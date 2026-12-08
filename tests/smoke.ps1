# End-to-end smoke test on Windows: runs the published service in console mode,
# talks to it over the named pipe exactly like the tray app does, backs up, restores.
param([string]$PublishDir = "publish")
$ErrorActionPreference = "Stop"

$root = Join-Path $env:RUNNER_TEMP "tvsmoke"
Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
$src = New-Item -ItemType Directory "$root\src" -Force
New-Item -ItemType Directory "$root\src\sub" -Force | Out-Null
Set-Content "$root\src\a.txt" "verze 1" -NoNewline
Set-Content "$root\src\sub\b.txt" "béčko" -NoNewline -Encoding utf8
$env:TIMEVAULT_DATA = "$root\data"

$svc = Start-Process -FilePath (Join-Path $PublishDir "TimeVault.Service.exe") -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput "$root\svc.out" -RedirectStandardError "$root\svc.err"

function Call($cmd, $payload = $null) {
    $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'TimeVault.Service.v1', [System.IO.Pipes.PipeDirection]::InOut)
    $p.Connect(10000)
    $w = New-Object System.IO.StreamWriter($p, (New-Object System.Text.UTF8Encoding($false))); $w.AutoFlush = $true
    $r = New-Object System.IO.StreamReader($p)
    $w.WriteLine((@{ command = $cmd; payload = $payload } | ConvertTo-Json -Depth 20 -Compress))
    $resp = $r.ReadLine() | ConvertFrom-Json
    $p.Dispose()
    if (-not $resp.ok) { throw "$cmd failed: $($resp.error)" }
    return $resp.payload
}

function WaitJob($expectedAttempts) {
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        $st = (Call "getStatus").jobs[0]
        if (-not $st.running -and $st.lastResult -ne "None" -and $st.lastAttemptUtc -ne $script:lastAttempt) { $script:lastAttempt = $st.lastAttemptUtc; return $st }
    }
    throw "job did not finish"
}

