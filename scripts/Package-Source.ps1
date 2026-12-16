param()
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$version = ([xml](Get-Content -LiteralPath (Join-Path $repoRoot 'FModel.Mcp/FModel.Mcp.csproj') -Raw)).Project.PropertyGroup.Version
$dependencyRoot = Join-Path $repoRoot 'CUE4Parse'
if (!(Test-Path -LiteralPath (Join-Path $dependencyRoot 'CUE4Parse/CUE4Parse.csproj'))) { throw 'Initialize CUE4Parse before bundling source.' }
$stampPath = Join-Path $dependencyRoot '.cue4parse-revision'
$expectedStamp = '90b49aa7e6e350efc5cc031fff69d8d06fbf9592:local-enhancements'
if (!(Test-Path -LiteralPath $stampPath -PathType Leaf) -or ([IO.File]::ReadAllText($stampPath).Trim() -ne $expectedStamp)) {
    throw "CUE4Parse integration stamp mismatch. Expected '$expectedStamp'. Run scripts/Initialize-Mcp.ps1 on a clean dependency directory before bundling."
}
$requiredMarkers = @(
    @{ Path = 'CUE4Parse-Conversion/ExportSession.cs'; Marker = 'OutputPathValidator?.Invoke(fullPath)' }
    @{ Path = 'CUE4Parse/GameTypes/RL/Encryption/Aes/RLAes.cs'; Marker = 'MCP offline integration: never fetch remote keys over the network.' }
    @{ Path = 'CUE4Parse/GameTypes/ProSpi/Encryption/Aes/ProSpiEncryption.cs'; Marker = '_managedDecryptLock' }
    @{ Path = 'CUE4Parse/UE4/IO/Objects/FIoStoreTocResource.cs'; Marker = 'public void Dispose() => _tocAr?.Dispose();' }
    @{ Path = 'CUE4Parse/UE4/Localization/FTextLocalizationResource.cs'; Marker = 'public static readonly FGuid LocResMagic' }
    @{ Path = 'CUE4Parse/UE4/Localization/FTextLocalizationMetaDataResource.cs'; Marker = 'public static readonly FGuid LocMetaMagic' }
    @{ Path = 'CUE4Parse/UE4/IO/IoStoreReader.cs'; Marker = 'release all opened container partition streams if constructor throws at any stage.' }
    @{ Path = 'CUE4Parse/UE4/IO/IoStoreReader.cs'; Marker = 'TocResource.Dispose();' }
    @{ Path = 'CUE4Parse/UE4/VirtualFileSystem/AbstractAesVfsReader.cs'; Marker = 'MCP key-safety integration: never allow null key to pass' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'private enum ContentKeyVerification' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'private static bool UsesSelfContainedEncryption' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'private void RefreshRequiredKeys()' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'Files.RebuildForMountedVfs(_mountedVfs.Keys)' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'perHeaderStore' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs'; Marker = 'public void RebuildForMountedVfs' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs'; Marker = 'public Dictionary<string, GameFile> BuildEffectivePathMap' }
    @{ Path = 'CUE4Parse/FileProvider/InternationalizationDictionary.cs'; Marker = '_availableCultures.Clear();' }
    @{ Path = 'CUE4Parse/FileProvider/AbstractFileProvider.cs'; Marker = 'public bool ResetAndReloadIniConfigs(' }
    @{ Path = 'CUE4Parse/FileProvider/AbstractFileProvider.cs'; Marker = 'ExplicitProjectName' }
    @{ Path = 'CUE4Parse/UE4/Assets/IoPackage.cs'; Marker = 'public int AllRealmsImportCount' }
    @{ Path = 'CUE4Parse/UE4/Assets/IoPackage.cs'; Marker = 'public ResolvedObject? ResolveAllRealmImport(int index)' }
    @{ Path = 'CUE4Parse/UE4/Assets/IoPackage.cs'; Marker = 'public IEnumerable<ResolvedObject?> EnumerateAllRealmImports()' }
)
foreach ($item in $requiredMarkers) {
    $full = Join-Path $dependencyRoot $item.Path
    if (!(Test-Path -LiteralPath $full -PathType Leaf) -or !([IO.File]::ReadAllText($full).Replace("`r`n", "`n").Contains($item.Marker))) {
        throw "CUE4Parse integration verification failed for '$($item.Path)'. Re-run scripts/Initialize-Mcp.ps1 before bundling."
    }
}
$files = @(& git -C $repoRoot ls-files)
if ($LASTEXITCODE -ne 0 -or !$files) { throw 'The source bundle requires a Git checkout with tracked source files.' }
$files += @(Get-ChildItem -LiteralPath $dependencyRoot -Recurse -File -Force |
    Where-Object { $_.FullName.Substring($dependencyRoot.Length) -notmatch '[\\/](bin|obj|builddir|\.git|\.vs)[\\/]' } |
    ForEach-Object { $_.FullName.Substring($repoRoot.Length + 1).Replace('\', '/') })
$zipPath = Join-Path $repoRoot "artifacts/fmodel-mcp-$version-source.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in ($files | Sort-Object -Unique)) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $repoRoot $file), $file, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $zip.Dispose() }
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(($zipPath + '.sha256'), "$hash  $([IO.Path]::GetFileName($zipPath))`n", [Text.UTF8Encoding]::new($false))
Write-Host "Source bundle: $zipPath ($($files.Count) files)"
