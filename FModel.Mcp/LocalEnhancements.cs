using System.ComponentModel;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse.Utils;

namespace FModel.Mcp;

public sealed partial class OpenGameOptions
{
    [Description("Optional absolute directories under allowed inputRoots whose PAK/UTOC/loose files are mounted on top of directory in order (read-only additive/replacement in-memory mod/patch overlay reusing the base directory's global.utoc, mappings and keys; patch delete markers are not applied and cross-format non-IoStore package overrides over IoStore packages are rejected).")]
    public string[]? OverlayDirectories { get; set; }

    [Description("Optional directory names or relative paths beneath directory to skip during base archive discovery (for example ['~mods'] to open a clean unmodded baseline without modifying files on disk).")]
    public string[]? ExcludeSubdirectories { get; set; }
}

public sealed record OverlayMountInfo(
    string Directory,
    int DiscoveredArchives,
    int RegisteredArchives,
    int MountedArchives,
    int UnloadedArchives,
    int FailedRegistrations,
    int LooseFiles,
    string[] FailedArchives,
    bool FailedArchivesTruncated = false,
    int SkippedGlobalContainers = 0);

internal sealed record LooseOverlayLayer(
    DirectoryInfo Directory,
    FileInfo[] Files,
    long ReadOrder,
    bool HasOwnUproject,
    string? ExplicitMountRoot);

internal sealed record ReaderMountState(byte[]? KeyBytes, long ReadOrder, long MountSequence);

internal sealed record MountStateSnapshot(
    Dictionary<IAesVfsReader, ReaderMountState> MountedReaders,
    bool HasGlobalData,
    int VisibleFileCount);

internal sealed partial class GameSession
{
    public string[] OverlayDirectories { get; init; } = [];
    public string[] ExcludedSubdirectories { get; init; } = [];
    public string BaseMountRoot { get; set; } = string.Empty;
    public Dictionary<string, GameFile> BaseLooseFiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool BaseHasGlobalContainer { get; init; }
    public bool BaseGlobalContainerBroken { get; init; }
    public IReadOnlyDictionary<string, bool>? InitialIniVersionDefaults { get; init; }
    public string? GlobalDataSource => Provider.GlobalData is null ? null : (BaseHasGlobalContainer ? "base" : "overlay");
    public List<LooseOverlayLayer> LooseOverlayLayers { get; init; } = [];
    public List<OverlayMountInfo> OverlayMounts { get; set; } = [];
    public Dictionary<string, List<IAesVfsReader>> OverlayReadersByDirectory { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<IAesVfsReader> OverlayReaders { get; init; } = [];
}

public sealed partial class FModelService
{
    private const long OverlayLayerBaseStart = 10_000_000_000_000L;
    private const long OverlayLayerStride = 10_000_000_000_000L;
    private const long OverlayArchiveStep = 1_000_000L;
    private const long OverlayLooseOffset = 5_000_000_000_000L;
    private const int MaxArchivesPerOverlay = 4096;
    private const int MaxFailedArchiveSamples = 16;

    private string? _oodleLoadError;

