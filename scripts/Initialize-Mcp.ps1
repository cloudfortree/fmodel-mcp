param()
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dependencyRoot = Join-Path $repoRoot 'CUE4Parse'
$revision = '90b49aa7e6e350efc5cc031fff69d8d06fbf9592'
$integrationProfile = 'local-enhancements'
$expectedStamp = "$revision`:$integrationProfile"
$extractedStamp = "$revision`:extracted"
$pendingStamp = "$revision`:$integrationProfile`:pending"
$expectedHash = '6E7C70D6E6A608F4954D58169FC2211788D7D6770DC950C41AC004E609A33625'
$stampPath = Join-Path $dependencyRoot '.cue4parse-revision'

if (!(Test-Path -LiteralPath (Join-Path $dependencyRoot 'CUE4Parse/CUE4Parse.csproj'))) {
    if ((Test-Path -LiteralPath $dependencyRoot) -and (Get-ChildItem -LiteralPath $dependencyRoot -Force | Measure-Object).Count -gt 0) {
        throw 'CUE4Parse is nonempty but incomplete. Preserve that directory and restore the dependency manually; this script will not overwrite it.'
    }
    [IO.Directory]::CreateDirectory($dependencyRoot) | Out-Null
    $archivePath = Join-Path ([IO.Path]::GetTempPath()) ('fmodel-cue4parse-' + [Guid]::NewGuid().ToString('N') + '.zip')
    try {
        Write-Host "Downloading pinned CUE4Parse revision $revision"
        Invoke-WebRequest -Uri "https://codeload.github.com/FabianFG/CUE4Parse/zip/$revision" -OutFile $archivePath
        if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ne $expectedHash) { throw 'CUE4Parse archive checksum mismatch.' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
        try {
            foreach ($entry in $archive.Entries) {
                $parts = $entry.FullName.Split('/', 2)
                if ($parts.Count -lt 2 -or !$parts[1]) { continue }
                $destination = [IO.Path]::GetFullPath((Join-Path $dependencyRoot $parts[1]))
                if (!$destination.StartsWith($dependencyRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe archive entry.' }
                if ($entry.FullName.EndsWith('/')) { [IO.Directory]::CreateDirectory($destination) | Out-Null }
                else {
                    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $false)
                }
            }
        } finally { $archive.Dispose() }
        [IO.File]::WriteAllText($stampPath, "$extractedStamp`n", [Text.UTF8Encoding]::new($false))
    } finally {
        if (Test-Path -LiteralPath $archivePath) { Remove-Item -LiteralPath $archivePath }
    }
} else {
    $recordedStamp = $null
    if (Test-Path -LiteralPath $stampPath -PathType Leaf) {
        $recordedStamp = ([IO.File]::ReadAllText($stampPath)).Trim()
    } elseif (Test-Path -LiteralPath (Join-Path $dependencyRoot '.git')) {
        $gitHead = (& git -C $dependencyRoot rev-parse HEAD 2>$null)
        if ($LASTEXITCODE -eq 0 -and $gitHead) { $recordedStamp = $gitHead.Trim() }
    }
    if ($recordedStamp -ne $expectedStamp -and $recordedStamp -ne $pendingStamp -and $recordedStamp -ne $extractedStamp -and $recordedStamp -ne $revision) {
        throw "CUE4Parse dependency revision/profile mismatch: found '$recordedStamp', expected '$expectedStamp' (or '$pendingStamp' / '$extractedStamp'). Remove or re-initialize '$dependencyRoot' before building."
    }
}

# Verify native Microsoft.Bcl.Memory 11.0.0 package reference in the pinned upstream revision.
$csprojText = [IO.File]::ReadAllText((Join-Path $dependencyRoot 'CUE4Parse/CUE4Parse.csproj'))
$packagesPropsText = [IO.File]::ReadAllText((Join-Path $dependencyRoot 'Directory.Packages.props'))
if (!$csprojText.Contains('Include="Microsoft.Bcl.Memory"') -or !$packagesPropsText.Contains('Include="Microsoft.Bcl.Memory" Version="11.0.0"')) {
    throw "Unsupported CUE4Parse revision: expected native Microsoft.Bcl.Memory 11.0.0 package reference in CUE4Parse.csproj and Directory.Packages.props."
}

# Stage all source integrations in memory, verify every anchor and post-condition, and write only after all checks succeed.
$pendingContents = @{}
$dirtyFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

function Get-StagedContent([string]$RelativePath) {
    if (!$pendingContents.ContainsKey($RelativePath)) {
        $fullPath = Join-Path $dependencyRoot $RelativePath
        $pendingContents[$RelativePath] = [IO.File]::ReadAllText($fullPath).Replace("`r`n", "`n")
    }
    return $pendingContents[$RelativePath]
}

function Add-StagedIntegration([string]$RelativePath, [string]$Marker, [string]$Anchor, [string]$Replacement) {
    $content = Get-StagedContent $RelativePath
    if ($content.Contains($Replacement)) { return }
    if ($content.Contains($Marker)) {
        throw "Partial or cross-profile integration state detected in ${RelativePath}: marker '$Marker' is present without exact expected replacement for profile '$integrationProfile'. Remove '$dependencyRoot' and re-run Initialize-Mcp.ps1."
    }
    if (!$content.Contains($Anchor)) {
        throw "Unsupported CUE4Parse revision or partial/cross-profile integration state in ${RelativePath} (profile '$integrationProfile'). Remove '$dependencyRoot' and re-run Initialize-Mcp.ps1. Tested revision is $revision."
    }
    $updated = $content.Replace($Anchor, $Replacement)
    if (!$updated.Contains($Marker) -or !$updated.Contains($Replacement)) {
        throw "Internal integration error: expected replacement missing after transforming $RelativePath."
    }
    $pendingContents[$RelativePath] = $updated
    $null = $dirtyFiles.Add($RelativePath)
}

function Assert-StagedContains([string]$RelativePath, [string]$RequiredFragment) {
    $content = Get-StagedContent $RelativePath
    if (!$content.Contains($RequiredFragment)) {
        throw "Integration verification failed: expected fragment missing in $RelativePath."
    }
}

# --- Upstream PR Integrations ---

# 1. Conversion output path validation callback.
$sessionPath = 'CUE4Parse-Conversion/ExportSession.cs'
$anchor = '    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount;'
Add-StagedIntegration $sessionPath 'public Func<string, string>? OutputPathValidator' $anchor ($anchor + "`n`n    // Hosts can constrain every output, including automatically queued dependencies.`n    public Func<string, string>? OutputPathValidator { get; init; }")
$anchor = "        var fullPath = Path.Combine(BaseDirectory.FullName, savePath) + nameSuffix + '.' + ext.ToLower();"
Add-StagedIntegration $sessionPath 'OutputPathValidator?.Invoke(fullPath)' $anchor ($anchor + "`n        fullPath = OutputPathValidator?.Invoke(fullPath) ?? fullPath;")

# 2. Offline RocketLeagueAes: disable implicit HTTP key fetching during static initialization.
$rlAesPath = 'CUE4Parse/GameTypes/RL/Encryption/Aes/RLAes.cs'
$rlAnchor = @'
    private static readonly HttpClient HttpClient = new();
    private static readonly byte[][] KeyList = LoadKeys();

    private static byte[][] LoadKeys()
    {
        try
        {
            // at the moment it's using this repo that gets updated every update
            var content = HttpClient
                .GetStringAsync("https://raw.githubusercontent.com/ShinyEmii/Toga-Files/refs/heads/master/aes.txt")
                .GetAwaiter()
                .GetResult();

            var keys = new List<byte[]> { DefaultKey };

            foreach (var line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                keys.Add(Convert.FromBase64String(line.Trim()));
            }

            return keys.ToArray();
        }
        catch
        {
            return [DefaultKey];
        }
    }
'@.Replace("`r`n", "`n")
$rlReplacement = @'
    // MCP offline integration: never fetch remote keys over the network.
    private static readonly byte[][] KeyList = [DefaultKey];
'@.Replace("`r`n", "`n")
Add-StagedIntegration $rlAesPath 'MCP offline integration: never fetch remote keys over the network.' $rlAnchor $rlReplacement

# 3. Read-only Honor of Kings World provider: never create GeneratedIndex or write .ind files into input/parent directories.
$hokProviderPath = 'CUE4Parse/GameTypes/HonorOfKings/FileProvider/HoKWorldDefaultFileProvider.cs'
$hokInitAnchor = @'
        var index = _workingDirectory.EnumerateFiles("1.db", _searchOption).FirstOrDefault();
        if (index is null)
        {
            Log.Warning("Can't find 1.db for building an index.");
            var generatedIndex = _workingDirectory.EnumerateDirectories("GeneratedIndex", _searchOption).FirstOrDefault();
            GeneratedIndexFolder = Path.GetFullPath(generatedIndex is null ? Path.Combine(_workingDirectory.FullName, "GeneratedIndex") : generatedIndex.FullName);
        }
        else
        {
            GeneratedIndexFolder = Path.GetFullPath(Path.Combine(index.DirectoryName!, "..", "GeneratedIndex"));
        }

        if (!Directory.Exists(GeneratedIndexFolder))
        {
            Directory.CreateDirectory(GeneratedIndexFolder);
        }
'@.Replace("`r`n", "`n")
$hokInitReplacement = @'
        var index = _workingDirectory.EnumerateFiles("1.db", _searchOption).FirstOrDefault();
        if (index is null)
        {
            Log.Warning("Can't find 1.db for building an index.");
        }

        // MCP read-only integration: never create or write GeneratedIndex directories under input roots or parent folders.
        var generatedIndex = _workingDirectory.EnumerateDirectories("GeneratedIndex", _searchOption).FirstOrDefault();
        GeneratedIndexFolder = generatedIndex is not null ? Path.GetFullPath(generatedIndex.FullName) : string.Empty;
'@.Replace("`r`n", "`n")
Add-StagedIntegration $hokProviderPath 'MCP read-only integration: never create or write GeneratedIndex directories' $hokInitAnchor $hokInitReplacement

$hokReadIdxAnchor = @'
    private static async Task<string> ReadGeneratedFileIndex(string indexDirectory)
    {
        // maybe binary with hashes would be better
        var path = Path.Combine(indexDirectory, "FileIndex.ind");
'@.Replace("`r`n", "`n")
$hokReadIdxReplacement = @'
    private static async Task<string> ReadGeneratedFileIndex(string indexDirectory)
    {
        if (string.IsNullOrEmpty(indexDirectory)) return string.Empty;
        // maybe binary with hashes would be better
        var path = Path.Combine(indexDirectory, "FileIndex.ind");
'@.Replace("`r`n", "`n")
Add-StagedIntegration $hokProviderPath 'if (string.IsNullOrEmpty(indexDirectory)) return string.Empty;' $hokReadIdxAnchor $hokReadIdxReplacement

$hokStreamPath = 'CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbContainerStream.cs'
$hokStreamAnchor = @'
        var indexPath = Path.Combine(HoKWDefaultFileProvider.GeneratedIndexFolder, Path.GetFileNameWithoutExtension(file.Name) + ".ind");
        if (File.Exists(indexPath))
        {
            VerifyIndex(indexPath);
        }
        else
        {
            CreateIndex(indexPath);
        }
    }

    private void CreateIndex(string indexPath)
    {
        using var byteAr = new FByteArchive(_path, File.ReadAllBytes(_path));
        var offsets = ReadEntriesOffsets(byteAr);
        var index = new Dictionary<ulong, List<FHoKCompressedChunk>>();
        ReadEntries(byteAr, offsets, index);
        using var ms = new MemoryStream();
        using var Ar = new BinaryWriter(ms);
        Ar.Write(_hash);
        Ar.Write(index.Count);
        foreach (var kvp in index)
        {
            var chunks = kvp.Value.ToArray();
            Array.Sort(chunks, static (x, y) => x.Index.CompareTo(y.Index));
            CompressedChunks[kvp.Key] = chunks;
            Ar.Write(kvp.Key);
            Ar.Write(chunks.Length);
            foreach(var chunk in chunks)
            {
                Ar.Write(chunk.Offset);
                Ar.Write(chunk.CompressedSize);
                Ar.Write(chunk.UncompressedSize);
                Ar.Write(chunk.Padding);
                Ar.Write(chunk.Index);
            }
        }

        Ar.Flush();
        ms.Position = 0;
        using var file = File.Create(indexPath);
        ms.CopyTo(file);
    }
'@.Replace("`r`n", "`n")
$hokStreamReplacement = @'
        // MCP read-only integration: read an existing index if present, otherwise build strictly in memory without writing .ind files.
        var indexPath = string.IsNullOrEmpty(HoKWDefaultFileProvider.GeneratedIndexFolder)
            ? string.Empty
            : Path.Combine(HoKWDefaultFileProvider.GeneratedIndexFolder, Path.GetFileNameWithoutExtension(file.Name) + ".ind");
        if (!string.IsNullOrEmpty(indexPath) && File.Exists(indexPath))
        {
            VerifyIndex(indexPath);
        }
        else
        {
            CreateIndex(indexPath);
        }
    }

    private void CreateIndex(string indexPath)
    {
        using var byteAr = new FByteArchive(_path, File.ReadAllBytes(_path));
        var offsets = ReadEntriesOffsets(byteAr);
        var index = new Dictionary<ulong, List<FHoKCompressedChunk>>();
        ReadEntries(byteAr, offsets, index);
        foreach (var kvp in index)
        {
            var chunks = kvp.Value.ToArray();
            Array.Sort(chunks, static (x, y) => x.Index.CompareTo(y.Index));
            CompressedChunks[kvp.Key] = chunks;
        }
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $hokStreamPath 'MCP read-only integration: read an existing index if present' $hokStreamAnchor $hokStreamReplacement

$hokReaderPath = 'CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbFileReader.cs'
$hokBuildStartAnchor = @'
    public async Task BuildIndex(string indexDirectory, string indexFile)
    {
        if (Ar is null || !Directory.Exists(indexDirectory)) return;
        var hashesFile = ReadFileHashes(indexDirectory, out var indexHashes);
'@.Replace("`r`n", "`n")
$hokBuildStartReplacement = @'
    public Task BuildIndex(string indexDirectory, string indexFile)
    {
        if (Ar is null) return Task.CompletedTask;
        HashSet<ulong> indexHashes = [];
        if (!string.IsNullOrEmpty(indexDirectory) && Directory.Exists(indexDirectory))
            ReadFileHashes(indexDirectory, out indexHashes);
'@.Replace("`r`n", "`n")
Add-StagedIntegration $hokReaderPath 'if (Ar is null) return Task.CompletedTask;' $hokBuildStartAnchor $hokBuildStartReplacement

$hokBuildEndAnchor = @'
        _ = WriteIndexFileAsync(indexFile);

        try
        {
            using var ms = new MemoryStream();
            await using var bw = new BinaryWriter(ms);
            bw.Write(indexHashes.Count);
            bw.Write(MemoryMarshal.Cast<ulong, byte>(indexHashes.ToArray()));
            bw.Flush();
            await File.WriteAllBytesAsync(hashesFile, ms.GetBuffer()).ConfigureAwait(false);
        }
        catch
        {
            Log.Error("Failed to write hashes file {0}", hashesFile);
        }

        Dispose();
    }

    private async Task WriteIndexFileAsync(string indexFile)
    {
        try
        {
            var files = HashMap.Values.ToArray();
            Array.Sort(files);
            await File.WriteAllLinesAsync(indexFile, files).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to write index file {IndexFile}", indexFile);
        }
    }
'@.Replace("`r`n", "`n")
$hokBuildEndReplacement = @'
        // MCP read-only integration: keep generated file/hash index strictly in memory.
        Dispose();
        return Task.CompletedTask;
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $hokReaderPath 'MCP read-only integration: keep generated file/hash index strictly in memory.' $hokBuildEndAnchor $hokBuildEndReplacement

# 4. Read-only Crystal of Atlan PAK reader: never traverse parent folders or write GeneratedIndex/*.txt.
$coaPath = 'CUE4Parse/GameTypes/CrystalOfAtlan/Pak/CoAPakFileReader.cs'
$coaReadAnchor = @'
            List<string> foundFiles = [];
            var packageNamesFile = System.IO.Path.Combine(System.IO.Path.ChangeExtension(Path, "txt"));
            var parentDir = Directory.GetParent(Path)?.Parent;
            if (parentDir is not null)
            {
                var baseFileName = System.IO.Path.GetFileNameWithoutExtension(Path);
                packageNamesFile = System.IO.Path.Combine(parentDir.FullName, "GeneratedIndex", baseFileName + ".txt");
            }

            if (System.IO.Path.Exists(packageNamesFile))
            {
                var allLines = File.ReadAllLines(packageNamesFile);
                foundFiles.AddRange(allLines);
                foreach (var line in allLines)
                {
                    var newhash = Fnv64Path(line, PathHashSeed);
                    if (pathHashIndex.TryGetValue(newhash, out var offset))
                    {
                        if (entries.ContainsKey(offset))
                        {
                            FindPayload(encodedEntries, line, "uexp", true);
                            FindPayload(encodedEntries, line, "ubulk");
                            FindPayload(encodedEntries, line, "uptnl");
                            continue;
                        }

                        if (offset != int.MinValue && !entries.ContainsKey(offset))
                        {
                            var filepath = string.Concat(MountPoint, line);
                            var entry = new FPakEntry(this, filepath, encodedEntries, offset);
                            if (entry.IsEncrypted)
                                EncryptedFileCount++;
                            files[filepath] = entry;
                            used.Add(newhash);

                            FindPayload(encodedEntries, line, "uexp", true);
                            FindPayload(encodedEntries, line, "ubulk");
                            FindPayload(encodedEntries, line, "uptnl");
                        }
                    }
                }
            }
'@.Replace("`r`n", "`n")
$coaReadReplacement = @'
            // MCP read-only integration: never traverse parent directories or read/write GeneratedIndex files.
            List<string> foundFiles = [];
'@.Replace("`r`n", "`n")
Add-StagedIntegration $coaPath 'MCP read-only integration: never traverse parent directories or read/write GeneratedIndex files.' $coaReadAnchor $coaReadReplacement

$coaWriteAnchor = @'
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(packageNamesFile)!);
            File.WriteAllLinesAsync(packageNamesFile, foundFiles);
'@.Replace("`r`n", "`n")
$coaWriteReplacement = @'
            // MCP read-only integration: keep discovered package names strictly in memory.
            _ = foundFiles;
'@.Replace("`r`n", "`n")
Add-StagedIntegration $coaPath 'MCP read-only integration: keep discovered package names strictly in memory.' $coaWriteAnchor $coaWriteReplacement

# 5. Confined Ash Echoes provider: never traverse Store/repo6 outside _workingDirectory.
$aePath = 'CUE4Parse/GameTypes/AshEchoes/FileProvider/AshEchoesDefaultFileProvider.cs'
$aeStoreAnchor = @'
                if (file.Directory.FullName.EndsWith("Content\\Paks", StringComparison.OrdinalIgnoreCase))
                {
                    string? contentPath = file.Directory.Parent?.Parent?.FullName;
                    var storePath = Path.Combine(contentPath ?? "", "Store");
                    var indexpath = Path.Combine(storePath, "new_index");
                    if (File.Exists(indexpath))
                    {
                        indexPath = indexpath;
                    }
                }
'@.Replace("`r`n", "`n")
$aeStoreReplacement = @'
                var dirNorm = file.Directory.FullName.Replace('\\', '/').TrimEnd('/');
                if (dirNorm.EndsWith("/Content/Paks", StringComparison.OrdinalIgnoreCase))
                {
                    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    var workingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_workingDirectory.FullName));
                    var contentPath = file.Directory.Parent?.Parent?.FullName;
                    if (!string.IsNullOrEmpty(contentPath))
                    {
                        var storePath = Path.GetFullPath(Path.Combine(contentPath, "Store"));
                        // MCP input-confinement integration: never access Store outside _workingDirectory.
                        var withinRoot = string.Equals(workingRoot, storePath, comparison) ||
                            storePath.StartsWith(Path.EndsInDirectorySeparator(workingRoot) ? workingRoot : workingRoot + Path.DirectorySeparatorChar, comparison);
                        if (withinRoot)
                        {
                            var indexpath = Path.Combine(storePath, "new_index");
                            if (File.Exists(indexpath))
                            {
                                indexPath = indexpath;
                            }
                        }
                    }
                }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $aePath 'MCP input-confinement integration: never access Store outside _workingDirectory.' $aeStoreAnchor $aeStoreReplacement

