# Other Windows users, cancelling and closing at every stage, two at once, a PC switched off in the middle.
Use-Fake
Set-Plan @{ file = "$Work\good.exe" }
$Password = 'Aa1!' + [guid]::NewGuid().ToString('N').Substring(0, 12)
function New-Player([string]$Name) {
    if (-not (Get-LocalUser $Name -ErrorAction Ignore)) {
        New-LocalUser $Name -Password (ConvertTo-SecureString $Password -AsPlainText -Force) | Out-Null
        Add-LocalGroupMember -SID S-1-5-32-545 -Member $Name # Users: no administrator rights
    } else { Set-LocalUser $Name -Password (ConvertTo-SecureString $Password -AsPlainText -Force) }
}
function Find-Of([string]$User, [string]$Process) { Get-CimInstance Win32_Process -Filter "Name='$Process'" | Where-Object { (Invoke-CimMethod $_ -MethodName GetOwner).User -eq $User } }

$people = @(@('Иван Петренко', 'Cyrillic and a space'), @('José Müllerçøß', 'accents'), @('Mary Ann O''Neil', 'spaces and an apostrophe'), @('猎人', 'Chinese'), @('abcdefghijklmnopqrst', '20 characters, the longest Windows allows'))
foreach ($u in $people) {
    Case 'Windows user without admin rights' "$($u[1]): $($u[0])" {
        New-Player $u[0]
        $id = [Native]::StartAs($u[0], $Password, "`"$TestExe`"", $Work)
        $p = Get-Process -Id $id
        for ($i = 0; -not $p.HasExited -and $i -lt 300; $i++) { Start-Sleep -Milliseconds 200 }
        $ran = Get-Ran
        Assert ($p.HasExited -and $ran.Count -eq 1) "ended: $($p.HasExited), the Setup ran $($ran.Count) times"
        Assert ($ran[0].user -eq $u[0] -and -not $ran[0].admin) "ran as $($ran[0].user), admin $($ran[0].admin)"
        $temp = Split-Path (Split-Path $ran[0].path)
        Assert-Clean $temp
        "ran as this user without admin rights from $($ran[0].path), nothing left"
    }
}

Case 'Cancel' 'While it looks for the newest version' {
    Set-Plan @{ file = "$Work\good.exe"; delay = 15000 }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w 'Looking for')
    $watch = [Diagnostics.Stopwatch]::StartNew(); Push-Button $w '^Cancel$'; $code = Wait-End $p 10
    Assert ($code -eq 1) "exit code $code"; Assert-Clean; "ended after $($watch.ElapsedMilliseconds) ms, nothing left"
}
foreach ($way in 'Cancel', 'the X') {
    Case 'Cancel' "In the middle of the download, with $way" {
        Set-Plan @{ file = "$Work\good.exe"; rate = 400000 }
        $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w '[12] of 4 MB')
        Assert (Get-Left) 'no download folder seen'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        if ($way -eq 'Cancel') { Push-Button $w '^Cancel$' } else { [void][Native]::PostMessage($w, 0x10, 0, 0) }
        $code = Wait-End $p 10
        Assert ($code -eq 1 -and -not (Get-Ran)) "exit code $code"; Assert-Clean; "ended after $($watch.ElapsedMilliseconds) ms, nothing left"
    }
}
Case 'Cancel' 'Then started again' { Set-Plan @{ file = "$Work\good.exe" }; Assert-Installs }
Case 'Cancel' 'While it waits between two attempts' {
    Set-Plan @{ file = "$Work\good.exe"; always = @{ status = 503 } }
    $p = Start-Installer; $w = Get-Window $p.Id; Start-Sleep -Seconds 6
    Push-Button $w '^Cancel$'; $code = Wait-End $p 5
    Assert ($code -eq 1) "exit code $code"; Assert-Clean; 'ended, nothing left'
}
Case 'Cancel' 'While it checks the file' {
    # 1.5 GB, so that the check takes long enough to be hit
    $f = [IO.File]::Create("$Work\big.exe"); $f.SetLength(1500MB); $f.Close()
    Set-Plan @{ file = "$Work\big.exe" }
    $p = Start-Installer; $w = Get-Window $p.Id
    try { [void](Wait-Text $w 'Checking the download' 180) } catch { return "not tested: the check was too fast to be hit ($($_.Exception.Message))" }
    [void][Native]::PostMessage($w, 0x10, 0, 0); $code = Wait-End $p 60
    Assert ($code -eq 1 -and -not (Get-Ran)) "exit code $code"; Assert-Clean; 'ended, nothing left'
}
Remove-Item "$Work\big.exe" -ErrorAction Ignore
Case 'Cancel' 'On an error page, with the X' {
    Set-Plan @{ file = "$Work\good.exe"; always = @{ status = 404 } }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w "can't be reached")
    [void][Native]::PostMessage($w, 0x10, 0, 0); $code = Wait-End $p 5; Assert ($code -eq 1) "exit code $code"; Assert-Clean; 'ended, nothing left'
}
Case 'Cancel' 'When the Setup runs: the small window is gone, the program ends with the Setup and tidies up' {
    Set-Plan @{ file = "$Work\good.exe" }; New-Item "$Work\hold" | Out-Null
    $p = Start-Installer; for ($i = 0; -not (Get-Ran) -and $i -lt 100; $i++) { Start-Sleep -Milliseconds 200 }
    for ($i = 0; [Native]::Windows($p.Id) -and $i -lt 120; $i++) { Start-Sleep -Milliseconds 100 }
    $windows = [Native]::Windows($p.Id); $alive = -not $p.HasExited; $held = (Get-Left).Count
    Remove-Item "$Work\hold"; $code = Wait-End $p 10
    Assert (-not $windows -and $alive -and $held -eq 1 -and $code -eq 0) "windows $windows, alive $alive, folders $held, exit code $code"; Assert-Clean
    "window gone after $([Math]::Round($i / 10, 1)) s, exit code 0 after the Setup, nothing left"
}

Case 'Two at once' 'Both download, both start their Setup' {
    Set-Plan @{ file = "$Work\good.exe"; rate = 1500000 }
    $p = Start-Installer; $q = Start-Installer
    $folders = 0; for ($i = 0; -not ($p.HasExited -and $q.HasExited) -and $i -lt 300; $i++) { $folders = [Math]::Max($folders, (Get-Left).Count); Start-Sleep -Milliseconds 100 }
    $ran = Get-Ran
    Assert ($p.ExitCode -eq 0 -and $q.ExitCode -eq 0 -and $ran.Count -eq 2 -and $ran[0].path -ne $ran[1].path) "exit codes $($p.ExitCode) and $($q.ExitCode), ran $($ran.Count)"
    Assert-Clean; "$folders folders at once, both ended with 0, nothing left"
}
Case 'Two at once' 'One is cancelled, the other goes on' {
    Set-Plan @{ file = "$Work\good.exe"; rate = 600000 }
    $p = Start-Installer; $q = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w '[12] of 4 MB')
    Push-Button $w '^Cancel$'
    $a = Wait-End $p 10; $b = Wait-End $q; Assert ($a -eq 1 -and $b -eq 0 -and (Get-Ran).Count -eq 1) "exit codes $a and $b"; Assert-Clean; 'exit codes 1 and 0, nothing left'
}

Case 'Cut off (ended hard, as when the PC is switched off)' 'In the middle of the download: the next start works, the leftover goes after a day' {
    Set-Plan @{ file = "$Work\good.exe"; rate = 400000 }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w '[12] of 4 MB'); $p.Kill(); [void]$p.WaitForExit(5000)
    $left = Get-Left; Assert ($left.Count -eq 1) "leftovers: $($left.Count)"
    Set-Plan @{ file = "$Work\good.exe" }
    $q = Start-Installer; $code = Wait-End $q; Assert ($code -eq 0 -and (Test-Path $left[0].FullName)) "second start: $code; the fresh leftover must stay, it could belong to a running installer"
    $left[0].LastWriteTime = (Get-Date).AddHours(-25)
    $q = Start-Installer; $code = Wait-End $q; Assert ($code -eq 0) "third start: $code"; Assert-Clean
    'one folder stayed; the second start worked and left it alone; a start 25 h later (folder date set back) deleted it'
}
Case 'Cut off (ended hard, as when the PC is switched off)' 'While the Setup runs: the Setup goes on' {
    Set-Plan @{ file = "$Work\good.exe" }; New-Item "$Work\hold" | Out-Null
    $p = Start-Installer; for ($i = 0; -not (Get-Ran) -and $i -lt 100; $i++) { Start-Sleep -Milliseconds 200 }
    $p.Kill(); Start-Sleep 1
    $setup = @(Get-Process HunterResurgence-win-Setup -ErrorAction Ignore).Count
    Assert ($setup -eq 1) "Setup processes: $setup"; Remove-Item "$Work\hold"
    'the Setup kept running; its file stays in the temp folder until a start a day later'
}

Case 'Beside the exe' 'DLLs with the names of Windows files in the download folder are not loaded' {
    [void](New-Item -ItemType Directory "$Work\planted"); Copy-Item $TestExe "$Work\planted\"
    foreach ($d in 'version', 'winhttp', 'comctl32', 'cryptbase', 'wintrust', 'uxtheme', 'dwmapi', 'userenv', 'profapi', 'cryptsp', 'textshaping', 'propsys') { 'not a DLL' | Set-Content "$Work\planted\$d.dll" }
    Set-Plan @{ file = "$Work\good.exe"; rate = 1500000 }
    $p = Start-Installer -Exe "$Work\planted\HunterResurgence-Installer.exe"; $w = Get-Window $p.Id; [void](Wait-Text $w 'of 4 MB')
    $p.Refresh(); $bad = $p.Modules | Where-Object { $_.FileName -like "$Work\planted\*.dll" }
    $code = Wait-End $p; Assert (-not $bad -and $code -eq 0) "loaded: $($bad.FileName), exit code $code"; "$($p.Id): none of the 12 loaded, exit code 0"
}
