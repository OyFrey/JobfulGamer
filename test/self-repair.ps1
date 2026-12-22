# Attacks a test copy of JobfulGamer the way forced uninstallers do, and checks that it repairs itself.
# Run as administrator, after "build.cmd test":  powershell -ExecutionPolicy Bypass -File test\self-repair.ps1
# Everything here uses the name JobfulGamerTest, so an installed JobfulGamer is left alone.
param([string]$Out = '')
$N = 'JobfulGamerTest'
$dir = "$env:ProgramFiles\$N"; $exe = "$dir\$N.exe"
$svcKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$N"
$uninst = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$N"
$run = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$soft = "HKLM:\SOFTWARE\$N"
$smKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$built = Join-Path $PSScriptRoot "..\bin\$N.exe" | Resolve-Path | ForEach-Object Path
$script:failed = 0

function Say($t) { Write-Output $t; if ($Out) { Add-Content -LiteralPath $Out -Value $t -Encoding utf8 } }
function Check($what, [bool]$ok) { if (!$ok) { $script:failed++ }; Say ("  {0}  {1}" -f $(if ($ok) { 'ok  ' } else { 'FAIL' }), $what) }
function Ask($pipe, $req) {
    $c = New-Object IO.Pipes.NamedPipeClientStream('.', $pipe, 'InOut')
    try { $c.Connect(2000); $b = [Text.Encoding]::UTF8.GetBytes("$req`n"); $c.Write($b, 0, $b.Length); $c.Flush()
          $r = New-Object IO.StreamReader($c); $a = @(); while (($l = $r.ReadLine()) -ne $null -and $l -ne '.') { $a += $l }; $a -join "`n" }
    catch { '' } finally { $c.Dispose() }
}
function SvcPid { (Get-CimInstance Win32_Service -Filter "Name='$N'").ProcessId }
function Healthy {
    $k = Get-ItemProperty $svcKey -ErrorAction SilentlyContinue
    $k -and !$k.DeleteFlag -and $k.Start -eq 2 -and (SvcPid) -and (Ask $N 'status') -match 'tokens='
}
function Whole {
    (Healthy) -and (Test-Path $exe) -and (Test-Path $uninst) -and (Get-ItemProperty $run).$N -and
    (Test-Path "$env:windir\System32\Tasks\${N}Guard") -and
    !(@('config.txt', 'played.txt', 'state.txt') | Where-Object { !(Test-Path "$dir\$_") })
}
function WaitFor($seconds, $test) { $t = [Diagnostics.Stopwatch]::StartNew(); while ($t.Elapsed.TotalSeconds -lt $seconds) { if (& $test) { return [math]::Round($t.Elapsed.TotalSeconds, 1) }; Start-Sleep -Milliseconds 500 }; return -1 }
function CheckRepaired($seconds, $oldPid) {
    $t = WaitFor $seconds { Whole }
    Check "everything is back (after $t s)" ($t -ge 0)
    if ($oldPid) { Check 'the service was really recreated (new process)' ((SvcPid) -ne $oldPid) }
    $s = Ask $N 'status'
    Check 'tokens and streak kept' ($s -match 'tokens=7' -and $s -match 'streak=3')
    Check 'the app and its limit kept' ($s -match 'app\|dummy\|Dummy\|\d+\|45\|0\|45\|')
}
function Queue { @((Get-ItemProperty $smKey -ErrorAction SilentlyContinue).PendingFileRenameOperations) }

Add-Type -Namespace T -Name K -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool MoveFileEx(string a, IntPtr b, int f);'
$queueBefore = Queue
$realBefore = Ask 'JobfulGamer' 'status'
$realPid = (Get-CimInstance Win32_Service -Filter "Name='JobfulGamer'").ProcessId