$aeRepoAnchor = @'
        var repoPath = Path.Combine(Directory.GetParent(indexPath).FullName, "repo6");
        foreach (var entry in fileEntries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.Size <= 0)
                continue;

            var path = Path.Combine(repoPath, entry.Folder, entry.FileName);
            if (!File.Exists(path))
            {
                Log.Warning("File not found: {Path}", path);
                continue;
            }

            var reader = new AEPakFileReader(path, entry.Name, Versions);
            PostLoadReader(reader);
        }
'@.Replace("`r`n", "`n")
$aeRepoReplacement = @'
        var repoPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Directory.GetParent(indexPath)!.FullName, "repo6")));
        var repoPrefix = Path.EndsInDirectorySeparator(repoPath) ? repoPath : repoPath + Path.DirectorySeparatorChar;
        var repoComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var entry in fileEntries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.Size <= 0)
                continue;

            var path = Path.GetFullPath(Path.Combine(repoPath, entry.Folder, entry.FileName));
            if (!path.StartsWith(repoPrefix, repoComparison))
            {
                Log.Warning("Skipped Ash Echoes repo entry escaping store root.");
                continue;
            }
            if (!File.Exists(path))
            {
                Log.Warning("File not found: {Path}", path);
                continue;
            }

            var reader = new AEPakFileReader(path, entry.Name, Versions);
            PostLoadReader(reader);
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $aePath 'Skipped Ash Echoes repo entry escaping store root.' $aeRepoAnchor $aeRepoReplacement

# 6. Managed-only ProSpi decryption: serialize shared static key state, clear key after each call, and disable parent-folder exe scan / native DLL extraction.
$proSpiPath = 'CUE4Parse/GameTypes/ProSpi/Encryption/Aes/ProSpiEncryption.cs'
Add-StagedIntegration $proSpiPath '_managedDecryptLock' '    private static byte[] _aesKey = [];' "    private static readonly object _managedDecryptLock = new();`n    private static byte[] _aesKey = [];"
$proSpiAnchor = @'
        _aesKey = reader.AesKey.Key;
        if (string.IsNullOrEmpty(_exePath))
        {
            _exePath = GetExePathFromReader(reader);
        }

        if (string.IsNullOrEmpty(_exePath))
            throw new InvalidOperationException("Could not determine ProSpi module path, cannot decrypt.");

        var input = new byte[count];
        Buffer.BlockCopy(bytes, beginOffset, input, 0, count);

        if (TryPortedDecrypt(input, out var staticOutput))
            return staticOutput;

        // In short, there were too many algorithms to cover manually
        // so instead mapped descriptors to algorithm RVAs and let module handle the decryption
        // (it's static but original module is needed)
        if (TryDllDecrypt(input, out var liftedOutput))
            return liftedOutput;

        throw new ParserException($"ProSpi decryption failed for {count} bytes at offset {beginOffset}.");
'@.Replace("`r`n", "`n")
$proSpiReplacement = @'
        // MCP offline/read-only integration: run managed decryption only under process-wide lock, clearing _aesKey immediately after each call.
        var input = new byte[count];
        Buffer.BlockCopy(bytes, beginOffset, input, 0, count);

        lock (_managedDecryptLock)
        {
            _aesKey = reader.AesKey.Key;
            try
            {
                if (TryPortedDecrypt(input, out var staticOutput))
                    return staticOutput;
            }
            finally
            {
                _aesKey = [];
            }
        }

        throw new NotSupportedException("ProSpi native DLL/executable decryption is disabled in offline read-only MCP mode.");
'@.Replace("`r`n", "`n")
Add-StagedIntegration $proSpiPath 'ProSpi native DLL/executable decryption is disabled in offline read-only MCP mode.' $proSpiAnchor $proSpiReplacement

# 7. Authoritative RequiredKeys tracking, two-phase global.utoc initialization, verified plaintext-index/encrypted-content PAK key binding, PostMount file rebuild, and deterministic TOC archive handle disposal.
$tocResourcePath = 'CUE4Parse/UE4/IO/Objects/FIoStoreTocResource.cs'
$tocDisposeAnchor = @'
public class FIoStoreTocResource
{
    private readonly FArchive? _tocAr;
'@.Replace("`r`n", "`n")
$tocDisposeReplacement = @'
public class FIoStoreTocResource : IDisposable
{
    private readonly FArchive? _tocAr;
    // MCP handle-lifecycle integration: dispose retained TOC archive when IoStoreReader is disposed.
    public void Dispose() => _tocAr?.Dispose();
'@.Replace("`r`n", "`n")
Add-StagedIntegration $tocResourcePath 'public void Dispose() => _tocAr?.Dispose();' $tocDisposeAnchor $tocDisposeReplacement

$locResPath = 'CUE4Parse/UE4/Localization/FTextLocalizationResource.cs'
$locResAnchor = @'
    private readonly FGuid _locResMagic = new (0x7574140Eu, 0xFC034A67u, 0x9D90154Au, 0x1B7F37C3u);
    public readonly Dictionary<FTextKey, Dictionary<FTextKey, FEntry>> Entries = [];

