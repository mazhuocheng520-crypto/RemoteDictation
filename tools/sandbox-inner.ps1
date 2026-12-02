# Runs inside Windows Sandbox (started by sandbox-test.ps1). Writes results to C:\rd\out, then shuts the sandbox down.
$out = 'C:\rd\out'; $run = 'C:\rd-run'
try {
    New-Item -ItemType Directory $run, "$out\hold", "$out\integration" -Force | Out-Null
    Copy-Item 'C:\rd\bin\RemoteDictation.exe' $run
    $exe = Join-Path $run 'RemoteDictation.exe'
    Start-Process $exe -ArgumentList '--self-test', "$out\unit.json" -Wait
    Start-Process $exe -ArgumentList '--hold-smoke', "$out\hold" -Wait
    Start-Process $exe -ArgumentList '--integration-test', "$out\integration" -Wait
} catch { $_ | Out-String | Set-Content "$out\inner-error.txt" }
finally {
    'done' | Set-Content "$out\done.txt"
    shutdown.exe /s /t 3
}