try {
    Say 'Install'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $today = Get-Date -Format 'yyyy-MM-dd'
    Set-Content "$dir\config.txt" "reset_hour=0`r`nremove_after_hours=72`r`n`r`n[app dummy]`r`nname=Dummy`r`nexe=JGTestDummy.exe`r`nlimit_minutes=45" -Encoding ascii
    Set-Content "$dir\state.txt" "tokens=7`r`nstreak=3`r`nawarded=$today" -Encoding ascii
    $res = "$env:TEMP\jgt-result.txt"
    Start-Process $built -ArgumentList "--install `"$res`" 0" -Wait
    Check "installer says: $(Get-Content $res -ErrorAction SilentlyContinue)" ((Get-Content $res -Raw) -match '^OK')
    Remove-Item $res -ErrorAction SilentlyContinue
    CheckRepaired 15

    Say 'Attack 1: what IObit Uninstaller did (disable, delete service, rename program, delete entries and saved tokens)'
    $p = SvcPid
    sc.exe config $N start= disabled | Out-Null; sc.exe delete $N | Out-Null
    Rename-Item $exe "${N}_IObitDel.exe"
    Remove-Item $uninst -Recurse; Remove-Item "$dir\state.txt", "$dir\state.bak"; Remove-ItemProperty $soft State
    Check 'the damage is real' (!(Whole))
    CheckRepaired 45 $p

    Say 'Attack 2: every file, the registry copy, the tray entry and the guard task deleted'
    $p = SvcPid
    schtasks.exe /delete /tn "${N}Guard" /f | Out-Null
    Remove-ItemProperty $run $N
    Rename-Item $exe 'gone.bin'
    Get-ChildItem $dir | Where-Object { $_.Name -match 'config|played|state' } | Remove-Item
    Remove-Item $soft -Recurse
    Check 'the damage is real' (!(Whole))
    CheckRepaired 45

    Say 'Attack 3: files queued for deletion at the next restart'
    foreach ($f in $exe, "$dir\config.txt", $dir) { [T.K]::MoveFileEx($f, [IntPtr]::Zero, 4) | Out-Null }
    Check 'the files are queued' ((Queue).Count -eq $queueBefore.Count + 6)
    $t = WaitFor 20 { (Queue).Count -eq $queueBefore.Count }
    Check "taken out of the queue (after $t s)" ($t -ge 0)
    Check "other programs' queue entries are unchanged" ((Compare-Object $queueBefore (Queue) -SyncWindow 0) -eq $null)

    Say 'Attack 4: service deleted and every process killed, then the guard task runs'
    $p = SvcPid
    sc.exe delete $N | Out-Null; Get-Process $N | Stop-Process -Force
    Start-Sleep 2
    Check 'the service is gone' (!(Get-Service $N -ErrorAction SilentlyContinue))
    schtasks.exe /run /tn "${N}Guard" | Out-Null
    CheckRepaired 45 $p

    Say "Attack 5: the service's registry key deleted directly"
    $p = SvcPid
    Remove-Item $svcKey -Recurse -Force
    CheckRepaired 60 $p

    Say 'Normal removal: must still work, and stay gone'
    (Get-Content "$dir\config.txt") -replace 'remove_after_hours=.*', 'remove_after_hours=0' | Set-Content "$dir\config.txt" -Encoding ascii
    Stop-Process -Id (SvcPid) -Force
    Check 'Windows restarts a killed wall' ((WaitFor 20 { Healthy }) -ge 0)
    $a = Ask $N 'uninstall'
    Check "asked to remove it: $($a -replace "`n", ' ')" ($a -match '^ok')
    $t = WaitFor 90 { !(Get-Service $N -ErrorAction SilentlyContinue) -and !(Test-Path $dir) }
    Check "gone (after $t s)" ($t -ge 0)
    Start-Sleep 5
    Check 'nothing left behind' (!(Get-Process $N -ErrorAction SilentlyContinue) -and !(Test-Path $svcKey) -and !(Test-Path $uninst) -and !(Test-Path $soft) -and
        !(Get-ItemProperty $run).$N -and !(Test-Path "$env:windir\System32\Tasks\${N}Guard"))
}
catch { $script:failed++; Say "FAIL  the test stopped: $($_ | Out-String)" }
finally {
    if (Test-Path "$dir\log.txt") { Say '--- log of the test copy'; Get-Content "$dir\log.txt" | ForEach-Object { Say "  $_" } }
    # whatever happened above, leave no test copy behind
    schtasks.exe /delete /tn "${N}Guard" /f 2>&1 | Out-Null
    sc.exe delete $N 2>&1 | Out-Null
    Get-Process $N -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 1
    Remove-Item $uninst, $soft -Recurse -ErrorAction SilentlyContinue
    Remove-ItemProperty $run $N -ErrorAction SilentlyContinue
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
}
if ($realBefore) {
    Say 'The installed JobfulGamer was left alone'
    Check 'same process, still answering' ((Get-CimInstance Win32_Service -Filter "Name='JobfulGamer'").ProcessId -eq $realPid -and (Ask 'JobfulGamer' 'status') -match 'tokens=')
}
Say $(if ($script:failed) { "$($script:failed) check(s) FAILED" } else { 'All checks passed' })
exit $script:failed
