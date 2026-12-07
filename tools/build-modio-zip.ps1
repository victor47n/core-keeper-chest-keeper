<#
Builds the zip uploaded to mod.io: ModManifest.json and Scripts/ at the root of the zip.
Usage: .\tools\build-modio-zip.ps1   ->  dist\ChestKeeper-<version>.zip
#>
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$mod = Join-Path $repo 'mod'
$version = (Get-Content -Raw (Join-Path $mod 'ModManifest.json') | ConvertFrom-Json).version

$dist = Join-Path $repo 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$zip = Join-Path $dist "ChestKeeper-$version.zip"
if (Test-Path $zip) { Remove-Item $zip }

# Not Compress-Archive: Windows PowerShell 5 writes "\" in entry names, which breaks on Linux servers.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    $modRoot = (Resolve-Path $mod).Path.TrimEnd('\') + '\'
    foreach ($file in Get-ChildItem -Recurse -File $mod) {
        $entryName = $file.FullName.Substring($modRoot.Length).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entryName)
    }
}
finally {
    $archive.Dispose()
}
Write-Host "Created $zip"
