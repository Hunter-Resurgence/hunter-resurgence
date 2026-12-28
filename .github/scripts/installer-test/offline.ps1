# Without a network. Last: a mistake here cuts the runner off, so Windows switches the network on again by itself after five minutes.
$Base = 'real'; Use-Real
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
    Case 'Connection' 'Network card off in the middle of a real download from GitHub, on again 5 s later' {
        # GitHub is too fast for a runner: a proxy on this PC slows it to 3 MB/s
        Set-Plan @{ real = $true; rate = 3000000 }
        $internet = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
        Set-ItemProperty $internet ProxyServer '127.0.0.1:8888'; Set-ItemProperty $internet ProxyEnable 1
        try {
            $p = Start-Installer -Exe $RealExe; $w = Get-Window $p.Id
            $seen = @(Wait-Text $w '(?s)Downloading.*\b([5-9]|1\d) of \d\d+ MB' 60)
            $adapters | ForEach-Object { Disable-NetAdapter $_ -Confirm:$false }
            Start-Sleep 5; $seen += Get-Text $w; Set-Network $true
            for ($i = 0; $i -lt 1200 -and -not (Get-Process HunterResurgence-win-Setup -ErrorAction Ignore); $i++) {
                try { $t = Get-Text $w } catch { continue }
                if ($t -match 'The download stopped') { $seen += $t; Push-Button $w '^Continue$'; Start-Sleep 1 }
                if ($t -match "can't be reached|failed the check") { throw "ended with: $t" }
                Start-Sleep -Milliseconds 100
            }
            Assert (Get-Process HunterResurgence-win-Setup -ErrorAction Ignore) "stuck at: $t"
            "seen: $($seen -join ' > '); then the rest came, the file passed the check and the Setup started"
        } finally { Set-ItemProperty $internet ProxyEnable 0; Get-Process HunterResurgence-win-Setup -ErrorAction Ignore | Stop-Process -Force; Set-Network $true }
    }
} finally { Get-NetAdapter | Enable-NetAdapter -Confirm:$false; Unregister-ScheduledTask installertest -Confirm:$false }
