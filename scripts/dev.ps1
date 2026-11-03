param(
    [ValidateSet('build', 'test', 'publish', 'smoke')][string]$Task = 'build',
    [string]$OutputDirectory = 'artifacts/app'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location $repo
try {
    $env:DOTNET_CLI_HOME = Join-Path $repo '.build/cli'
    $env:NUGET_PACKAGES = Join-Path $repo '.build/packages'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $common = @('-c', 'Release', '--disable-build-servers', '-p:UseSharedCompilation=false', '-m:1')
    switch ($Task) {
        'build' { & dotnet build VoiceKeep.slnx @common }
        'test' { & dotnet test VoiceKeep.slnx @common }
        'publish' {
            & (Join-Path $PSScriptRoot 'verify-native-assets.ps1')
            & dotnet publish src/VoiceKeep.App @common -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' -o $OutputDirectory
        }
        'smoke' {
            & (Join-Path $PSScriptRoot 'verify-native-assets.ps1')
            & dotnet publish tools/VoiceKeep.Smoke @common -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' -o artifacts/smoke
            if ($LASTEXITCODE -ne 0) { throw 'Smoke publish failed.' }
            $output = Join-Path $repo ('artifacts/smoke-' + [guid]::NewGuid().ToString('N') + '.opus')
            & artifacts/smoke/VoiceKeep.Smoke.exe $output
        }
    }
    if ($LASTEXITCODE -ne 0) { throw "dotnet task failed: $Task (exit $LASTEXITCODE)" }
}
finally { Pop-Location }