    private void InitializeOodleSafely(string? oodlePath, string? basePath)
    {
        if (string.IsNullOrWhiteSpace(oodlePath)) return;
        try
        {
            var resolved = Path.GetFullPath(oodlePath, basePath ?? Environment.CurrentDirectory);
            PathPolicy.RejectLinks(resolved);
            if (!System.IO.File.Exists(resolved))
            {
                _oodleLoadError = "Configured Oodle library was not found or is inaccessible in the current environment.";
                return;
            }
            OodleHelper.Initialize(new OodleDotNet.Oodle(resolved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            _oodleLoadError = $"Configured Oodle library could not be loaded ({ex.GetType().Name}). Managed decompression and non-Oodle operations remain available.";
        }
    }

    private static string NormalizeResolvedProjectName(string name, StringComparer pathComparer) =>
        pathComparer.Equals(name, "MidnightSuns") ? "CodaGame" : name;

    private static Dictionary<string, bool> CaptureIniControlledVersionDefaults(VersionContainer versions)
    {
        var keys = new[]
        {
            "StripAdditiveRefPose",
            "StaticMesh.KeepMobileMinLODSettingOnDesktop",
            "SkeletalMesh.KeepMobileMinLODSettingOnDesktop"
        };
        var snapshot = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var k in keys)
            snapshot[k] = versions.Options.TryGetValue(k, out var val) && val;
        return snapshot;
    }

    private static string ResolveBaseMountRoot(
        AbstractVfsFileProvider provider,
        string baseDirectory,
        HashSet<IAesVfsReader>? excludeReaders = null,
        IReadOnlyList<LooseOverlayLayer>? excludeLooseLayers = null)
    {
        var baseDir = new DirectoryInfo(baseDirectory);
        if (baseDir.Exists && baseDir.GetFiles("*.uproject", SearchOption.TopDirectoryOnly).FirstOrDefault() is { } baseUproject)
            return NormalizeResolvedProjectName(baseUproject.Name.SubstringBeforeLast('.'), provider.PathComparer);

        var rootCounts = new Dictionary<string, (int ContentFiles, int TotalFiles)>(StringComparer.OrdinalIgnoreCase);
        var baseMountedReaders = provider.MountedVfs
            .Where(r => excludeReaders is null || !excludeReaders.Contains(r))
            .ToArray();

        IEnumerable<string> keys;
        if (baseMountedReaders.Length > 0)
        {
            keys = baseMountedReaders.SelectMany(r => r.Files.Keys);
        }
        else
        {
            // Never let overlay VFS archives or loose overlay layers pollute the base project root when base archives are not yet unlocked.
            keys = provider.Files
                .Where(kv => kv.Value is not VfsEntry &&
                    (excludeLooseLayers is not { Count: > 0 } ||
                     kv.Value is not OsGameFile os ||
                     !excludeLooseLayers.Any(l => PathPolicy.IsWithin(l.Directory.FullName, os.ActualFile.FullName))))
                .Select(kv => kv.Key);
        }

        foreach (var k in keys)
        {
            if (string.IsNullOrEmpty(k) || k.StartsWith('/')) continue;
            var slash = k.IndexOf('/');
            if (slash <= 0) continue;
            var root = k[..slash];
            if (root.Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
            var isContent = k.Length > slash + 9 &&
                k.AsSpan(slash + 1).StartsWith("Content/", StringComparison.OrdinalIgnoreCase);
            rootCounts.TryGetValue(root, out var prev);
            rootCounts[root] = (prev.ContentFiles + (isContent ? 1 : 0), prev.TotalFiles + 1);
        }

        if (rootCounts.Count > 0)
        {
            var chosen = rootCounts
                .OrderByDescending(kv => kv.Value.ContentFiles > 0)
                .ThenByDescending(kv => kv.Value.ContentFiles)
                .ThenByDescending(kv => kv.Value.TotalFiles)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .First().Key;
            return NormalizeResolvedProjectName(chosen, provider.PathComparer);
        }

        return NormalizeResolvedProjectName(baseDir.Name, provider.PathComparer);
    }

    private (string[] OverlayDirs, string[] ExcludeRules, Func<string, bool>? SkipDirectory) PrepareLocalMountOptions(
        string baseDirectory, OpenGameOptions request)
    {
        var excludeRules = ValidateExcludeSubdirectories(request.ExcludeSubdirectories);
        var overlayDirs = ValidateOverlayDirectories(baseDirectory, request.OverlayDirectories, excludeRules);
        Func<string, bool>? skipDir = excludeRules.Length > 0 ? candidate => ShouldExcludeSubdirectory(baseDirectory, candidate, excludeRules) : null;
        return (overlayDirs, excludeRules, skipDir);
    }

    private static void CheckOverlayTrees(string[] overlayDirs, EGame game, string[] excludeRules, CancellationToken ct)
    {
        foreach (var overlay in overlayDirs) PathPolicy.CheckInputTree(overlay, ct);
        if (excludeRules.Length > 0 && game is EGame.GAME_AshEchoes or EGame.GAME_HonorofKingsWorld or EGame.GAME_LordOfMysteries or EGame.GAME_MarchofGiants or EGame.GAME_ArcRaiders or EGame.GAME_Highguard or EGame.GAME_MARVELTokonFightingSouls)
            throw new NotSupportedException("excludeSubdirectories is only supported with standard DefaultFileProvider profiles.");
    }

    private static AbstractVfsFileProvider CreateStandardProvider(
        string directory, VersionContainer versions, StringComparer comparer, Func<string, bool>? skipDirectory) =>
        skipDirectory is null
            ? new DefaultFileProvider(directory, SearchOption.AllDirectories, versions, comparer)
            : new FilteredDefaultFileProvider(new DirectoryInfo(directory), SearchOption.AllDirectories, versions, comparer, skipDirectory);

    private string[] ValidateOverlayDirectories(string baseDirectory, string[]? rawOverlays, string[] excludeRules)
    {
        if (rawOverlays is not { Length: > 0 }) return [];
        if (rawOverlays.Length > 16) throw new ArgumentException("At most 16 overlayDirectories per session.");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var resolved = new List<string>(rawOverlays.Length);
        foreach (var raw in rawOverlays)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException("overlayDirectories entries must be nonempty.");
            var dir = _paths.Input(raw, true);
            if (comparer.Equals(dir, baseDirectory) || PathPolicy.IsWithin(dir, baseDirectory))
                throw new ArgumentException("overlayDirectories cannot equal or contain the base directory.");
            if (PathPolicy.IsWithin(baseDirectory, dir) &&
                !(excludeRules.Length > 0 && ShouldExcludeSubdirectory(baseDirectory, dir, excludeRules)))
                throw new ArgumentException("An overlay directory inside the base directory must be listed in excludeSubdirectories so its archives are not mounted twice.");
            if (resolved.Any(prev => comparer.Equals(prev, dir) || PathPolicy.IsWithin(prev, dir) || PathPolicy.IsWithin(dir, prev)))
                throw new ArgumentException("overlayDirectories must be distinct and non-overlapping.");
            resolved.Add(dir);
        }
        return resolved.ToArray();
    }

    private static string[] ValidateExcludeSubdirectories(string[]? rawExcludes)
    {
        if (rawExcludes is not { Length: > 0 }) return [];
        if (rawExcludes.Length > 64) throw new ArgumentException("At most 64 excludeSubdirectories entries per session.");
        var result = new List<string>(rawExcludes.Length);
        foreach (var raw in rawExcludes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("excludeSubdirectories entries must be nonempty folder names or relative subpaths without '..'.");
            if (raw.StartsWith('/') || raw.StartsWith('\\') || Path.IsPathRooted(raw) || raw.Contains(':'))
                throw new ArgumentException("excludeSubdirectories entries must be relative subpaths without leading '/' or '\\' or drive prefixes.");
            var normalized = raw.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrWhiteSpace(normalized) ||
                normalized.Split('/').Any(seg => seg is "" or "." or ".."))
                throw new ArgumentException("excludeSubdirectories entries must be nonempty folder names or relative subpaths without '..'.");
            if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase)) result.Add(normalized);
        }
        return result.ToArray();
    }

    internal static bool ShouldExcludeSubdirectory(string baseRoot, string candidateDirectory, string[] rules)
    {
        var rel = Path.GetRelativePath(baseRoot, candidateDirectory).Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal)) return false;
        var segments = rel.Split('/');
        foreach (var rule in rules)
        {
            if (!rule.Contains('/'))
            {
                if (segments.Any(seg => string.Equals(seg, rule, StringComparison.OrdinalIgnoreCase))) return true;
            }
            else if (string.Equals(rel, rule, StringComparison.OrdinalIgnoreCase) ||
                     rel.StartsWith(rule + '/', StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsSkippedThirdPartyArchive(string fullName) =>
        fullName.Contains(@"Binaries\ThirdParty\CEF", StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains(@"Binaries\Win32\host", StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains(@"Binaries\Win64\host", StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains(@"\qtwebengine_", StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains(@"NexonPlatformWebView\ThirdParty", StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains("SnapversePCGameSDK", StringComparison.OrdinalIgnoreCase);

    internal static (int IsPatch, long PatchOrder) ComputeUnrealPatchPriority(string archiveName)
    {
        if (!archiveName.EndsWith("_P.pak", StringComparison.OrdinalIgnoreCase) &&
            !archiveName.EndsWith("_P.utoc", StringComparison.OrdinalIgnoreCase) &&
            !archiveName.EndsWith("_P.o.utoc", StringComparison.OrdinalIgnoreCase))
            return (0, 0);

        long chunkVersionNumber = 1;
        var versionEndIndex = archiveName.LastIndexOf('_');
        if (versionEndIndex > 0)
        {
            var versionStartIndex = archiveName.LastIndexOf('_', versionEndIndex - 1);
            if (versionStartIndex != -1)
            {
                versionStartIndex++;
                var versionString = archiveName.Substring(versionStartIndex, versionEndIndex - versionStartIndex);
                if (int.TryParse(versionString, out var chunkVersionSigned) && chunkVersionSigned >= 1)
                    chunkVersionNumber = (long)chunkVersionSigned + 1;
            }
        }
        return (1, chunkVersionNumber);
    }

    internal static bool IsGlobalIoStoreFileName(string name) =>
        name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("global_console_win.utoc", StringComparison.OrdinalIgnoreCase);

    internal static bool IsGlobalIoStoreContainer(IAesVfsReader reader) =>
        reader is IoStoreReader && IsGlobalIoStoreFileName(reader.Name);

    internal static bool HasPhysicalGlobalIoStoreFile(string baseDirectory, Func<string, bool>? skipDirectory)
    {
        var root = new DirectoryInfo(baseDirectory);
        if (!root.Exists) return false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var current))
        {
            foreach (var file in current.EnumerateFiles("*.utoc", SearchOption.TopDirectoryOnly))
            {
                if (!IsSkippedThirdPartyArchive(file.FullName) && IsGlobalIoStoreFileName(file.Name))
                    return true;
            }
            foreach (var sub in current.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            {
                if (skipDirectory is null || !skipDirectory(sub.FullName))
                    pending.Push(sub);
            }
        }
        return false;
    }

    private static (string BaseMountRoot, List<OverlayMountInfo> Mounts, List<LooseOverlayLayer> LooseLayers,
        Dictionary<string, List<IAesVfsReader>> ReadersByDir, HashSet<IAesVfsReader> AllOverlayReaders)
        MountOverlayDirectories(
            AbstractVfsFileProvider provider, string baseDirectory, string[] overlayDirs, VersionContainer versions,
            Dictionary<FGuid, FAesKey> keys, bool baseOwnsGlobalContainer, CancellationToken ct)
    {
        // Capture the base virtual mount root once before mounting any overlay archives so loose files in mixed overlay folders do not adopt an archive's unrelated root.
        var baseMountRoot = ResolveBaseMountRoot(provider, baseDirectory);
        var maxExistingOrder = provider.MountedVfs.Concat(provider.UnloadedVfs).Select(v => v.ReadOrder).DefaultIfEmpty(0).Max();
        var orderBase = Math.Max(OverlayLayerBaseStart, ((maxExistingOrder / OverlayLayerStride) + 1) * OverlayLayerStride);

        var mounts = new List<OverlayMountInfo>(overlayDirs.Length);
        var looseLayers = new List<LooseOverlayLayer>();
        var readersByDir = new Dictionary<string, List<IAesVfsReader>>(StringComparer.OrdinalIgnoreCase);
        var allOverlayReaders = new HashSet<IAesVfsReader>();

        foreach (var overlayPath in overlayDirs)
        {
            ct.ThrowIfCancellationRequested();
            var dirInfo = new DirectoryInfo(overlayPath);
            var uproject = dirInfo.GetFiles("*.uproject", SearchOption.TopDirectoryOnly).FirstOrDefault();
            var looseCandidates = new List<FileInfo>();
            var discoveredArchives = 0;
            var failedRegistrations = 0;
            var failedArchiveSamples = new List<string>(MaxFailedArchiveSamples);
            var skippedGlobalContainers = 0;
            var newlyRegisteredReaders = new List<IAesVfsReader>();

            var registeredCurrent = false;
            void OnVfsRegistered(object? sender, int _)
            {
                registeredCurrent = true;
                if (sender is IAesVfsReader r)
                    newlyRegisteredReaders.Add(r);
            }

            provider.VfsRegistered += OnVfsRegistered;
            try
            {
                foreach (var file in dirInfo.EnumerateFiles("*.*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    var upperExt = file.Extension.SubstringAfter('.').ToUpperInvariant();
                    if (uproject is null && (upperExt is "PAK" or "UTOC" || (upperExt == "UPAK" && versions.Game == EGame.GAME_LordOfMysteries)))
                    {
                        if (IsSkippedThirdPartyArchive(file.FullName)) continue;
                        if (upperExt == "UTOC" && IsGlobalIoStoreFileName(file.Name) && (baseOwnsGlobalContainer || provider.GlobalData is not null))
                        {
                            skippedGlobalContainers++;
                            continue;
                        }
                        discoveredArchives++;
                        registeredCurrent = false;
                        provider.RegisterVfs(file);
                        if (!registeredCurrent)
                        {
                            failedRegistrations++;
                            if (failedArchiveSamples.Count < MaxFailedArchiveSamples)
                                failedArchiveSamples.Add(file.Name);
                        }
                        continue;
                    }
                    if (uproject is null && provider.OnDemandOptions is not null && upperExt == "UONDEMANDTOC")
                    {
                        discoveredArchives++;
                        registeredCurrent = false;
                        provider.RegisterVfs(new IoChunkToc(file.FullName, versions));
                        if (!registeredCurrent)
                        {
                            failedRegistrations++;
                            if (failedArchiveSamples.Count < MaxFailedArchiveSamples)
                                failedArchiveSamples.Add(file.Name);
                        }
                        continue;
                    }
                    if (upperExt == "TFC")
                    {
                        provider.RegisterTextureCache(file);
                        continue;
                    }
                    if (!GameFile.UeKnownExtensionsSet.Contains(upperExt)) continue;
                    looseCandidates.Add(file);
                }
            }
            finally
            {
                provider.VfsRegistered -= OnVfsRegistered;
            }

            var newReaders = newlyRegisteredReaders
                .Distinct()
                .Select(r => (Reader: r, Priority: ComputeUnrealPatchPriority(r.Name)))
                .OrderBy(x => x.Priority.IsPatch)
                .ThenBy(x => x.Priority.PatchOrder)
                .ThenBy(x => x.Reader.Path, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Reader)
                .ToList();

            if (newReaders.Count > MaxArchivesPerOverlay)
                throw new InvalidOperationException($"Overlay directory '{overlayPath}' exceeds the maximum of {MaxArchivesPerOverlay} archives.");

            if (newReaders.Count == 0 && looseCandidates.Count == 0)
            {
                var detail = failedArchiveSamples.Count > 0 ? $" Failed archives: {string.Join(", ", failedArchiveSamples.Take(8))}." : string.Empty;
                var skippedNote = skippedGlobalContainers > 0 ? $" Skipped {skippedGlobalContainers} overlay global container(s) because the base directory owns global IoStore data." : string.Empty;
                throw new InvalidOperationException($"Overlay directory '{overlayPath}' yielded no mountable archives or Unreal files (discoveredArchives={discoveredArchives}, failedRegistrations={failedRegistrations}).{detail}{skippedNote}");
            }

            var seq = 0;
            foreach (var reader in newReaders)
            {
                if (reader is AbstractVfsReader vfsReader)
                    vfsReader.CustomReadOrder = orderBase + (++seq * OverlayArchiveStep);
                allOverlayReaders.Add(reader);
            }
            readersByDir[overlayPath] = newReaders;

            provider.Mount();
            if (keys.Count > 0) provider.SubmitKeys(keys);

            if (looseCandidates.Count > 0)
            {
                var hasOwnUproject = uproject is not null;
                var explicitRoot = hasOwnUproject ? uproject!.Name.SubstringBeforeLast('.') : null;
                var mountRoot = explicitRoot ?? baseMountRoot;
                var looseOrder = orderBase + OverlayLooseOffset;
                var looseFiles = BuildLooseOverlayFileMap(dirInfo, looseCandidates, mountRoot, versions, provider.PathComparer);
                provider.Files.AddFiles(looseFiles, looseOrder);
                looseLayers.Add(new LooseOverlayLayer(dirInfo, looseCandidates.ToArray(), looseOrder, hasOwnUproject, explicitRoot));
            }

            var mountedSet = provider.MountedVfs.ToHashSet();
            var mountedCount = newReaders.Count(mountedSet.Contains);
            var unloadedCount = newReaders.Count - mountedCount;
            mounts.Add(new OverlayMountInfo(
                overlayPath,
                discoveredArchives,
                newReaders.Count,
                mountedCount,
                unloadedCount,
                failedRegistrations,
                looseCandidates.Count,
                failedArchiveSamples.ToArray(),
                failedRegistrations > MaxFailedArchiveSamples,
                skippedGlobalContainers));

            orderBase += OverlayLayerStride;
        }

        return (baseMountRoot, mounts, looseLayers, readersByDir, allOverlayReaders);
    }

    private static Dictionary<string, GameFile> BuildLooseOverlayFileMap(
        DirectoryInfo dirInfo, IEnumerable<FileInfo> files, string mountRoot, VersionContainer versions, StringComparer pathComparer)
    {
        var looseFiles = new Dictionary<string, GameFile>(pathComparer);
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(dirInfo.FullName, file.FullName).Replace('\\', '/');
            var firstSeg = rel.Contains('/') ? rel.SubstringBefore('/') : string.Empty;
            var fileMountPoint = firstSeg.Length > 0 &&
                (pathComparer.Equals(firstSeg, mountRoot) || firstSeg.Equals("Engine", StringComparison.OrdinalIgnoreCase))
                ? string.Empty
                : mountRoot + '/';
            var osFile = new OsGameFile(dirInfo, file, fileMountPoint, versions);
            looseFiles[osFile.Path] = osFile;
        }
        return looseFiles;
    }

    private static bool IsOverlayGameFile(GameSession session, GameFile file) =>
        (file is VfsEntry ve && session.OverlayReaders.Contains(ve.Vfs)) ||
        (file is OsGameFile os && session.LooseOverlayLayers.Any(l => PathPolicy.IsWithin(l.Directory.FullName, os.ActualFile.FullName)));

    private void ValidateNoCrossFormatIoStorePackageShadowing(GameSession session, CancellationToken ct = default)
    {
        // Only reject cross-format shadowing when overlayDirectories are explicitly mounted; native base installations keep upstream behavior.
        if (session.OverlayDirectories.Length == 0) return;
        var provider = session.Provider;
        if (provider.Files.ById.Count == 0 && provider.Files.OptionalById.Count == 0) return;

        BeforeCrossFormatCheckHook?.Invoke();
        ct.ThrowIfCancellationRequested();

        // Build the winning path view including hidden entries so it matches Files.TryGetValue exactly.
        var winners = provider.Files.BuildEffectivePathMap(provider.PathComparer, ct);

        foreach (var ioFile in provider.Files.ById.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (winners.TryGetValue(ioFile.Path, out var winner) &&
                winner is not FIoStoreEntry &&
                IsOverlayGameFile(session, winner))
            {
                throw new NotSupportedException(
                    $"Cross-format overlay conflict at '{ioFile.Path}': a non-IoStore package ({winner.GetType().Name}) cannot safely override an IoStore package because Zen PackageId imports would still resolve the base IoStore package. Package the override as IoStore (.utoc/.ucas) instead.");
            }
        }

        foreach (var ioOptFile in provider.Files.OptionalById.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (winners.TryGetValue(ioOptFile.Path, out var winner) &&
                winner is not FIoStoreEntry &&
                IsOverlayGameFile(session, winner))
            {
                throw new NotSupportedException(
                    $"Cross-format overlay conflict at '{ioOptFile.Path}': a non-IoStore optional package ({winner.GetType().Name}) cannot safely override an IoStore optional segment package.");
            }
        }
    }

    private static void RefreshOverlayMountStats(GameSession session)
    {
        if (session.OverlayMounts.Count == 0) return;
        var mountedSet = session.Provider.MountedVfs.ToHashSet();
        var updated = new List<OverlayMountInfo>(session.OverlayMounts.Count);
        foreach (var info in session.OverlayMounts)
        {
            if (session.OverlayReadersByDirectory.TryGetValue(info.Directory, out var readers))
            {
                var mountedCount = readers.Count(mountedSet.Contains);
                updated.Add(info with { MountedArchives = mountedCount, UnloadedArchives = readers.Count - mountedCount });
            }
            else
            {
                updated.Add(info);
            }
        }
        session.OverlayMounts = updated;
    }

    private static MountStateSnapshot CaptureMountState(AbstractVfsFileProvider provider)
    {
        var mounted = new Dictionary<IAesVfsReader, ReaderMountState>();
        foreach (var reader in provider.MountedVfs)
        {
            var keyCopy = reader.AesKey?.Key is { } bytes ? (byte[])bytes.Clone() : null;
            var mountSeq = (reader as AbstractVfsReader)?.MountSequence ?? 0L;
            mounted[reader] = new ReaderMountState(keyCopy, reader.ReadOrder, mountSeq);
        }
        return new(mounted, provider.GlobalData is not null, provider.Files.Count);
    }

    private static bool MountStateEquals(MountStateSnapshot before, MountStateSnapshot after)
    {
        if (before.HasGlobalData != after.HasGlobalData ||
            before.VisibleFileCount != after.VisibleFileCount ||
            before.MountedReaders.Count != after.MountedReaders.Count)
            return false;

        foreach (var (reader, bState) in before.MountedReaders)
        {
            if (!after.MountedReaders.TryGetValue(reader, out var aState))
                return false;
            if (bState.ReadOrder != aState.ReadOrder || bState.MountSequence != aState.MountSequence)
                return false;
            if (bState.KeyBytes is null != aState.KeyBytes is null)
                return false;
            if (bState.KeyBytes is not null && !bState.KeyBytes.AsSpan().SequenceEqual(aState.KeyBytes))
                return false;
        }
        return true;
    }

    private void HandlePostKeySubmissionRefresh(GameSession session, MountStateSnapshot before, CancellationToken ct = default)
    {
        var after = CaptureMountState(session.Provider);
        var stateChanged = !MountStateEquals(before, after);

        if (stateChanged)
        {
            // 1. Determine true base virtual mount root after Reader state changes.
            var newBaseRoot = ResolveBaseMountRoot(session.Provider, session.Directory, session.OverlayReaders, session.LooseOverlayLayers);

            // 2. Re-root loose overlay indices if base mount root changed.
            if (session.LooseOverlayLayers.Any(l => !l.HasOwnUproject) &&
                !string.Equals(newBaseRoot, session.BaseMountRoot, StringComparison.OrdinalIgnoreCase))
            {
                RebuildFilesWithReRootedLooseOverlays(session, newBaseRoot);
            }
            else
            {
                session.BaseMountRoot = newBaseRoot;
            }

            // 3. Constrain Provider.ProjectName to the base project root for overlay sessions, then reset derived caches & INI state.
            session.Provider.ExplicitProjectName = session.OverlayDirectories.Length > 0 ? session.BaseMountRoot : null;
            session.Provider.ResetProjectName();
            session.Registry = null;
            session.Provider.VirtualPaths.Clear();

            // 4. Full reset + reload of INI configs and internationalization metadata against the finalized effective file view.
            session.Provider.ResetAndReloadIniConfigs(session.InitialIniVersionDefaults);
        }

        // 5. Validate cross-format overlay shadowing and refresh session snapshots.
        ValidateNoCrossFormatIoStorePackageShadowing(session, ct);
        RefreshOverlayMountStats(session);
        session.RefreshFiles();
    }

    private static void RebuildFilesWithReRootedLooseOverlays(GameSession session, string newBaseRoot)
    {
        session.Provider.Files.Clear();
        if (session.BaseLooseFiles.Count > 0)
            session.Provider.Files.AddFiles(session.BaseLooseFiles);

        var orderedMounted = session.Provider.MountedVfs
            .OrderBy(r => r.ReadOrder)
            .ThenBy(r => (r as AbstractVfsReader)?.MountSequence ?? 0L)
            .ToArray();
        foreach (var reader in orderedMounted)
        {
            var io = reader as IoStoreReader;
            var seq = session.Provider.Files.AddFilesWithSequence(
                reader.Files, reader.ReadOrder, io?.PackageIdIndex, io?.OptionalSegmentPackageIdIndex, reader);
            if (reader is AbstractVfsReader vfs) vfs.MountSequence = seq;
        }

        foreach (var layer in session.LooseOverlayLayers)
        {
            var mountRoot = layer.HasOwnUproject ? layer.ExplicitMountRoot! : newBaseRoot;
            var looseFiles = BuildLooseOverlayFileMap(
                layer.Directory, layer.Files, mountRoot, session.Provider.Versions, session.Provider.PathComparer);
            session.Provider.Files.AddFiles(looseFiles, layer.ReadOrder);
        }

        session.BaseMountRoot = newBaseRoot;
        session.Provider.ResetProjectName();
    }

    private sealed class FilteredDefaultFileProvider(
        DirectoryInfo directory, SearchOption searchOption, VersionContainer versions,
        StringComparer pathComparer, Func<string, bool> skipDirectory)
        : DefaultFileProvider(directory, searchOption, versions, pathComparer)
    {
        public override void Initialize()
        {
            if (!_workingDirectory.Exists) throw new DirectoryNotFoundException("The game directory could not be found.");
            var uproject = _workingDirectory.GetFiles("*.uproject", SearchOption.TopDirectoryOnly).FirstOrDefault();
            var mountPoint = uproject is not null ? uproject.Name.SubstringBeforeLast('.') + '/' : _workingDirectory.Name + '/';
            var recursive = uproject is not null || _searchOption == SearchOption.AllDirectories;
            var osFiles = new Dictionary<string, GameFile>(PathComparer);
            var packageCount = 0;
            var pending = new Stack<DirectoryInfo>();
            pending.Push(_workingDirectory);
            while (pending.TryPop(out var current))
            {
                foreach (var file in current.EnumerateFiles("*.*", SearchOption.TopDirectoryOnly))
                {
                    var upperExt = file.Extension.SubstringAfter('.').ToUpperInvariant();
                    if (uproject is null && (upperExt is "APK" or "XAPK"))
                    {
                        packageCount += ApkFileProvider.LoadInto(file, this, osFiles);
                        continue;
                    }
                    if (uproject is null && (upperExt is "PAK" or "UTOC" || (upperExt == "UPAK" && Versions.Game == EGame.GAME_LordOfMysteries)))
                    {
                        if (IsSkippedThirdPartyArchive(file.FullName)) continue;
                        RegisterVfs(file);
                        continue;
                    }
                    if (uproject is null && OnDemandOptions is not null && upperExt == "UONDEMANDTOC")
                    {
                        RegisterVfs(new IoChunkToc(file.FullName, Versions));
                        continue;
                    }
                    if (upperExt == "TFC")
                    {
                        RegisterTextureCache(file);
                        continue;
                    }
                    if (!GameFile.UeKnownExtensionsSet.Contains(upperExt)) continue;
                    if (!GameFile.UePackagePayloadExtensionsSet.Contains(upperExt)) packageCount++;
                    var osFile = new OsGameFile(_workingDirectory, file, mountPoint, Versions);
                    osFiles[osFile.Path] = osFile;
                }
                if (!recursive) continue;
                foreach (var sub in current.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
                {
                    if (!skipDirectory(sub.FullName)) pending.Push(sub);
                }
            }
            Files.AddFiles(osFiles);
            LooseFileCount += packageCount;
        }
    }
}
