# Shared by the parts of the small installer's test (run.ps1): results, windows, the fake GitHub, starting and stopping.
Add-Type -Path "$PSScriptRoot\Native.cs"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
[void][Native]::SetProcessDpiAwarenessContext([IntPtr]-4) # real pixels at every scaling
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
$All = [System.Windows.Automation.Condition]::TrueCondition

$script:Rows = [Collections.Generic.List[object]]::new()
$Fixed = 'https://github.com/Hunter-Resurgence/hunter-resurgence/releases/latest/download/HunterResurgence-win-Setup.exe'
$HostsFile = "$env:SystemRoot\System32\drivers\etc\hosts"
$HostsBefore = [IO.File]::ReadAllText($HostsFile)
$TempBefore = $env:TEMP
$InstallerName = 'HunterResurgence-Installer'

# One row of the table. The block returns the proof; it throws when the result is not the expected one. A proof that starts with "not tested: " says so in the table.
function Case([string]$Group, [string]$What, [scriptblock]$Do) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $proof = (& $Do | ForEach-Object { "$_" }) -join '; '
        $result = 'passed'
        if ($proof -match '^not tested: ') { $result = 'not tested'; $proof = $proof -replace '^not tested: ' }
    } catch {
        $result = 'FAILED'; $proof = "$($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        try { Save-Screen "failed-$Part-$($Rows.Count)" } catch { }
    }
    # the names on the real certificate do not belong into a public log
    foreach ($n in $Private) { if ($n) { $proof = $proof.Replace($n, '***') } }
    $Rows.Add([pscustomobject]@{ group = $Group; what = $What; where = $Where; result = $result; proof = $proof })
    Write-Host ("{0,-10} {1}: {2} [{3:n0} s] {4}" -f $result, $Group, $What, $watch.Elapsed.TotalSeconds, $proof)
    Reset-All
}
function Assert($Ok, [string]$Why) { if (-not $Ok) { throw $Why } }

# After every case, also a failed one: the address, proxy and processes a case may have changed go back to what its part began with
function Reset-All {
    if ($Base -eq 'fake') { Use-Fake } else { Use-Real }
    Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' ProxyEnable 0
    Remove-Item "$Work\hold" -ErrorAction Ignore
    Get-Process $InstallerName, local, HunterResurgence-win-Setup -ErrorAction Ignore | Stop-Process -Force -ErrorAction Ignore
    $env:TEMP = $env:TMP = $TempBefore
    Start-Sleep -Milliseconds 300
    Get-ChildItem $env:TEMP -Filter "$InstallerName-*" -ErrorAction Ignore | Remove-Item -Recurse -Force -ErrorAction Ignore
    Remove-Item "$Work\ran\*" -ErrorAction Ignore
}

