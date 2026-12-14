param()
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$version = ([xml](Get-Content -LiteralPath (Join-Path $repoRoot 'FModel.Mcp/FModel.Mcp.csproj') -Raw)).Project.PropertyGroup.Version
$dependencyRoot = Join-Path $repoRoot 'CUE4Parse'
if (!(Test-Path -LiteralPath (Join-Path $dependencyRoot 'CUE4Parse/CUE4Parse.csproj'))) { throw 'Initialize CUE4Parse before bundling source.' }
$stampPath = Join-Path $dependencyRoot '.cue4parse-revision'
$expectedStamp = '90b49aa7e6e350efc5cc031fff69d8d06fbf9592:upstream'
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
    @{ Path = 'CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs'; Marker = 'MCP upstream consistency integration: rebuild Files after PostMount unmounts archives' }
)
foreach ($item in $requiredMarkers) {
    $full = Join-Path $dependencyRoot $item.Path
    if (!(Test-Path -LiteralPath $full -PathType Leaf) -or !([IO.File]::ReadAllText($full).Replace("`r`n", "`n").Contains($item.Marker))) {
        throw "CUE4Parse integration verification failed for '$($item.Path)'. Re-run scripts/Initialize-Mcp.ps1 before bundling."
    }
}
$pristineUpstreamFiles = @(
    @{ Path = 'CUE4Parse/FileProvider/AbstractFileProvider.cs'; Sha256 = '021111be29c94ce99567aefb0c470e5c1a5d011805a875aba1b5cb68f0e5c83e' }
    @{ Path = 'CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs'; Sha256 = '8398f0550560a1959d1aa31a027cda902d70d14ce917e6cce408a5b8625dcdea' }
    @{ Path = 'CUE4Parse/UE4/VirtualFileSystem/AbstractVfsReader.cs'; Sha256 = '752adf3c5563ad8c782c54c7b22a0735c9e4eee8f85ed43f68b82737eb28347d' }
    @{ Path = 'CUE4Parse/UE4/VirtualFileSystem/AesVfsReaderForProvider.cs'; Sha256 = 'a7466bf23e608337c3ca72f1a7666ceb29b6c6f77178f7639fd9896fcce14986' }
    @{ Path = 'CUE4Parse/FileProvider/InternationalizationDictionary.cs'; Sha256 = 'd80e4d4c0983651eb9e9477455bbc93bd92bdba6c800ed06c8323742abb25b57' }
    @{ Path = 'CUE4Parse/UE4/Assets/IoPackage.cs'; Sha256 = '97592e779f902de8951f2bf92691440155338f7777297c39396c54b0e3e3054c' }
    @{ Path = 'CUE4Parse/FileProvider/ApkFileProvider.cs'; Sha256 = 'c714f1aa95cebeffb9ba2573a9ded1199824334179b92258cda67a9edcae8470' }
)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    foreach ($item in $pristineUpstreamFiles) {
        $full = Join-Path $dependencyRoot $item.Path
        if (!(Test-Path -LiteralPath $full -PathType Leaf)) {
            throw "CUE4Parse source verification failed: missing '$($item.Path)'."
        }
        $norm = [IO.File]::ReadAllText($full).Replace("`r`n", "`n")
        $actual = [BitConverter]::ToString($sha.ComputeHash([Text.UTF8Encoding]::new($false).GetBytes($norm))).Replace('-', '').ToLowerInvariant()
        if ($actual -ne $item.Sha256) {
            throw "CUE4Parse profile contamination detected in '$($item.Path)' (SHA-256 '$actual' != '$($item.Sha256)'). Remove CUE4Parse and re-run scripts/Initialize-Mcp.ps1 before bundling."
        }
    }
} finally { $sha.Dispose() }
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
