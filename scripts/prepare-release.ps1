param([ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '0.3.2')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = Join-Path $repo "artifacts/app-$Version/VoiceKeep.App.exe"
$binary = Get-Item -LiteralPath $source
if ($binary.VersionInfo.ProductVersion -ne $Version) { throw 'Published version does not match the requested release.' }
& (Join-Path $PSScriptRoot 'verify-native-assets.ps1')
$stage = Join-Path $repo "artifacts/release/VoiceKeep-$Version-win-x64"
New-Item -ItemType Directory -Force -Path $stage | Out-Null
$target = Join-Path $stage 'VoiceKeep.exe'
Copy-Item -LiteralPath $source -Destination $target
$guide = Join-Path $stage 'README.md'
$checks = Join-Path $stage '確認手順.md'
Copy-Item -LiteralPath (Join-Path $repo 'docs/release-guide.md') -Destination $guide
Copy-Item -LiteralPath (Join-Path $repo 'docs/final-checklist.md') -Destination $checks
$license = Join-Path $stage 'LICENSE'
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $license
$hashFile = Join-Path $stage 'SHA256SUMS.txt'
$hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
Set-Content -LiteralPath $hashFile -Value "$hash  VoiceKeep.exe" -Encoding ascii
$zip = Join-Path $repo "artifacts/release/VoiceKeep-$Version-win-x64.zip"
# Explicit file list keeps recordings, local data, test tools and build caches outside the package.
Compress-Archive -LiteralPath @($target, $guide, $checks, $license, $hashFile) -DestinationPath $zip -Force
Write-Output "Release candidate: $zip"
Write-Output "EXE SHA-256: $hash"
