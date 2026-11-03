param([string]$Executable = 'artifacts/smoke/VoiceKeep.Smoke.exe')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = if ([IO.Path]::IsPathRooted($Executable)) { $Executable } else { Join-Path $repo $Executable }
$root = Join-Path $repo ('artifacts/bundle-verification/' + [guid]::NewGuid().ToString('N') + '/日本語 path')
New-Item -ItemType Directory -Path $root -Force | Out-Null
$copy = Join-Path $root 'VoiceKeep.Smoke.exe'
Copy-Item -LiteralPath $source -Destination $copy
$previousExtract = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
$previousRoot = $env:DOTNET_ROOT
$previousLookup = $env:DOTNET_MULTILEVEL_LOOKUP
try {
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $root '展開'
    $env:DOTNET_ROOT = Join-Path $root 'no-installed-dotnet'
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $lines = @(& $copy --verify-bundle (Join-Path $root 'isolated.opus'))
    if ($LASTEXITCODE -ne 0) { throw 'Isolated bundle verification failed.' }
    $result = $lines[-1] | ConvertFrom-Json
    $manifest = Get-Content -LiteralPath (Join-Path $repo 'assets/native/vc-runtime-manifest.json') -Raw | ConvertFrom-Json
    foreach ($entry in $manifest.Files) {
        $loaded = @($result.NativeModules | Where-Object { $_.Name -ieq $entry.File })
        if ($loaded.Count -ne 1 -or (Get-FileHash -LiteralPath $loaded[0].Path -Algorithm SHA256).Hash -ne $entry.Sha256) {
            throw "Loaded runtime does not match the pinned asset: $($entry.File)"
        }
    }
    $lines | Set-Content -LiteralPath (Join-Path $root 'bundle-verification.json') -Encoding utf8
    Write-Output "Isolated EXE verification passed: $(Join-Path $root 'bundle-verification.json')"
}
finally {
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $previousExtract
    $env:DOTNET_ROOT = $previousRoot
    $env:DOTNET_MULTILEVEL_LOOKUP = $previousLookup
}
