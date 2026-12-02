# Runs the isolated tests inside Windows Sandbox, so they never touch the real desktop, mouse, keyboard or clipboard.
# Usage (after build.ps1):
#   powershell -ExecutionPolicy Bypass -File tools\sandbox-test.ps1         # logic tests, fully in the background (no window)
#   powershell -ExecutionPolicy Bypass -File tools\sandbox-test.ps1 -Full   # also UI tests; these need a desktop, so a sandbox window opens for 1-2 minutes
# Needs the Windows Sandbox feature. The sandbox has no network, no clipboard sharing, and is discarded when it closes.
param([switch]$Full, [int]$TimeoutSec = 600)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\RemoteDictation.exe'
if (-not (Test-Path $exe)) { throw "Build first: $exe not found." }
if (-not (Test-Path "$env:windir\System32\WindowsSandbox.exe")) { throw 'Windows Sandbox is not enabled on this PC.' }
if (Get-Process WindowsSandboxRemoteSession, WindowsSandboxClient -ErrorAction SilentlyContinue) { throw 'A Windows Sandbox is already open; close it first (only one can run at a time).' }

$work = Join-Path $env:TEMP ('RemoteDictation-sandbox-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$out = Join-Path $work 'out'; $bin = Join-Path $work 'bin'
New-Item -ItemType Directory $out, $bin | Out-Null
Copy-Item $exe $bin
Copy-Item (Join-Path $PSScriptRoot 'sandbox-inner.ps1') $bin

$logon = if ($Full) { '<LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\rd\bin\sandbox-inner.ps1</Command></LogonCommand>' } else { '' }
$config = @"
<Configuration>
  <Networking>Disable</Networking>
  <VGpu>Disable</VGpu>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <AudioInput>Disable</AudioInput>
  <MappedFolders>
    <MappedFolder><HostFolder>$bin</HostFolder><SandboxFolder>C:\rd\bin</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$out</HostFolder><SandboxFolder>C:\rd\out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  $logon
</Configuration>
"@

if ($Full) {
    $wsb = Join-Path $work 'test.wsb'; $config | Set-Content -Path $wsb -Encoding UTF8
    Write-Host 'Starting Windows Sandbox with a window (UI tests need a desktop; about 1-2 minutes)...'
    Start-Process $wsb
    $done = Join-Path $out 'done.txt'; $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while (-not (Test-Path $done) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
    if (-not (Test-Path $done)) { Write-Host "Timed out after $TimeoutSec s. Partial output: $out"; exit 2 }
} else {
    # 后台模式：不开窗口，只跑逻辑测试（以系统身份在沙盒里执行，跑完立即关掉沙盒）。
    if (-not (Get-Command wsb.exe -ErrorAction SilentlyContinue)) { throw 'wsb.exe (Windows Sandbox CLI) not found; use -Full instead.' }
    Write-Host 'Starting Windows Sandbox in the background (no window)...'
    $id = ((wsb start --config $config --raw | Out-String) | ConvertFrom-Json).Id
    try { wsb exec --id $id -c 'cmd /c C:\rd\bin\RemoteDictation.exe --self-test C:\rd\out\unit.json' -r System | Out-Null }
    finally { wsb stop --id $id | Out-Null }
}

$failed = 0
function Show-Results([string]$name, [string]$file) {
    if (-not (Test-Path $file)) { Write-Host "$name : no result file"; $script:failed++; return }
    $tests = @((Get-Content $file -Raw | ConvertFrom-Json).tests)
    $bad = @($tests | Where-Object { -not $_.passed })
    Write-Host ("{0} : {1}/{2} passed" -f $name, ($tests.Count - $bad.Count), $tests.Count)
    foreach ($t in $bad) { Write-Host "   FAILED: $($t.name) $($t.error)" }
    $script:failed += $bad.Count
}
Show-Results 'unit' (Join-Path $out 'unit.json')
if ($Full) {
    Show-Results 'hold-smoke' (Join-Path $out 'hold\hold-results.json')
    Show-Results 'integration' (Join-Path $out 'integration\integration-results.json')
    Get-ChildItem $out -Recurse -Filter ui-error.txt | ForEach-Object { Write-Host "ui-error ($($_.Directory.Name)):"; Get-Content $_.FullName | Select-Object -First 5 }
}
Write-Host "Results folder: $out"
if ($failed -gt 0) { exit 1 } else { exit 0 }
