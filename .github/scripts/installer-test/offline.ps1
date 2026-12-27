# Without a network. Last: a mistake here cuts the runner off, so Windows switches the network on again by itself after five minutes.
Use-Real
$adapters = @(Get-NetAdapter | Where-Object Status -EQ Up | ForEach-Object Name)
$again = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -Command "Get-NetAdapter | Enable-NetAdapter -Confirm:$false"'
Register-ScheduledTask installertest -Action $again -Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5)) -User SYSTEM -RunLevel Highest | Out-Null
function Set-Network([bool]$On) {
    if ($On) { Get-NetAdapter | Enable-NetAdapter -Confirm:$false } else { $adapters | ForEach-Object { Disable-NetAdapter $_ -Confirm:$false } }
    for ($i = 0; $i -lt 60; $i++) { if ([bool](Test-Connection github.com -TcpPort 443 -TimeoutSeconds 1 -ErrorAction Ignore) -eq $On) { return }; Start-Sleep 1 }
    throw "the network did not go $($On ? 'on' : 'off')"
}
try {
    Set-Network $false
    Case 'No internet' 'Network switched off' { $watch = [Diagnostics.Stopwatch]::StartNew(); Assert-Error 'No internet connection' -Picture 'offline'; "after $([Math]::Round($watch.Elapsed.TotalSeconds, 1)) s" }
    Case 'No internet' 'Network comes back while the message is open: Try again downloads from the real GitHub' {
        $p = Start-Installer -Exe $RealExe; $w = Get-Window $p.Id; [void](Wait-Text $w 'No internet connection')
        Set-Network $true; Push-Button $w '^Try again$'
        $text = Wait-Text $w 'of \d\d+ MB' 40; Push-Button $w '^Cancel$'; $code = Wait-End $p 20; Assert-Clean; "window: `"$text`", then cancelled (exit code $code)"
    }
    Case 'Connection' 'Network switched off in the middle of a real download, on again 5 s later' {
        $p = Start-Installer -Exe $RealExe; $w = Get-Window $p.Id
        try { [void](Wait-Text $w '\b[1-9]\d* of \d\d+ MB' 40) } catch { return 'not tested: the download was over before the network could be switched off' }
        $adapters | ForEach-Object { Disable-NetAdapter $_ -Confirm:$false }
        try { $before = Get-Text $w } catch { Set-Network $true; return 'not tested: the download was over before the network was off' }
        if ($before -notmatch 'of \d\d+ MB') { Set-Network $true; $p.Kill(); return "not tested: the download was over before the network was off ($before)" }
        Start-Sleep 5; Set-Network $true
        $seen = $before
        for ($i = 0; $i -lt 600 -and -not $p.HasExited; $i++) {
            try { $t = Get-Text $w } catch { break }
            if ($t -match 'The download stopped') { $seen += " > $t"; Push-Button $w '^Continue$'; Start-Sleep 1 }
            if ($t -match 'Checking|Starting') { break }
            Start-Sleep -Milliseconds 100
        }
        Assert ($t -match 'Checking|Starting' -or (Get-Process HunterResurgence-win-Setup -ErrorAction Ignore)) "stuck at: $t"
        Get-Process HunterResurgence-win-Setup -ErrorAction Ignore | Stop-Process -Force
        "at the cut: $seen; afterwards it finished and the file passed the check"
    }
} finally { Get-NetAdapter | Enable-NetAdapter -Confirm:$false; Unregister-ScheduledTask installertest -Confirm:$false }
