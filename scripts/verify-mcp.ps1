param(
    [string]$Executable = 'artifacts/app-mcp/VoiceKeep.App.exe',
    [switch]$CheckAutoStart
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = if ([IO.Path]::IsPathRooted($Executable)) { $Executable } else { Join-Path $repo $Executable }
$fixture = Join-Path $repo ('.build/mcp-verification/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$info = [Diagnostics.ProcessStartInfo]::new($source)
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$info.ArgumentList.Add('--mcp')
$info.ArgumentList.Add('--data-directory')
$info.ArgumentList.Add($fixture)
$process = [Diagnostics.Process]::Start($info)
$stderr = $process.StandardError.ReadToEndAsync()
function Exchange-Mcp([hashtable]$Message) {
    $process.StandardInput.WriteLine(($Message | ConvertTo-Json -Depth 10 -Compress))
    $process.StandardInput.Flush()
    $line = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(25)).GetAwaiter().GetResult()
    if (!$line) { throw 'MCP returned EOF before a response.' }
    $response = $line | ConvertFrom-Json
    if ($response.id -ne $Message.id -or $response.jsonrpc -ne '2.0') { throw 'Unexpected MCP response.' }
    return $response
}
try {
    $init = Exchange-Mcp @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{
        protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{ name = 'VoiceKeep-verification'; version = '1' }
    } }
    if ($init.result.protocolVersion -ne '2025-11-25') { throw 'Protocol negotiation failed.' }
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $process.StandardInput.Flush()
    $list = Exchange-Mcp @{ jsonrpc = '2.0'; id = 2; method = 'tools/list'; params = @{} }
    $expected = @('get_status', 'list_recordings', 'start_recording', 'stop_recording')
    if (@(Compare-Object $expected @($list.result.tools.name)).Count -ne 0) { throw 'Unexpected tool list.' }
    $invalid = Exchange-Mcp @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'start_recording'; arguments = @{} } }
    if (!$invalid.result.isError) { throw 'Invalid recording request was accepted.' }
    if ($CheckAutoStart) {
        # Starts an isolated GUI, but no recording: MCP permission is off by default.
        $denied = Exchange-Mcp @{ jsonrpc = '2.0'; id = 4; method = 'tools/call'; params = @{ name = 'get_status'; arguments = @{} } }
        if (!$denied.result.isError -or $denied.result.content[0].text -notmatch 'MCP連携が無効') {
            throw 'Auto-start or default permission check failed.'
        }
        Write-Output 'Auto-start and default-deny verified. Close the isolated VoiceKeep GUI with 終了.'
    }
    $process.StandardInput.Close()
    if (!$process.WaitForExit(10000)) { throw 'MCP did not exit after stdin EOF.' }
    $errorText = $stderr.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) { throw "MCP exited with $($process.ExitCode): $errorText" }
    $remaining = $process.StandardOutput.ReadToEndAsync().WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($remaining.Trim()) { throw 'Unexpected stdout after protocol responses.' }
    if (Test-Path -LiteralPath (Join-Path $fixture 'history.json')) { throw 'Unexpected recording history.' }
    Write-Output 'MCP EXE verification passed: initialize, four tools, invalid arguments, stdin EOF. No audio capture requested.'
}
finally {
    if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
}
