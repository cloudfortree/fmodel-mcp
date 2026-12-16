using FModel.Mcp;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FModel.Mcp.Tests;

public sealed class LocalEnhancementsTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly string _repo = FindRepo();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "fmodel-local-ext-tests-" + Guid.NewGuid().ToString("N"));
    private FModelService _service = null!;
    private FModelTools _tools = null!;

    private string Fixture(params string[] paths) => Path.Combine([_repo, "CUE4Parse", "CUE4Parse.Tests", "Fixtures", "UE5_8", .. paths]);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_temp);
        var options = new ServerOptions { InputRoots = [_temp, Fixture()], OutputRoot = Path.Combine(_temp, "output") };
        _service = new(options, new(options));
        _tools = new(_service, options);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        Assert.True(PathPolicy.IsWithin(Path.GetTempPath(), _temp));
        Directory.Delete(_temp, true);
    }

    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "FModel.Mcp", "FModel.Mcp.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static JObject Data(CallToolResult result)
    {
        Assert.False(result.IsError, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(x => x.Text)));
        return JObject.Parse(result.Content.OfType<TextContentBlock>().First().Text);
    }

    [Fact]
    public async Task TrustSavedGameRootsAllowsSavedProfilesMappingsAndSecondarySettingsWithoutWideningSiblingFiles()
    {
        var staticOnlyRoot = Directory.CreateDirectory(Path.Combine(_temp, "static-only")).FullName;
        var mappingDir = Directory.CreateDirectory(Path.Combine(_temp, "external-mappings")).FullName;
        var explicitUsmap = Path.Combine(mappingDir, "Explicit.usmap");
        var siblingSecret = Path.Combine(mappingDir, "Secret.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), explicitUsmap);
        File.Copy(explicitUsmap, siblingSecret);

        var secondarySettingsPath = Path.Combine(_temp, "PortableAppSettings.json");
        var secondaryDir = Directory.CreateDirectory(Path.Combine(_temp, "portable-game")).FullName;
        File.WriteAllText(Path.Combine(secondaryDir, "Loose.ini"), "[Test]\nOk=1\n");
        File.WriteAllText(secondarySettingsPath, JObject.FromObject(new
        {
            GameDirectory = secondaryDir,
            OutputDirectory = Path.Combine(_temp, "portable-out"),
            PerDirectory = new Dictionary<string, object>
            {
                [secondaryDir] = new
                {
                    GameName = "PortableGame",
                    GameDirectory = secondaryDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                }
            }
        }).ToString());

        var primaryPath = Path.Combine(_temp, "PrimaryAppSettings.json");
        var primaryDir = Fixture("Pak", "Uncompressed");
        File.WriteAllText(primaryPath, JObject.FromObject(new
        {
            GameDirectory = primaryDir,
            OutputDirectory = _temp,
            PerDirectory = new Dictionary<string, object>
            {
                [primaryDir] = new
                {
                    GameName = "PrimaryGame",
                    GameDirectory = primaryDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = new[]
                    {
                        new { Overwrite = false, FilePath = "" },
                        new { Overwrite = true, FilePath = explicitUsmap }
                    }
                }
            }
        }).ToString());

        var options = new ServerOptions
        {
            InputRoots = [staticOnlyRoot],
            OutputRoot = Path.Combine(_temp, "saved-exports"),
            FModelSettingsPath = primaryPath,
            AdditionalFModelSettingsPaths = [secondarySettingsPath],
            TrustSavedGameRoots = true
        };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var listed = Data(await tools.ListSavedGames());
        var games = (JArray)listed["games"]!;
        Assert.Equal(2, games.Count);
        Assert.All(games, g => Assert.True((bool)g["allowed"]!));

        var openedPrimary = Data(await tools.OpenSavedGame(Ct));
        Assert.True((bool)openedPrimary["hasMappings"]!);
        var sid = (string)openedPrimary["sessionId"]!;
        Assert.True((await tools.SetMappings(sid, siblingSecret, Ct)).IsError);

        var openedSecondary = Data(await tools.OpenSavedGame(Ct, selector: "PortableGame"));
        Assert.True((int)openedSecondary["fileCount"]! > 0);
    }

    [Fact]
    public async Task OverlayIoStoreWithoutGlobalUtocUsesBaseGlobalDataExcludesModsAndDetectsArchiveChanges()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "BaseIoStore")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(baseDir, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(baseDir, "BaseConfig.ini"), "[Base]\nMode=Vanilla\n");
        var modsSubdir = Directory.CreateDirectory(Path.Combine(baseDir, "Content", "Paks", "~mods")).FullName;
        File.WriteAllText(Path.Combine(modsSubdir, "UnwantedMod.ini"), "[Mod]\nPolluted=1\n");

        var overlayDir = Directory.CreateDirectory(Path.Combine(_temp, "StandaloneModOverlay")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
        {
            var destName = "ModPatch_P" + Path.GetExtension(file);
            File.Copy(file, Path.Combine(overlayDir, destName));
        }

        var fullBaseDir = Directory.CreateDirectory(Path.Combine(_temp, "FullBaseIoStore")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(fullBaseDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(fullBaseDir, Path.GetFileName(file)));
        var fullModsDir = Directory.CreateDirectory(Path.Combine(fullBaseDir, "~mods")).FullName;
        File.WriteAllText(Path.Combine(fullModsDir, "IgnoredInVanilla.ini"), "ignored");

        var vanillaOpened = Data(await _tools.OpenGame(new()
        {
            Directory = fullBaseDir,
            Game = "GAME_UE5_8",
            ReadScriptData = true,
            ExcludeSubdirectories = ["~mods"]
        }, Ct));
        var vanillaId = (string)vanillaOpened["sessionId"]!;
        Assert.Empty((JArray)Data(await _tools.Search(vanillaId, Ct, query: "IgnoredInVanilla"))["items"]!);

        var standaloneOverlayOpened = Data(await _tools.OpenGame(new()
        {
            Directory = baseDir,
            Game = "GAME_UE5_8",
            ReadScriptData = true,
            ExcludeSubdirectories = ["~mods"],
            OverlayDirectories = [overlayDir]
        }, Ct));
        Assert.True((bool)standaloneOverlayOpened["hasIoStoreGlobalData"]!);
        var standaloneModId = (string)standaloneOverlayOpened["sessionId"]!;
        Assert.Empty((JArray)Data(await _tools.Search(standaloneModId, Ct, query: "UnwantedMod"))["items"]!);
        var bp = Data(await _tools.DecompileBlueprint(standaloneModId, "CUE4ParseFixtures/Content/Fixtures/Blueprints/BP_Fixture.uasset", Ct));
        Assert.Contains("class ", bp.ToString());

        var overlaidFullOpened = Data(await _tools.OpenGame(new()
        {
            Directory = fullBaseDir,
            Game = "GAME_UE5_8",
            ReadScriptData = true,
            ExcludeSubdirectories = ["~mods"],
            OverlayDirectories = [overlayDir]
        }, Ct));
        var overlaidFullId = (string)overlaidFullOpened["sessionId"]!;
        var cmp = Data(await _tools.Compare(vanillaId, overlaidFullId, Ct, limit: 200));
        var diffItems = (JArray)cmp["data"]!["items"]!;
        Assert.NotEmpty(diffItems);
        Assert.Contains(diffItems, item => (string?)item["change"] == "archive_changed" &&
            ((string?)item["after"]?["archive"])!.Contains("ModPatch_P", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RevocableTrustMissingOodleLooseOverlayMountAndPackageIdReadOrderPriority()
    {
        // 1. Missing Oodle DLL degrades gracefully without crashing service construction
        var staticRoot = Directory.CreateDirectory(Path.Combine(_temp, "manual-root")).FullName;
        var settingsPath = Path.Combine(_temp, "RevocableSettings.json");
        var dynamicGameDir = Directory.CreateDirectory(Path.Combine(_temp, "dynamic-saved-game")).FullName;
        File.WriteAllText(Path.Combine(dynamicGameDir, "Game.ini"), "[Base]\nValue=1\n");
        var settingsObj = JObject.FromObject(new
        {
            GameDirectory = dynamicGameDir,
            OutputDirectory = Path.Combine(_temp, "dyn-out"),
            PerDirectory = new Dictionary<string, object>
            {
                [dynamicGameDir] = new
                {
                    GameName = "DynGame",
                    GameDirectory = dynamicGameDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                }
            }
        });
        File.WriteAllText(settingsPath, settingsObj.ToString());

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "rev-exports"),
            OodleLibrary = Path.Combine(_temp, "missing-oodle-data-shared.dll"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = true
        };
        await using (var svc = new FModelService(opts, new(opts)))
        {
            var tls = new FModelTools(svc, opts);
            var caps = Data(await tls.Capabilities());
            Assert.False((bool)caps["oodleLoaded"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)caps["oodleLoadError"]));
            Assert.True((bool)Data(await tls.ListSavedGames())["games"]![0]!["allowed"]!);

            // Remove the saved game from AppSettings.json -> dynamic authorization is revoked immediately
            ((JObject)settingsObj["PerDirectory"]!).Remove(dynamicGameDir);
            File.WriteAllText(settingsPath, settingsObj.ToString());
            Assert.True((await tls.OpenGame(new() { Directory = dynamicGameDir, Game = "GAME_UE5_8" }, Ct)).IsError);
        }

        // 1b. Valid loadable DLL missing Oodle exports (EntryPointNotFoundException) also degrades gracefully
        var nonOodleDll = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "version.dll")
            : typeof(FModelService).Assembly.Location;
        var entryPointOpts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "ep-exports"),
            OodleLibrary = nonOodleDll
        };
        await using (var epSvc = new FModelService(entryPointOpts, new(entryPointOpts)))
        {
            var epCaps = Data(await new FModelTools(epSvc, entryPointOpts).Capabilities());
            Assert.False((bool)epCaps["oodleLoaded"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)epCaps["oodleLoadError"]));
        }

        // 2. Mixed overlay directory containing BOTH an archive with a different virtual root AND loose files keeps the base virtual mount root for loose files
        var looseBase = Directory.CreateDirectory(Path.Combine(_temp, "ProjectAlpha")).FullName;
        Directory.CreateDirectory(Path.Combine(looseBase, "Config"));
        File.WriteAllText(Path.Combine(looseBase, "Config", "DefaultGame.ini"), "[Test]\nStage=Base\n");

        var looseOverlay = Directory.CreateDirectory(Path.Combine(_temp, "ArbitraryModFolder")).FullName;
        foreach (var pak in Directory.GetFiles(Fixture("Pak", "Uncompressed"), "*.pak"))
            File.Copy(pak, Path.Combine(looseOverlay, Path.GetFileName(pak)));
        Directory.CreateDirectory(Path.Combine(looseOverlay, "Config"));
        File.WriteAllText(Path.Combine(looseOverlay, "Config", "DefaultGame.ini"), "[Test]\nStage=Overlaid\n");

        var looseOpened = Data(await _tools.OpenGame(new()
        {
            Directory = looseBase,
            Game = "GAME_UE5_8",
            OverlayDirectories = [looseOverlay]
        }, Ct));
        var looseSid = (string)looseOpened["sessionId"]!;
        var readOverlaid = Data(await _tools.ReadFile(looseSid, "ProjectAlpha/Config/DefaultGame.ini", Ct));
        Assert.Contains("Stage=Overlaid", (string)readOverlaid["text"]!);

        // 3. IoStore overlay WITHOUT _P suffix keeps higher ReadOrder in both virtual paths and Files.ById even under concurrent parallel AddFiles
        var baseIoDir = Directory.CreateDirectory(Path.Combine(_temp, "OrderBaseIo")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(baseIoDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(baseIoDir, Path.GetFileName(file)));

        var nonPatchNamedOverlay = Directory.CreateDirectory(Path.Combine(_temp, "CustomNamedOverlay")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(nonPatchNamedOverlay, "CustomModContainer" + Path.GetExtension(file)));

        using var provider = new CUE4Parse.FileProvider.DefaultFileProvider(
            baseIoDir, SearchOption.AllDirectories, new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8), StringComparer.OrdinalIgnoreCase);
        provider.Initialize();
        var overlayUtoc = new FileInfo(Path.Combine(nonPatchNamedOverlay, "CustomModContainer.utoc"));
        provider.RegisterVfs(overlayUtoc);
        foreach (var r in provider.UnloadedVfs.Where(x => x.Name.StartsWith("CustomModContainer", StringComparison.OrdinalIgnoreCase)))
            if (r is CUE4Parse.UE4.VirtualFileSystem.AbstractVfsReader vr) vr.CustomReadOrder = 25_000;
        provider.Mount();
        var targetPkg = provider.Files.ById.First();
        var baseReader = provider.MountedVfs.First(x => !x.Name.StartsWith("CustomModContainer", StringComparison.OrdinalIgnoreCase));
        var overlayReader = provider.MountedVfs.First(x => x.Name.StartsWith("CustomModContainer", StringComparison.OrdinalIgnoreCase));
        Parallel.For(0, 64, idx =>
        {
            if (idx % 2 == 0) provider.Files.AddFiles(baseReader.Files, readOrder: 3);
            else provider.Files.AddFiles(overlayReader.Files, readOrder: 25_000);
        });
        Assert.Equal("CustomModContainer.utoc", (provider.Files.ById[targetPkg.Key] as CUE4Parse.UE4.VirtualFileSystem.VfsEntry)?.Vfs.Name);
    }

    [Fact]
    public async Task MalformedSavedEntriesTrailingSlashesAndNumericOverlayPatchOrderStaySafe()
    {
        // 1. Malformed OutputDirectory and earlier PerDirectory entries must not revoke TrustSavedGameRoots for later healthy siblings
        var staticOnly = Directory.CreateDirectory(Path.Combine(_temp, "static-root-iso")).FullName;
        var healthyDir = Directory.CreateDirectory(Path.Combine(_temp, "healthy-after-malformed")).FullName;
        File.WriteAllText(Path.Combine(healthyDir, "Game.ini"), "[Ok]\nValid=1\n");
        var explicitUsmap = Path.Combine(_temp, "ValidMap.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), explicitUsmap);

        var primaryPath = Path.Combine(_temp, "MalformedThenHealthy.json");
        File.WriteAllText(primaryPath, JObject.FromObject(new
        {
            GameDirectory = healthyDir,
            OutputDirectory = new[] { "not-a-string" },
            PerDirectory = new Dictionary<string, object>
            {
                ["bad-null-char"] = new { GameName = "NullCharDir", GameDirectory = "C:\\bad\0path", UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8, TexturePlatform = 0 },
                ["bad-overwrite"] = new
                {
                    GameName = "BadOverwriteType",
                    GameDirectory = Path.Combine(_temp, "bad-overwrite-dir"),
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = new object[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = "yes", FilePath = 123 } }
                },
                [healthyDir + Path.DirectorySeparatorChar] = new
                {
                    GameName = "HealthyAfterMalformed",
                    GameDirectory = healthyDir + Path.DirectorySeparatorChar,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = new object[]
                    {
                        new { Overwrite = false, FilePath = "" },
                        new { Overwrite = true, FilePath = explicitUsmap }
                    }
                }
            }
        }).ToString());

        // 2. Trailing directory separator in secondary AppSettings.json deduplicates cleanly with primary
        var secondaryPath = Path.Combine(_temp, "DuplicateTrailingSlash.json");
        File.WriteAllText(secondaryPath, JObject.FromObject(new
        {
            GameDirectory = healthyDir,
            PerDirectory = new Dictionary<string, object>
            {
                [healthyDir] = new
                {
                    GameName = "HealthyAfterMalformed",
                    GameDirectory = healthyDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0
                }
            }
        }).ToString());

        var opts = new ServerOptions
        {
            InputRoots = [staticOnly],
            OutputRoot = Path.Combine(_temp, "iso-exports"),
            FModelSettingsPath = primaryPath,
            AdditionalFModelSettingsPaths = [secondaryPath],
            TrustSavedGameRoots = true
        };
        await using (var svc = new FModelService(opts, new(opts)))
        {
            var tls = new FModelTools(svc, opts);
            var listed = Data(await tls.ListSavedGames());
            var games = (JArray)listed["games"]!;
            var healthyMatches = games.Where(g => (string)g["name"]! == "HealthyAfterMalformed").ToArray();
            Assert.Single(healthyMatches);
            Assert.True((bool)healthyMatches[0]["supported"]!);
            Assert.True((bool)healthyMatches[0]["allowed"]!);
            Assert.True((bool)healthyMatches[0]["selected"]!);
            var openedEmpty = Data(await tls.OpenSavedGame(Ct));
            Assert.True((bool)openedEmpty["hasMappings"]!);
            Data(await tls.CloseGame((string)openedEmpty["sessionId"]!, Ct));
            var openedByTrimmedDir = Data(await tls.OpenSavedGame(Ct, selector: healthyDir));
            Assert.True((bool)openedByTrimmedDir["hasMappings"]!);
            Data(await tls.CloseGame((string)openedByTrimmedDir["sessionId"]!, Ct));
        }

        // 3. Trailing directory separator cannot bypass self-overlay or duplicate-overlay rejection
        var modDir = Directory.CreateDirectory(Path.Combine(_temp, "TrailingSlashMod")).FullName;
        var selfOverlayRes = await _tools.OpenGame(new()
        {
            Directory = healthyDir + Path.DirectorySeparatorChar,
            Game = "GAME_UE5_8",
            OverlayDirectories = [healthyDir]
        }, Ct);
        Assert.True(selfOverlayRes.IsError);
        var dupOverlayRes = await _tools.OpenGame(new()
        {
            Directory = healthyDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [modDir + Path.DirectorySeparatorChar, modDir]
        }, Ct);
        Assert.True(dupOverlayRes.IsError);

        // 4. Overlay numeric _10_P beats _2_P and overlay beats delayed-key _20000_P base patch (P2-20)
        var numericOrder2 = FModelService.ComputeUnrealPatchPriority("Mod_2_P.utoc");
        var numericOrder10 = FModelService.ComputeUnrealPatchPriority("Mod_10_P.utoc");
        Assert.True(numericOrder10.PatchOrder > numericOrder2.PatchOrder);

        var baseEncryptedDir = Directory.CreateDirectory(Path.Combine(_temp, "BaseDelayed20000P")).FullName;
        var key = Enumerable.Range(31, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(baseEncryptedDir, "pakchunk0_20000_P.pak"), key);
        var overlayPatchDir = Directory.CreateDirectory(Path.Combine(_temp, "OverlayNumericOrder")).FullName;
        PakFixture.WriteEncryptedIndex(Path.Combine(overlayPatchDir, "Mod_2_P.pak"), key);
        PakFixture.WriteEncryptedIndex(Path.Combine(overlayPatchDir, "Mod_10_P.pak"), key);

        var delayedOpened = Data(await _tools.OpenGame(new()
        {
            Directory = baseEncryptedDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [overlayPatchDir]
        }, Ct));
        var delayedSid = (string)delayedOpened["sessionId"]!;
        Data(await _tools.SubmitKeys(delayedSid, new Dictionary<string, string> { [new string('0', 32)] = hex }, Ct));
        var assets = (JArray)Data(await _tools.Search(delayedSid, Ct))["items"]!;
        Assert.NotEmpty(assets);
        Assert.Equal("Mod_10_P.pak", (string)assets[0]["archive"]!);
    }

    [Fact]
    public async Task LiveSessionRevocationSecondarySettingsIsolationAndInvalidOodlePathDegradeSafely()
    {
        // P1-05: Removing a saved game from AppSettings.json immediately revokes already-open archive sessions.
        var staticRoot = Directory.CreateDirectory(Path.Combine(_temp, "live-rev-static")).FullName;
        var gameDir = Directory.CreateDirectory(Path.Combine(_temp, "live-rev-game")).FullName;
        var key = Enumerable.Range(51, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(gameDir, "live.pak"), key);

        var primaryPath = Path.Combine(_temp, "LiveRevPrimary.json");
        var corruptSecondaryPath = Path.Combine(_temp, "LiveRevCorruptSecondary.json");
        File.WriteAllText(corruptSecondaryPath, "{ broken-secondary-json");

        var primaryObj = JObject.FromObject(new
        {
            GameDirectory = gameDir,
            OutputDirectory = Path.Combine(_temp, "live-rev-out"),
            PerDirectory = new Dictionary<string, object>
            {
                [gameDir] = new
                {
                    GameName = "LiveRevGame",
                    GameDirectory = gameDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    AesKeys = new { mainKey = hex, dynamicKeys = Array.Empty<object>() },
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                }
            }
        });
        File.WriteAllText(primaryPath, primaryObj.ToString());

        // P3-04: Invalid OodleLibrary characters must degrade safely instead of crashing construction.
        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "live-rev-exports"),
            OodleLibrary = "C:\\bad\0oodle.dll",
            FModelSettingsPath = primaryPath,
            AdditionalFModelSettingsPaths = [corruptSecondaryPath],
            TrustSavedGameRoots = true
        };
        await using var svc = new FModelService(opts, new(opts));
        var tls = new FModelTools(svc, opts);

        var caps = Data(await tls.Capabilities());
        Assert.False((bool)caps["oodleLoaded"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)caps["oodleLoadError"]));

        // P2-12: Corrupt secondary settings file is isolated with warning while healthy primary works.
        var listed = Data(await tls.ListSavedGames());
        Assert.NotEmpty((JArray)listed["settingsWarnings"]!);
        Assert.Single((JArray)listed["games"]!);

        var opened = Data(await tls.OpenSavedGame(Ct));
        var sid = (string)opened["sessionId"]!;
        var okRead = Data(await tls.ReadFile(sid, "SyntheticGame/Config/Test.ini", Ct));
        Assert.Contains("Value=42", (string)okRead["text"]!);

        // Revoke saved entry -> existing session reads, key submissions, and exports fail immediately, while close remains allowed.
        ((JObject)primaryObj["PerDirectory"]!).Remove(gameDir);
        File.WriteAllText(primaryPath, primaryObj.ToString());

        Assert.True((await tls.ReadFile(sid, "SyntheticGame/Config/Test.ini", Ct)).IsError);
        Assert.True((await tls.SubmitKeys(sid, new Dictionary<string, string> { [new string('0', 32)] = hex }, Ct)).IsError);
        Assert.True((await tls.StartExport(sid, new() { Paths = ["SyntheticGame/Config/Test.ini"], Mode = "raw" }, Ct)).IsError);
        var closed = Data(await tls.CloseGame(sid, Ct));
        Assert.True((bool)closed["closed"]!);
    }

    [Fact]
    public async Task RealIoStorePatchOverlayOverridesDirectHardSoftReverseRefsAndRejectsCrossFormatShadowing()
    {
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "RealPatchIoBase")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(baseDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase.*"))
            File.Copy(file, Path.Combine(baseDir, Path.GetFileName(file)));

        var ioOverlayDir = Directory.CreateDirectory(Path.Combine(_temp, "RealPatchIoOverlay")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase_0_P.*"))
            File.Copy(file, Path.Combine(ioOverlayDir, "CustomNoSuffixOverlay" + Path.GetExtension(file)));

        var opened = Data(await _tools.OpenGame(new()
        {
            Directory = baseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [ioOverlayDir]
        }, Ct));
        var sid = (string)opened["sessionId"]!;
        var mounts = (JArray)opened["overlayMounts"]!;
        Assert.Single(mounts);
        Assert.Equal(1, (int)mounts[0]["mountedArchives"]!);

        const string targetPath = "CUE4ParseFixtures/Content/PatchFixtures/DA_PatchTarget.uasset";
        const string refPath = "CUE4ParseFixtures/Content/PatchFixtures/DA_PatchReferencer.uasset";

        // Direct properties read sees patched values (0x22222222 == 572662306, "Patch version").
        var targetProps = Data(await _tools.Properties(sid, targetPath, Ct, objectName: "DA_PatchTarget", pointer: "/Properties"));
        Assert.Contains("Patch version", targetProps.ToString());
        Assert.Contains("572662306", targetProps.ToString());

        // Referencer dependencies & reverse referencers both resolve cleanly across overlay.
        var deps = Data(await _tools.References(sid, refPath, Ct, direction: "dependencies"));
        Assert.Contains("DA_PatchTarget", deps.ToString());
        var refs = Data(await _tools.References(sid, targetPath, Ct, direction: "referencers"));
        Assert.Contains("DA_PatchReferencer.uasset", refs.ToString());

        // Section 10.1: Verify actual hard-reference and soft-reference UObject loads directly on the live MCP session's Provider!
        var liveSessionProvider = _service.GetSessionProviderForTest(sid);
        Assert.NotNull(liveSessionProvider);
        var liveReferencer = liveSessionProvider!.LoadPackage(refPath).GetExport("DA_PatchReferencer");
        var liveHardTarget = Assert.IsAssignableFrom<CUE4Parse.UE4.Assets.Exports.UObject>(
            liveReferencer.Get<CUE4Parse.UE4.Objects.UObject.FPackageIndex>("HardObjectReference").Load());
        Assert.Equal(0x22222222, liveHardTarget.Get<int>("BaseMarker"));
        Assert.Equal("Patch version", liveHardTarget.Get<string>("BaseString"));
        Assert.Equal(200, liveHardTarget.Get<int>("Integer"));
        Assert.Equal("Patch payload", liveHardTarget.Get<string>("String"));
        var liveSoftPath = liveReferencer.Get<CUE4Parse.UE4.Objects.UObject.FSoftObjectPath>("SoftObjectReference").ToString();
        var liveSoftTarget = liveSessionProvider.LoadPackageObject<CUE4Parse.UE4.Assets.Exports.UObject>(liveSoftPath);
        Assert.Equal(0x22222222, liveSoftTarget.Get<int>("BaseMarker"));
        Assert.Equal("Patch version", liveSoftTarget.Get<string>("BaseString"));
        Assert.Equal(200, liveSoftTarget.Get<int>("Integer"));
        Assert.Equal("Patch payload", liveSoftTarget.Get<string>("String"));

        Data(await _tools.CloseGame(sid, Ct));

        // Section 12.1: Verify actual hard-reference and soft-reference UObject loads resolve patched 0x22222222 / "Patch version".
        using (var directProvider = new CUE4Parse.FileProvider.DefaultFileProvider(
            baseDir, SearchOption.AllDirectories, new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8), StringComparer.OrdinalIgnoreCase))
        {
            directProvider.Initialize();
            directProvider.Mount();
            directProvider.RegisterVfs(new FileInfo(Path.Combine(ioOverlayDir, "CustomNoSuffixOverlay.utoc")));
            foreach (var r in directProvider.UnloadedVfs.Where(x => x.Name.StartsWith("CustomNoSuffixOverlay", StringComparison.OrdinalIgnoreCase)))
                if (r is CUE4Parse.UE4.VirtualFileSystem.AbstractVfsReader vr) vr.CustomReadOrder = 10_000_001_000_000L;
            directProvider.Mount();

            var referencer = directProvider.LoadPackage(refPath).GetExport("DA_PatchReferencer");
            var hardTarget = Assert.IsAssignableFrom<CUE4Parse.UE4.Assets.Exports.UObject>(
                referencer.Get<CUE4Parse.UE4.Objects.UObject.FPackageIndex>("HardObjectReference").Load());
            Assert.Equal(0x22222222, hardTarget.Get<int>("BaseMarker"));
            Assert.Equal("Patch version", hardTarget.Get<string>("BaseString"));
            Assert.Equal(200, hardTarget.Get<int>("Integer"));
            Assert.Equal("Patch payload", hardTarget.Get<string>("String"));

            var softPath = referencer.Get<CUE4Parse.UE4.Objects.UObject.FSoftObjectPath>("SoftObjectReference").ToString();
            var softTarget = directProvider.LoadPackageObject<CUE4Parse.UE4.Assets.Exports.UObject>(softPath);
            Assert.Equal(0x22222222, softTarget.Get<int>("BaseMarker"));
            Assert.Equal("Patch version", softTarget.Get<string>("BaseString"));
            Assert.Equal(200, softTarget.Get<int>("Integer"));
            Assert.Equal("Patch payload", softTarget.Get<string>("String"));

            // R2-P2-08: Simulate legacy IoStore header with null OptionalSegment* arrays; ScanForPackageRefs must not throw NRE.
            foreach (var ioReader in directProvider.MountedVfs.OfType<CUE4Parse.UE4.IO.IoStoreReader>())
            {
                if (ioReader.ContainerHeader is { } hdr)
                {
                    hdr.OptionalSegmentPackageIds = null!;
                    hdr.OptionalSegmentStoreEntries = null!;
                }
            }
            var legacyRefs = directProvider.ScanForPackageRefs(directProvider.Files[targetPath]);
            Assert.Contains(legacyRefs, r => r.Path.EndsWith("DA_PatchReferencer.uasset", StringComparison.OrdinalIgnoreCase));
        }

        // P1-08: PAK package shadowing an IoStore package MUST be rejected with error="unsupported".
        var pakOverlayDir = Directory.CreateDirectory(Path.Combine(_temp, "RealPatchPakShadow")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("Patch", "Pak"), "CUE4ParseFixtures-PatchBase_0_P.*"))
            File.Copy(file, Path.Combine(pakOverlayDir, Path.GetFileName(file)));

        var crossFormat = await _tools.OpenGame(new()
        {
            Directory = baseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [pakOverlayDir]
        }, Ct);
        Assert.True(crossFormat.IsError);
        var cfErr = JObject.Parse(crossFormat.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("unsupported", (string)cfErr["error"]!);
    }

    [Fact]
    public async Task DelayedBaseRootReRootsLooseOverlaysBrokenOverlayFailsAndExcludeOverlapRulesEnforced()
    {
        // P2-26 & P2-29: Base named "Paks" with encrypted archive revealing "SyntheticGame" on SubmitKeys re-roots loose overlay.
        var basePaks = Directory.CreateDirectory(Path.Combine(_temp, "re-root-case", "Paks")).FullName;
        var key = Enumerable.Range(61, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(basePaks, "base_enc.pak"), key);

        var looseOverlay = Directory.CreateDirectory(Path.Combine(_temp, "re-root-loose-mod")).FullName;
        Directory.CreateDirectory(Path.Combine(looseOverlay, "Config"));
        File.WriteAllText(Path.Combine(looseOverlay, "Config", "Test.ini"), "[Fixture]\nFromOverlay=777\n");

        var opened = Data(await _tools.OpenGame(new()
        {
            Directory = basePaks,
            Game = "GAME_UE5_8",
            OverlayDirectories = [looseOverlay]
        }, Ct));
        var sid = (string)opened["sessionId"]!;
        var afterKeys = Data(await _tools.SubmitKeys(sid, new Dictionary<string, string> { [new string('0', 32)] = hex }, Ct));
        Assert.Equal("SyntheticGame", (string)afterKeys["projectName"]!);
        var readOverlaid = Data(await _tools.ReadFile(sid, "SyntheticGame/Config/Test.ini", Ct));
        Assert.Contains("FromOverlay=777", (string)readOverlaid["text"]!);
        Data(await _tools.CloseGame(sid, Ct));

        // P2-31: Broken overlay with orphaned .utoc (missing .ucas) fails with clear diagnostic.
        var brokenOverlay = Directory.CreateDirectory(Path.Combine(_temp, "broken-utoc-only")).FullName;
        var sampleUtoc = Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed"), "*.utoc").First();
        File.Copy(sampleUtoc, Path.Combine(brokenOverlay, "OrphanOnly.utoc"));
        var brokenRes = await _tools.OpenGame(new()
        {
            Directory = basePaks,
            Game = "GAME_UE5_8",
            OverlayDirectories = [brokenOverlay]
        }, Ct);
        Assert.True(brokenRes.IsError);
        Assert.Contains("failedRegistrations=1", brokenRes.Content.OfType<TextContentBlock>().First().Text);

        // P2-32: Leading '/' in ExcludeSubdirectories rejected; '..mods' allowed; nested overlay requires explicit exclusion.
        var baseNested = Directory.CreateDirectory(Path.Combine(_temp, "nested-base")).FullName;
        File.WriteAllText(Path.Combine(baseNested, "Base.ini"), "[Base]\nOk=1\n");
        var dotDotMods = Directory.CreateDirectory(Path.Combine(baseNested, "..mods")).FullName;
        File.WriteAllText(Path.Combine(dotDotMods, "Skipped.ini"), "[Skip]\nX=1\n");
        var nestedSubOverlay = Directory.CreateDirectory(Path.Combine(baseNested, "ext_mods")).FullName;
        File.WriteAllText(Path.Combine(nestedSubOverlay, "Overlay.ini"), "[Overlay]\nY=1\n");

        Assert.True((await _tools.OpenGame(new()
        {
            Directory = baseNested,
            Game = "GAME_UE5_8",
            ExcludeSubdirectories = ["/mods"]
        }, Ct)).IsError);

        Assert.True((await _tools.OpenGame(new()
        {
            Directory = baseNested,
            Game = "GAME_UE5_8",
            OverlayDirectories = [nestedSubOverlay]
        }, Ct)).IsError);

        var nestedOk = Data(await _tools.OpenGame(new()
        {
            Directory = baseNested,
            Game = "GAME_UE5_8",
            ExcludeSubdirectories = ["..mods", "ext_mods"],
            OverlayDirectories = [nestedSubOverlay]
        }, Ct));
        var nestedSid = (string)nestedOk["sessionId"]!;
        Assert.Empty((JArray)Data(await _tools.Search(nestedSid, Ct, query: "Skipped.ini"))["items"]!);
        Assert.Single((JArray)Data(await _tools.Search(nestedSid, Ct, query: "Overlay.ini"))["items"]!);
        Data(await _tools.CloseGame(nestedSid, Ct));
    }

    [Fact]
    public async Task DelayedCrossFormatConflictInvalidatesSessionAndPostMountPreservesLooseOverlayPriority()
    {
        // R2-P1-01: Delayed SubmitKeys cross-format conflict must invalidate and remove the session cleanly.
        var ioBaseDir = Directory.CreateDirectory(Path.Combine(_temp, "DelayedConflictIoBase")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(ioBaseDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase.*"))
            File.Copy(file, Path.Combine(ioBaseDir, Path.GetFileName(file)));

        var delayedOverlay = Directory.CreateDirectory(Path.Combine(_temp, "DelayedConflictEncPakOverlay")).FullName;
        var key = Enumerable.Range(71, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        WriteCustomEncryptedIndexPak(
            Path.Combine(delayedOverlay, "shadow_enc.pak"),
            key,
            "../../../CUE4ParseFixtures/",
            "Content/PatchFixtures/DA_PatchTarget.uasset",
            System.Text.Encoding.UTF8.GetBytes("synthetic-shadow-uasset"));

        var opened = Data(await _tools.OpenGame(new()
        {
            Directory = ioBaseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [delayedOverlay]
        }, Ct));
        var sid = (string)opened["sessionId"]!;

        var conflictRes = await _tools.SubmitKeys(sid, new Dictionary<string, string> { [new string('0', 32)] = hex }, Ct);
        Assert.True(conflictRes.IsError);
        var cfErr = JObject.Parse(conflictRes.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("unsupported", (string)cfErr["error"]!);

        // Session must be fully invalidated and removed; CloseGame remains idempotent.
        Assert.True((await _tools.ReadFile(sid, "CUE4ParseFixtures/Content/PatchFixtures/DA_PatchTarget.uasset", Ct)).IsError);
        Assert.True((await _tools.Search(sid, Ct)).IsError);
        Assert.True((await _tools.SessionInfo(sid, Ct)).IsError);
        Assert.True((await _tools.StartExport(sid, new() { Paths = ["CUE4ParseFixtures/Content/PatchFixtures/DA_PatchTarget.uasset"], Mode = "raw" }, Ct)).IsError);
        var sessionsAfterConflict = (JArray)Data(await _tools.Sessions())["sessions"]!;
        Assert.DoesNotContain(sessionsAfterConflict, s => (string)s["sessionId"]! == sid);
        Assert.True((bool)Data(await _tools.CloseGame(sid, Ct))["closed"]!);

        // R2-P1-02: PostMount() unmounting a failed plaintext-index PAK must preserve all loose overlay priorities.
        var pmBase = Directory.CreateDirectory(Path.Combine(_temp, "PostMountPreserveBase")).FullName;
        Directory.CreateDirectory(Path.Combine(pmBase, "Config"));
        File.WriteAllText(Path.Combine(pmBase, "Config", "Priority.ini"), "[Order]\nLayer=BaseLoose\n");
        var wrongKey = Enumerable.Range(81, 32).Select(i => (byte)i).ToArray();
        // Plaintext-index PAK with encrypted DefaultGame.ini triggers PostMount() unmountedAny=true when key is missing/wrong.
        WriteCustomPlainIndexPak(
            Path.Combine(pmBase, "bad_ini_encrypted.pak"),
            wrongKey,
            "../../../SyntheticGame/",
            "Config/DefaultGame.ini",
            "[/Script/EngineSettings.GeneralProjectSettings]\nProjectName=SyntheticGame\n",
            encryptPayload: true);
        // Unencrypted base PAK providing Priority.ini at normal archive priority.
        WriteCustomPlainIndexPak(
            Path.Combine(pmBase, "base_plain.pak"),
            wrongKey,
            "../../../SyntheticGame/",
            "Config/Priority.ini",
            "[Order]\nLayer=BasePak\n",
            encryptPayload: false);

        var pmOverlay1 = Directory.CreateDirectory(Path.Combine(_temp, "PostMountOverlay1")).FullName;
        Directory.CreateDirectory(Path.Combine(pmOverlay1, "Config"));
        File.WriteAllText(Path.Combine(pmOverlay1, "Config", "Priority.ini"), "[Order]\nLayer=Overlay1Loose\n");

        var pmOverlay2 = Directory.CreateDirectory(Path.Combine(_temp, "PostMountOverlay2")).FullName;
        Directory.CreateDirectory(Path.Combine(pmOverlay2, "Config"));
        File.WriteAllText(Path.Combine(pmOverlay2, "Config", "Priority.ini"), "[Order]\nLayer=Overlay2Loose\n");

        var pmOpened = Data(await _tools.OpenGame(new()
        {
            Directory = pmBase,
            Game = "GAME_UE5_8",
            OverlayDirectories = [pmOverlay1, pmOverlay2]
        }, Ct));
        var pmSid = (string)pmOpened["sessionId"]!;
        // bad_ini_encrypted.pak was unmounted by PostMount, leaving base_plain.pak mounted and loose overlay layers intact!
        Assert.Equal(1, (int)pmOpened["unloadedArchives"]!);
        var readWinner = Data(await _tools.ReadFile(pmSid, "SyntheticGame/Config/Priority.ini", Ct));
        Assert.Contains("Layer=Overlay2Loose", (string)readWinner["text"]!);
        Data(await _tools.CloseGame(pmSid, Ct));
    }

    [Fact]
    public async Task RevocationMatrixBaseGlobalOwnershipBoundedFailedArchivesAndOptionalByIdTieBreakHold()
    {
        // R2-P2-13, R2-P2-14 & Section 12.3: Revocation matrix (SubmitKeys first, StartExport first, ListSessions filtering,
        // overlay-only revocation, and directoryAllowed vs mappingAllowed split).
        var staticRoot = Directory.CreateDirectory(Path.Combine(_temp, "matrix-static")).FullName;
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "matrix-base")).FullName;
        var overlayDir = Directory.CreateDirectory(Path.Combine(_temp, "matrix-overlay")).FullName;
        var outsideMapDir = Directory.CreateDirectory(Path.Combine(_temp, "matrix-outside-map")).FullName;
        var outsideUsmap = Path.Combine(outsideMapDir, "Outside.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), outsideUsmap);

        var key = Enumerable.Range(91, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(baseDir, "base.pak"), key);
        File.WriteAllText(Path.Combine(overlayDir, "Extra.ini"), "[Extra]\nOk=1\n");

        var settingsPath = Path.Combine(_temp, "MatrixSettings.json");
        JObject MakeSettings(bool includeBase, bool includeOverlay, string? explicitMap = null)
        {
            var perDir = new JObject();
            if (includeBase)
            {
                perDir[baseDir] = JObject.FromObject(new
                {
                    GameName = "MatrixBase",
                    GameDirectory = baseDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    AesKeys = new { mainKey = hex, dynamicKeys = Array.Empty<object>() },
                    Endpoints = explicitMap is null
                        ? new object[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                        : new object[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = true, FilePath = explicitMap } }
                });
            }
            if (includeOverlay)
            {
                perDir[overlayDir] = JObject.FromObject(new
                {
                    GameName = "MatrixOverlay",
                    GameDirectory = overlayDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0
                });
            }
            return new JObject { ["GameDirectory"] = baseDir, ["PerDirectory"] = perDir };
        }

        // 1. Mapping-only disallowed: static InputRoots allows baseDir, TrustSavedGameRoots=false, explicit mapping outside InputRoots.
        File.WriteAllText(settingsPath, MakeSettings(true, false, outsideUsmap).ToString());
        var staticMapOpts = new ServerOptions
        {
            InputRoots = [baseDir],
            OutputRoot = Path.Combine(_temp, "matrix-exports-static"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = false
        };
        await using (var staticSvc = new FModelService(staticMapOpts, new(staticMapOpts)))
        {
            var staticTools = new FModelTools(staticSvc, staticMapOpts);
            var listed = Data(await staticTools.ListSavedGames());
            var item = listed["games"]![0]!;
            Assert.True((bool)item["directoryAllowed"]!);
            Assert.False((bool)item["mappingAllowed"]!);
            Assert.False((bool)item["allowed"]!);
            Assert.True((bool)item["directoryExists"]!);
        }

        // 2. Dynamic trust revocation matrix across first-call SubmitKeys, first-call StartExport, ListSessions, and overlay-only revocation.
        File.WriteAllText(settingsPath, MakeSettings(true, true).ToString());
        var dynOpts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "matrix-exports-dyn"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = true,
            MaxSessions = 6
        };
        await using (var dynSvc = new FModelService(dynOpts, new(dynOpts)))
        {
            var dynTools = new FModelTools(dynSvc, dynOpts);
            var sSubmit = (string)Data(await dynTools.OpenSavedGame(Ct, selector: "MatrixBase"))["sessionId"]!;
            var sExport = (string)Data(await dynTools.OpenSavedGame(Ct, selector: "MatrixBase"))["sessionId"]!;
            var sList = (string)Data(await dynTools.OpenSavedGame(Ct, selector: "MatrixBase"))["sessionId"]!;
            var sOverlay = (string)Data(await dynTools.OpenSavedGame(Ct, selector: "MatrixBase", overlayDirectories: [overlayDir]))["sessionId"]!;

            // Revoke ONLY overlayDir while baseDir remains authorized -> sOverlay must be revoked while base sessions remain healthy!
            File.WriteAllText(settingsPath, MakeSettings(true, false).ToString());
            Assert.True((await dynTools.ReadFile(sOverlay, "SyntheticGame/Config/Test.ini", Ct)).IsError);
            Assert.Contains("Value=42", (string)Data(await dynTools.ReadFile(sSubmit, "SyntheticGame/Config/Test.ini", Ct))["text"]!);

            // Now revoke baseDir too -> first-call SubmitKeys fails, first-call StartExport fails, ListSessions hides & cleans up sList!
            File.WriteAllText(settingsPath, MakeSettings(false, false).ToString());
            Assert.True((await dynTools.SubmitKeys(sSubmit, new Dictionary<string, string> { [new string('0', 32)] = hex }, Ct)).IsError);
            Assert.True((await dynTools.StartExport(sExport, new() { Paths = ["SyntheticGame/Config/Test.ini"], Mode = "raw" }, Ct)).IsError);
            var activeSessions = (JArray)Data(await dynTools.Sessions())["sessions"]!;
            Assert.Empty(activeSessions);
            Assert.True((await dynTools.SessionInfo(sList, Ct)).IsError);
        }

        // R2-P2-16 & R2-P2-18: Base owns global.utoc (overlay global.utoc skipped) AND failedArchives capped to 16 samples.
        var globalBaseDir = Directory.CreateDirectory(Path.Combine(_temp, "GlobalOwnerBase")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(globalBaseDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase.*"))
            File.Copy(file, Path.Combine(globalBaseDir, Path.GetFileName(file)));

        var noisyOverlay = Directory.CreateDirectory(Path.Combine(_temp, "GlobalOwnerAndNoisyOverlay")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(noisyOverlay, Path.GetFileName(file)));
        var sampleUtoc = Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed"), "*.utoc").First();
        for (var i = 1; i <= 20; i++)
            File.Copy(sampleUtoc, Path.Combine(noisyOverlay, $"Orphan_{i:D2}.utoc"));
        Directory.CreateDirectory(Path.Combine(noisyOverlay, "Config"));
        File.WriteAllText(Path.Combine(noisyOverlay, "Config", "NoisyOk.ini"), "[Noisy]\nOk=1\n");

        var globalOpened = Data(await _tools.OpenGame(new()
        {
            Directory = globalBaseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [noisyOverlay]
        }, Ct));
        Assert.Equal("base", (string?)globalOpened["globalDataSource"]);
        var mount = globalOpened["overlayMounts"]![0]!;
        Assert.Equal(1, (int)mount["skippedGlobalContainers"]!);
        Assert.Equal(20, (int)mount["failedRegistrations"]!);
        Assert.Equal(16, ((JArray)mount["failedArchives"]!).Count);
        Assert.True((bool)mount["failedArchivesTruncated"]!);
        Data(await _tools.CloseGame((string)globalOpened["sessionId"]!, Ct));

        // Section 12.2: OptionalById + equal-Order Seq tie-breaking + RebuildForMountedVfs preservation.
        var dict = new CUE4Parse.FileProvider.Vfs.FileProviderDictionary();
        var dummyDir = new DirectoryInfo(_temp);
        var f1Path = Path.Combine(_temp, "opt_a.uasset");
        var f2Path = Path.Combine(_temp, "opt_b.uasset");
        var fLooseBasePath = Path.Combine(_temp, "loose_base.ini");
        var fLooseOverlayPath = Path.Combine(_temp, "loose_overlay.ini");
        File.WriteAllText(f1Path, "a");
        File.WriteAllText(f2Path, "b");
        File.WriteAllText(fLooseBasePath, "base");
        File.WriteAllText(fLooseOverlayPath, "overlay");
        var versions = new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8);
        var optA = new CUE4Parse.FileProvider.Objects.OsGameFile(dummyDir, new FileInfo(f1Path), "Game/", versions);
        var optB = new CUE4Parse.FileProvider.Objects.OsGameFile(dummyDir, new FileInfo(f2Path), "Game/", versions);
        var looseBase = new CUE4Parse.FileProvider.Objects.OsGameFile(dummyDir, new FileInfo(fLooseBasePath), "Game/", versions);
        var looseOverlay = new CUE4Parse.FileProvider.Objects.OsGameFile(dummyDir, new FileInfo(fLooseOverlayPath), "Game/", versions);
        var pkgId = CUE4Parse.UE4.IO.Objects.FPackageId.FromName("/Game/OptTest");

        dict.AddFilesWithSequence(new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(StringComparer.OrdinalIgnoreCase) { ["Game/Shared.ini"] = looseBase }, readOrder: 0);
        dict.AddFilesWithSequence(new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(StringComparer.OrdinalIgnoreCase) { ["Game/Shared.ini"] = looseOverlay }, readOrder: 15_000_000_000_000L);
        var seq1 = dict.AddFilesWithSequence(
            new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(StringComparer.OrdinalIgnoreCase) { ["Game/Opt.o.uasset"] = optA },
            readOrder: 100,
            optionalSegmentPackageFiles: new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile> { [pkgId] = optA });
        var seq2 = dict.AddFilesWithSequence(
            new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(StringComparer.OrdinalIgnoreCase) { ["Game/Opt.o.uasset"] = optB },
            readOrder: 100,
            optionalSegmentPackageFiles: new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile> { [pkgId] = optB });
        Assert.True(seq2 > seq1);
        Assert.Same(optB, dict.OptionalById[pkgId]);
        Assert.Same(optB, dict["Game/Opt.o.uasset"]);
        dict.RebuildForMountedVfs([]);
        Assert.Same(looseOverlay, dict["Game/Shared.ini"]);
    }

    [Fact]
    public async Task MidRefreshCancellationInSubmitKeysRevokesMutatedSession()
    {
        // R3-P1-01: Cancellation occurring AFTER Provider.SubmitKeys mounts a conflicting PAK overlay
        // and BEFORE ValidateNoCrossFormatIoStorePackageShadowing finishes MUST revoke & dispose the session!
        var ioBaseDir = Directory.CreateDirectory(Path.Combine(_temp, "CancelConflictIoBase")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(ioBaseDir, Path.GetFileName(file)));
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase.*"))
            File.Copy(file, Path.Combine(ioBaseDir, Path.GetFileName(file)));

        var delayedOverlay = Directory.CreateDirectory(Path.Combine(_temp, "CancelConflictEncPakOverlay")).FullName;
        var key = Enumerable.Range(111, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        WriteCustomEncryptedIndexPak(
            Path.Combine(delayedOverlay, "cancel_shadow_enc.pak"),
            key,
            "../../../CUE4ParseFixtures/",
            "Content/PatchFixtures/DA_PatchTarget.uasset",
            System.Text.Encoding.UTF8.GetBytes("synthetic-shadow-uasset"));

        var opened = Data(await _tools.OpenGame(new()
        {
            Directory = ioBaseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [delayedOverlay]
        }, Ct));
        var sid = (string)opened["sessionId"]!;

        // Pre-cancelled token BEFORE Provider mutation must NOT destroy the healthy session.
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _tools.SubmitKeys(sid, new Dictionary<string, string> { [new string('0', 32)] = hex }, preCancelled.Token));
        }
        Assert.False((await _tools.SessionInfo(sid, Ct)).IsError);

        // Mid-refresh cancellation INSIDE BeforeCrossFormatCheckHook (after SubmitKeys already mounted the conflicting PAK) MUST revoke the session!
        using var midCts = new CancellationTokenSource();
        _service.BeforeCrossFormatCheckHook = () => midCts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _tools.SubmitKeys(sid, new Dictionary<string, string> { [new string('0', 32)] = hex }, midCts.Token));
        }
        finally
        {
            _service.BeforeCrossFormatCheckHook = null;
        }

        // Session must be gone from ListSessions and rejected by all read/search/export calls; CloseGame remains idempotent.
        var sessionsAfter = (JArray)Data(await _tools.Sessions())["sessions"]!;
        Assert.DoesNotContain(sessionsAfter, s => (string)s["sessionId"]! == sid);
        Assert.True((await _tools.ReadFile(sid, "CUE4ParseFixtures/Content/PatchFixtures/DA_PatchTarget.uasset", Ct)).IsError);
        Assert.True((await _tools.Search(sid, Ct)).IsError);
        Assert.True((await _tools.SessionInfo(sid, Ct)).IsError);
        Assert.True((bool)Data(await _tools.CloseGame(sid, Ct))["closed"]!);
    }

    [Fact]
    public async Task Section102ConcurrentEqualOrderRealIoStoreOptionalByIdAndPostMountRebuildStayConsistent()
    {
        // Section 10.2: Real IoStoreReader containers with equal ReadOrder registered concurrently via Parallel.For
        // across path, ById, OptionalById, and StoreEntry views, followed by real PostMount() unmount & RebuildForMountedVfs!
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "Sec102Base")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(baseDir, Path.GetFileName(file)));

        var ioCopyA = Directory.CreateDirectory(Path.Combine(_temp, "Sec102IoA")).FullName;
        var ioCopyB = Directory.CreateDirectory(Path.Combine(_temp, "Sec102IoB")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase.*"))
            File.Copy(file, Path.Combine(ioCopyA, "SameOrder_A" + Path.GetExtension(file)));
        foreach (var file in Directory.GetFiles(Fixture("Patch", "IoStore"), "CUE4ParseFixtures-PatchBase_0_P.*"))
            File.Copy(file, Path.Combine(ioCopyB, "SameOrder_B" + Path.GetExtension(file)));

        // Also place a plaintext-index encrypted DefaultGame.ini PAK in baseDir to force real PostMount() unmount & RebuildForMountedVfs!
        var wrongKey = Enumerable.Range(121, 32).Select(i => (byte)i).ToArray();
        WriteCustomPlainIndexPak(
            Path.Combine(baseDir, "trigger_postmount_unmount.pak"),
            wrongKey,
            "../../../CUE4ParseFixtures/",
            "Config/DefaultGame.ini",
            "[/Script/EngineSettings.GeneralProjectSettings]\nProjectName=CUE4ParseFixtures\n",
            encryptPayload: true);

        var looseOverlayDir = Directory.CreateDirectory(Path.Combine(_temp, "Sec102LooseOverlay")).FullName;
        var looseIniPath = Path.Combine(looseOverlayDir, "Priority.ini");
        File.WriteAllText(looseIniPath, "[Sec102]\nWinner=LooseOverlay\n");
        var looseBasePath = Path.Combine(baseDir, "Priority.ini");
        File.WriteAllText(looseBasePath, "[Sec102]\nWinner=BaseLoose\n");

        var versions = new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8);
        using var provider = new CUE4Parse.FileProvider.DefaultFileProvider(baseDir, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
        provider.Initialize();
        provider.Mount();

        // Register two real IoStoreReaders and prepare their OptionalSegmentPackageIdIndex & ContainerHeader optional arrays.
        provider.RegisterVfs(new FileInfo(Path.Combine(ioCopyA, "SameOrder_A.utoc")));
        provider.RegisterVfs(new FileInfo(Path.Combine(ioCopyB, "SameOrder_B.utoc")));
        var readerA = provider.UnloadedVfs.OfType<CUE4Parse.UE4.IO.IoStoreReader>().Single(r => r.Name == "SameOrder_A.utoc");
        var readerB = provider.UnloadedVfs.OfType<CUE4Parse.UE4.IO.IoStoreReader>().Single(r => r.Name == "SameOrder_B.utoc");
        const long equalOrder = 500_000L;
        readerA.CustomReadOrder = equalOrder;
        readerB.CustomReadOrder = equalOrder;

        const string targetPath = "CUE4ParseFixtures/Content/PatchFixtures/DA_PatchTarget.uasset";
        var targetPkgId = CUE4Parse.UE4.IO.Objects.FPackageId.FromName("/Game/PatchFixtures/DA_PatchTarget");
        var optPkgId = CUE4Parse.UE4.IO.Objects.FPackageId.FromName("/Game/PatchFixtures/DA_PatchReferencer");

        // Pre-mount both IoStoreReaders in isolation to read their Files/PackageIdIndex/ContainerHeader, then seed identical OptionalSegmentPackageIdIndex entries.
        readerA.Mount(provider.PathComparer);
        readerB.Mount(provider.PathComparer);
        Assert.Equal(equalOrder, readerA.ReadOrder);
        Assert.Equal(equalOrder, readerB.ReadOrder);

        var optFileA = readerA.Files[targetPath];
        var optFileB = readerB.Files[targetPath];
        var optField = typeof(CUE4Parse.UE4.IO.IoStoreReader).GetProperty(
            "OptionalSegmentPackageIdIndex",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(optField);
        var optIdxA = new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile> { [optPkgId] = optFileA };
        var optIdxB = new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile> { [optPkgId] = optFileB };
        optField!.SetValue(readerA, optIdxA);
        optField.SetValue(readerB, optIdxB);

        var optStoreAIdx = Array.IndexOf(readerA.ContainerHeader!.PackageIds, optPkgId);
        var optStoreA = readerA.ContainerHeader.StoreEntries[optStoreAIdx >= 0 ? optStoreAIdx : 0];
        var optStoreBIdx = Array.IndexOf(readerB.ContainerHeader!.PackageIds, optPkgId);
        var optStoreB = readerB.ContainerHeader.StoreEntries[optStoreBIdx >= 0 ? optStoreBIdx : 0];
        Assert.NotSame(optStoreA, optStoreB);
        readerA.ContainerHeader.OptionalSegmentPackageIds = [optPkgId];
        readerA.ContainerHeader.OptionalSegmentStoreEntries = [optStoreA];
        readerB.ContainerHeader.OptionalSegmentPackageIds = [optPkgId];
        readerB.ContainerHeader.OptionalSegmentStoreEntries = [optStoreB];

        // Add loose overlay layer ABOVE archive order.
        provider.Files.AddFiles(
            new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(provider.PathComparer)
            {
                ["CUE4ParseFixtures/Priority.ini"] = new CUE4Parse.FileProvider.Objects.OsGameFile(new DirectoryInfo(looseOverlayDir), new FileInfo(looseIniPath), "CUE4ParseFixtures/", versions)
            },
            readOrder: 15_000_000_000_000L);

        // True concurrent Parallel.For registration at equal ReadOrder across both real IoStoreReaders!
        var readers = new[] { readerA, readerB };
        var seqs = new long[2];
        var mountedDictField = typeof(CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider).GetField("_mountedVfs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var unloadedDictField = typeof(CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider).GetField("_unloadedVfs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var mountedMap = (System.Collections.Concurrent.ConcurrentDictionary<CUE4Parse.UE4.VirtualFileSystem.IAesVfsReader, object?>)mountedDictField.GetValue(provider)!;
        var unloadedMap = (System.Collections.Concurrent.ConcurrentDictionary<CUE4Parse.UE4.VirtualFileSystem.IAesVfsReader, object?>)unloadedDictField.GetValue(provider)!;

        Parallel.For(0, 2, i =>
        {
            var r = readers[i];
            var seq = provider.Files.AddFilesWithSequence(r.Files, r.ReadOrder, r.PackageIdIndex, r.OptionalSegmentPackageIdIndex, r);
            r.MountSequence = seq;
            seqs[i] = seq;
            unloadedMap.TryRemove(r, out _);
            mountedMap[r] = null;
        });

        var winnerIdx = seqs[0] > seqs[1] ? 0 : 1;
        var winnerReader = readers[winnerIdx];
        var expectedOptFile = winnerIdx == 0 ? optFileA : optFileB;
        var expectedOptStore = winnerIdx == 0 ? optStoreA : optStoreB;

        // Assert ALL 5 views agree on the highest-Seq winner BEFORE PostMount!
        Assert.Same(winnerReader.Files[targetPath], provider.Files[targetPath]);
        Assert.Same(winnerReader.PackageIdIndex![targetPkgId], provider.Files.ById[targetPkgId]);
        Assert.Same(expectedOptFile, provider.Files.OptionalById[optPkgId]);
        var winnerStoreIdx = Array.IndexOf(winnerReader.ContainerHeader!.PackageIds, targetPkgId);
        Assert.Same(winnerReader.ContainerHeader.StoreEntries[winnerStoreIdx], provider.TryFindStoreEntry(targetPkgId));
        Assert.Same(expectedOptStore, provider.TryFindOptionalSegmentStoreEntry(optPkgId));

        // Trigger REAL PostMount() which unmounts trigger_postmount_unmount.pak and executes Files.RebuildForMountedVfs(_mountedVfs.Keys)!
        var unmountedCount = 0;
        provider.VfsUnmounted += (_, _) => unmountedCount++;
        provider.PostMount();
        Assert.True(unmountedCount >= 1);

        // Re-assert ALL 5 IoStore views + loose overlay winner + O(1) optional ScanForPackageRefs AFTER real PostMount rebuild!
        Assert.Same(winnerReader.Files[targetPath], provider.Files[targetPath]);
        Assert.Same(winnerReader.PackageIdIndex![targetPkgId], provider.Files.ById[targetPkgId]);
        Assert.Same(expectedOptFile, provider.Files.OptionalById[optPkgId]);
        Assert.Same(winnerReader.ContainerHeader.StoreEntries[winnerStoreIdx], provider.TryFindStoreEntry(targetPkgId));
        Assert.Same(expectedOptStore, provider.TryFindOptionalSegmentStoreEntry(optPkgId));
        Assert.Contains("Winner=LooseOverlay", System.Text.Encoding.UTF8.GetString(provider.Files["CUE4ParseFixtures/Priority.ini"].Read()));

        var refsAfterRebuild = provider.ScanForPackageRefs(provider.Files[targetPath], Ct);
        Assert.Contains(refsAfterRebuild, f => f.Path.EndsWith("DA_PatchReferencer.uasset", StringComparison.OrdinalIgnoreCase));

        // Also test cancellation token in ScanForPackageRefs.
        using var cancelledScan = new CancellationTokenSource();
        cancelledScan.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => provider.ScanForPackageRefs(provider.Files[targetPath], cancelledScan.Token));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Section103ActiveMappingOnlyCreationLockPublishAndMidExportRevocationHold()
    {
        var staticRoot = Directory.CreateDirectory(Path.Combine(_temp, "s103-static")).FullName;
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "s103-base")).FullName;
        Directory.CreateDirectory(Path.Combine(baseDir, "Content"));
        File.WriteAllText(Path.Combine(baseDir, "Content", "Item1.ini"), "[One]\nA=1\n");
        File.WriteAllText(Path.Combine(baseDir, "Content", "Item2.ini"), "[Two]\nB=2\n");

        var mapDir = Directory.CreateDirectory(Path.Combine(_temp, "s103-map")).FullName;
        var explicitMap = Path.Combine(mapDir, "DynamicMap.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), explicitMap);

        var settingsPath = Path.Combine(_temp, "S103Settings.json");
        void WriteSettings(bool includeBase, bool includeExplicitMap)
        {
            var perDir = new JObject();
            if (includeBase)
            {
                perDir[baseDir] = JObject.FromObject(new
                {
                    GameName = "S103Game",
                    GameDirectory = baseDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Endpoints = includeExplicitMap
                        ? new object[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = true, FilePath = explicitMap } }
                        : new object[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                });
            }
            File.WriteAllText(settingsPath, new JObject { ["GameDirectory"] = baseDir, ["PerDirectory"] = perDir }.ToString());
        }

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "s103-exports"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = true,
            MaxSessions = 6
        };
        await using var svc = new FModelService(opts, new(opts));
        var tls = new FModelTools(svc, opts);

        // 1. Active session explicit-mapping-only revocation: baseDir stays authorized, explicit .usmap removed -> open session revoked!
        WriteSettings(includeBase: true, includeExplicitMap: true);
        var mappedOpen = Data(await tls.OpenSavedGame(Ct, selector: "S103Game"));
        var mappedSid = (string)mappedOpen["sessionId"]!;
        Assert.True((bool)mappedOpen["hasMappings"]!);

        WriteSettings(includeBase: true, includeExplicitMap: false);
        Assert.True((await tls.ReadFile(mappedSid, "s103-base/Content/Item1.ini", Ct)).IsError);
        Assert.Empty((JArray)Data(await tls.Sessions())["sessions"]!);

        // 2. Revocation after acquiring _sessionCreation lock -> OpenGame fails with zero leaked sessions.
        WriteSettings(includeBase: true, includeExplicitMap: false);
        svc.AfterSessionCreationLockHook = () => WriteSettings(includeBase: false, includeExplicitMap: false);
        try
        {
            var lockRevoked = await tls.OpenGame(new() { Directory = baseDir, Game = "GAME_UE5_8" }, Ct);
            Assert.True(lockRevoked.IsError);
            Assert.Empty((JArray)Data(await tls.Sessions())["sessions"]!);
        }
        finally { svc.AfterSessionCreationLockHook = null; }

        // 3. Revocation after mounting completes, right before session publish -> OpenGame fails with zero leaked sessions.
        WriteSettings(includeBase: true, includeExplicitMap: false);
        svc.BeforeSessionPublishHook = () => WriteSettings(includeBase: false, includeExplicitMap: false);
        try
        {
            var pubRevoked = await tls.OpenGame(new() { Directory = baseDir, Game = "GAME_UE5_8" }, Ct);
            Assert.True(pubRevoked.IsError);
            Assert.Empty((JArray)Data(await tls.Sessions())["sessions"]!);
        }
        finally { svc.BeforeSessionPublishHook = null; }

        // 4. Mid-export revocation between Item1.ini and Item2.ini -> Item1 succeeds, Item2 aborts job & revokes session!
        WriteSettings(includeBase: true, includeExplicitMap: false);
        var expOpen = Data(await tls.OpenGame(new() { Directory = baseDir, Game = "GAME_UE5_8" }, Ct));
        var expSid = (string)expOpen["sessionId"]!;
        svc.BeforeExportItemHook = itemPath =>
        {
            if (itemPath.EndsWith("Item2.ini", StringComparison.OrdinalIgnoreCase))
                WriteSettings(includeBase: false, includeExplicitMap: false);
        };
        try
        {
            var started = Data(await tls.StartExport(expSid, new ExportRequest
            {
                Paths = ["s103-base/Content/Item1.ini", "s103-base/Content/Item2.ini"],
                Mode = "raw"
            }, Ct));
            var jobId = (string)started["jobId"]!;
            JObject status = started;
            for (var i = 0; i < 100; i++)
            {
                status = Data(await tls.JobStatus(jobId));
                var st = (string)status["state"]!;
                if (st is "completed" or "completed_with_errors" or "failed" or "cancelled") break;
                await Task.Delay(25, Ct);
            }
            Assert.Equal("failed", (string)status["state"]!);
            Assert.Contains("revoked", (string?)status["error"] ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            var jobResults = Data(await tls.JobResults(jobId));
            var items = (JArray)jobResults["results"]!["items"]!;
            Assert.Single(items);
            Assert.True((bool)items[0]["success"]!);
            Assert.Contains("Item1.ini", (string)items[0]["path"]!);
            // Session must be closed and removed!
            Assert.Empty((JArray)Data(await tls.Sessions())["sessions"]!);
        }
        finally { svc.BeforeExportItemHook = null; }

        // 5. Queued export revoked BEFORE acquiring session.Gate (before item 1 starts): 0 items exported, BeforeExportItemHook never runs, session revoked!
        WriteSettings(includeBase: true, includeExplicitMap: false);
        var qOpen = Data(await tls.OpenGame(new() { Directory = baseDir, Game = "GAME_UE5_8" }, Ct));
        var qSid = (string)qOpen["sessionId"]!;
        var qGate = svc.GetSessionGateForTest(qSid)!;
        Assert.NotNull(qGate);
        var enteredPreGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateWaitCreated = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePreGate = new ManualResetEventSlim(false);
        var exportItemAttempted = false;
        svc.BeforeExportGateHook = jid =>
        {
            enteredPreGate.TrySetResult(jid);
            releasePreGate.Wait(TimeSpan.FromSeconds(10));
        };
        svc.OnExportGateWaitTaskCreated = (_, waitTask) => gateWaitCreated.TrySetResult(waitTask);
        svc.BeforeExportItemHook = _ => exportItemAttempted = true;
        try
        {
            var qStarted = Data(await tls.StartExport(qSid, new ExportRequest
            {
                Paths = ["s103-base/Content/Item1.ini", "s103-base/Content/Item2.ini"],
                Mode = "raw"
            }, Ct));
            var qJobId = (string)qStarted["jobId"]!;
            await enteredPreGate.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // Hold session.Gate on this thread, let RunExport call session.Gate.WaitAsync(ct) and deterministically prove it is enqueued (incomplete WaitTask) without fixed delays.
            await qGate.WaitAsync(Ct);
            try
            {
                releasePreGate.Set();
                var activeGateWait = await gateWaitCreated.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
                Assert.False(activeGateWait.IsCompleted);
                var queuedStatus = Data(await tls.JobStatus(qJobId));
                Assert.Equal("queued", (string)queuedStatus["state"]!);
                Assert.False(exportItemAttempted);

                // Revoke AppSettings.json authorization BEFORE releasing session.Gate!
                WriteSettings(includeBase: false, includeExplicitMap: false);
            }
            finally
            {
                qGate.Release();
            }

            JObject qFinal = qStarted;
            for (var i = 0; i < 100; i++)
            {
                qFinal = Data(await tls.JobStatus(qJobId));
                var st = (string)qFinal["state"]!;
                if (st is "completed" or "completed_with_errors" or "failed" or "cancelled") break;
                await Task.Delay(25, Ct);
            }
            Assert.Equal("failed", (string)qFinal["state"]!);
            Assert.Contains("revoked", (string?)qFinal["error"] ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(exportItemAttempted);
            var qResults = Data(await tls.JobResults(qJobId));
            Assert.Empty((JArray)qResults["results"]!["items"]!);
            Assert.Empty((JArray)Data(await tls.Sessions())["sessions"]!);
        }
        finally
        {
            releasePreGate.Set();
            svc.BeforeExportGateHook = null;
            svc.OnExportGateWaitTaskCreated = null;
            svc.BeforeExportItemHook = null;
        }
    }

    [Fact]
    public async Task MountedKeyReplacementRefreshesDerivedStateAndOptionalRealmImportsRoundTrip()
    {
        // Part 1: Replacing non-null key A -> non-null key B on the SAME already-mounted reader (mountedArchives unchanged)
        // must be detected by MountStateSnapshot and trigger derived-cache refresh.
        var keyA = Enumerable.Range(61, 32).Select(i => (byte)i).ToArray();
        var keyB = Enumerable.Range(161, 32).Select(i => (byte)i).ToArray();
        var zeroGuid = new string('0', 32);
        var opaqueBytes = Enumerable.Range(0, 32).Select(i => (byte)(0xAC ^ (i * 11))).ToArray();
        var keySwapDir = Directory.CreateDirectory(Path.Combine(_temp, "mounted-key-swap")).FullName;
        PakFixture.WritePlainIndexEncryptedEntries(Path.Combine(keySwapDir, "opaque_swap.pak"), keyB, [("Data/Swap.bin", opaqueBytes)]);

        var swapOpened = Data(await _tools.OpenGame(new() { Directory = keySwapDir, Game = "GAME_UE5_8" }, Ct));
        var swapSid = (string)swapOpened["sessionId"]!;
        Assert.Equal(1, (int)swapOpened["mountedArchives"]!);

        // Bind non-null key A first, then seed a sentinel entry in VirtualPaths.
        Data(await _tools.SubmitKeys(swapSid, new() { [zeroGuid] = Convert.ToHexString(keyA) }, Ct));
        var swapProv = _service.GetSessionProviderForTest(swapSid)!;
        swapProv.VirtualPaths["StaleBeforeKeySwap"] = "StaleValue";
        Assert.Contains("StaleBeforeKeySwap", swapProv.VirtualPaths.Keys);

        // Submit non-null key B on the SAME mounted reader -> MountStateEquals sees KeyBytes A != B and clears/reloads derived state!
        var afterSwap = Data(await _tools.SubmitKeys(swapSid, new() { [zeroGuid] = Convert.ToHexString(keyB) }, Ct));
        Assert.Equal(1, (int)afterSwap["mountedArchives"]!);
        Assert.DoesNotContain("StaleBeforeKeySwap", swapProv.VirtualPaths.Keys);
        var decrypted = Data(await _tools.ReadFile(swapSid, "SyntheticGame/Data/Swap.bin", Ct, encoding: "hex"));
        Assert.Equal(Convert.ToHexString(opaqueBytes), ((string)decrypted["text"]!).ToUpperInvariant());
        Data(await _tools.CloseGame(swapSid, Ct));

        // Part 2: Real 2-realm IoPackage where an import exists ONLY in the merged optional realm (_realms[1], not _realms[0]):
        // verify forward MCP References(dependencies) + Package(imports) AND reverse References(referencers) round-trip!
        var optDir = Directory.CreateDirectory(Path.Combine(_temp, "opt-realm-roundtrip")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(optDir, "global.utoc"));
        File.Copy(Fixture("IoStore", "Tagged", "global.ucas"), Path.Combine(optDir, "global.ucas"));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(optDir, Path.GetFileName(file)));

        var optOpened = Data(await _tools.OpenGame(new() { Directory = optDir, Game = "GAME_UE5_8" }, Ct));
        var optSid = (string)optOpened["sessionId"]!;
        var optProv = _service.GetSessionProviderForTest(optSid)!;
        var ioReader = optProv.MountedVfs.OfType<CUE4Parse.UE4.IO.IoStoreReader>()
            .First(r => r.ContainerHeader?.PackageIds is { Length: > 0 } && !r.Name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase));
        var header = ioReader.ContainerHeader!;
        var ioPkgs = ioReader.Files.Values.OfType<CUE4Parse.UE4.IO.Objects.FIoStoreEntry>()
            .Where(e => e.IsUePackage && !e.IsOptionalSegmentPackage)
            .ToArray();

        CUE4Parse.UE4.IO.Objects.FIoStoreEntry? basePkg = null;
        CUE4Parse.UE4.IO.Objects.FIoStoreEntry? optDonorPkg = null;
        CUE4Parse.UE4.IO.Objects.FIoStoreEntry? uniqueTargetPkg = null;
        CUE4Parse.UE4.IO.Objects.FFilePackageStoreEntry? optDonorStore = null;
        string? uniqueOptImportPath = null;
        var baseOnlyImportMapLen = 0;

        var loadedPkgs = new Dictionary<CUE4Parse.UE4.IO.Objects.FIoStoreEntry, CUE4Parse.UE4.Assets.IoPackage>();
        var loadedBaseImports = new Dictionary<CUE4Parse.UE4.IO.Objects.FIoStoreEntry, HashSet<string>>();
        var resolvedImportObjects = new Dictionary<CUE4Parse.UE4.IO.Objects.FIoStoreEntry, List<(string Path, string? PackageName)>>();
        foreach (var p in ioPkgs)
        {
            var pkg = (CUE4Parse.UE4.Assets.IoPackage)optProv.LoadPackage(p);
            loadedPkgs[p] = pkg;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var objs = new List<(string Path, string? PackageName)>();
            for (var i = 0; i < pkg.ImportMapLength; i++)
            {
                var resolved = pkg.ResolvePackageIndex(new CUE4Parse.UE4.Objects.UObject.FPackageIndex(pkg, -i - 1));
                var rPath = resolved?.GetPathName();
                if (!string.IsNullOrWhiteSpace(rPath))
                {
                    paths.Add(rPath!);
                    objs.Add((rPath!, resolved?.Package?.Name));
                }
            }
            loadedBaseImports[p] = paths;
            resolvedImportObjects[p] = objs;
        }

        // Bind forward dependency, InspectPackage(imports/summary), AND reverse referencers to the EXACT same uniqueTargetPkg!
        foreach (var donor in ioPkgs)
        {
            var donorId = donor.ChunkId.AsPackageId();
            var donorIdx = Array.IndexOf(header.PackageIds, donorId);
            if (donorIdx < 0) continue;
            var donorStore = header.StoreEntries[donorIdx];
            if (donorStore.ImportedPackages is not { Length: > 0 } donorImports) continue;

            foreach (var candBase in ioPkgs)
            {
                if (ReferenceEquals(candBase, donor)) continue;
                var baseId = candBase.ChunkId.AsPackageId();
                var baseIdx = Array.IndexOf(header.PackageIds, baseId);
                if (baseIdx < 0) continue;
                var baseStoreImports = header.StoreEntries[baseIdx].ImportedPackages ?? [];

                foreach (var impId in donorImports)
                {
                    if (baseStoreImports.Contains(impId)) continue;
                    if (!optProv.Files.ById.TryGetValue(impId, out var tf) || tf is not CUE4Parse.UE4.IO.Objects.FIoStoreEntry targetEntry) continue;
                    if (!loadedPkgs.TryGetValue(targetEntry, out var targetLoadedPkg)) continue;
                    var targetPkgName = targetLoadedPkg.Name;

                    // Pick an import resolved by donor that belongs specifically to targetEntry (same targetPkgName) and is absent from candBase!
                    var matchedImport = resolvedImportObjects[donor].FirstOrDefault(item =>
                        !loadedBaseImports[candBase].Contains(item.Path) &&
                        (string.Equals(item.PackageName, targetPkgName, StringComparison.OrdinalIgnoreCase) ||
                         item.Path.Equals(targetPkgName, StringComparison.OrdinalIgnoreCase) ||
                         item.Path.StartsWith(targetPkgName + ".", StringComparison.OrdinalIgnoreCase)));
                    if (string.IsNullOrWhiteSpace(matchedImport.Path)) continue;

                    basePkg = candBase;
                    optDonorPkg = donor;
                    optDonorStore = donorStore;
                    uniqueTargetPkg = targetEntry;
                    uniqueOptImportPath = matchedImport.Path;
                    baseOnlyImportMapLen = loadedPkgs[candBase].ImportMapLength;
                    break;
                }
                if (basePkg is not null) break;
            }
            if (basePkg is not null) break;
        }

        Assert.NotNull(basePkg);
        Assert.NotNull(optDonorPkg);
        Assert.NotNull(uniqueTargetPkg);
        Assert.NotNull(optDonorStore);
        Assert.NotNull(uniqueOptImportPath);

        // 1. BEFORE injecting the optional realm: reverse referencers for uniqueTargetPkg MUST NOT contain basePkg.Path!
        var preRefs = Data(await _tools.References(optSid, uniqueTargetPkg!.Path, Ct, direction: "referencers", limit: 200));
        var preRefPaths = ((JArray)preRefs["data"]!["items"]!).Select(x => (string)x["path"]!).ToArray();
        Assert.DoesNotContain(basePkg!.Path, preRefPaths, StringComparer.OrdinalIgnoreCase);

        var basePkgId = basePkg.ChunkId.AsPackageId();
        optProv.Files.AddFilesWithSequence(
            new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(optProv.PathComparer),
            ioReader.ReadOrder,
            null,
            new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile> { [basePkgId] = optDonorPkg! },
            ioReader);
        header.OptionalSegmentPackageIds = [basePkgId];
        header.OptionalSegmentStoreEntries = [optDonorStore!];

        // Confirm real 2-realm merge happened and base-realm ImportMap alone lacks the optional-only import.
        var mergedPkg = (CUE4Parse.UE4.Assets.IoPackage)optProv.LoadPackage(basePkg);
        Assert.True(mergedPkg.HasOptionalSegment);
        Assert.DoesNotContain(uniqueOptImportPath!, loadedBaseImports[basePkg]);

        // 2. AFTER injecting the optional realm: reverse referencers for the SAME uniqueTargetPkg MUST NOW contain basePkg.Path!
        var postRefs = Data(await _tools.References(optSid, uniqueTargetPkg.Path, Ct, direction: "referencers", limit: 200));
        var postRefPaths = ((JArray)postRefs["data"]!["items"]!).Select(x => (string)x["path"]!).ToArray();
        Assert.Contains(basePkg.Path, postRefPaths, StringComparer.OrdinalIgnoreCase);

        // 3. Forward MCP References(dependencies) and InspectPackage(imports) MUST include uniqueOptImportPath belonging to uniqueTargetPkg!
        var deps = Data(await _tools.References(optSid, basePkg.Path, Ct, direction: "dependencies", limit: 200));
        var depItems = ((JArray)deps["data"]!["items"]!).Select(x => (string)x!).ToArray();
        Assert.Contains(uniqueOptImportPath!, depItems, StringComparer.OrdinalIgnoreCase);

        var pkgImports = Data(await _tools.InspectPackage(optSid, basePkg.Path, Ct, section: "imports", limit: 200));
        var importPaths = ((JArray)pkgImports["items"]!).Select(x => (string?)x["path"]).Where(x => x is not null).ToArray();
        Assert.Contains(uniqueOptImportPath!, importPaths!, StringComparer.OrdinalIgnoreCase);

        // 4. InspectPackage(summary) MUST report all-realm importCount == imports.total > baseRealmImportCount without resolving imports, and paging/cancellation hold!
        var pkgSummary = Data(await _tools.InspectPackage(optSid, basePkg.Path, Ct, section: "summary"));
        Assert.True((bool)pkgSummary["hasOptionalSegment"]!);
        Assert.Equal(baseOnlyImportMapLen, (int)pkgSummary["baseRealmImportCount"]!);
        Assert.True((int)pkgSummary["optionalSegmentImportCount"]! > 0);
        Assert.Equal((int)pkgImports["total"]!, (int)pkgSummary["importCount"]!);
        Assert.True((int)pkgSummary["importCount"]! > (int)pkgSummary["baseRealmImportCount"]!);

        var uniqueOptImportIdx = ((JArray)pkgImports["items"]!)
            .Select(x => (Index: (int)x["index"]!, Path: (string?)x["path"]))
            .First(x => string.Equals(x.Path, uniqueOptImportPath, StringComparison.OrdinalIgnoreCase))
            .Index;
        Assert.True(uniqueOptImportIdx >= baseOnlyImportMapLen);
        var pagedOptImport = Data(await _tools.InspectPackage(optSid, basePkg.Path, Ct, section: "imports", offset: uniqueOptImportIdx, limit: 1));
        Assert.Single((JArray)pagedOptImport["items"]!);
        Assert.Equal((int)pkgSummary["importCount"]!, (int)pagedOptImport["total"]!);
        Assert.Equal(uniqueOptImportIdx, (int)((JArray)pagedOptImport["items"]!)[0]["index"]!);
        Assert.Equal(uniqueOptImportPath!, (string)((JArray)pagedOptImport["items"]!)[0]["path"]!, ignoreCase: true);

        using (var cancelledCts = new CancellationTokenSource())
        {
            cancelledCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _tools.InspectPackage(optSid, basePkg.Path, cancelledCts.Token, section: "imports", limit: 10));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _tools.References(optSid, basePkg.Path, cancelledCts.Token, direction: "dependencies", limit: 10));
        }
        Data(await _tools.CloseGame(optSid, Ct));

        // Part 3: R4-P3-01 Local early-return malformed/relative SavedGame flags must explicitly report false (not default true).
        var badSettings = Path.Combine(_temp, "local-r4p301-settings.json");
        File.WriteAllText(badSettings, new JObject
        {
            ["PerDirectory"] = new JObject
            {
                ["NonObjectEntry"] = 12345,
                ["relative/path/game"] = new JObject
                {
                    ["GameName"] = "RelGame",
                    ["GameDirectory"] = "relative/path/game",
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0
                }
            }
        }.ToString());
        var badOpts = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "r4p301-exp"), FModelSettingsPath = badSettings, TrustSavedGameRoots = true };
        await using var badSvc = new FModelService(badOpts, new(badOpts));
        var badTools = new FModelTools(badSvc, badOpts);
        var badList = Data(await badTools.ListSavedGames());
        var badGames = (JArray)badList["games"]!;
        Assert.Equal(2, badGames.Count);
        foreach (var g in badGames)
        {
            Assert.False((bool)g["supported"]!);
            Assert.False((bool)g["savedKeysValid"]!);
            Assert.False((bool)g["directoryAllowed"]!);
            Assert.False((bool)g["mappingAllowed"]!);
            Assert.False((bool)g["allowed"]!);
        }
    }

    [Fact]
    public async Task ForeignOverlayRootPreservesBaseProjectNameIniResetKeyReplacementAndBrokenBaseGlobalHold()
    {
        // R3-P2-07: Foreign overlay archive virtual root must NOT hijack provider.ProjectName or FixPath("/Game/...").
        var baseDir = Directory.CreateDirectory(Path.Combine(_temp, "ProjectRootBase")).FullName;
        var keyBase = Enumerable.Range(131, 32).Select(i => (byte)i).ToArray();
        WriteCustomPlainIndexPak(
            Path.Combine(baseDir, "base_game.pak"),
            keyBase,
            "../../../RealBaseProject/",
            "Config/DefaultGame.ini",
            "[/Script/EngineSettings.GeneralProjectSettings]\nProjectName=RealBaseProject\nProjectDisplayedTitle=Real Title\n",
            encryptPayload: false);
        WriteCustomPlainIndexPak(
            Path.Combine(baseDir, "base_engine.pak"),
            keyBase,
            "../../../RealBaseProject/",
            "Config/DefaultEngine.ini",
            "[ConsoleVariables]\na.StripAdditiveRefPose=1\n",
            encryptPayload: false);

        var foreignOverlay = Directory.CreateDirectory(Path.Combine(_temp, "ForeignRootOverlay")).FullName;
        WriteCustomPlainIndexPak(
            Path.Combine(foreignOverlay, "zzz_foreign_mod.pak"),
            keyBase,
            "../../../ForeignModProject/",
            "Content/ForeignAsset.ini",
            "[Foreign]\nOk=1\n",
            encryptPayload: false);

        var opened = Data(await _tools.OpenGame(new()
        {
            Directory = baseDir,
            Game = "GAME_UE5_8",
            OverlayDirectories = [foreignOverlay]
        }, Ct));
        var sid = (string)opened["sessionId"]!;
        Assert.Equal("RealBaseProject", (string)opened["projectName"]!);
        var liveProv = _service.GetSessionProviderForTest(sid)!;
        Assert.Equal("RealBaseProject", liveProv.ProjectName);
        Assert.Equal("RealBaseProject/Config/DefaultGame.ini", liveProv.FixPath("/Game/Config/DefaultGame.ini"));
        Assert.True(liveProv.Versions["StripAdditiveRefPose"]);

        // Test ResetAndReloadIniConfigs clears stale INI state when INI disappears, while preserving explicit initial defaults!
        liveProv.Files.Clear();
        liveProv.ResetAndReloadIniConfigs(new Dictionary<string, bool>
        {
            ["StripAdditiveRefPose"] = false,
            ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true,
            ["SkeletalMesh.KeepMobileMinLODSettingOnDesktop"] = false
        });
        Assert.Empty(liveProv.DefaultGame.Sections);
        Assert.Empty(liveProv.DefaultEngine.Sections);
        Assert.False(liveProv.Versions["StripAdditiveRefPose"]);
        Assert.True(liveProv.Versions["StaticMesh.KeepMobileMinLODSettingOnDesktop"]);
        Assert.Empty(liveProv.Internationalization.AvailableCultures);
        Assert.Empty(liveProv.Internationalization.CultureMappings);
        Assert.Empty(liveProv.Internationalization.LocalizationPaths);
        Assert.Null(liveProv.Internationalization.Culture);
        Data(await _tools.CloseGame(sid, Ct));

        // R3-P3-03: CompareSessions across two sessions with identical-filename/size overlays in DIFFERENT overlay roots reports archive_changed!
        var cmpBase = Directory.CreateDirectory(Path.Combine(_temp, "CmpPhysicalBase")).FullName;
        File.WriteAllText(Path.Combine(cmpBase, "Base.ini"), "[Base]\nV=1\n");
        var cmpOvA = Directory.CreateDirectory(Path.Combine(_temp, "CmpPhysicalOverlayA")).FullName;
        var cmpOvB = Directory.CreateDirectory(Path.Combine(_temp, "CmpPhysicalOverlayB")).FullName;
        File.WriteAllText(Path.Combine(cmpOvA, "Mod.ini"), "[Mod]\nV=1\n");
        File.WriteAllText(Path.Combine(cmpOvB, "Mod.ini"), "[Mod]\nV=2\n");
        var sA = (string)Data(await _tools.OpenGame(new() { Directory = cmpBase, Game = "GAME_UE5_8", OverlayDirectories = [cmpOvA] }, Ct))["sessionId"]!;
        var sB = (string)Data(await _tools.OpenGame(new() { Directory = cmpBase, Game = "GAME_UE5_8", OverlayDirectories = [cmpOvB] }, Ct))["sessionId"]!;
        var cmp = Data(await _tools.Compare(sA, sB, Ct));
        var diffs = (JArray)cmp["data"]!["items"]!;
        Assert.Single(diffs);
        Assert.Equal("archive_changed", (string)diffs[0]["change"]!);
        Data(await _tools.CloseGame(sA, Ct));
        Data(await _tools.CloseGame(sB, Ct));

        // R3-P3-05: Broken base global.utoc (missing global.ucas) still owns global container and blocks overlay global.utoc!
        var brokenGlobalBase = Directory.CreateDirectory(Path.Combine(_temp, "BrokenBaseGlobal")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(brokenGlobalBase, "global.utoc")); // intentionally NO global.ucas!
        File.WriteAllText(Path.Combine(brokenGlobalBase, "Dummy.ini"), "[Dummy]\nOk=1\n");
        var overlayWithGlobal = Directory.CreateDirectory(Path.Combine(_temp, "OverlayWithGlobal")).FullName;
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged"), "global.*"))
            File.Copy(file, Path.Combine(overlayWithGlobal, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(overlayWithGlobal, "Extra.ini"), "[Extra]\nOk=1\n");

        var bgOpened = Data(await _tools.OpenGame(new()
        {
            Directory = brokenGlobalBase,
            Game = "GAME_UE5_8",
            OverlayDirectories = [overlayWithGlobal]
        }, Ct));
        Assert.True((bool)bgOpened["baseGlobalContainerBroken"]!);
        Assert.False((bool)bgOpened["hasIoStoreGlobalData"]!);
        Assert.Equal(1, (int)bgOpened["overlayMounts"]![0]!["skippedGlobalContainers"]!);
        Data(await _tools.CloseGame((string)bgOpened["sessionId"]!, Ct));

        // R3-P2-05 (Local) & 64 MiB cumulative settings warning: verify Local Capabilities at 1024 chars AND explicit 64 MiB warning!
        var minLocalOpts = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "min-local-exp"), MaxResponseChars = 1024, TrustSavedGameRoots = true };
        await using (var minSvc = new FModelService(minLocalOpts, new(minLocalOpts)))
        {
            var minTools = new FModelTools(minSvc, minLocalOpts);
            var minCap = await minTools.Capabilities();
            Assert.False(minCap.IsError);
            var minCapText = minCap.Content.OfType<TextContentBlock>().First().Text;
            Assert.True(minCapText.Length <= 1024, $"Local Capabilities exceeded 1024 chars ({minCapText.Length}).");
            Assert.True((bool)JObject.Parse(minCapText)["trustSavedGameRoots"]!);
        }

        // 64 MiB cumulative settings budget: 5 x 15 MiB valid JSON files -> 5th file exceeds 64 MiB and triggers explicit warning!
        var bigSettingsDir = Directory.CreateDirectory(Path.Combine(_temp, "cum64-settings")).FullName;
        var pad = new string('x', 15 * 1024 * 1024);
        var bigPaths = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var sp = Path.Combine(bigSettingsDir, $"settings_{i}.json");
            var gameFolder = Directory.CreateDirectory(Path.Combine(bigSettingsDir, $"Game{i}")).FullName;
            var json = $"{{\"GameDirectory\":\"\",\"Padding\":\"{pad}\",\"PerDirectory\":{{\"{gameFolder.Replace("\\", "\\\\")}\":{{\"GameName\":\"BigGame{i}\",\"GameDirectory\":\"{gameFolder.Replace("\\", "\\\\")}\",\"UeVersion\":{(int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8},\"TexturePlatform\":0}}}}}}";
            File.WriteAllText(sp, json);
            bigPaths.Add(sp);
        }
        var bigOpts = new ServerOptions
        {
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "cum64-exp"),
            FModelSettingsPath = bigPaths[0],
            AdditionalFModelSettingsPaths = bigPaths.Skip(1).ToArray(),
            TrustSavedGameRoots = true
        };
        await using (var bigSvc = new FModelService(bigOpts, new(bigOpts)))
        {
            var bigTools = new FModelTools(bigSvc, bigOpts);
            var listedBig = Data(await bigTools.ListSavedGames());
            var warnings = ((JArray)listedBig["settingsWarnings"]!).Select(x => (string)x!).ToArray();
            Assert.Contains(warnings, w => w.Contains("64 MiB cumulative limit", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void BidirectionalCrossProfileInitRejectsUpstreamPendingOnLocalProfile()
    {
        // R3-P2-01: Verify local-enhancements Initialize-Mcp.ps1 rejects :upstream:pending AND PR PostMount code!
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var realCue = Path.Combine(repoRoot, "CUE4Parse");
        var localInit = Path.Combine(repoRoot, "scripts", "Initialize-Mcp.ps1");
        var sandbox = Directory.CreateDirectory(Path.Combine(_temp, "bidir-local-init")).FullName;
        Directory.CreateDirectory(Path.Combine(sandbox, "scripts"));
        var sandboxInit = Path.Combine(sandbox, "scripts", "Initialize-Mcp.ps1");
        File.Copy(localInit, sandboxInit);

        var relFiles = new[]
        {
            "Directory.Packages.props",
            "CUE4Parse/CUE4Parse.csproj",
            "CUE4Parse-Conversion/ExportSession.cs",
            "CUE4Parse/GameTypes/RL/Encryption/Aes/RLAes.cs",
            "CUE4Parse/GameTypes/HonorOfKings/FileProvider/HoKWorldDefaultFileProvider.cs",
            "CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbContainerStream.cs",
            "CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbFileReader.cs",
            "CUE4Parse/GameTypes/CrystalOfAtlan/Pak/CoAPakFileReader.cs",
            "CUE4Parse/GameTypes/AshEchoes/FileProvider/AshEchoesDefaultFileProvider.cs",
            "CUE4Parse/GameTypes/ProSpi/Encryption/Aes/ProSpiEncryption.cs",
            "CUE4Parse/UE4/IO/Objects/FIoStoreTocResource.cs",
            "CUE4Parse/UE4/Localization/FTextLocalizationResource.cs",
            "CUE4Parse/UE4/Localization/FTextLocalizationMetaDataResource.cs",
            "CUE4Parse/UE4/IO/IoStoreReader.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AbstractAesVfsReader.cs",
            "CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs",
            "CUE4Parse/FileProvider/AbstractFileProvider.cs",
            "CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AbstractVfsReader.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AesVfsReaderForProvider.cs",
            "CUE4Parse/FileProvider/InternationalizationDictionary.cs",
            "CUE4Parse/UE4/Assets/IoPackage.cs",
            "CUE4Parse/FileProvider/ApkFileProvider.cs"
        };
        foreach (var rel in relFiles)
        {
            var dst = Path.Combine(sandbox, "CUE4Parse", rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(realCue, rel), dst);
        }

        const string rev = "90b49aa7e6e350efc5cc031fff69d8d06fbf9592";
        var stampPath = Path.Combine(sandbox, "CUE4Parse", ".cue4parse-revision");
        (int Code, string Output) RunInit()
        {
            var psi = new System.Diagnostics.ProcessStartInfo("pwsh", $"-NoProfile -File \"{sandboxInit}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd() + "\n" + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, text);
        }

        // 1. :upstream:pending and :upstream stamps must be rejected by local-enhancements profile.
        File.WriteAllText(stampPath, $"{rev}:upstream:pending\n");
        Assert.NotEqual(0, RunInit().Code);
        File.WriteAllText(stampPath, $"{rev}:upstream\n");
        Assert.NotEqual(0, RunInit().Code);

        // 2. Even under :local-enhancements:pending, if PostMount was replaced with upstream's Files.Clear() loop (not RebuildForMountedVfs), MUST fail!
        File.WriteAllText(stampPath, $"{rev}:local-enhancements:pending\n");
        var vfsPath = Path.Combine(sandbox, "CUE4Parse", "CUE4Parse", "FileProvider", "Vfs", "AbstractVfsFileProvider.cs");
        var origVfs = File.ReadAllText(vfsPath);
        File.WriteAllText(vfsPath, origVfs.Replace("Files.RebuildForMountedVfs(_mountedVfs.Keys);", "Files.Clear(); // upstream PostMount"));
        Assert.NotEqual(0, RunInit().Code);

        // 3. Restoring valid file completes same-profile :local-enhancements:pending recovery cleanly!
        File.WriteAllText(vfsPath, origVfs);
        var ok = RunInit();
        Assert.Equal(0, ok.Code);
        Assert.Equal($"{rev}:local-enhancements", File.ReadAllText(stampPath).Trim());
    }

    private static void WriteCustomEncryptedIndexPak(string path, byte[] key, string mountPoint, string relativeEntry, byte[] payload)
    {
        using var output = new BinaryWriter(File.Create(path));
        WritePakEntryHeader(output, payload);
        output.Write(payload);
        var indexOffset = output.BaseStream.Position;
        using var indexStream = new MemoryStream();
        using (var index = new BinaryWriter(indexStream, System.Text.Encoding.UTF8, true))
        {
            WritePakString(index, mountPoint); index.Write(1);
            WritePakString(index, relativeEntry); WritePakEntryHeader(index, payload);
        }
        var plainIndex = indexStream.ToArray();
        var padded = new byte[(plainIndex.Length + 15) / 16 * 16];
        plainIndex.CopyTo(padded, 0);
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        var encrypted = aes.EncryptEcb(padded, System.Security.Cryptography.PaddingMode.None);
        output.Write(encrypted);
        output.Write(new byte[16]);
        output.Write((byte)1);
        output.Write(0x5A6F12E1u); output.Write(7);
        output.Write(indexOffset); output.Write((long)encrypted.Length); output.Write(System.Security.Cryptography.SHA1.HashData(plainIndex));
    }

    private static void WriteCustomPlainIndexPak(string path, byte[] key, string mountPoint, string relativeEntry, string content, bool encryptPayload)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(content);
        byte[] stored;
        if (encryptPayload)
        {
            var padded = new byte[(payload.Length + 15) / 16 * 16];
            payload.CopyTo(padded, 0);
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            stored = aes.EncryptEcb(padded, System.Security.Cryptography.PaddingMode.None);
        }
        else
        {
            stored = payload;
        }
        using var output = new BinaryWriter(File.Create(path));
        WritePakEntryHeader(output, payload, encryptPayload, stored.Length);
        output.Write(stored);
        var indexOffset = output.BaseStream.Position;
        using var indexStream = new MemoryStream();
        using (var index = new BinaryWriter(indexStream, System.Text.Encoding.UTF8, true))
        {
            WritePakString(index, mountPoint); index.Write(1);
            WritePakString(index, relativeEntry); WritePakEntryHeader(index, payload, encryptPayload, stored.Length);
        }
        var plainIndex = indexStream.ToArray();
        output.Write(plainIndex);
        output.Write(new byte[16]);
        output.Write((byte)0);
        output.Write(0x5A6F12E1u); output.Write(7);
        output.Write(indexOffset); output.Write((long)plainIndex.Length); output.Write(System.Security.Cryptography.SHA1.HashData(plainIndex));
    }

    private static void WritePakEntryHeader(BinaryWriter writer, byte[] payload, bool encrypted = false, long? encryptedSize = null)
    {
        writer.Write(0L); writer.Write(encryptedSize ?? (long)payload.Length); writer.Write((long)payload.Length);
        writer.Write(0); writer.Write(System.Security.Cryptography.SHA1.HashData(payload)); writer.Write((byte)(encrypted ? 1 : 0)); writer.Write(0u);
    }

    private static void WritePakString(BinaryWriter writer, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length + 1); writer.Write(bytes); writer.Write((byte)0);
    }
}
