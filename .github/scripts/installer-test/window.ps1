# The window: languages, scaling, small screens, keyboard only, names for a screen reader. local.exe (examples/local.rs) shows the shipped window in a chosen language against its own server.
$Base = 'fake'; Use-Fake
$Languages = [regex]::Matches((Get-Content -Raw "$Repo\native\installer\src\texts.rs"), '(?m)^        language: "([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
# every page: name, fault of local.exe, how it is told from the progress page (a button more), special settings
$Pages = [ordered]@{ progress = 'slow'; broken = 'cut'; unreachable = 'missing'; disk = 'huge'; refused = 'none'; blocked = 'none' }

# What does not fit: outside the window or the screen, buttons over each other, a button narrower than its text. Empty when all fits.
function Get-Misfit([IntPtr]$Window) {
    $r = [Native]::Rect($Window); $dpi = [Native]::GetDpiForWindow($Window)
    $width = [Native]::GetSystemMetrics(0); $height = [Native]::GetSystemMetrics(1)
    if ($r[0] -lt 0 -or $r[1] -lt 0 -or $r[2] -gt $width -or $r[3] -gt $height) { "window $($r -join ',') outside the screen's ${width}x$height" }
    $e = @(Get-Elements $Window | Where-Object { $_.type -in 'Text', 'Button', 'ProgressBar' -and $_.name -and $_.rect.Width -gt 0 })
    if (@($e | Where-Object type -EQ Text).Count -lt 2) { 'fewer than two texts found' }
    foreach ($x in $e) { if ($x.rect.Left -lt $r[0] -or $x.rect.Right -gt $r[2] -or $x.rect.Bottom -gt $r[3]) { "'$($x.name)' reaches out of the window" } }
    $font = [Drawing.Font]::new('Segoe UI', [float](12 * $dpi / 96), [Drawing.GraphicsUnit]::Pixel)
    $buttons = @($e | Where-Object { $_.type -eq 'Button' -and $_.id -match '^CommandButton' })
    if (-not $buttons) { 'no buttons found' }
    foreach ($b in $buttons) {
        $needs = [System.Windows.Forms.TextRenderer]::MeasureText($b.name, $font, [Drawing.Size]::Empty, 'NoPadding').Width
        if ($needs -gt $b.rect.Width) { "button '$($b.name)' needs $needs, has $($b.rect.Width)" }
        foreach ($c in $buttons) { if ($c -ne $b -and [System.Windows.Rect]::Intersect($b.rect, $c.rect).Width -gt 1) { "'$($b.name)' lies over '$($c.name)'" } }
    }
    $font.Dispose()
}
# Shows one page and returns what does not fit; the size of the window goes to $script:Size
function Test-Page([string]$Language, [string]$Page, [string]$Picture) {
    $signer = $Page -eq 'refused' ? '"somebody else"' : '"ci publisher"'
    $p = Start-Installer -Exe $LocalExe -Temp ($Page -eq 'blocked' ? "$Work\nowhere" : '') -Arguments 'install', ($Page -eq 'progress' ? "$Work\medium.exe" : "$Work\good.exe"), $signer, '"ci ours"', $Language, $Pages[$Page]
    try {
        $w = Get-Window $p.Id
        for ($i = 0; $i -lt 300; $i++) {
            $buttons = @(Get-Elements $w | Where-Object { $_.id -match '^CommandButton' })
            if ($Page -eq 'progress' -and (Get-Text $w) -match '1\.2\.3' -or $buttons.Count -eq 3) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($i -eq 300) { return 'the page never came' }
        Start-Sleep -Milliseconds 200
        $r = [Native]::Rect($w); $script:Size = "$($r[2] - $r[0])x$($r[3] - $r[1])"
        if ($Picture) { Save-Picture $w $Picture }
        Get-Misfit $w
    } finally { if (-not $p.HasExited) { $p.Kill() }; Get-Left | Remove-Item -Recurse -Force -ErrorAction Ignore }
}

foreach ($page in $Pages.Keys) {
    Case 'Languages, 100 %' "All $($Languages.Count) languages: page '$page'" {
        $bad = @(); $sizes = @()
        foreach ($l in $Languages) { $m = @(Test-Page $l $page "$l-$page"); $sizes += $Size; if ($m) { $bad += "${l}: $($m -join ', ')" } }
        Assert (-not $bad) ($bad -join ' | ')
        "nothing cut off, all inside the screen ($([Native]::GetSystemMetrics(0))x$([Native]::GetSystemMetrics(1))); windows from $(($sizes | Sort-Object)[0]) to $(($sizes | Sort-Object)[-1]); pictures <language>-$page"
    }
}

$modes = [Native]::Modes(); $first = "$([Native]::GetSystemMetrics(0))x$([Native]::GetSystemMetrics(1))"
Write-Host "screen sizes here: $($modes -join ' ')"
foreach ($s in @('1024x768', 100), @('1024x768', 125), @('1366x768', 125), @('1920x1080', 150), @('1920x1080', 175), @('2560x1440', 200), @('3840x2160', 250), @('3840x2160', 300)) {
    Case 'Scaling' "$($s[1]) % at $($s[0]), all languages, the longest page and the progress page" {
        $screen = $s[0] -split 'x'
        if ($s[0] -notin $modes) { return "not tested: this PC's screen has no $($s[0]) (it has $($modes -join ', '))" }
        $e = [Native]::SetMode($screen[0], $screen[1]); if ($e) { return "not tested: Windows refused the screen size ($e)" }
        Start-Sleep 1
        $why = [Native]::SetScale($s[1]); if ($why) { return "not tested: $why" }
        Start-Sleep 2
        $bad = @(); $dpi = 0
        foreach ($l in $Languages) {
            foreach ($page in 'refused', 'progress') { $m = @(Test-Page $l $page ($l -in 'en', 'de', 'ru', 'fi' ? "$($s[1])-$($s[0])-$l-$page" : '')); if ($m) { $bad += "$l ${page}: $($m -join ', ')" } }
        }
        Assert (-not $bad) ($bad -join ' | ')
        "nothing cut off, all inside the screen; last window $Size"
    }
}
$screen = $first -split 'x'; [void][Native]::SetScale(100); [void][Native]::SetMode($screen[0], $screen[1]); Start-Sleep 1

# --- the shipped exe from here on
Case 'Keyboard only' 'Tab reaches every button of an error page, Enter and Space press them, Esc closes' {
    Set-Plan @{ file = "$Work\good.exe"; always = @{ status = 404 } }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w "can't be reached")
    [void][Native]::SetForegroundWindow($w); Start-Sleep -Milliseconds 300
    $order = @()
    for ($i = 0; $i -lt 4; $i++) { $order += $A::FocusedElement.Current.Name; [System.Windows.Forms.SendKeys]::SendWait('{TAB}'); Start-Sleep -Milliseconds 200 }
    Assert (($order | Select-Object -Unique).Count -eq 3 -and $order[3] -eq $order[0]) "order: $($order -join ' > ')"
    while ($A::FocusedElement.Current.Name -ne 'Try again') { [System.Windows.Forms.SendKeys]::SendWait('{TAB}'); Start-Sleep -Milliseconds 200; if ($i++ -gt 12) { throw 'Try again never had the focus' } }
    $before = (Get-Asked).Count; [System.Windows.Forms.SendKeys]::SendWait(' '); Start-Sleep 2; [void](Wait-Text $w "can't be reached")
    Assert ((Get-Asked).Count -gt $before) 'Space on Try again asked nothing'
    $mid = (Get-Asked).Count; $focus = $A::FocusedElement.Current.Name; [System.Windows.Forms.SendKeys]::SendWait('{ENTER}'); Start-Sleep 2; [void](Wait-Text $w "can't be reached")
    Assert ((Get-Asked).Count -gt $mid) "Enter on '$focus' asked nothing"
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); $code = Wait-End $p 5
    "Tab order: $($order -join ' > '); Space and Enter tried again, Esc ended it (exit code $code)"
}
Case 'Keyboard only' 'Esc during the download cancels' {
    Set-Plan @{ file = "$Work\good.exe"; rate = 400000 }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w '[12] of 4 MB'); [void][Native]::SetForegroundWindow($w); Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); $code = Wait-End $p 5; Assert ($code -eq 1) "exit code $code"; Assert-Clean; 'ended, nothing left'
}
Case 'Screen reader' 'Every text, button and picture has a name and buttons are buttons (what Narrator and NVDA read through UI Automation)' {
    Set-Plan @{ file = "$Work\good.exe"; rate = 400000 }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w '[12] of 4 MB')
    # read by Windows PowerShell: the reader of PowerShell 7 calls every classic control a pane
    $read = 'Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes; $A = [Windows.Automation.AutomationElement]; $A::FromHandle([IntPtr]WINDOW).FindAll("Descendants", [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $c = $_.Current; "$($c.ControlType.ProgrammaticName -replace ".*\.")|$($c.AutomationId)|$($c.Name -replace "\s+", " ")" }'.Replace('WINDOW', "$w")
    $list = @(powershell.exe -NoProfile -EncodedCommand ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($read))) | ForEach-Object { $type, $id, $name = $_ -split '\|', 3; [pscustomobject]@{ type = $type; id = $id; name = $name } })
    Push-Button $w '^Cancel$'; [void](Wait-End $p 10)
    $seen = ($list | ForEach-Object { "$($_.type) '$($_.name)'" }) -join ', '
    $button = $list | Where-Object id -EQ 'CommandButton_2'
    Assert ($button.type -eq 'Button' -and $button.name -eq 'Cancel') "Cancel is read as $($button.type) '$($button.name)'; all: $seen"
    Assert ($list.name -match '[12] of 4 MB') "the amount is not read: $seen"
    $nameless = $list | Where-Object { $_.type -in 'Text', 'Button', 'Image' -and -not $_.name.Trim() }; Assert (-not $nameless) "without a name: $($nameless.id); all: $seen"
    $seen
}
Case 'Buttons' '"Open the download page" opens it in the browser' {
    Set-Plan @{ file = "$Work\good.exe"; always = @{ status = 404 } }
    $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w "can't be reached")
    Push-Button $w '^Open the download page$'
    for ($i = 0; -not ($b = Get-CimInstance Win32_Process | Where-Object { $_.Name -ne 'pwsh.exe' -and $_.CommandLine -match 'hunter-resurgence\.com/download' } | Select-Object -First 1) -and $i -lt 40; $i++) { Start-Sleep -Milliseconds 250 }
    $still = Get-Text $w; Push-Button $w '^Close$'; [void](Wait-End $p 10)
    Get-Process msedge, chrome, firefox -ErrorAction Ignore | Stop-Process -Force -ErrorAction Ignore
    Assert ($b -and $still -match "can't be reached") 'no browser with the address'; "$($b.Name) got the address, the window stayed open"
}
Case 'Language of Windows' 'A Windows user with German as display language sees German (shipped exe)' {
    if (-not (Get-Command Install-Language -ErrorAction Ignore)) { return 'not tested: this Windows cannot install a language from a script' }
    $job = Start-Job { Install-Language de-DE }; if (-not (Wait-Job $job -Timeout 2400)) { Stop-Job $job; return 'not tested: Windows did not finish installing German within 40 minutes' }
    $name = 'german'; $password = 'Aa1!' + [guid]::NewGuid().ToString('N').Substring(0, 12)
    New-LocalUser $name -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null; Add-LocalGroupMember -SID S-1-5-32-545 -Member $name
    $id = [Native]::StartAs($name, $password, 'reg.exe add "HKCU\Control Panel\Desktop" /v PreferredUILanguages /t REG_MULTI_SZ /d de-DE /f', $Work); Wait-Process -Id $id -ErrorAction Ignore
    Set-Plan @{ file = "$Work\good.exe"; always = @{ status = 404 } }
    $id = [Native]::StartAs($name, $password, "`"$TestExe`"", $Work); $w = Get-Window $id
    $text = Wait-Text $w '404'; Save-Picture $w 'windows-in-german'; Push-Button $w '^Schließen$'
    Assert ($text -match 'Herunterladen|Download|GitHub' -and $text -notmatch "can't") "shows: $text"; "window: `"$text`""
}
