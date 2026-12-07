<#
Uploads the mod to the Steam Workshop with the official PugModUploader
(https://github.com/Pugstorm/CoreKeeperModSDK/tree/main/PugModUploader/dist/win).

Steam must be running and logged in. Usage, from anywhere:
    .\tools\upload-steam.ps1 -UploaderDir "C:\path\to\folder\with\PugModUploader.exe"

publishing/upload-config.json keeps relative paths; this script turns them into absolute
paths (Steam needs them), writes a temporary config and runs the uploader with it.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$UploaderDir
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$uploader = Join-Path $UploaderDir 'PugModUploader.exe'
if (-not (Test-Path $uploader)) { throw "PugModUploader.exe not found in $UploaderDir" }

$config = Get-Content -Raw -Encoding UTF8 (Join-Path $repo 'publishing\upload-config.json') | ConvertFrom-Json
$config.ContentPath = (Resolve-Path (Join-Path $repo $config.ContentPath)).Path
$config.PreviewPath = (Resolve-Path (Join-Path $repo $config.PreviewPath)).Path

$tempConfig = Join-Path ([IO.Path]::GetTempPath()) 'chest-keeper-upload-config.json'
[IO.File]::WriteAllText($tempConfig, ($config | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))

Push-Location $UploaderDir
try {
    & $uploader $tempConfig
    if ($LASTEXITCODE -ne 0) { throw "Upload failed (exit code $LASTEXITCODE)" }
}
finally {
    Pop-Location
    Remove-Item $tempConfig -ErrorAction SilentlyContinue
}