    public FTextLocalizationResource(FArchive Ar)
    {
        var locResMagic = Ar.Read<FGuid>();
        var versionNumber = ELocResVersion.Legacy;
        if (locResMagic == _locResMagic)
'@.Replace("`r`n", "`n")
$locResReplacement = @'
    // MCP probe-magic integration: expose canonical LocRes magic GUID for single-source content verification.
    public static readonly FGuid LocResMagic = new (0x7574140Eu, 0xFC034A67u, 0x9D90154Au, 0x1B7F37C3u);
    public readonly Dictionary<FTextKey, Dictionary<FTextKey, FEntry>> Entries = [];

    public FTextLocalizationResource(FArchive Ar)
    {
        var locResMagic = Ar.Read<FGuid>();
        var versionNumber = ELocResVersion.Legacy;
        if (locResMagic == LocResMagic)
'@.Replace("`r`n", "`n")
Add-StagedIntegration $locResPath 'public static readonly FGuid LocResMagic' $locResAnchor $locResReplacement

$locMetaPath = 'CUE4Parse/UE4/Localization/FTextLocalizationMetaDataResource.cs'
$locMetaAnchor = @'
        private readonly FGuid _locMetaMagic = new (0xA14CEE4Fu, 0x83554868u, 0xBD464C6Cu, 0x7C50DA70u);
        public readonly string NativeCulture;
        public readonly string NativeLocRes;
        public readonly string[]? CompiledCultures;
        public readonly bool bIsUGC;

        public FTextLocalizationMetaDataResource(FArchive Ar)
        {
            var versionNumber = ELocMetaVersion.Initial;
            var locResMagic = Ar.Read<FGuid>();
            if (locResMagic == _locMetaMagic)
'@.Replace("`r`n", "`n")
$locMetaReplacement = @'
        // MCP probe-magic integration: expose canonical LocMeta magic GUID for single-source content verification.
        public static readonly FGuid LocMetaMagic = new (0xA14CEE4Fu, 0x83554868u, 0xBD464C6Cu, 0x7C50DA70u);
        public readonly string NativeCulture;
        public readonly string NativeLocRes;
        public readonly string[]? CompiledCultures;
        public readonly bool bIsUGC;

        public FTextLocalizationMetaDataResource(FArchive Ar)
        {
            var versionNumber = ELocMetaVersion.Initial;
            var locResMagic = Ar.Read<FGuid>();
            if (locResMagic == LocMetaMagic)
'@.Replace("`r`n", "`n")
Add-StagedIntegration $locMetaPath 'public static readonly FGuid LocMetaMagic' $locMetaAnchor $locMetaReplacement

$ioStoreReaderPath = 'CUE4Parse/UE4/IO/IoStoreReader.cs'
$ioStoreCtorAnchor = @'
        List<FArchive> containerStreams;
        if (TocResource.Header.PartitionCount <= 1)
        {
            containerStreams = new List<FArchive>(1);
            try
            {
                containerStreams.Add(openContainerStreamFunc(tocStream.Name.SubstringBeforeLast('.') + ".ucas"));
            }
            catch (Exception e)
            {
                throw new FIoStatusException(EIoErrorCode.FileOpenFailed, $"Failed to open container partition 0 for {tocStream.Name}", e);
            }
        }
        else
        {
            containerStreams = new List<FArchive>((int) TocResource.Header.PartitionCount);
            var environmentPath = tocStream.Name.SubstringBeforeLast('.');
            for (var i = 0; i < TocResource.Header.PartitionCount; i++)
            {
                try
                {
                    var path = i > 0 ? string.Concat(environmentPath, "_s", i, ".ucas") : string.Concat(environmentPath, ".ucas");
                    containerStreams.Add(openContainerStreamFunc(path));
                }
                catch (Exception e)
                {
                    throw new FIoStatusException(EIoErrorCode.FileOpenFailed, $"Failed to open container partition {i} for {tocStream.Name}", e);
                }
            }
        }

        Length += containerStreams.Sum(x => x.Length);
        ContainerStreams = containerStreams;
        if (TocResource.ChunkPerfectHashSeeds != null)
        {
            TocImperfectHashMapFallback = new Dictionary<FIoChunkId, FIoOffsetAndLength>();
            if (TocResource.ChunkIndicesWithoutPerfectHash != null)
            {
                foreach (var chunkIndexWithoutPerfectHash in TocResource.ChunkIndicesWithoutPerfectHash)
                {
                    TocImperfectHashMapFallback[TocResource.ChunkIds[chunkIndexWithoutPerfectHash]] = TocResource.ChunkOffsetLengths[chunkIndexWithoutPerfectHash];
                }
            }
        }
#if GENERATE_CHUNK_ID_DICT
            else
            {
                TocImperfectHashMapFallback = new Dictionary<FIoChunkId, FIoOffsetAndLength>((int) TocResource.Header.TocEntryCount);
                for (var i = 0; i < TocResource.ChunkIds.Length; i++)
                {
                    TocImperfectHashMapFallback[TocResource.ChunkIds[i]] = TocResource.ChunkOffsetLengths[i];
                }
            }
#endif
        if (TocResource.Header.Version > EIoStoreTocVersion.Latest)
        {
            Log.Warning("Io Store \"{0}\" has unsupported version {1}", Path, (int) TocResource.Header.Version);
        }
'@.Replace("`r`n", "`n")
$ioStoreCtorReplacement = @'
        var containerStreams = new List<FArchive>(TocResource.Header.PartitionCount <= 1 ? 1 : (int) TocResource.Header.PartitionCount);
        try
        {
            if (TocResource.Header.PartitionCount <= 1)
            {
                try
                {
                    containerStreams.Add(openContainerStreamFunc(tocStream.Name.SubstringBeforeLast('.') + ".ucas"));
                }
                catch (Exception e)
                {
                    throw new FIoStatusException(EIoErrorCode.FileOpenFailed, $"Failed to open container partition 0 for {tocStream.Name}", e);
                }
            }
            else
            {
                var environmentPath = tocStream.Name.SubstringBeforeLast('.');
                for (var i = 0; i < TocResource.Header.PartitionCount; i++)
                {
                    try
                    {
                        var path = i > 0 ? string.Concat(environmentPath, "_s", i, ".ucas") : string.Concat(environmentPath, ".ucas");
                        containerStreams.Add(openContainerStreamFunc(path));
                    }
                    catch (Exception e)
                    {
                        throw new FIoStatusException(EIoErrorCode.FileOpenFailed, $"Failed to open container partition {i} for {tocStream.Name}", e);
                    }
                }
            }

            Length += containerStreams.Sum(x => x.Length);
            ContainerStreams = containerStreams;
            if (TocResource.ChunkPerfectHashSeeds != null)
            {
                TocImperfectHashMapFallback = new Dictionary<FIoChunkId, FIoOffsetAndLength>();
                if (TocResource.ChunkIndicesWithoutPerfectHash != null)
                {
                    foreach (var chunkIndexWithoutPerfectHash in TocResource.ChunkIndicesWithoutPerfectHash)
                    {
                        TocImperfectHashMapFallback[TocResource.ChunkIds[chunkIndexWithoutPerfectHash]] = TocResource.ChunkOffsetLengths[chunkIndexWithoutPerfectHash];
                    }
                }
            }
#if GENERATE_CHUNK_ID_DICT
            else
            {
                TocImperfectHashMapFallback = new Dictionary<FIoChunkId, FIoOffsetAndLength>((int) TocResource.Header.TocEntryCount);
                for (var i = 0; i < TocResource.ChunkIds.Length; i++)
                {
                    TocImperfectHashMapFallback[TocResource.ChunkIds[i]] = TocResource.ChunkOffsetLengths[i];
                }
            }
#endif
            if (TocResource.Header.Version > EIoStoreTocVersion.Latest)
            {
                Log.Warning("Io Store \"{0}\" has unsupported version {1}", Path, (int) TocResource.Header.Version);
            }
        }
        catch
        {
            // MCP handle-lifecycle integration: release all opened container partition streams if constructor throws at any stage.
            foreach (var opened in containerStreams)
                opened.Dispose();
            throw;
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $ioStoreReaderPath 'release all opened container partition streams if constructor throws at any stage.' $ioStoreCtorAnchor $ioStoreCtorReplacement

$ioStoreDisposeAnchor = @'
    public override void Dispose()
    {
        foreach (var stream in ContainerStreams)
        {
            stream.Dispose();
        }
    }
'@.Replace("`r`n", "`n")
$ioStoreDisposeReplacement = @'
    public override void Dispose()
    {
        foreach (var stream in ContainerStreams)
        {
            stream.Dispose();
        }
        TocResource.Dispose();
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $ioStoreReaderPath 'TocResource.Dispose();' $ioStoreDisposeAnchor $ioStoreDisposeReplacement

$aesVfsReaderPath = 'CUE4Parse/UE4/VirtualFileSystem/AbstractAesVfsReader.cs'
$ensureAesAnchor = @'
    protected void EnsureValidAesKey(FAesKey? key, bool bypassMountPointCheck = false)
    {
        if (bDecrypted)
            return;
        if (key != null && (TestAesKey(key) || bypassMountPointCheck))
        {
            bDecrypted = true;
            return;
        }
        throw new InvalidAesKeyException("Reading encrypted data requires a valid aes key");
    }
'@.Replace("`r`n", "`n")
$ensureAesReplacement = @'
    protected void EnsureValidAesKey(FAesKey? key, bool bypassMountPointCheck = false)
    {
        // MCP key-safety integration: never allow null key to pass after bDecrypted was set earlier.
        if (key == null)
            throw new InvalidAesKeyException("Reading encrypted data requires a valid aes key");
        if (bDecrypted)
            return;
        if (TestAesKey(key) || bypassMountPointCheck)
        {
            bDecrypted = true;
            return;
        }
        throw new InvalidAesKeyException("Reading encrypted data requires a valid aes key");
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $aesVfsReaderPath 'MCP key-safety integration: never allow null key to pass' $ensureAesAnchor $ensureAesReplacement

$vfsProviderPath = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'
$vfsFieldsAnchor = @'
        protected readonly ConcurrentDictionary<FGuid, object?> _requiredKeys = new();
        public IReadOnlyCollection<FGuid> RequiredKeys => (IReadOnlyCollection<FGuid>) _requiredKeys.Keys;
'@.Replace("`r`n", "`n")
$vfsFieldsReplacement = @'
        protected readonly ConcurrentDictionary<FGuid, object?> _requiredKeys = new();
        public IReadOnlyCollection<FGuid> RequiredKeys => (IReadOnlyCollection<FGuid>) _requiredKeys.Keys;
        private readonly ConcurrentDictionary<IAesVfsReader, byte> _unverifiedContentKeyReaders = new();
        public IReadOnlyCollection<IAesVfsReader> UnverifiedContentKeyVfs => (IReadOnlyCollection<IAesVfsReader>) _unverifiedContentKeyReaders.Keys;
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'UnverifiedContentKeyVfs' $vfsFieldsAnchor $vfsFieldsReplacement

$registerVfsAnchor = @'
        public void RegisterVfs(FArchive archive, Stream? stream, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            try
            {
                AbstractAesVfsReader reader;
                switch (archive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when archive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(archive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= it => new FStreamArchive(it, stream!, Versions);
                        reader = new IoStoreReader(archive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(archive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader);
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
        }
        public void RegisterRandomAccessVfs(FArchive pakOrUtocArchive, FArchive? utocArchive, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            try
            {
                pakOrUtocArchive.Versions = Versions;
                utocArchive?.Versions = Versions;

                AbstractAesVfsReader reader;
                switch (pakOrUtocArchive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when pakOrUtocArchive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(pakOrUtocArchive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= _ => utocArchive!;
                        reader = new IoStoreReader(pakOrUtocArchive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(pakOrUtocArchive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader, false);
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
        }
        public void RegisterRandomAccessVfs(FArchive pakOrUtocArchive, RandomAccessStream? utocStream, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            try
            {
                pakOrUtocArchive.Versions = Versions;

                AbstractAesVfsReader reader;
                switch (pakOrUtocArchive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when pakOrUtocArchive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(pakOrUtocArchive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= it => new FRandomAccessStreamArchive(it, utocStream!, Versions);
                        reader = new IoStoreReader(pakOrUtocArchive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(pakOrUtocArchive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader, false);
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
        }
'@.Replace("`r`n", "`n")
$registerVfsReplacement = @'
        public void RegisterVfs(FArchive archive, Stream? stream, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            var ownedByReader = false;
            try
            {
                AbstractAesVfsReader reader;
                switch (archive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when archive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(archive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= it => new FStreamArchive(it, stream!, Versions);
                        reader = new IoStoreReader(archive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(archive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader);
                ownedByReader = true;
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
            finally
            {
                // MCP handle-lifecycle integration: dispose unowned TOC/PAK archives immediately on skip or registration failure.
                if (!ownedByReader)
                    archive.Dispose();
            }
        }
        public void RegisterRandomAccessVfs(FArchive pakOrUtocArchive, FArchive? utocArchive, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            var ownedByReader = false;
            try
            {
                pakOrUtocArchive.Versions = Versions;
                utocArchive?.Versions = Versions;

                AbstractAesVfsReader reader;
                switch (pakOrUtocArchive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when pakOrUtocArchive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(pakOrUtocArchive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= _ => utocArchive!;
                        reader = new IoStoreReader(pakOrUtocArchive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(pakOrUtocArchive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader, false);
                ownedByReader = true;
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
            finally
            {
                if (!ownedByReader)
                {
                    pakOrUtocArchive.Dispose();
                    utocArchive?.Dispose();
                }
            }
        }
        public void RegisterRandomAccessVfs(FArchive pakOrUtocArchive, RandomAccessStream? utocStream, Func<string, FArchive>? openContainerStreamFunc = null)
        {
            var ownedByReader = false;
            try
            {
                pakOrUtocArchive.Versions = Versions;

                AbstractAesVfsReader reader;
                switch (pakOrUtocArchive.Name.SubstringAfterLast('.').ToUpper())
                {
                    case "PAK":
                    case "UPAK" when pakOrUtocArchive.Game is GAME_LordOfMysteries:
                        reader = new PakFileReader(pakOrUtocArchive);
                        break;
                    case "UTOC":
                        openContainerStreamFunc ??= it => new FRandomAccessStreamArchive(it, utocStream!, Versions);
                        reader = new IoStoreReader(pakOrUtocArchive, openContainerStreamFunc);
                        break;
                    case "UONDEMANDTOC":
                        if (OnDemandOptions is null)
                            return;
                        var chunkToc = new IoChunkToc(pakOrUtocArchive);
                        RegisterVfs(chunkToc);
                        return;
                    default:
                        return;
                }
                PostLoadReader(reader, false);
                ownedByReader = true;
            }
            catch (Exception e)
            {
                Log.Warning(e.ToString());
            }
            finally
            {
                if (!ownedByReader)
                    pakOrUtocArchive.Dispose();
            }
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'MCP handle-lifecycle integration: dispose unowned TOC/PAK archives' $registerVfsAnchor $registerVfsReplacement

$tryMountAnchor = @'
        private void TryMountReader(IAesVfsReader reader, ref int countNewMounts)
        {
            if ((reader.IsEncrypted && CustomEncryption == null) || !reader.HasDirectoryIndex)
                return;

            try
            {
                reader.MountTo(Files, PathComparer, VfsMounted);
                _unloadedVfs.TryRemove(reader, out _);
                _mountedVfs[reader] = null;
                Interlocked.Increment(ref countNewMounts);
            }
'@.Replace("`r`n", "`n")
$tryMountReplacement = @'
        private void TryMountReader(IAesVfsReader reader, ref int countNewMounts)
        {
            if ((reader.IsEncrypted && reader.AesKey == null && !UsesSelfContainedEncryption(reader, isIndex: true)) || !reader.HasDirectoryIndex)
                return;

            try
            {
                reader.MountTo(Files, PathComparer, VfsMounted);
                _unloadedVfs.TryRemove(reader, out _);
                _mountedVfs[reader] = null;
                // MCP key-tracking integration: bind verified known keys to mounted plaintext-index archives with encrypted payloads.
                if (NeedsExternalContentAesKey(reader) && _keys.TryGetValue(reader.EncryptionKeyGuid, out var existingKey))
                    TryBindMountedContentKey(reader, existingKey);
                Interlocked.Increment(ref countNewMounts);
            }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'MCP key-tracking integration: bind verified known keys to mounted plaintext-index archives' $tryMountAnchor $tryMountReplacement

$mountMethodsAnchor = @'
        public int Mount()
        {
            var countNewMounts = 0;
            var readers = _unloadedVfs.Keys.ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader =>
                (!reader.IsEncrypted || CustomEncryption != null) && reader.HasDirectoryIndex)));

            foreach (var reader in readers)
            {
                VerifyGlobalData(reader);
                TryMountReader(reader, ref countNewMounts);
            }

            return countNewMounts;
        }

        public async Task<int> MountAsync()
        {
            var countNewMounts = 0;
            var tasks = new LinkedList<Task>();
            var readers = _unloadedVfs.Keys.ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader =>
                (!reader.IsEncrypted || CustomEncryption != null) && reader.HasDirectoryIndex)));

            foreach (var reader in readers)
            {
                VerifyGlobalData(reader);
                tasks.AddLast(Task.Run(() => TryMountReader(reader, ref countNewMounts)));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return countNewMounts;
        }
'@.Replace("`r`n", "`n")
$mountMethodsReplacement = @'
        private enum ContentKeyVerification
        {
            Verified,
            Invalid,
            Unverifiable
        }

        private static bool IsGlobalIoStoreReader(IAesVfsReader reader) =>
            reader is IoStoreReader &&
            (reader.Name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase) ||
             reader.Name.Equals("global_console_win.utoc", StringComparison.OrdinalIgnoreCase));

        private static bool UsesSelfContainedEncryption(IAesVfsReader reader, bool isIndex)
        {
            if (reader is CUE4Parse.GameTypes.MarchOfGiants.Vfs.MogFileReader)
                return true;
            var custom = reader.CustomEncryption;
            if (custom == null)
                return false;
            if (custom == CustomAesKeyExpansion.DecryptWithRoundKeys)
                return reader.Game is GAME_3on3FreeStyleRebound or GAME_FunkoFusion;
            if (custom == ABIDecryption.ABIDecrypt)
                return !isIndex || reader.Game is GAME_ArenaBreakoutMobile;
            if (custom == THPS12Aes.THPS12Decrypt ||
                custom == OnePieceAmbitionEncryption.OnePieceAmbitionDecrypt ||
                custom == PUBGMobileAes.PUBGMobileDecrypt)
                return true;
            if (custom == ValorantSourceAes.ValorantSourceDecrypt &&
                reader is PakFileReader { Info.CustomEncryptionData: not null })
                return true;
            return false;
        }

        private static bool NeedsExternalContentAesKey(IAesVfsReader reader) =>
            !UsesSelfContainedEncryption(reader, isIndex: false) &&
            reader.EncryptedFileCount > 0 &&
            reader.AesKey == null;

        private static bool IsKnownTextProbeExtension(string ext) =>
            ext.Equals("ini", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("json", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("uproject", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("uplugin", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("txt", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("xml", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals("cfg", StringComparison.OrdinalIgnoreCase);

        private static int ClassifyProbeEntryPriority(VfsEntry entry)
        {
            if (entry.CompressionMethod != CUE4Parse.Compression.CompressionMethod.None) return 0;
            if (IsKnownTextProbeExtension(entry.Extension)) return 1;
            if (entry.IsUePackage) return 2;
            if (entry.Extension.Equals("uexp", StringComparison.OrdinalIgnoreCase)) return 3;
            if (entry.Extension.Equals("locres", StringComparison.OrdinalIgnoreCase) ||
                entry.Extension.Equals("locmeta", StringComparison.OrdinalIgnoreCase)) return 4;
            return -1;
        }

        private static FGuid ReadGuidLittleEndian(ReadOnlySpan<byte> data) =>
            new(
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4)),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4)),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4)));

        private static bool TrySkipValidFString(ReadOnlySpan<byte> data, ref int offset, out bool isNonEmpty)
        {
            isNonEmpty = false;
            if (offset + 4 > data.Length)
                return false;
            var len = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            if (len == 0)
                return true;
            if (len > 0)
            {
                if (len > data.Length - offset || data[offset + len - 1] != 0)
                    return false;
                try
                {
                    var text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetString(data.Slice(offset, len - 1));
                    foreach (var ch in text)
                    {
                        if (ch < 0x20 && ch != '\r' && ch != '\n' && ch != '\t')
                            return false;
                    }
                }
                catch
                {
                    return false;
                }
                isNonEmpty = len > 1;
                offset += len;
                return true;
            }
            if (len == int.MinValue)
                return false;
            var byteLen = (long)(-len) * 2L;
            if (byteLen > data.Length - offset)
                return false;
            var utf16 = data.Slice(offset, (int)byteLen);
            if (utf16[^2] != 0 || utf16[^1] != 0)
                return false;
            try
            {
                var text = new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true)
                    .GetString(utf16[..^2]);
                foreach (var ch in text)
                {
                    if (ch < 0x20 && ch != '\r' && ch != '\n' && ch != '\t')
                        return false;
                }
            }
            catch
            {
                return false;
            }
            isNonEmpty = (-len) > 1;
            offset += (int)byteLen;
            return true;
        }

        private static bool IsValidLegacyLocRes(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4)
                return false;
            var offset = 0;
            var namespaceCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            if (namespaceCount > (uint)((data.Length - offset) / 8))
                return false;
            for (uint i = 0; i < namespaceCount; i++)
            {
                if (!TrySkipValidFString(data, ref offset, out _))
                    return false;
                if (offset + 4 > data.Length)
                    return false;
                var keyCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
                offset += 4;
                if (keyCount > (uint)((data.Length - offset) / 12))
                    return false;
                for (uint j = 0; j < keyCount; j++)
                {
                    if (!TrySkipValidFString(data, ref offset, out _))
                        return false;
                    if (offset + 4 > data.Length)
                        return false;
                    offset += 4; // FEntry.SourceStringHash
                    if (!TrySkipValidFString(data, ref offset, out _))
                        return false;
                }
            }
            return offset == data.Length;
        }

        private static bool IsValidLocMetaBody(ReadOnlySpan<byte> data, int offset, CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion version, bool requireNonEmpty)
        {
            if (!TrySkipValidFString(data, ref offset, out var hasCulture) ||
                !TrySkipValidFString(data, ref offset, out var hasLocRes))
                return false;
            if (requireNonEmpty && !hasCulture && !hasLocRes)
                return false;
            if (version >= CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion.AddedCompiledCultures)
            {
                if (offset + 4 > data.Length)
                    return false;
                var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
                offset += 4;
                if (count < 0 || count > (data.Length - offset) / 4)
                    return false;
                for (var i = 0; i < count; i++)
                {
                    if (!TrySkipValidFString(data, ref offset, out _))
                        return false;
                }
            }
            if (version >= CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion.AddedIsUGC)
            {
                if (offset + 4 > data.Length)
                    return false;
                var flag = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
                offset += 4;
                if (flag != 0 && flag != 1)
                    return false;
            }
            return offset == data.Length;
        }

        private static bool ValidateDecryptedProbePayload(IAesVfsReader reader, VfsEntry entry, byte[] data)
        {
            if (entry.CompressionMethod != CUE4Parse.Compression.CompressionMethod.None)
                return true;
            if (entry.IsUePackage)
            {
                if (data.Length < 4) return false;
                var tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
                return tag == 0x9E2A83C1u || tag == 0xC1832A9Eu;
            }
            if (entry.Extension.Equals("uexp", StringComparison.OrdinalIgnoreCase))
            {
                if (data.Length < 4) return false;
                var tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 4));
                return tag == 0x9E2A83C1u || tag == 0xC1832A9Eu;
            }
            if (IsKnownTextProbeExtension(entry.Extension))
            {
                try
                {
                    var text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(data);
                    foreach (var ch in text)
                    {
                        if (ch < 0x20 && ch != '\r' && ch != '\n' && ch != '\t')
                            return false;
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            if (entry.Extension.Equals("locres", StringComparison.OrdinalIgnoreCase))
            {
                if (data.Length >= 17 && ReadGuidLittleEndian(data) == CUE4Parse.UE4.Localization.FTextLocalizationResource.LocResMagic)
                {
                    var version = (CUE4Parse.UE4.Objects.Core.i18N.ELocResVersion) data[16];
                    return version <= CUE4Parse.UE4.Objects.Core.i18N.ELocResVersion.Latest ||
                        reader.Game is GAME_StellarBlade or GAME_HonorofKingsWorld;
                }
                return IsValidLegacyLocRes(data);
            }
            if (entry.Extension.Equals("locmeta", StringComparison.OrdinalIgnoreCase))
            {
                if (data.Length >= 17 && ReadGuidLittleEndian(data) == CUE4Parse.UE4.Localization.FTextLocalizationMetaDataResource.LocMetaMagic)
                {
                    var version = (CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion) data[16];
                    return version <= CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion.Latest &&
                        IsValidLocMetaBody(data, 17, version, requireNonEmpty: false);
                }
                return IsValidLocMetaBody(data, 0, CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion.Initial, requireNonEmpty: true);
            }
            return true;
        }

        private static ContentKeyVerification VerifyMountedContentKey(IAesVfsReader reader, FAesKey candidateKey)
        {
            const long maxProbeBytes = 4L * 1024L * 1024L;
            var probes = reader.Files.Values
                .OfType<VfsEntry>()
                .Where(e => e.IsEncrypted && e.Size > 0 && e.Size <= maxProbeBytes)
                .Select(e => (Entry: e, Priority: ClassifyProbeEntryPriority(e)))
                .Where(x => x.Priority >= 0)
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.Entry.Size)
                .Take(3)
                .ToArray();

            if (probes.Length == 0)
                return ContentKeyVerification.Unverifiable;

            var prevKey = reader.AesKey;
            try
            {
                reader.AesKey = candidateKey;
                foreach (var (entry, _) in probes)
                {
                    var bytes = entry.Read();
                    if (!ValidateDecryptedProbePayload(reader, entry, bytes))
                        return ContentKeyVerification.Invalid;
                }
                return ContentKeyVerification.Verified;
            }
            catch
            {
                return ContentKeyVerification.Invalid;
            }
            finally
            {
                reader.AesKey = prevKey;
            }
        }

        private bool TryBindMountedContentKey(IAesVfsReader reader, FAesKey candidateKey)
        {
            if (reader.AesKey is { } currentKey)
            {
                if (currentKey.Key.AsSpan().SequenceEqual(candidateKey.Key))
                    return false;
                var currentStatus = VerifyMountedContentKey(reader, currentKey);
                if (currentStatus == ContentKeyVerification.Verified)
                {
                    // Keep an already-verified content key on a mounted reader so another same-GUID archive's key cannot clobber it.
                    _unverifiedContentKeyReaders.TryRemove(reader, out _);
                    return false;
                }

                var candidateStatus = VerifyMountedContentKey(reader, candidateKey);
                if (candidateStatus == ContentKeyVerification.Verified)
                {
                    reader.AesKey = candidateKey;
                    _unverifiedContentKeyReaders.TryRemove(reader, out _);
                    return true;
                }
                if (candidateStatus == ContentKeyVerification.Unverifiable && currentStatus == ContentKeyVerification.Unverifiable)
                {
                    // Allow correcting an unverified content key when no verifiable probe exists.
                    reader.AesKey = candidateKey;
                    _unverifiedContentKeyReaders[reader] = 0;
                    return true;
                }
                return false;
            }

            var status = VerifyMountedContentKey(reader, candidateKey);
            if (status == ContentKeyVerification.Verified)
            {
                reader.AesKey = candidateKey;
                _unverifiedContentKeyReaders.TryRemove(reader, out _);
                return true;
            }
            if (status == ContentKeyVerification.Unverifiable)
            {
                reader.AesKey = candidateKey;
                _unverifiedContentKeyReaders[reader] = 0;
                return true;
            }
            return false;
        }

        private void RefreshRequiredKeys()
        {
            var needed = new HashSet<FGuid>();
            foreach (var unloaded in _unloadedVfs.Keys)
            {
                var needsIndexKey = unloaded.IsEncrypted && !UsesSelfContainedEncryption(unloaded, isIndex: true);
                var needsContentKey = !unloaded.IsEncrypted && NeedsExternalContentAesKey(unloaded);
                if (!needsIndexKey && !needsContentKey)
                    continue;
                if (!unloaded.HasDirectoryIndex && GlobalData != null && IsGlobalIoStoreReader(unloaded))
                    continue;
                needed.Add(unloaded.EncryptionKeyGuid);
            }

            foreach (var mounted in _mountedVfs.Keys)
            {
                if (NeedsExternalContentAesKey(mounted))
                    needed.Add(mounted.EncryptionKeyGuid);
            }

            foreach (var existing in _requiredKeys.Keys.ToArray())
            {
                if (!needed.Contains(existing))
                    _requiredKeys.TryRemove(existing, out _);
            }

            foreach (var guid in needed)
            {
                _requiredKeys[guid] = null;
            }
        }

        public int Mount()
        {
            var countNewMounts = 0;
            var readers = _unloadedVfs.Keys.ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader =>
                (!reader.IsEncrypted || UsesSelfContainedEncryption(reader, isIndex: true)) && reader.HasDirectoryIndex)));

            foreach (var globalReader in readers.Where(IsGlobalIoStoreReader))
                VerifyGlobalData(globalReader);

            foreach (var reader in readers)
            {
                TryMountReader(reader, ref countNewMounts);
            }

            RefreshRequiredKeys();
            return countNewMounts;
        }

        public async Task<int> MountAsync()
        {
            var countNewMounts = 0;
            var tasks = new LinkedList<Task>();
            var readers = _unloadedVfs.Keys.ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader =>
                (!reader.IsEncrypted || UsesSelfContainedEncryption(reader, isIndex: true)) && reader.HasDirectoryIndex)));

            foreach (var globalReader in readers.Where(IsGlobalIoStoreReader))
                VerifyGlobalData(globalReader);

            try
            {
                foreach (var reader in readers)
                {
                    tasks.AddLast(Task.Run(() => TryMountReader(reader, ref countNewMounts)));
                }
            }
            finally
            {
                if (tasks.Count > 0)
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                RefreshRequiredKeys();
            }

            return countNewMounts;
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'private enum ContentKeyVerification' $mountMethodsAnchor $mountMethodsReplacement

$submitKeysAnchor = @'
            var readers = _unloadedVfs.Keys.Where(reader => submittedKeyGuids.Contains(reader.EncryptionKeyGuid)).ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader => reader.HasDirectoryIndex)));

            foreach (var (guid, key) in submittedKeys)
            {
                foreach (var reader in readers.Where(it => it.EncryptionKeyGuid == guid))
                {
                    if (reader.Game == GAME_FragPunk && reader.Name.Contains("global")) reader.AesKey = key;
                    VerifyGlobalData(reader);

                    if (!reader.HasDirectoryIndex)
                        continue;

                    tasks.AddLast(Task.Run(() =>
                    {
                        try
                        {
                            reader.MountTo(Files, PathComparer, key, VfsMounted);
                            _unloadedVfs.TryRemove(reader, out _);
                            _mountedVfs[reader] = null;
                            Interlocked.Increment(ref countNewMounts);
                            return reader;
                        }
                        catch (InvalidAesKeyException)
                        {
                            // Ignore this
                        }
                        catch (Exception e)
                        {
                            Log.Warning(e, "Uncaught exception while loading pak file {FileName}", reader.Path.SubstringAfterLast('/'));
                        }

                        return null;
                    }));
                }
            }

            var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var it in completed)
            {
                var key = it?.AesKey;
                if (it == null || key == null) continue;
                _requiredKeys.TryRemove(it.EncryptionKeyGuid, out _);
                _keys.TryAdd(it.EncryptionKeyGuid, key);
            }

            return countNewMounts;
'@.Replace("`r`n", "`n")
$submitKeysReplacement = @'
            var readers = _unloadedVfs.Keys
                .Where(reader => submittedKeyGuids.Contains(reader.EncryptionKeyGuid))
                .ToArray();
            Files.PreallocatePackageIndex(EstimatePackageIndexCapacity(readers.Where(reader => reader.HasDirectoryIndex)));

            // MCP key-binding integration: bind verified keys to mounted plaintext-index archives without clobbering working same-GUID keys.
            foreach (var (guid, key) in submittedKeys)
            {
                foreach (var mountedReader in _mountedVfs.Keys.Where(it =>
                    !UsesSelfContainedEncryption(it, isIndex: false) &&
                    it.EncryptedFileCount > 0 &&
                    it.EncryptionKeyGuid == guid &&
                    (it.AesKey == null || !it.IsEncrypted)))
                {
                    if (TryBindMountedContentKey(mountedReader, key))
                        _keys[guid] = key;
                }
            }

            // Phase 1: Initialize global IoStore containers synchronously across all submitted GUIDs before launching any parallel mounts.
            foreach (var (guid, key) in submittedKeys)
            {
                foreach (var globalReader in readers.Where(it => it.EncryptionKeyGuid == guid && IsGlobalIoStoreReader(it)))
                {
                    var hadGlobal = GlobalData != null;
                    var prevKey = globalReader.AesKey;
                    try
                    {
                        if (globalReader.IsEncrypted || globalReader.Game == GAME_FragPunk)
                            globalReader.AesKey = key;
                        VerifyGlobalData(globalReader);
                        if (!hadGlobal && GlobalData != null)
                            _keys[guid] = key;
                        else if (!hadGlobal && GlobalData == null)
                            globalReader.AesKey = prevKey;
                    }
                    catch (Exception e)
                    {
                        globalReader.AesKey = prevKey;
                        Log.Warning(e, "Uncaught exception while initializing global IoStore container {FileName}", globalReader.Path.SubstringAfterLast('/'));
                    }
                }
            }

            // Phase 2: Mount directory-indexed archives concurrently and always await started tasks and recompute RequiredKeys.
            try
            {
                foreach (var (guid, key) in submittedKeys)
                {
                    foreach (var reader in readers.Where(it => it.EncryptionKeyGuid == guid && it.HasDirectoryIndex))
                    {
                        tasks.AddLast(Task.Run(() =>
                        {
                            try
                            {
                                if (!reader.IsEncrypted && !UsesSelfContainedEncryption(reader, isIndex: false))
                                {
                                    // Plaintext-index reader previously unmounted (e.g. by PostMount): verify content key before exposing files.
                                    if (reader.Files.Count == 0)
                                        reader.Mount(PathComparer);
                                    if (reader.EncryptedFileCount > 0)
                                    {
                                        var status = VerifyMountedContentKey(reader, key);
                                        if (status == ContentKeyVerification.Invalid)
                                        {
                                            if (reader is AbstractAesVfsReader aesReader)
                                                aesReader.AesKey = null;
                                            _unverifiedContentKeyReaders.TryRemove(reader, out _);
                                            return null;
                                        }
                                        if (status == ContentKeyVerification.Unverifiable)
                                            _unverifiedContentKeyReaders[reader] = 0;
                                        else
                                            _unverifiedContentKeyReaders.TryRemove(reader, out _);
                                    }
                                }
                                reader.MountTo(Files, PathComparer, key, VfsMounted);
                                _unloadedVfs.TryRemove(reader, out _);
                                _mountedVfs[reader] = null;
                                Interlocked.Increment(ref countNewMounts);
                                return reader;
                            }
                            catch (InvalidAesKeyException)
                            {
                                if (reader is AbstractAesVfsReader aesReader)
                                    aesReader.AesKey = null;
                                _unverifiedContentKeyReaders.TryRemove(reader, out _);
                            }
                            catch (Exception e)
                            {
                                if (reader is AbstractAesVfsReader aesReader)
                                    aesReader.AesKey = null;
                                _unverifiedContentKeyReaders.TryRemove(reader, out _);
                                Log.Warning(e, "Uncaught exception while loading pak file {FileName}", reader.Path.SubstringAfterLast('/'));
                            }

                            return null;
                        }));
                    }
                }
            }
            finally
            {
                if (tasks.Count > 0)
                {
                    var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
                    foreach (var it in completed)
                    {
                        var key = it?.AesKey;
                        if (it == null || key == null) continue;
                        _keys[it.EncryptionKeyGuid] = key;
                    }
                }
                RefreshRequiredKeys();
            }

            return countNewMounts;
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'Phase 1: Initialize global IoStore containers synchronously' $submitKeysAnchor $submitKeysReplacement

$postMountAnchor = @'
        public void PostMount()
        {
            var workingAes = LoadIniConfigs();
            if (workingAes || DefaultGame.EncryptionKeyGuid is null) return;

            var vfsToVerify = _mountedVfs.Keys
                .Where(it => it is { IsEncrypted: false, EncryptedFileCount: > 0 })
                .GroupBy(it => it.EncryptionKeyGuid);

            foreach (var group in vfsToVerify)
            {
                if (group.Key != DefaultGame.EncryptionKeyGuid) continue;
                foreach (var reader in group)
                {
                    _mountedVfs.TryRemove(reader, out _);
                    _unloadedVfs[reader] = null;
                    VfsUnmounted?.Invoke(reader, _unloadedVfs.Count);
                }
                _keys.TryRemove(group.Key, out _);
                _requiredKeys[group.Key] = null;
            }
        }

        private void VerifyGlobalData(IAesVfsReader reader)
        {
            if (GlobalData != null || reader is not IoStoreReader ioStoreReader) return;

            if (ioStoreReader.Name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase) ||
                ioStoreReader.Name.Equals("global_console_win.utoc", StringComparison.OrdinalIgnoreCase))
            {
                GlobalData = new IoGlobalData(ioStoreReader);
            }
        }

        public void UnloadAllVfs()
        {
            Files.Clear();
            foreach (var reader in _mountedVfs.Keys)
            {
                _keys.TryRemove(reader.EncryptionKeyGuid, out _);
                _requiredKeys[reader.EncryptionKeyGuid] = null;
                _mountedVfs.TryRemove(reader, out _);
                _unloadedVfs[reader] = null;
                VfsUnmounted?.Invoke(reader, _unloadedVfs.Count);
            }
        }
'@.Replace("`r`n", "`n")
$postMountReplacement = @'
        public void PostMount()
        {
            var defaultGameReader = TryGetGameFile("/Game/Config/DefaultGame.ini", out var defaultGameFile) &&
                defaultGameFile is VfsEntry { Vfs: IAesVfsReader dgVfs }
                ? dgVfs
                : null;
            // Clear any stale EncryptionKeyGuid from a previously unmounted DefaultGame.ini before reloading INI configs.
            DefaultGame.EncryptionKeyGuid = null;
            var workingAes = LoadIniConfigs();
            if (workingAes || DefaultGame.EncryptionKeyGuid is null) return;

            var vfsToVerify = _mountedVfs.Keys
                .Where(it => it is { IsEncrypted: false, EncryptedFileCount: > 0 })
                .GroupBy(it => it.EncryptionKeyGuid);

            var unmountedAny = false;
            foreach (var group in vfsToVerify)
            {
                if (group.Key != DefaultGame.EncryptionKeyGuid) continue;
                var keptVerifiedKey = false;
                FAesKey? survivingKey = null;
                foreach (var reader in group)
                {
                    // Preserve sibling same-GUID archives whose content key was already independently verified against their own encrypted entries.
                    if (!ReferenceEquals(reader, defaultGameReader) &&
                        reader.AesKey is { } boundKey &&
                        !_unverifiedContentKeyReaders.ContainsKey(reader) &&
                        VerifyMountedContentKey(reader, boundKey) == ContentKeyVerification.Verified)
                    {
                        keptVerifiedKey = true;
                        survivingKey = boundKey;
                        continue;
                    }

                    _mountedVfs.TryRemove(reader, out _);
                    _unverifiedContentKeyReaders.TryRemove(reader, out _);
                    if (reader is AbstractAesVfsReader aesReader)
                        aesReader.AesKey = null;
                    _unloadedVfs[reader] = null;
                    unmountedAny = true;
                    VfsUnmounted?.Invoke(reader, _unloadedVfs.Count);
                }
                if (keptVerifiedKey && survivingKey is not null)
                    _keys[group.Key] = survivingKey;
                else
                    _keys.TryRemove(group.Key, out _);
            }

            if (unmountedAny)
            {
                // MCP local-enhancements consistency integration: rebuild Files after PostMount while preserving non-VFS and loose overlay layer priorities.
                Files.RebuildForMountedVfs(_mountedVfs.Keys);
            }

            RefreshRequiredKeys();
        }

        private void VerifyGlobalData(IAesVfsReader reader)
        {
            if (GlobalData != null || reader is not IoStoreReader ioStoreReader) return;

            if (ioStoreReader.Name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase) ||
                ioStoreReader.Name.Equals("global_console_win.utoc", StringComparison.OrdinalIgnoreCase))
            {
                if (ioStoreReader.IsEncrypted && ioStoreReader.AesKey == null && !UsesSelfContainedEncryption(ioStoreReader, isIndex: true))
                    return;
                try
                {
                    GlobalData = new IoGlobalData(ioStoreReader);
                }
                catch (InvalidAesKeyException)
                {
                    // Wait for a matching key via SubmitKeysAsync.
                }
            }
        }

        public void UnloadAllVfs()
        {
            Files.Clear();
            foreach (var reader in _mountedVfs.Keys)
            {
                _keys.TryRemove(reader.EncryptionKeyGuid, out _);
                _unverifiedContentKeyReaders.TryRemove(reader, out _);
                if (reader is AbstractAesVfsReader aesReader)
                    aesReader.AesKey = null;
                _mountedVfs.TryRemove(reader, out _);
                _unloadedVfs[reader] = null;
                VfsUnmounted?.Invoke(reader, _unloadedVfs.Count);
            }
            RefreshRequiredKeys();
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'MCP local-enhancements consistency integration: rebuild Files after PostMount' $postMountAnchor $postMountReplacement

# --- Local-Enhancements Integrations (Overlays, Atomic PackageId Ordering, Deterministic Localization, Explicit/Resettable ProjectName, Full INI Reset & Optional Realm Imports) ---

# 8. Explicit/resettable ProjectName, resettable GameDisplayName, and full ResetAndReloadIniConfigs on AbstractFileProvider.
$abstractProviderPath = 'CUE4Parse/FileProvider/AbstractFileProvider.cs'
$gameDisplayAnchor = @'
        public string? GameDisplayName
        {
            get
            {
                if (string.IsNullOrEmpty(field))
                {
                    var inst = new List<InstructionToken>();
                    // account for android projects that may not set the display title
                    DefaultEngine.FindPropertyInstructions("/Script/AndroidRuntimeSettings.AndroidRuntimeSettings", "ApplicationDisplayName", inst);
                    if (inst.Count > 0 && !string.IsNullOrWhiteSpace(inst[0].Value))
                    {
                        field = inst[0].Value;
                    }

                    if (string.IsNullOrEmpty(field))
                    {
                        DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectDisplayedTitle", inst);
                        if (inst.Count > 0)
                        {
                            var projectMatch = Regex.Match(inst[0].Value, "^(?:NSLOCTEXT\\(\".*\", \".*\", \"(?'target'.*)\"\\)|(?:INVTEXT\\(\"(?'target'.*)\"\\))|(?'target'.*))$", RegexOptions.Singleline);
                            if (projectMatch.Groups.TryGetValue("target", out var g))
                            {
                                if (g.Value.StartsWith("LOCTABLE(\"/Game/"))
                                {
                                    var stringTablePath = g.Value.SubstringAfter("LOCTABLE(\"").SubstringBeforeLast("\",");

                                    if (UStringTable.TryGet(this, stringTablePath, out var stringTable))
                                    {
                                        var keyName = g.Value.SubstringAfterLast(", \"").SubstringBeforeLast("\")"); // LOCTABLE("/Game/Narrative/LocalisedStrings/UI_Strings.UI_Strings", "23138_ui_pc_game_name_titlebar")
                                        var stringTableEntry = stringTable.StringTable.KeysToEntries;
                                        if (stringTableEntry.TryGetValue(keyName, out var value))
                                        {
                                            field = value;
                                        }
                                    }
                                }
                                else if (!string.IsNullOrWhiteSpace(g.Value) && g.Value != "{GameName}")
                                {
                                    field = g.Value;
                                }
                                else
                                {
                                    inst.Clear();
                                    DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectName", inst);
                                    if (inst.Count > 0) field = inst[0].Value;
                                }
                            }
                        }
                        else
                        {
                            DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectName", inst);
                            if (inst.Count > 0) field = inst[0].Value;
                        }
                    }
                }

                if (Versions.Game is GAME_Back4Blood)
                    field = "Back 4 Blood"; // They left is as LDTEXT("TEXT_UI_GameTitle")

                return field;
            }
        }

        public string ProjectName
        {
            get
            {
                if (string.IsNullOrEmpty(field))
                {
                    if (Files.Keys.FirstOrDefault(it => it.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)) is not { } t)
                    {
                        t = Files.Keys.FirstOrDefault(
                            it => !it.StartsWith('/') && it.Contains('/') &&
                                  !it.SubstringBefore('/').EndsWith("Engine", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
                    }

                    field = t.SubstringBefore('/');
                    if (PathComparer.Equals(field, "MidnightSuns"))
                        field = "CodaGame";
                }
                return field;
            }
        }
'@.Replace("`r`n", "`n")
$gameDisplayReplacement = @'
        private string? _gameDisplayName;
        public string? GameDisplayName
        {
            get
            {
                if (string.IsNullOrEmpty(_gameDisplayName))
                {
                    var inst = new List<InstructionToken>();
                    // account for android projects that may not set the display title
                    DefaultEngine.FindPropertyInstructions("/Script/AndroidRuntimeSettings.AndroidRuntimeSettings", "ApplicationDisplayName", inst);
                    if (inst.Count > 0 && !string.IsNullOrWhiteSpace(inst[0].Value))
                    {
                        _gameDisplayName = inst[0].Value;
                    }

                    if (string.IsNullOrEmpty(_gameDisplayName))
                    {
                        DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectDisplayedTitle", inst);
                        if (inst.Count > 0)
                        {
                            var projectMatch = Regex.Match(inst[0].Value, "^(?:NSLOCTEXT\\(\".*\", \".*\", \"(?'target'.*)\"\\)|(?:INVTEXT\\(\"(?'target'.*)\"\\))|(?'target'.*))$", RegexOptions.Singleline);
                            if (projectMatch.Groups.TryGetValue("target", out var g))
                            {
                                if (g.Value.StartsWith("LOCTABLE(\"/Game/"))
                                {
                                    var stringTablePath = g.Value.SubstringAfter("LOCTABLE(\"").SubstringBeforeLast("\",");

                                    if (UStringTable.TryGet(this, stringTablePath, out var stringTable))
                                    {
                                        var keyName = g.Value.SubstringAfterLast(", \"").SubstringBeforeLast("\")"); // LOCTABLE("/Game/Narrative/LocalisedStrings/UI_Strings.UI_Strings", "23138_ui_pc_game_name_titlebar")
                                        var stringTableEntry = stringTable.StringTable.KeysToEntries;
                                        if (stringTableEntry.TryGetValue(keyName, out var value))
                                        {
                                            _gameDisplayName = value;
                                        }
                                    }
                                }
                                else if (!string.IsNullOrWhiteSpace(g.Value) && g.Value != "{GameName}")
                                {
                                    _gameDisplayName = g.Value;
                                }
                                else
                                {
                                    inst.Clear();
                                    DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectName", inst);
                                    if (inst.Count > 0) _gameDisplayName = inst[0].Value;
                                }
                            }
                        }
                        else
                        {
                            DefaultGame.FindPropertyInstructions("/Script/EngineSettings.GeneralProjectSettings", "ProjectName", inst);
                            if (inst.Count > 0) _gameDisplayName = inst[0].Value;
                        }
                    }
                }

                if (Versions.Game is GAME_Back4Blood)
                    _gameDisplayName = "Back 4 Blood"; // They left is as LDTEXT("TEXT_UI_GameTitle")

                return _gameDisplayName;
            }
        }

        private static readonly string[] _iniControlledVersionKeys =
        [
            "StripAdditiveRefPose",
            "StaticMesh.KeepMobileMinLODSettingOnDesktop",
            "SkeletalMesh.KeepMobileMinLODSettingOnDesktop"
        ];

        public string? ExplicitProjectName { get; set; }
        private string? _projectName;
        public void ResetProjectName() => _projectName = null;

        public bool ResetAndReloadIniConfigs(IReadOnlyDictionary<string, bool>? initialIniVersionDefaults = null)
        {
            DefaultGame.Sections.Clear();
            DefaultGame.EncryptionKeyGuid = null;
            DefaultEngine.Sections.Clear();
            DefaultEngine.EncryptionKeyGuid = null;
            DefaultLightUnit = ELightUnits.Unitless;
            _gameDisplayName = null;
            Internationalization.Reset();
            foreach (var key in _iniControlledVersionKeys)
            {
                Versions[key] = initialIniVersionDefaults != null && initialIniVersionDefaults.TryGetValue(key, out var val)
                    ? val
                    : false;
            }
            return LoadIniConfigs();
        }

        public string ProjectName
        {
            get
            {
                if (!string.IsNullOrEmpty(ExplicitProjectName))
                    return ExplicitProjectName;
                if (string.IsNullOrEmpty(_projectName))
                {
                    if (Files.Keys.FirstOrDefault(it => it.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)) is not { } t)
                    {
                        t = Files.Keys.FirstOrDefault(
                            it => !it.StartsWith('/') && it.Contains('/') &&
                                  !it.SubstringBefore('/').EndsWith("Engine", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
                    }

                    _projectName = t.SubstringBefore('/');
                    if (PathComparer.Equals(_projectName, "MidnightSuns"))
                        _projectName = "CodaGame";
                }
                return _projectName;
            }
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $abstractProviderPath 'public bool ResetAndReloadIniConfigs(' $gameDisplayAnchor $gameDisplayReplacement

# 9. CustomReadOrder and MountSequence on AbstractVfsReader + unconditional enforcement in MountTo (covers UE6 badMountPoint early return).
$vfsReaderPath = 'CUE4Parse/UE4/VirtualFileSystem/AbstractVfsReader.cs'
Add-StagedIntegration $vfsReaderPath 'public long MountSequence { get; set; }' '        public long ReadOrder { get; private set; }' "        public long ReadOrder { get; private set; }`n        public long? CustomReadOrder { get; set; }`n        public long MountSequence { get; set; }"
Add-StagedIntegration $vfsReaderPath 'if (CustomReadOrder.HasValue) ReadOrder = CustomReadOrder.Value;' '            VerifyReadOrder();' "            VerifyReadOrder();`n            if (CustomReadOrder.HasValue) ReadOrder = CustomReadOrder.Value;"

$vfsMountToPath = 'CUE4Parse/UE4/VirtualFileSystem/AesVfsReaderForProvider.cs'
$mountToAnchor = @'
    public void MountTo(FileProviderDictionary files, StringComparer pathComparer, EventHandler<int>? vfsMounted = null)
    {
        Mount(pathComparer);

        var ioStoreReader = this as IoStoreReader;
        files.AddFiles(Files, ReadOrder, ioStoreReader?.PackageIdIndex, ioStoreReader?.OptionalSegmentPackageIdIndex);
        vfsMounted?.Invoke(this, files.Count);
    }
'@.Replace("`r`n", "`n")
$mountToReplacement = @'
    public void MountTo(FileProviderDictionary files, StringComparer pathComparer, EventHandler<int>? vfsMounted = null)
    {
        Mount(pathComparer);
        if (CustomReadOrder.HasValue)
            ReadOrder = CustomReadOrder.Value;

        var ioStoreReader = this as IoStoreReader;
        MountSequence = files.AddFilesWithSequence(Files, ReadOrder, ioStoreReader?.PackageIdIndex, ioStoreReader?.OptionalSegmentPackageIdIndex, this as IAesVfsReader);
        vfsMounted?.Invoke(this, files.Count);
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsMountToPath 'MountSequence = files.AddFilesWithSequence' $mountToAnchor $mountToReplacement

# 10. Unified deterministic (Order, Seq) priority across path lookups, ById, OptionalById, and layer-preserving RebuildForMountedVfs.
$dictPath = 'CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs'
$dictFieldsAnchor = @'
        private readonly ConcurrentBag<KeyValuePair<long, IReadOnlyDictionary<string, GameFile>>> _indicesBag = [];

        private ConcurrentDictionary<FPackageId, GameFile>? _byId;
        private ConcurrentDictionary<FPackageId, GameFile>? _optionalById;
        private int _count;
        public IReadOnlyDictionary<FPackageId, GameFile> ById => GetPackageIndex();
        public IReadOnlyDictionary<FPackageId, GameFile> OptionalById => GetOptionalSegmentPackageIndex();
'@.Replace("`r`n", "`n")
$dictFieldsReplacement = @'
        private readonly ConcurrentBag<(long Order, long Seq, IAesVfsReader? Reader, IReadOnlyDictionary<string, GameFile> Files)> _indicesBag = [];
        private long _nextSequence;

        private ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>? _byId;
        private ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>? _optionalById;
        private int _count;
        public IReadOnlyDictionary<FPackageId, GameFile> ById => new OrderedPackageIdDictionaryView(GetPackageIndex());
        public IReadOnlyDictionary<FPackageId, GameFile> OptionalById => new OrderedPackageIdDictionaryView(GetOptionalSegmentPackageIndex());

        private static void UpsertPackageById(
            ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)> index,
            FPackageId packageId, long readOrder, long seq, GameFile file)
        {
            index.AddOrUpdate(
                packageId,
                static (_, incoming) => incoming,
                static (_, existing, incoming) =>
                    incoming.Order > existing.Order || (incoming.Order == existing.Order && incoming.Seq >= existing.Seq)
                        ? incoming
                        : existing,
                (Order: readOrder, Seq: seq, File: file));
        }

        private sealed class OrderedPackageIdDictionaryView(ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)> inner)
            : IReadOnlyDictionary<FPackageId, GameFile>
        {
            public GameFile this[FPackageId key] => inner[key].File;
            public IEnumerable<FPackageId> Keys => inner.Keys;
            public IEnumerable<GameFile> Values => inner.Values.Select(v => v.File);
            public int Count => inner.Count;
            public bool ContainsKey(FPackageId key) => inner.ContainsKey(key);
            public bool TryGetValue(FPackageId key, [MaybeNullWhen(false)] out GameFile value)
            {
                if (inner.TryGetValue(key, out var pair))
                {
                    value = pair.File;
                    return true;
                }
                value = null;
                return false;
            }
            public IEnumerator<KeyValuePair<FPackageId, GameFile>> GetEnumerator()
            {
                foreach (var kvp in inner)
                    yield return new KeyValuePair<FPackageId, GameFile>(kvp.Key, kvp.Value.File);
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $dictPath 'OrderedPackageIdDictionaryView' $dictFieldsAnchor $dictFieldsReplacement

$dictIndexHelpersAnchor = @'
        internal void PreallocatePackageIndex(int capacity)
        {
            if (capacity <= 0 || Volatile.Read(ref _byId) is not null)
                return;

            var packageIndex = new ConcurrentDictionary<FPackageId, GameFile>(Environment.ProcessorCount, capacity);
            Interlocked.CompareExchange(ref _byId, packageIndex, null);
        }

        private ConcurrentDictionary<FPackageId, GameFile> GetPackageIndex()
        {
            var packageIndex = Volatile.Read(ref _byId);
            if (packageIndex is not null)
                return packageIndex;

            var newPackageIndex = new ConcurrentDictionary<FPackageId, GameFile>();
            return Interlocked.CompareExchange(ref _byId, newPackageIndex, null) ?? newPackageIndex;
        }

        private ConcurrentDictionary<FPackageId, GameFile> GetOptionalSegmentPackageIndex()
        {
            var packageIndex = Volatile.Read(ref _optionalById);
            if (packageIndex is not null)
                return packageIndex;

            var newPackageIndex = new ConcurrentDictionary<FPackageId, GameFile>();
            return Interlocked.CompareExchange(ref _optionalById, newPackageIndex, null) ?? newPackageIndex;
        }

        /// <summary>
        /// Tries to find the optional segment package ("Foo.o.uasset") cooked for the package
        /// with the given id. Unreal Engine loads and merges it together with the package.
        /// </summary>
        public bool TryGetOptionalSegmentPackage(FPackageId packageId, [MaybeNullWhen(false)] out GameFile file)
        {
            var packageIndex = Volatile.Read(ref _optionalById);
            if (packageIndex is not null && packageIndex.TryGetValue(packageId, out file))
                return true;

            file = null;
            return false;
        }
'@.Replace("`r`n", "`n")
$dictIndexHelpersReplacement = @'
        internal void PreallocatePackageIndex(int capacity)
        {
            if (capacity <= 0 || Volatile.Read(ref _byId) is not null)
                return;

            var packageIndex = new ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>(Environment.ProcessorCount, capacity);
            Interlocked.CompareExchange(ref _byId, packageIndex, null);
        }

        private ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)> GetPackageIndex()
        {
            var packageIndex = Volatile.Read(ref _byId);
            if (packageIndex is not null)
                return packageIndex;

            var newPackageIndex = new ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>();
            return Interlocked.CompareExchange(ref _byId, newPackageIndex, null) ?? newPackageIndex;
        }

        private ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)> GetOptionalSegmentPackageIndex()
        {
            var packageIndex = Volatile.Read(ref _optionalById);
            if (packageIndex is not null)
                return packageIndex;

            var newPackageIndex = new ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>();
            return Interlocked.CompareExchange(ref _optionalById, newPackageIndex, null) ?? newPackageIndex;
        }

        /// <summary>
        /// Tries to find the optional segment package ("Foo.o.uasset") cooked for the package
        /// with the given id. Unreal Engine loads and merges it together with the package.
        /// </summary>
        public bool TryGetOptionalSegmentPackage(FPackageId packageId, [MaybeNullWhen(false)] out GameFile file)
        {
            var packageIndex = Volatile.Read(ref _optionalById);
            if (packageIndex is not null && packageIndex.TryGetValue(packageId, out var pair))
            {
                file = pair.File;
                return true;
            }

            file = null;
            return false;
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $dictPath 'private ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)> GetPackageIndex()' $dictIndexHelpersAnchor $dictIndexHelpersReplacement

$dictAddFilesAnchor = @'
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddFiles(IReadOnlyDictionary<string, GameFile> newFiles, long readOrder = 0,
            IReadOnlyDictionary<FPackageId, GameFile>? packageFiles = null,
            IReadOnlyDictionary<FPackageId, GameFile>? optionalSegmentPackageFiles = null)
        {
            if (packageFiles is null)
            {
                ConcurrentDictionary<FPackageId, GameFile>? packageIndex = null;
                foreach (var file in newFiles.Values)
                {
                    // packages, their optional variant and their respective payloads share the same id
                    // only load the normal package in this dict for later use by IoPackage.ImportedPackages
                    if (file is FIoStoreEntry { IsPackageData: true, IsOptionalPackage: false } ioEntry)
                    {
                        (packageIndex ??= GetPackageIndex())[ioEntry.ChunkId.AsPackageId()] = file;
                    }
                }
            }
            else
            {
                var packageIndex = GetPackageIndex();
                foreach (var (packageId, file) in packageFiles)
                    packageIndex[packageId] = file;
            }

            _indicesBag.Add(new KeyValuePair<long, IReadOnlyDictionary<string, GameFile>>(readOrder, newFiles));
            Interlocked.Add(ref _count, CountVisible(newFiles));

            if (optionalSegmentPackageFiles is { Count: > 0 })
            {
                var optionalSegmentIndex = GetOptionalSegmentPackageIndex();
                foreach (var (packageId, file) in optionalSegmentPackageFiles)
                    optionalSegmentIndex[packageId] = file;
            }
        }
'@.Replace("`r`n", "`n")
$dictAddFilesReplacement = @'
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddFiles(IReadOnlyDictionary<string, GameFile> newFiles, long readOrder = 0,
            IReadOnlyDictionary<FPackageId, GameFile>? packageFiles = null,
            IReadOnlyDictionary<FPackageId, GameFile>? optionalSegmentPackageFiles = null) =>
            AddFilesWithSequence(newFiles, readOrder, packageFiles, optionalSegmentPackageFiles);

        public long AddFilesWithSequence(IReadOnlyDictionary<string, GameFile> newFiles, long readOrder = 0,
            IReadOnlyDictionary<FPackageId, GameFile>? packageFiles = null,
            IReadOnlyDictionary<FPackageId, GameFile>? optionalSegmentPackageFiles = null,
            IAesVfsReader? sourceReader = null)
        {
            var seq = Interlocked.Increment(ref _nextSequence);
            if (packageFiles is null)
            {
                ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>? packageIndex = null;
                foreach (var file in newFiles.Values)
                {
                    // packages, their optional variant and their respective payloads share the same id
                    // only load the normal package in this dict for later use by IoPackage.ImportedPackages
                    if (file is FIoStoreEntry { IsPackageData: true, IsOptionalPackage: false } ioEntry)
                    {
                        UpsertPackageById(packageIndex ??= GetPackageIndex(), ioEntry.ChunkId.AsPackageId(), readOrder, seq, file);
                    }
                }
            }
            else
            {
                var packageIndex = GetPackageIndex();
                foreach (var (packageId, file) in packageFiles)
                    UpsertPackageById(packageIndex, packageId, readOrder, seq, file);
            }

            _indicesBag.Add((readOrder, seq, sourceReader, newFiles));
            Interlocked.Add(ref _count, CountVisible(newFiles));

            if (optionalSegmentPackageFiles is { Count: > 0 })
            {
                var optionalSegmentIndex = GetOptionalSegmentPackageIndex();
                foreach (var (packageId, file) in optionalSegmentPackageFiles)
                    UpsertPackageById(optionalSegmentIndex, packageId, readOrder, seq, file);
            }
            return seq;
        }

        public void RebuildForMountedVfs(ICollection<IAesVfsReader> mountedReaders)
        {
            var mountedSet = mountedReaders as HashSet<IAesVfsReader> ?? [.. mountedReaders];
            var existing = _indicesBag.ToArray();
            var retained = new List<(long Order, long Seq, IAesVfsReader? Reader, IReadOnlyDictionary<string, GameFile> Files)>(existing.Length);
            var retainedReaders = new HashSet<IAesVfsReader>();

            foreach (var entry in existing)
            {
                if (entry.Reader is not null)
                {
                    if (mountedSet.Contains(entry.Reader))
                    {
                        retained.Add(entry);
                        retainedReaders.Add(entry.Reader);
                    }
                }
                else if (entry.Files.Values.FirstOrDefault() is not VfsEntry)
                {
                    retained.Add(entry);
                }
            }

            foreach (var reader in mountedSet
                .Where(r => !retainedReaders.Contains(r))
                .OrderBy(r => r.ReadOrder)
                .ThenBy(r => (r as AbstractVfsReader)?.MountSequence ?? 0L))
            {
                var seq = (reader as AbstractVfsReader)?.MountSequence ?? 0L;
                if (seq <= 0)
                {
                    seq = Interlocked.Increment(ref _nextSequence);
                    if (reader is AbstractVfsReader vfs) vfs.MountSequence = seq;
                }
                retained.Add((reader.ReadOrder, seq, reader, reader.Files));
            }

            Clear();
            foreach (var entry in retained.OrderBy(x => x.Order).ThenBy(x => x.Seq))
            {
                _indicesBag.Add(entry);
                Interlocked.Add(ref _count, CountVisible(entry.Files));
                if (entry.Reader is CUE4Parse.UE4.IO.IoStoreReader io)
                {
                    if (io.PackageIdIndex is { Count: > 0 })
                    {
                        var packageIndex = GetPackageIndex();
                        foreach (var (packageId, file) in io.PackageIdIndex)
                            UpsertPackageById(packageIndex, packageId, entry.Order, entry.Seq, file);
                    }
                    if (io.OptionalSegmentPackageIdIndex is { Count: > 0 })
                    {
                        var optionalSegmentIndex = GetOptionalSegmentPackageIndex();
                        foreach (var (packageId, file) in io.OptionalSegmentPackageIdIndex)
                            UpsertPackageById(optionalSegmentIndex, packageId, entry.Order, entry.Seq, file);
                    }
                }
                else
                {
                    ConcurrentDictionary<FPackageId, (long Order, long Seq, GameFile File)>? packageIndex = null;
                    foreach (var file in entry.Files.Values)
                    {
                        if (file is FIoStoreEntry { IsPackageData: true, IsOptionalPackage: false } ioEntry)
                            UpsertPackageById(packageIndex ??= GetPackageIndex(), ioEntry.ChunkId.AsPackageId(), entry.Order, entry.Seq, file);
                    }
                }
            }
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $dictPath 'public long AddFilesWithSequence' $dictAddFilesAnchor $dictAddFilesReplacement

$dictLookupAnchor = @'
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(string key)
        {
            return _indicesBag.Any(files => files.Value.ContainsKey(key));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out GameFile value)
        {
            foreach (var files in _indicesBag.OrderByDescending(kvp => kvp.Key))
            {
                if (files.Value.TryGetValue(key, out value))
                    return true;
            }

            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValues(string key, out List<GameFile> values)
        {
            values = [];
            foreach (var files in _indicesBag.OrderByDescending(kvp => kvp.Key))
            {
                if (files.Value.TryGetValue(key, out var value))
                {
                    values.Add(value);
                }
            }
            return values.Count > 0;
        }

        public GameFile this[string path] => TryGetValue(path, out var value) ? value : throw new KeyNotFoundException();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IEnumerator<KeyValuePair<string, GameFile>> GetEnumerator()
        {
            return (from index in _indicesBag.OrderByDescending(kvp => kvp.Key) from entry in index.Value where !entry.Value.IsHidden select entry).GetEnumerator();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => Volatile.Read(ref _count);

        private class KeyEnumerable : IEnumerable<string>
        {
            private readonly FileProviderDictionary _orig;

            internal KeyEnumerable(FileProviderDictionary orig)
            {
                _orig = orig;
            }

            public IEnumerator<string> GetEnumerator()
            {
                return (from index in _orig._indicesBag.OrderByDescending(kvp => kvp.Key) from entry in index.Value where !entry.Value.IsHidden select entry.Key).GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private class ValueEnumerable : IEnumerable<GameFile>
        {
            private readonly FileProviderDictionary _orig;

            internal ValueEnumerable(FileProviderDictionary orig)
            {
                _orig = orig;
            }

            public IEnumerator<GameFile> GetEnumerator()
            {
                return (from index in _orig._indicesBag.OrderByDescending(kvp => kvp.Key) from value in index.Value.Values where !value.IsHidden select value).GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
'@.Replace("`r`n", "`n")
$dictLookupReplacement = @'
        public Dictionary<string, GameFile> BuildEffectivePathMap(StringComparer comparer, CancellationToken cancellationToken = default)
        {
            var winners = new Dictionary<string, GameFile>(comparer);
            var scanned = 0;
            foreach (var index in _indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var kv in index.Files)
                {
                    if ((++scanned & 0x3FF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    winners.TryAdd(kv.Key, kv.Value);
                }
            }
            return winners;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(string key)
        {
            return _indicesBag.Any(entry => entry.Files.ContainsKey(key));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out GameFile value)
        {
            foreach (var entry in _indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq))
            {
                if (entry.Files.TryGetValue(key, out value))
                    return true;
            }

            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValues(string key, out List<GameFile> values)
        {
            values = [];
            foreach (var entry in _indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq))
            {
                if (entry.Files.TryGetValue(key, out var value))
                {
                    values.Add(value);
                }
            }
            return values.Count > 0;
        }

        public GameFile this[string path] => TryGetValue(path, out var value) ? value : throw new KeyNotFoundException();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IEnumerator<KeyValuePair<string, GameFile>> GetEnumerator()
        {
            return (from index in _indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq) from entry in index.Files where !entry.Value.IsHidden select entry).GetEnumerator();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => Volatile.Read(ref _count);

        private class KeyEnumerable : IEnumerable<string>
        {
            private readonly FileProviderDictionary _orig;

            internal KeyEnumerable(FileProviderDictionary orig)
            {
                _orig = orig;
            }

            public IEnumerator<string> GetEnumerator()
            {
                return (from index in _orig._indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq) from entry in index.Files where !entry.Value.IsHidden select entry.Key).GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private class ValueEnumerable : IEnumerable<GameFile>
        {
            private readonly FileProviderDictionary _orig;

            internal ValueEnumerable(FileProviderDictionary orig)
            {
                _orig = orig;
            }

            public IEnumerator<GameFile> GetEnumerator()
            {
                return (from index in _orig._indicesBag.OrderByDescending(x => x.Order).ThenByDescending(x => x.Seq) from value in index.Files.Values where !value.IsHidden select value).GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $dictPath 'ThenByDescending(x => x.Seq)' $dictLookupAnchor $dictLookupReplacement

# 11. Active-package + optional-segment cross-container ScanForPackageRefs and (Order DESC, Seq DESC) StoreEntry lookup.
$vfsRefsAnchor = @'
        public List<GameFile> ScanForPackageRefs(GameFile asset)
        {
            if (asset is not FIoStoreEntry { IsUePackage: true })
                return [];

            var package = LoadPackage(asset);
            var id = FPackageId.FromName(package.Name);
            var refList = new List<GameFile>();
            foreach (var reader in MountedVfs)
            {
                if (reader is not IoStoreReader { ContainerHeader: { StoreEntries.Length: > 0 } header } ioReader)
                    continue;
                for (var i = 0; i < header.StoreEntries.Length; i++)
                {
                    if (header.StoreEntries[i].ImportedPackages.Contains(id) && ioReader.PackageIdIndex.TryGetValue(header.PackageIds[i], out var file))
                    {
                        refList.Add(file);
                    }
                }
            }
            return refList;
        }

        public FFilePackageStoreEntry? TryFindStoreEntry(FPackageId packageId)
        {
            FFilePackageStoreEntry? storeEntry = null;
            foreach (var reader in MountedVfs)
            {
                if (reader is not IoStoreReader { ContainerHeader: { StoreEntries.Length: > 0 } header })
                    continue;

                var idx = Array.IndexOf(header.PackageIds, packageId);
                if (idx != -1)
                {
                    storeEntry = header.StoreEntries[idx];
                    break;
                }
            }
            return storeEntry;
        }

        /// <summary>
        /// Finds the store entry of the optional segment of a package, which lives
        /// in the dedicated optional segment arrays of a container header.
        /// </summary>
        public FFilePackageStoreEntry? TryFindOptionalSegmentStoreEntry(FPackageId packageId)
        {
            FFilePackageStoreEntry? storeEntry = null;
            foreach (var reader in MountedVfs)
            {
                if (reader is not IoStoreReader { ContainerHeader: { OptionalSegmentStoreEntries.Length: > 0 } header })
                    continue;

                var idx = Array.IndexOf(header.OptionalSegmentPackageIds, packageId);
                if (idx != -1)
                {
                    storeEntry = header.OptionalSegmentStoreEntries[idx];
                    break;
                }
            }

            return storeEntry;
        }
'@.Replace("`r`n", "`n")
$vfsRefsReplacement = @'
        public List<GameFile> ScanForPackageRefs(GameFile asset, CancellationToken cancellationToken = default)
        {
            if (asset is not FIoStoreEntry { IsUePackage: true })
                return [];

            cancellationToken.ThrowIfCancellationRequested();
            var package = LoadPackage(asset);
            var id = FPackageId.FromName(package.Name);
            var orderedIoReaders = MountedVfs
                .OfType<IoStoreReader>()
                .OrderByDescending(r => r.ReadOrder)
                .ThenByDescending(r => r.MountSequence)
                .ToArray();

            var activeStoreEntries = new Dictionary<FPackageId, FFilePackageStoreEntry>();
            var activeOptionalStoreEntries = new Dictionary<FPackageId, FFilePackageStoreEntry>();
            var perHeaderStore = new Dictionary<FIoContainerHeader, Dictionary<FPackageId, FFilePackageStoreEntry>>(ReferenceEqualityComparer.Instance);
            var perHeaderOptional = new Dictionary<FIoContainerHeader, Dictionary<FPackageId, FFilePackageStoreEntry>>(ReferenceEqualityComparer.Instance);

            foreach (var ioReader in orderedIoReaders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ioReader.ContainerHeader is not { } header)
                    continue;
                if (header.StoreEntries is { Length: > 0 } storeEntries && header.PackageIds is { Length: > 0 } packageIds)
                {
                    var count = Math.Min(storeEntries.Length, packageIds.Length);
                    Dictionary<FPackageId, FFilePackageStoreEntry>? localMap = null;
                    if (!perHeaderStore.ContainsKey(header))
                    {
                        localMap = new Dictionary<FPackageId, FFilePackageStoreEntry>(count);
                        perHeaderStore[header] = localMap;
                    }
                    for (var i = 0; i < count; i++)
                    {
                        if ((i & 0x3FF) == 0)
                            cancellationToken.ThrowIfCancellationRequested();
                        activeStoreEntries.TryAdd(packageIds[i], storeEntries[i]);
                        localMap?.TryAdd(packageIds[i], storeEntries[i]);
                    }
                }
                if (header.OptionalSegmentStoreEntries is { Length: > 0 } optEntries && header.OptionalSegmentPackageIds is { Length: > 0 } optIds)
                {
                    var optCount = Math.Min(optEntries.Length, optIds.Length);
                    Dictionary<FPackageId, FFilePackageStoreEntry>? localOptMap = null;
                    if (!perHeaderOptional.ContainsKey(header))
                    {
                        localOptMap = new Dictionary<FPackageId, FFilePackageStoreEntry>(optCount);
                        perHeaderOptional[header] = localOptMap;
                    }
                    for (var i = 0; i < optCount; i++)
                    {
                        if ((i & 0x3FF) == 0)
                            cancellationToken.ThrowIfCancellationRequested();
                        activeOptionalStoreEntries.TryAdd(optIds[i], optEntries[i]);
                        localOptMap?.TryAdd(optIds[i], optEntries[i]);
                    }
                }
            }

            FFilePackageStoreEntry? ResolveLocalStoreEntry(FIoContainerHeader? localHeader, FPackageId pkgId, bool isOptionalSegment)
            {
                if (localHeader is null) return null;
                FFilePackageStoreEntry? storeEntry = null;
                FFilePackageStoreEntry? optEntry = null;
                if (perHeaderStore.TryGetValue(localHeader, out var sMap))
                    sMap.TryGetValue(pkgId, out storeEntry);
                if (perHeaderOptional.TryGetValue(localHeader, out var oMap))
                    oMap.TryGetValue(pkgId, out optEntry);

                if (isOptionalSegment && optEntry is not null)
                    return optEntry;
                if (storeEntry is not null)
                    return storeEntry;
                return optEntry;
            }

            var refList = new List<GameFile>();
            var seen = new HashSet<GameFile>();
            foreach (var (pkgId, activeFile) in Files.ById)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var localHeader = (activeFile as FIoStoreEntry)?.IoStoreReader.ContainerHeader;
                var storeEntry = ResolveLocalStoreEntry(localHeader, pkgId, isOptionalSegment: false)
                    ?? (activeStoreEntries.TryGetValue(pkgId, out var globalEntry) ? globalEntry : null);
                if (storeEntry?.ImportedPackages is { Length: > 0 } imported &&
                    imported.Contains(id) &&
                    seen.Add(activeFile))
                {
                    refList.Add(activeFile);
                }
            }
            foreach (var (pkgId, optFile) in Files.OptionalById)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (optFile is not FIoStoreEntry { IsUePackage: true } optEntry)
                    continue;
                var hasMain = Files.ById.TryGetValue(pkgId, out var mainFile);
                if (hasMain && (mainFile is not FIoStoreEntry { IsOptionalSegmentPackage: false, IsPackageData: true } || ReferenceEquals(optEntry, mainFile)))
                    continue;
                var effectiveOptHeader = optEntry.IoStoreReader.ContainerHeader ?? (hasMain ? (mainFile as FIoStoreEntry)?.IoStoreReader.ContainerHeader : null);
                var optStoreEntry = ResolveLocalStoreEntry(effectiveOptHeader, pkgId, isOptionalSegment: true)
                    ?? (activeOptionalStoreEntries.TryGetValue(pkgId, out var globalOptEntry) ? globalOptEntry : null);
                if (optStoreEntry?.ImportedPackages is { Length: > 0 } optImported &&
                    optImported.Contains(id))
                {
                    var reportFile = hasMain ? mainFile! : optFile;
                    if (seen.Add(reportFile))
                        refList.Add(reportFile);
                }
            }
            return refList;
        }

        public FFilePackageStoreEntry? TryFindStoreEntry(FPackageId packageId)
        {
            FFilePackageStoreEntry? storeEntry = null;
            foreach (var reader in MountedVfs.OrderByDescending(r => r.ReadOrder).ThenByDescending(r => (r as AbstractVfsReader)?.MountSequence ?? 0L))
            {
                if (reader is not IoStoreReader { ContainerHeader: { StoreEntries.Length: > 0, PackageIds.Length: > 0 } header })
                    continue;

                var idx = Array.IndexOf(header.PackageIds, packageId);
                if (idx != -1 && idx < header.StoreEntries.Length)
                {
                    storeEntry = header.StoreEntries[idx];
                    break;
                }
            }
            return storeEntry;
        }

        /// <summary>
        /// Finds the store entry of the optional segment of a package, which lives
        /// in the dedicated optional segment arrays of a container header.
        /// </summary>
        public FFilePackageStoreEntry? TryFindOptionalSegmentStoreEntry(FPackageId packageId)
        {
            FFilePackageStoreEntry? storeEntry = null;
            foreach (var reader in MountedVfs.OrderByDescending(r => r.ReadOrder).ThenByDescending(r => (r as AbstractVfsReader)?.MountSequence ?? 0L))
            {
                if (reader is not IoStoreReader { ContainerHeader: { OptionalSegmentStoreEntries.Length: > 0, OptionalSegmentPackageIds.Length: > 0 } header })
                    continue;

                var idx = Array.IndexOf(header.OptionalSegmentPackageIds, packageId);
                if (idx != -1 && idx < header.OptionalSegmentStoreEntries.Length)
                {
                    storeEntry = header.OptionalSegmentStoreEntries[idx];
                    break;
                }
            }

            return storeEntry;
        }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $vfsProviderPath 'activeOptionalStoreEntries' $vfsRefsAnchor $vfsRefsReplacement

# 12. Deterministic deduplicated localization loading (highest-priority winning files win without Parallel.ForEach races).
$i18nPath = 'CUE4Parse/FileProvider/InternationalizationDictionary.cs'
$i18nAnchor = @'
    private void LoadByPattern(string pattern, IReadOnlyDictionary<string, GameFile> files)
    {
        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Streamed providers can turn each locres read into one or more network requests. Letting
        // Parallel.ForEach use every available worker overwhelms BuildPatch/CDN reads and causes
        // requests to sit in the queue until the HttpClient timeout expires.
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _provider is StreamedFileProvider ? 4 : -1
        };
        Parallel.ForEach(files.Where(x => regex.IsMatch(x.Key)), parallelOptions, file =>
        {
            if (!file.Value.TryCreateReader(out var archive)) return;

            var locres = new FTextLocalizationResource(archive);
            foreach (var entries in locres.Entries)
            {
                var dictionary = (Dictionary<string, string>) _collection.GetOrAdd(entries.Key.Str, _ => new Dictionary<string, string>());
                lock (dictionary)
                {
                    foreach (var entry in entries.Value)
                    {
                        // TODO: we ignore the value priority here
                        dictionary[entry.Key.Str] = entry.Value.LocalizedString;
                    }
                }
            }
        });
    }

    private void LoadAion2L10NDatFiles(string culture)
    {
        if (_provider is null) return;
        foreach (var file in _provider.Files.Where(x =>
                     x.Key.EndsWith("/L10NString.dat", StringComparison.OrdinalIgnoreCase) &&
                     x.Key.Contains($"/{culture}/", StringComparison.OrdinalIgnoreCase)))
        {

            var locfile = new FAion2L10NFile(file.Value, _provider);
            var dictionary = (Dictionary<string, string>) _collection.GetOrAdd(locfile.Namespace, _ => new Dictionary<string, string>());
            lock (dictionary)
            {
                foreach (var entry in locfile.Entries)
                {
                    dictionary[entry.Key] = entry.Value;
                }
            }
        }
    }
'@.Replace("`r`n", "`n")
$i18nReplacement = @'
    private void LoadByPattern(string pattern, IReadOnlyDictionary<string, GameFile> files)
    {
        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // MCP deterministic localization integration: files enumerates descending by (ReadOrder, Seq);
        // deduplicate by path to keep winning overrides, then merge lowest-to-highest so higher overlays win cleanly.
        var orderedEffective = files
            .Select((kvp, index) => (kvp.Key, kvp.Value, EnumIndex: index))
            .Where(x => regex.IsMatch(x.Key))
            .DistinctBy(x => x.Key, _comparer ?? StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.EnumIndex)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var file in orderedEffective)
        {
            if (!file.Value.TryCreateReader(out var archive)) continue;

            var locres = new FTextLocalizationResource(archive);
            foreach (var entries in locres.Entries)
            {
                var dictionary = (Dictionary<string, string>) _collection.GetOrAdd(entries.Key.Str, _ => new Dictionary<string, string>());
                lock (dictionary)
                {
                    foreach (var entry in entries.Value)
                    {
                        dictionary[entry.Key.Str] = entry.Value.LocalizedString;
                    }
                }
            }
        }
    }

    private void LoadAion2L10NDatFiles(string culture)
    {
        if (_provider is null) return;
        var orderedEffective = _provider.Files
            .Select((kvp, index) => (kvp.Key, kvp.Value, EnumIndex: index))
            .Where(x =>
                x.Key.EndsWith("/L10NString.dat", StringComparison.OrdinalIgnoreCase) &&
                x.Key.Contains($"/{culture}/", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(x => x.Key, _comparer ?? StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.EnumIndex)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var file in orderedEffective)
        {
            var locfile = new FAion2L10NFile(file.Value, _provider);
            var dictionary = (Dictionary<string, string>) _collection.GetOrAdd(locfile.Namespace, _ => new Dictionary<string, string>());
            lock (dictionary)
            {
                foreach (var entry in locfile.Entries)
                {
                    dictionary[entry.Key] = entry.Value;
                }
            }
        }
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $i18nPath 'MCP deterministic localization integration' $i18nAnchor $i18nReplacement
$i18nResetAnchor = @'
    public void Clear()
    {
        _collection.Clear();
    }
'@.Replace("`r`n", "`n")
$i18nResetReplacement = @'
    public void Clear()
    {
        _collection.Clear();
    }

    public void Reset()
    {
        _collection.Clear();
        _availableCultures.Clear();
        _cultureMappings.Clear();
        _localizationPaths.Clear();
        Culture = null;
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $i18nPath 'public void Reset()' $i18nResetAnchor $i18nResetReplacement

# 13. Expose ApkFileProvider.LoadInto for FilteredDefaultFileProvider.
Add-StagedIntegration 'CUE4Parse/FileProvider/ApkFileProvider.cs' 'public static int LoadInto(' '    internal static int LoadInto(' '    public static int LoadInto('

# 14. Read-only multi-realm import enumerator on IoPackage so outgoing dependencies include optional segment realms.
$ioPackagePath = 'CUE4Parse/UE4/Assets/IoPackage.cs'
$ioPackageRealmAnchor = @'
        var realm = RealmOf(index.RealmIndex);
        if (index.IsImport && -index.Index - 1 < realm.ImportMap.Length)
            return ResolveObjectIndex(realm, realm.ImportMap[-index.Index - 1]);
        if (index.IsExport && index.Index - 1 < realm.ExportMap.Length)
            return CreateResolvedExport(realm.ExportBaseIndex + index.Index - 1);
        return null;
    }
'@.Replace("`r`n", "`n")
$ioPackageRealmReplacement = @'
        var realm = RealmOf(index.RealmIndex);
        if (index.IsImport && -index.Index - 1 < realm.ImportMap.Length)
            return ResolveObjectIndex(realm, realm.ImportMap[-index.Index - 1]);
        if (index.IsExport && index.Index - 1 < realm.ExportMap.Length)
            return CreateResolvedExport(realm.ExportBaseIndex + index.Index - 1);
        return null;
    }

    public int AllRealmsImportCount
    {
        get
        {
            var total = 0;
            foreach (var realm in _realms)
                total += realm.ImportMap.Length;
            return total;
        }
    }

    public ResolvedObject? ResolveAllRealmImport(int index)
    {
        if (index < 0)
            return null;
        var remaining = index;
        foreach (var realm in _realms)
        {
            if (remaining < realm.ImportMap.Length)
                return ResolveObjectIndex(realm, realm.ImportMap[remaining]);
            remaining -= realm.ImportMap.Length;
        }
        return null;
    }

    public IEnumerable<ResolvedObject?> EnumerateAllRealmImports()
    {
        foreach (var realm in _realms)
        {
            for (var i = 0; i < realm.ImportMap.Length; i++)
            {
                yield return ResolveObjectIndex(realm, realm.ImportMap[i]);
            }
        }
    }
'@.Replace("`r`n", "`n")
Add-StagedIntegration $ioPackagePath 'public int AllRealmsImportCount' $ioPackageRealmAnchor $ioPackageRealmReplacement

# Final post-condition verification across key integrated methods before touching disk.
Assert-StagedContains $dictPath 'UpsertPackageById(optionalSegmentIndex'
Assert-StagedContains $dictPath 'OrderedPackageIdDictionaryView'
Assert-StagedContains $dictPath 'public void RebuildForMountedVfs'
Assert-StagedContains $dictPath 'public Dictionary<string, GameFile> BuildEffectivePathMap'
Assert-StagedContains $vfsMountToPath 'if (CustomReadOrder.HasValue)'
Assert-StagedContains $vfsProviderPath 'Files.RebuildForMountedVfs(_mountedVfs.Keys)'
Assert-StagedContains $vfsProviderPath 'perHeaderStore'
Assert-StagedContains $i18nPath 'OrderByDescending(x => x.EnumIndex)'
Assert-StagedContains $i18nPath '_availableCultures.Clear();'
Assert-StagedContains $abstractProviderPath 'public bool ResetAndReloadIniConfigs('
Assert-StagedContains $abstractProviderPath 'ExplicitProjectName'
Assert-StagedContains $ioPackagePath 'public int AllRealmsImportCount'
Assert-StagedContains $ioPackagePath 'public ResolvedObject? ResolveAllRealmImport(int index)'
Assert-StagedContains $ioPackagePath 'public IEnumerable<ResolvedObject?> EnumerateAllRealmImports()'

function Assert-DiskContains([string]$RelativePath, [string]$RequiredFragment) {
    $diskText = [IO.File]::ReadAllText((Join-Path $dependencyRoot $RelativePath)).Replace("`r`n", "`n")
    if (!$diskText.Contains($RequiredFragment)) {
        throw "Post-write integration verification failed: expected fragment missing in $RelativePath."
    }
}

if ($dirtyFiles.Count -gt 0) {
    [IO.File]::WriteAllText($stampPath, "$pendingStamp`n", [Text.UTF8Encoding]::new($false))
    foreach ($relativePath in $dirtyFiles) {
        [IO.File]::WriteAllText((Join-Path $dependencyRoot $relativePath), $pendingContents[$relativePath], [Text.UTF8Encoding]::new($false))
    }
}

Assert-DiskContains $sessionPath 'OutputPathValidator?.Invoke(fullPath)'
Assert-DiskContains $rlAesPath 'MCP offline integration: never fetch remote keys over the network.'
Assert-DiskContains $hokProviderPath 'MCP read-only integration: never create or write GeneratedIndex directories'
Assert-DiskContains $coaPath 'MCP read-only integration: keep discovered package names strictly in memory.'
Assert-DiskContains $aePath 'Skipped Ash Echoes repo entry escaping store root.'
Assert-DiskContains $proSpiPath '_managedDecryptLock'
Assert-DiskContains $tocResourcePath 'public void Dispose() => _tocAr?.Dispose();'
Assert-DiskContains $locResPath 'public static readonly FGuid LocResMagic'
Assert-DiskContains $locMetaPath 'public static readonly FGuid LocMetaMagic'
Assert-DiskContains $ioStoreReaderPath 'release all opened container partition streams if constructor throws at any stage.'
Assert-DiskContains $ioStoreReaderPath 'TocResource.Dispose();'
Assert-DiskContains $aesVfsReaderPath 'MCP key-safety integration: never allow null key to pass'
Assert-DiskContains $vfsProviderPath 'UnverifiedContentKeyVfs'
Assert-DiskContains $vfsProviderPath 'private enum ContentKeyVerification'
Assert-DiskContains $vfsProviderPath 'private static bool UsesSelfContainedEncryption'
Assert-DiskContains $vfsProviderPath 'private bool TryBindMountedContentKey'
Assert-DiskContains $vfsProviderPath 'private void RefreshRequiredKeys()'
Assert-DiskContains $vfsProviderPath 'Phase 1: Initialize global IoStore containers synchronously'
Assert-DiskContains $vfsProviderPath 'Files.RebuildForMountedVfs(_mountedVfs.Keys)'
Assert-DiskContains $vfsProviderPath 'perHeaderStore'
Assert-DiskContains $dictPath 'public void RebuildForMountedVfs'
Assert-DiskContains $dictPath 'public Dictionary<string, GameFile> BuildEffectivePathMap'
Assert-DiskContains $i18nPath '_availableCultures.Clear();'
Assert-DiskContains $abstractProviderPath 'public bool ResetAndReloadIniConfigs('
Assert-DiskContains $abstractProviderPath 'ExplicitProjectName'
Assert-DiskContains $ioPackagePath 'public int AllRealmsImportCount'
Assert-DiskContains $ioPackagePath 'public ResolvedObject? ResolveAllRealmImport(int index)'
Assert-DiskContains $ioPackagePath 'public IEnumerable<ResolvedObject?> EnumerateAllRealmImports()'

[IO.File]::WriteAllText($stampPath, "$expectedStamp`n", [Text.UTF8Encoding]::new($false))
Write-Host "CUE4Parse MCP integrations ($integrationProfile) are ready."