try {
    Start-Sleep 3
    $status = Call "getStatus"
    Write-Host "Service version $($status.version)"

    $cfg = @{
        targets = @(@{ id = "t1"; name = "local"; path = "$root\nas" }, @{ id = "t2"; name = "second"; path = "$root\nas2" })
        jobs    = @(
            @{ id = "j1"; name = "Smoke"; sourcePath = "$root\src"; targetIds = @("t1"); mode = "Timeline"; useShadowCopy = $true; schedule = @{ kind = "Manual" } },
            @{ id = "j2"; name = "Secret"; sourcePath = "$root\src"; targetIds = @("t1", "t2"); mode = "Timeline"; useShadowCopy = $false;
               encryption = @{ enabled = $true; newPassword = "smoke-heslo" }; verifyEveryDays = 1; verifyReadPercent = 100; schedule = @{ kind = "Manual" } },
            @{ id = "j3"; name = "Mirror"; sourcePath = "$root\src"; targetIds = @("t2"); mode = "Mirror"; mirrorDeleteMode = "Archive"; schedule = @{ kind = "Manual" } }
        )
    }
    Call "saveConfig" $cfg | Out-Null
    $script:lastAttempt = $null

    Call "runNow" @{ jobId = "j1" } | Out-Null
    $st = WaitJob
    Write-Host "Run 1: $($st.lastResult) – $($st.lastMessage)"
    if ($st.lastResult -ne "Success") { throw "first backup failed" }

    Set-Content "$root\src\a.txt" "verze 2" -NoNewline
    Remove-Item "$root\src\sub\b.txt"
    Call "runNow" @{ jobId = "j1" } | Out-Null
    $st = WaitJob
    Write-Host "Run 2: $($st.lastResult) – $($st.lastMessage)"

    $snaps = @(Call "listSnapshots" @{ jobId = "j1" })
    Write-Host "Snapshots: $($snaps.Count)"
    if ($snaps.Count -ne 2) { throw "expected 2 snapshots" }
    $oldest = $snaps[-1].id

    $changes = @(Call "changes" @{ jobId = "j1"; snapshotId = $snaps[0].id })
    Write-Host "Changes in newest: $($changes.Count)"
    if ($changes.Count -ne 2) { throw "expected 2 changes" }

    Call "restore" @{ jobId = "j1"; snapshotId = $oldest; destination = "$root\restore"; conflict = "Overwrite" } | Out-Null
    for ($i = 0; $i -lt 40 -and -not (Test-Path "$root\restore\sub\b.txt"); $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep 1
    $a = Get-Content "$root\restore\a.txt" -Raw
    $b = Get-Content "$root\restore\sub\b.txt" -Raw -Encoding utf8
    Write-Host "Restored: a='$a' b='$b'"
    if ($a -ne "verze 1" -or $b -ne "béčko") { throw "restore content mismatch" }

    # ---- v2: encrypted job to two targets + verification, mirror job, pause
    function WaitJobId($id) {
        for ($i = 0; $i -lt 120; $i++) {
            Start-Sleep -Milliseconds 500
            $st = (Call "getStatus").jobs | Where-Object { $_.jobId -eq $id }
            if (-not $st.running -and $st.lastResult -ne "None") { return $st }
        }
        throw "job $id did not finish"
    }
    Call "runNow" @{ jobId = "j2"; tag = "smoke" } | Out-Null
    $s2 = WaitJobId "j2"
    Write-Host "Encrypted job: $($s2.lastResult) – $($s2.lastMessage)"
    if ($s2.lastResult -ne "Success") { throw "encrypted backup failed" }
    if (@($s2.targets).Count -ne 2) { throw "expected 2 target states" }
    foreach ($t in $s2.targets) { Write-Host "  target $($t.targetId): stored $($t.storedBytes) B, verify $($t.lastVerifyResult) – $($t.lastVerifyMessage)"; if ($t.lastVerifyResult -ne "Success") { throw "verify failed" } }
    $plain = Get-ChildItem "$root\nas\Secret" -Recurse -File | ForEach-Object { [IO.File]::ReadAllText($_.FullName) } | Select-String -SimpleMatch "verze" 
    if ($plain) { throw "plain text found in encrypted repository" }
    $snaps2 = @(Call "listSnapshots" @{ jobId = "j2"; targetId = "t2" })
    Write-Host "Encrypted snapshots on t2: $($snaps2.Count), tag '$($snaps2[0].tag)'"

    Call "runNow" @{ jobId = "j3" } | Out-Null
    $s3 = WaitJobId "j3"
    Write-Host "Mirror job: $($s3.lastResult) – $($s3.lastMessage)"
    if (-not (Test-Path "$root\nas2\Mirror\a.txt")) { throw "mirror file missing" }

    Call "setPause" @{ untilUtc = (Get-Date).ToUniversalTime().AddHours(1).ToString("o") } | Out-Null
    if (-not (Call "getStatus").pausedUntilUtc) { throw "pause not set" }
    Call "setPause" | Out-Null

    $hist = @(Call "getRunHistory" @{ limit = 100 })
    Write-Host "History records: $($hist.Count)"
    $drives = @(Call "listDrives")
    Write-Host "Drives: $($drives.Count)"
    $log = Call "getLog"
    $vss = ($log -split "`n") | Where-Object { $_ -match "VSS" } | Select-Object -First 3
    Write-Host "VSS log: $vss"

    $tray = Start-Process -FilePath (Join-Path $PublishDir "TimeVault.exe") -PassThru
    Start-Sleep 6
    if ($tray.HasExited) { throw "tray app exited with code $($tray.ExitCode)" }
    Write-Host "Tray app is running"
    Stop-Process $tray -Force

    Write-Host "SMOKE TEST OK"
}
finally {
    Stop-Process $svc -Force -ErrorAction SilentlyContinue
    Get-ChildItem "$root\data\logs" -ErrorAction SilentlyContinue | ForEach-Object { Get-Content $_.FullName }
    Get-Content "$root\svc.err" -ErrorAction SilentlyContinue
}
