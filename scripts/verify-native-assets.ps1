$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$manifest = Get-Content -LiteralPath (Join-Path $repo 'assets/native/vc-runtime-manifest.json') -Raw | ConvertFrom-Json
foreach ($entry in $manifest.Files) {
    $path = Join-Path $repo ('assets/native/win-x64/' + $entry.File)
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    if ($actual -ne $entry.Sha256) { throw "Native runtime asset checksum mismatch: $($entry.File)" }
}
Write-Output "Verified $($manifest.Files.Count) pinned Visual C++ runtime assets."