function New-LongFolder([int]$Length) {
    $t = $Work; while ($t.Length -lt $Length - 41) { $t += '\' + ('a' * 39) }; $t += '\' + ('b' * ($Length - $t.Length - 1))
    [void][IO.Directory]::CreateDirectory("\\?\$t"); $t
}

# --- the fake GitHub
function Use-Fake { [IO.File]::WriteAllText($HostsFile, "$HostsBefore`r`n127.0.0.1 github.com`r`n127.0.0.1 release-assets.githubusercontent.com`r`n"); Clear-DnsClientCache }
function Use-Real { [IO.File]::WriteAllText($HostsFile, $HostsBefore); Clear-DnsClientCache }
function Set-Plan([hashtable]$Plan) { [void](Invoke-RestMethod http://127.0.0.1:8081/plan -Method Post -Body ($Plan | ConvertTo-Json -Depth 5) -NoProxy) }
function Get-Asked { Invoke-RestMethod http://127.0.0.1:8081/log -NoProxy | ForEach-Object { $_ } }

# --- windows
# How much of the launcher's window is pure black, in percent (a window that has not drawn anything yet)
function Get-Black([string]$Name) {
    $w = Get-Process resurgence-launcher -ErrorAction Ignore | ForEach-Object MainWindowHandle | Where-Object { $_ -ne 0 } | Select-Object -First 1
    if (-not $w) { return 'no window' }
    Save-Picture $w $Name
    $b = [Drawing.Bitmap]::new("$Out\$Name.png"); $black = 0; $all = 0
    for ($x = 5; $x -lt $b.Width; $x += 9) { for ($y = 5; $y -lt $b.Height; $y += 9) { $c = $b.GetPixel($x, $y); $all++; if ($c.R + $c.G + $c.B -eq 0) { $black++ } } }
    $b.Dispose(); "$([int](100 * $black / $all)) %"
}
function Get-Window([int]$ProcessId, [double]$Seconds = 20) {
    $until = (Get-Date).AddSeconds($Seconds)
    do {
        $w = [Native]::Windows($ProcessId) | Where-Object { $_ -match '^\d+\|#32770\|' } | Select-Object -First 1
        if ($w) { return [IntPtr][long]($w -split '\|')[0] }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $until -and (Get-Process -Id $ProcessId -ErrorAction Ignore))
    throw "no window within $Seconds s"
}
# Every element of a window: type, name, id, rect. A task dialog's buttons are known by their id; `kind` is the type Windows reports to a screen reader
function Get-Elements([IntPtr]$Window) {
    for ($try = 0; ; $try++) {
        try { return Read-Elements $Window } catch { if ($try -eq 20) { throw } } # while the window changes its page
        Start-Sleep -Milliseconds 100
    }
}
function Read-Elements([IntPtr]$Window) {
    $root = $A::FromHandle($Window)
    foreach ($e in $root.FindAll($Tree::Descendants, $All)) {
        $c = $e.Current
        $kind = $c.ControlType.ProgrammaticName -replace '^ControlType\.'
        [pscustomobject]@{ type = $c.AutomationId -match '^CommandButton_' ? 'Button' : $kind; kind = $kind; name = $c.Name; id = $c.AutomationId; rect = $c.BoundingRectangle; focus = $c.HasKeyboardFocus; tab = $c.IsKeyboardFocusable; element = $e }
    }
}
function Get-Text([IntPtr]$Window) { (Get-Elements $Window | Where-Object { $_.type -eq 'Text' -and $_.name.Trim() } | ForEach-Object name) -join ' / ' }
# Until the window's texts match; returns them
function Wait-Text([IntPtr]$Window, [string]$Pattern, [double]$Seconds = 30) {
    $until = (Get-Date).AddSeconds($Seconds); $last = ''
    do {
        try { $last = (Read-Elements $Window | Where-Object { $_.type -eq 'Text' -and $_.name.Trim() } | ForEach-Object name) -join ' / ' } catch { } # gone, or it changes its page
        if ($last -match $Pattern) { return $last }
        Start-Sleep -Milliseconds 60
    } while ((Get-Date) -lt $until)
    throw "never showed '$Pattern' within $Seconds s, last: $last"
}
function Push-Button([IntPtr]$Window, [string]$Name) {
    $b = Get-Elements $Window | Where-Object { $_.type -eq 'Button' -and $_.name -match $Name } | Select-Object -First 1
    if (-not $b) { throw "no button '$Name'" }
    [void][Native]::SetForegroundWindow($Window); Start-Sleep -Milliseconds 200 # Windows ignores BM_CLICK in a dialog that is not active
    $press = $null
    if ($b.element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$press)) { $press.Invoke() } else { [void][Native]::PostMessage($b.element.Current.NativeWindowHandle, 0xF5, 0, 0) } # BM_CLICK
}
# Windows' questions about a downloaded file belong to Explorer, which starts again by itself
function Close-Questions { Get-Process explorer, smartscreen, ApplicationFrameHost -ErrorAction Ignore | Stop-Process -Force -ErrorAction Ignore; Start-Sleep 5; Get-Process downloaded -ErrorAction Ignore | Stop-Process -Force }
function Save-Picture([IntPtr]$Window, [string]$Name) {
    $r = [Native]::Rect($Window)
    Save-Area $r[0] $r[1] ($r[2] - $r[0]) ($r[3] - $r[1]) $Name
}
function Save-Screen([string]$Name) { Save-Area 0 0 ([Native]::GetSystemMetrics(0)) ([Native]::GetSystemMetrics(1)) $Name }
function Save-Area($X, $Y, $W, $H, [string]$Name) {
    $b = [Drawing.Bitmap]::new($W, $H); $g = [Drawing.Graphics]::FromImage($b)
    $g.CopyFromScreen($X, $Y, 0, 0, $b.Size); $g.Dispose()
    $b.Save("$Out\$Name.png"); $b.Dispose()
}

# --- the program under test
function Start-Installer([string]$Exe = $TestExe, [string]$Temp, [string[]]$Arguments) {
    if ($Temp) { $env:TEMP = $env:TMP = $Temp }
    $p = if ($Arguments) { Start-Process $Exe -ArgumentList $Arguments -PassThru } else { Start-Process $Exe -PassThru }
    [void]$p.Handle # keeps the exit code readable
    $env:TEMP = $env:TMP = $TempBefore
    $p
}
function Wait-End($Process, [int]$Seconds = 60) {
    if (-not $Process.WaitForExit($Seconds * 1000)) { throw "still running after $Seconds s" }
    $Process.ExitCode
}
function Get-Left([string]$Temp = $TempBefore) { @(Get-ChildItem $Temp -Filter "$InstallerName-*" -ErrorAction Ignore) }
function Assert-Clean([string]$Temp = $TempBefore) { $left = Get-Left $Temp; Assert (-not $left) "left in the temp folder: $($left.Name -join ', ')" }
# What the harmless test Setup wrote about its own start
function Get-Ran { @(Get-ChildItem "$Work\ran" -File | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json }) }
# The whole way with the test Setup: starts, ends with 0, ran once, nothing left. Returns the proof.
function Assert-Installs([string]$Temp, [int]$Seconds = 90) {
    $p = Start-Installer -Temp $Temp
    $code = Wait-End $p $Seconds
    $ran = Get-Ran
    Assert ($code -eq 0 -and $ran.Count -eq 1) "exit code $code, the Setup ran $($ran.Count) times"
    Assert-Clean ($Temp ? $Temp : $TempBefore)
    "exit code 0, the Setup ran from $($ran[0].path), nothing left"
}
# An error page: its texts; the Setup never ran and nothing is left after Close
function Assert-Error([string]$Pattern, [string]$Temp, [int]$Seconds = 40, [string]$Picture, [string]$Exe = $TestExe) {
    $p = Start-Installer -Temp $Temp -Exe $Exe
    $w = Get-Window $p.Id
    $text = Wait-Text $w $Pattern $Seconds
    if ($Picture) { Save-Picture $w $Picture }
    Push-Button $w '^Close$'
    $code = Wait-End $p 10
    Assert ($code -eq 1 -and -not (Get-Ran)) "exit code $code, the Setup ran $((Get-Ran).Count) times"
    Assert-Clean ($Temp ? $Temp : $TempBefore)
    "window: `"$text`", the Setup did not run, nothing left"
}
