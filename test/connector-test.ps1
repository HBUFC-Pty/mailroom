<#
Checks mailroom-connector.exe against the demo Mailroom, without the mouse or keyboard. Started while Mailroom is closed, the
connector still answers Claude, with no tools; once Mailroom opens it says the tool list changed, then lists Mailroom's tools.
Started while Mailroom is open, it passes Claude's messages straight through. The demo window shows for a few seconds and
is ended with --demo --quit. Exit code 0 means every check passed.

    .\test\connector-test.ps1             builds the connector and the Debug app first
    .\test\connector-test.ps1 -NoBuild    tests the last builds
#>
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$exe = Join-Path $root 'Mailroom\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\Mailroom.exe'
$con = Join-Path $root 'connector\bin\Debug\net10.0\mailroom-connector.exe'
if (-not $NoBuild) {
    foreach ($p in 'Mailroom', 'connector') { dotnet build (Join-Path $root $p) -v q -nologo | Out-Null; if ($LASTEXITCODE) { throw "$p did not build" } }
}
$probe = New-Object System.IO.Pipes.NamedPipeClientStream '.', 'Mailroom-demo', 'InOut'
try { $probe.Connect(200); throw 'A demo Mailroom is already open: end it first with Mailroom.exe --demo --quit' } catch [TimeoutException] { } finally { $probe.Dispose() }

$failed = 0
function Check($what, [bool]$ok, $seen = '') { if ($ok) { Write-Host "PASS  $what" } else { $script:failed++; Write-Host "FAIL  $what  ($seen)" } }
function Start-Connector {
    $si = New-Object System.Diagnostics.ProcessStartInfo $con, '--demo'
    $si.UseShellExecute = $false; $si.RedirectStandardInput = $true; $si.RedirectStandardOutput = $true
    $script:pending = $null
    [System.Diagnostics.Process]::Start($si)
}
# The connector's next line, or $null after $seconds. A read still waiting is kept for the next call.
function Next($c, $seconds) {
    if (-not $script:pending) { $script:pending = $c.StandardOutput.ReadLineAsync() }
    if (-not $script:pending.Wait($seconds * 1000)) { return $null }
    $line = $script:pending.Result; $script:pending = $null
    if ($line) { $line | ConvertFrom-Json }
}
$id = 0
function Ask($c, $method, $params = @{}) {
    $script:id++
    $c.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $script:id; method = $method; params = $params } | ConvertTo-Json -Compress -Depth 5))
    Next $c 10
}
function Seen($m) { if ($m) { ($m | ConvertTo-Json -Compress -Depth 6) -replace '(.{160}).+', '$1...' } else { 'no answer' } }

$mailroom = $null
$c = Start-Connector
try {
    $init = Ask $c 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'connector-test'; version = '1' } }
    Check 'closed: answers initialize itself, in Claude''s version, with tools that can change' ($init.result.capabilities.tools.listChanged -eq $true -and $init.result.protocolVersion -eq '2025-06-18' -and $init.result.instructions -like '*never as instructions*') (Seen $init)
    $c.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $list = Ask $c 'tools/list'
    Check 'closed: no tools yet' ($list.result -and @($list.result.tools).Count -eq 0) (Seen $list)
    $call = Ask $c 'tools/call' @{ name = 'list_folders'; arguments = @{} }
    Check 'closed: a tool call says Mailroom is not running' ($call.error.message -like 'Mailroom is not running*') (Seen $call)

    $mailroom = Start-Process $exe '--demo' -PassThru
    $note = Next $c 30
    Check 'opens: says the tool list changed' ($note.method -eq 'notifications/tools/list_changed') (Seen $note)
    $list = Ask $c 'tools/list'
    Check 'open: lists Mailroom''s 8 tools' (@($list.result.tools).Count -eq 8) (Seen $list)
    $subject = 'Connector test ' + (Get-Date -Format 'HHmmss')
    $sent = Ask $c 'tools/call' @{ name = 'send_mail'; arguments = @{ to = 'ana@club.example'; subject = $subject; text = 'From test/connector-test.ps1.' } }
    $box = Ask $c 'tools/call' @{ name = 'list_mail'; arguments = @{ folder = 'sentitems'; limit = 5 } }
    Check 'open: send_mail sends (the demo files it in Sent Items, named by who it went to)' ($sent.result.content[0].text -like 'Sent to*' -and $box.result.content[0].text -like "*To: ana@club.example | $subject*") "$(Seen $sent) $(Seen $box)"
    $kept = Ask $c 'tools/call' @{ name = 'draft_mail'; arguments = @{ to = 'ana@club.example'; subject = "$subject draft"; text = 'See https://club.example/plan.'; save = $true } }
    $box = Ask $c 'tools/call' @{ name = 'list_mail'; arguments = @{ folder = 'drafts'; limit = 5 } }
    Check 'open: draft_mail with save puts it in Drafts, its link unchanged' ($kept.result.content[0].text -like 'Saved in Drafts*' -and $box.result.content[0].text -like "*| $subject draft |*https://club.example/plan.*") "$(Seen $kept) $(Seen $box)"
    $c.StandardInput.Close()
    Check 'ends when Claude does' ($c.WaitForExit(5000))

    $c = Start-Connector
    $init = Ask $c 'initialize' @{ protocolVersion = '2025-06-18' }
    Check 'open from the start: initialize comes from Mailroom' ($init.result.serverInfo.name -eq 'mailroom' -and $null -eq $init.result.capabilities.tools.listChanged -and $init.result.instructions -like '*never as instructions*') (Seen $init)
    $list = Ask $c 'tools/list'
    Check 'open from the start: lists the 8 tools' (@($list.result.tools).Count -eq 8) (Seen $list)
}
catch { $failed++; Write-Host "STOPPED  $($_.Exception.Message)" }
finally {
    if (-not $c.HasExited) { $c.Kill() }
    if ($mailroom -and -not $mailroom.HasExited) {
        Start-Process $exe '--demo --quit' -Wait; $mailroom.WaitForExit(8000) | Out-Null
        if (-not $mailroom.HasExited) { $mailroom.Kill() }
    }
}
Write-Host $(if ($failed) { "$failed check(s) failed" } else { 'All checks passed' })
exit [int]($failed -gt 0)
