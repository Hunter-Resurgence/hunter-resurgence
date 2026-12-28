# The real way: the build that trusts the published Setup, the real GitHub, the real launcher.
$Root = "$env:LOCALAPPDATA\HunterResurgence"
$Latest = $State.latest -replace '^v'; $Previous = $State.previous -replace '^v'
$UninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HunterResurgence'
$Base = 'real'; Use-Real

function Get-Version([string]$At = $Root) { if (Test-Path "$At\current\sq.version") { ([xml](Get-Content -Raw "$At\current\sq.version")).package.metadata.version } }
function Stop-Launcher { Get-Process resurgence-launcher -ErrorAction Ignore | Stop-Process -Force; Start-Sleep 2 }
function Remove-Launcher {
    Stop-Launcher
    if (Test-Path "$Root\Update.exe") { $p = Start-Process "$Root\Update.exe" -ArgumentList '--uninstall', '--silent' -Wait -PassThru; Start-Sleep 3; $p.ExitCode }
}
function Get-Shortcuts { @(Get-ChildItem ([Environment]::GetFolderPath('Desktop')), ([Environment]::GetFolderPath('StartMenu')), ([Environment]::GetFolderPath('CommonStartMenu')) -Recurse -Filter '*Hunter Resurgence*.lnk' -ErrorAction Ignore | ForEach-Object FullName) }
# Runs the small installer and presses what the Setup asks. Returns what was seen.
function Invoke-Real([string]$Press = 'none', [int]$Seconds = 240, [string]$Picture, [string]$Temp) {
    $p = Start-Installer -Exe $RealExe -Temp $Temp; $seen = [Collections.Generic.List[string]]::new(); $until = (Get-Date).AddSeconds($Seconds)
    while (-not $p.HasExited) {
        if ((Get-Date) -gt $until) { Save-Screen "stuck-$Picture"; throw "still running after $Seconds s, saw: $($seen -join ' > ')" }
        foreach ($owner in @($p.Id) + @(Get-Process HunterResurgence-win-Setup -ErrorAction Ignore | ForEach-Object Id)) {
            foreach ($line in [Native]::Windows($owner)) {
                $h, $class, $title = $line -split '\|', 3
                try { $e = @(Get-Elements ([IntPtr][long]$h)) } catch { continue }
                $text = ($e | Where-Object { $_.type -eq 'Text' -and $_.name.Trim() } | Select-Object -First 1).name
                $buttons = @($e | Where-Object { $_.type -eq 'Button' -and $_.id -notmatch 'Close|Minimize|Maximize' } | ForEach-Object name)
                $what = ($owner -eq $p.Id ? '' : 'Setup: ') + ($text ?? "($title)") + ($owner -ne $p.Id -and $buttons ? " [$($buttons -join ' | ')]" : '')
                if ($what -notin $seen) {
                    $seen.Add($what)
                    if ($Picture) { Save-Screen "$Picture-$($seen.Count)" }
                    if ($owner -ne $p.Id -and $buttons -match $Press) { Start-Sleep 1; Push-Button ([IntPtr][long]$h) $Press; $seen.Add("pressed $($buttons -match $Press | Select-Object -First 1)") }
                }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    Assert ($p.ExitCode -eq 0) "exit code $($p.ExitCode), saw: $($seen -join ' > ')"
    Assert-Clean
    "saw: $($seen -join ' > ')"
}
function Assert-Launcher { for ($i = 0; -not (Get-Process resurgence-launcher -ErrorAction Ignore) -and $i -lt 60; $i++) { Start-Sleep -Milliseconds 500 }; Assert (Get-Process resurgence-launcher -ErrorAction Ignore) 'the launcher does not run'; 'the launcher started by itself' }

[void](Remove-Launcher)
Case 'For comparison' 'The normal Setup alone on the same PC: the launcher''s window afterwards' {
    $p = Start-Process "$Work\latest\HunterResurgence-win-Setup.exe" -PassThru; Assert ($p.WaitForExit(240000)) 'still running after 240 s'
    Assert-Launcher; Start-Sleep 12; $a = Get-Black 'normal-launcher-12s'; Start-Sleep 33; $b = Get-Black 'normal-launcher-45s'
    [void](Remove-Launcher); "installed $Latest; black part of its window: $a after 12 s, $b after 45 s"
}
Case 'For comparison' 'What Windows shows for the published normal Setup, marked as downloaded' {
    # no pictures and no text of the windows: they can name the publisher
    $file = "$Work\normal.exe"; Copy-Item "$Work\latest\HunterResurgence-win-Setup.exe" $file
    Set-Content $file -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://github.com/x"
    $before = [Native]::Windows(0); Start-Process explorer.exe $file; Start-Sleep 10
    $classes = [Native]::Windows(0) | Where-Object { $_ -notin $before } | ForEach-Object { ($_ -split '\|')[1] }
    $runs = [bool](Get-Process normal, resurgence-launcher -ErrorAction Ignore)
    if (-not $runs) { Close-Questions }
    for ($i = 0; (Get-Process normal -ErrorAction Ignore) -and $i -lt 120; $i++) { Start-Sleep 1 }
    [void](Remove-Launcher); "after 10 s: the Setup $($runs ? 'runs without a question' : 'does not run, Windows shows a warning'); windows: $($classes -join ', ')"
}
Case 'Real install' 'Fresh PC, published Setup from the real GitHub' {
    Invoke-Real -Picture 'real-fresh'
    Assert ((Get-Version) -eq $Latest) "installed $(Get-Version), the newest is $Latest"; "installed $(Get-Version), the newest release"
    Assert-Launcher; Start-Sleep 12; $a = Get-Black 'small-launcher-12s'; Start-Sleep 33; $b = Get-Black 'small-launcher-45s'; "black part of the launcher's window: $a after 12 s, $b after 45 s"
}
Case 'After the install' 'Shortcuts' { $s = Get-Shortcuts; Assert $s 'none'; $s | ForEach-Object { $_ -replace [regex]::Escape($env:USERPROFILE), '~' } }
Case 'After the install' 'Entry in Installed apps' { $u = Get-ItemProperty $UninstallKey; Assert ($u.DisplayVersion -eq $Latest -and $u.UninstallString) "entry: $u"; "$($u.DisplayName) $($u.DisplayVersion), $($u.EstimatedSize / 1024 -as [int]) MB" }
Case 'After the install' 'Invite link hunter-resurgence:// starts the launcher' {
    Stop-Launcher
    $command = (Get-ItemProperty 'HKCU:\Software\Classes\hunter-resurgence\shell\open\command').'(default)'
    Start-Process 'hunter-resurgence://open'; Assert-Launcher; "registered: $($command -replace [regex]::Escape($env:USERPROFILE), '~')"
}
Case 'Over an install' 'Same version, launcher running' {
    Assert (Get-Process resurgence-launcher -ErrorAction Ignore) 'no launcher runs'
    Invoke-Real -Press 'Repair|Update' -Picture 'real-same'
    Assert ((Get-Version) -eq $Latest) "installed $(Get-Version)"; "installed $(Get-Version)"; Assert-Launcher
}
Case 'Over an install' 'Same version, the question answered with no' {
    Stop-Launcher
    Invoke-Real -Press 'Cancel|No' -Picture 'real-same-no'
    Assert ((Get-Version) -eq $Latest) "installed $(Get-Version)"; "still $(Get-Version)"
}
Case 'Over an install' 'Older version, launcher closed' {
    [void](Remove-Launcher)
    Start-Process "$Work\previous\HunterResurgence-win-Setup.exe" -ArgumentList '--silent' -Wait; Stop-Launcher
    Assert ((Get-Version) -eq $Previous) "before: $(Get-Version)"
    "before: $(Get-Version)"; Invoke-Real -Press 'Repair|Update' -Picture 'real-older'
    Assert ((Get-Version) -eq $Latest) "installed $(Get-Version)"; "after: $(Get-Version)"
}
Case 'Over an install' 'Another program of the same player runs on (stands in for the running game)' {
    # the game is not on a runner: what is tested is that neither program ends or touches a program outside the launcher's folder
    Copy-Item "$env:SystemRoot\System32\PING.EXE" "$Work\game.exe"; $game = Start-Process "$Work\game.exe" -ArgumentList '-t', '127.0.0.1' -PassThru -WindowStyle Hidden
    Invoke-Real -Press 'Repair|Update'
    $alive = -not $game.HasExited; Stop-Process $game -ErrorAction Ignore
    Assert $alive 'it was ended'; 'it kept running; the real game was not running (none on this PC)'
}
Case 'Self-update' 'Installed by the small installer, then a newer release: the launcher updates itself' {
    [void](Remove-Launcher)
    # the fake GitHub offers the previous published release as the newest one
    Use-Fake; Set-Plan @{ file = "$Work\previous\HunterResurgence-win-Setup.exe"; version = $Previous }
    try { Invoke-Real | Out-Null } finally { Use-Real }
    Assert ((Get-Version) -eq $Previous) "installed $(Get-Version)"
    "the small installer installed $(Get-Version)"
    Stop-Launcher; Start-Process "$Root\current\resurgence-launcher.exe"
    for ($i = 0; $i -lt 120; $i++) { $line = Select-String "downloaded $([regex]::Escape($Latest))" (Get-ChildItem $env:APPDATA, $env:LOCALAPPDATA -Recurse -Filter launcher.log -ErrorAction Ignore | ForEach-Object FullName) -ErrorAction Ignore | Select-Object -Last 1; if ($line) { break }; Start-Sleep 1 }
    Assert $line 'the launcher never wrote that it downloaded the update'
    Save-Screen 'real-self-update'
    Stop-Launcher; Start-Process "$Root\current\resurgence-launcher.exe"
    for ($i = 0; (Get-Version) -ne $Latest -and $i -lt 60; $i++) { Start-Sleep 1 }
    Assert ((Get-Version) -eq $Latest) "still $(Get-Version)"; "its log: '$($line.Line.Trim())'; after the next start: $(Get-Version)"
}
Case 'Uninstall' 'Everything the Setup made is gone' {
    Start-Sleep 5; $code = Remove-Launcher
    $left = @(Get-ChildItem $Root -Recurse -File -ErrorAction Ignore | ForEach-Object { $_.FullName -replace [regex]::Escape($Root) })
    Assert ($code -eq 0 -and -not (Test-Path $UninstallKey) -and -not (Get-Shortcuts) -and -not (Test-Path 'HKCU:\Software\Classes\hunter-resurgence') -and -not (Test-Path "$Root\current")) "exit code $code, entry $(Test-Path $UninstallKey), shortcuts $(Get-Shortcuts), link $(Test-Path 'HKCU:\Software\Classes\hunter-resurgence')"
    "exit code 0; no entry, shortcuts or link; files left in the launcher's folder: $($left.Count) $(($left | Select-Object -First 5) -join ', ')"
}

foreach ($n in 200, 240) {
    Case 'Temp folder' "Very long path ($n characters, the file's path $($n + 75)), published Setup: installs, or its error is seen and nothing stays" {
        $t = New-LongFolder $n; $p = Start-Installer -Exe $RealExe -Temp $t; $said = @()
        for ($i = 0; -not $p.HasExited -and $i -lt 400; $i++) {
            foreach ($h in Get-Process HunterResurgence-win-Setup -ErrorAction Ignore | ForEach-Object { [Native]::Windows($_.Id) } | ForEach-Object { [IntPtr][long]($_ -split '\|')[0] }) {
                $text = try { Get-Text $h } catch { '' }
                if ($text -and $text -notmatch '^Installing') { $said += $text; try { Push-Button $h '^OK$' } catch { } }
            }
            Start-Sleep -Milliseconds 300
        }
        Assert $p.HasExited "still running, the Setup said: $said"; Assert-Clean $t; Assert ($said -or (Get-Version) -eq $Latest) 'neither installed nor an error'
        $said ? "the Setup itself does not work there and says: $($said | Select-Object -Unique); after OK the small installer ended too, nothing left" : "installed $Latest"
    }
    [void](Remove-Launcher)
}

$Password = 'Aa1!' + [guid]::NewGuid().ToString('N').Substring(0, 12)
foreach ($u in 'Олена Лис', 'Zoë Größe') {
    Case 'Real install' "Fresh install by a Windows user without admin rights: $u" {
        New-LocalUser $u -Password (ConvertTo-SecureString $Password -AsPlainText -Force) | Out-Null; Add-LocalGroupMember -SID S-1-5-32-545 -Member $u
        $p = Get-Process -Id ([Native]::StartAs($u, $Password, "`"$RealExe`"", $Work))
        Assert ($p.WaitForExit(240000)) 'still running after 240 s'
        $at = "$env:SystemDrive\Users\$u\AppData\Local"; for ($i = 0; -not (Get-Process resurgence-launcher -ErrorAction Ignore) -and $i -lt 40; $i++) { Start-Sleep -Milliseconds 500 }
        Save-Screen "real-user-$($u.Length)"
        $runs = @(Get-CimInstance Win32_Process -Filter "Name='resurgence-launcher.exe'" | Where-Object { (Invoke-CimMethod $_ -MethodName GetOwner).User -eq $u }).Count
        Stop-Launcher
        Assert ((Get-Version "$at\HunterResurgence") -eq $Latest -and $runs) "installed '$(Get-Version "$at\HunterResurgence")', launcher processes $runs"
        Assert-Clean "$at\Temp"; "installed $(Get-Version "$at\HunterResurgence") in the user's own folder, the launcher ran as this user, nothing left in temp"
    }
}
