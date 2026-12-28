# The small installer in a virtual machine with an old or a client Windows (job `vm` of the workflow installer-test): what a runner cannot show.
# C:\installer-test holds the programs the job `vm-files` made and the newest published Setup. Restarts Windows once in the middle of a download; the second part runs after the sign-in.
param([Parameter(Mandatory)][ValidateSet('first', 'second')][string]$Part)
$ErrorActionPreference = 'Stop'
$Work = 'C:\installer-test'; $Out = "$Work\out"; $Share = '\\host.lan\Data'
# at the sign-in after the restart the network can take a while
for ($i = 0; -not (Test-Path $Share); $i++) {
    if ($i -eq 30) { throw 'only for the virtual machine of the job `vm`: this trusts a test certificate, uninstalls the launcher and restarts Windows' }
    Start-Sleep 2
}
$TestExe = "$Work\test\HunterResurgence-Installer.exe"; $LocalExe = "$Work\local.exe"
$Setup = "$Work\latest\HunterResurgence-win-Setup.exe"
$v = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$Where = "virtual machine, $($v.ProductName) build $($v.CurrentBuild).$($v.UBR)"
foreach ($d in 'ran', 'out') { [void](New-Item -ItemType Directory -Force "$Work\$d") }
$c = (Get-AuthenticodeSignature $Setup).SignerCertificate
$Private = foreach ($n in @(@($c.SubjectName, '2.5.4.3'), @($c.IssuerName, '2.5.4.10'))) { ($n[0].EnumerateRelativeDistinguishedNames() | Where-Object { $_.GetSingleElementType().Value -eq $n[1] } | Select-Object -First 1).GetSingleElementValue() }
. "$PSScriptRoot\common.ps1"
$Root = "$env:LOCALAPPDATA\HunterResurgence"
$Base = 'real'

try {
    if ($Part -eq 'first') {
        Import-Certificate -FilePath "$Work\ca.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        for ($i = 0; -not (Test-Connection github.com -TcpPort 443 -TimeoutSeconds 2 -ErrorAction Ignore) -and $i -lt 60; $i++) { Start-Sleep 2 }
        Case 'This Windows' 'Shipped exe: starts, finds the newest release on the real GitHub over https, downloads all of it; the test build then refuses the published Setup' {
            $p = Start-Installer; $w = Get-Window $p.Id; $mid = Wait-Text $w 'of \d\d+ MB' 60; Save-Picture $w 'vm-download'
            $end = Wait-Text $w 'failed the check' 600; Push-Button $w '^Close$'; $code = Wait-End $p 20; Assert-Clean
            "window: `"$mid`", then `"$end`", exit code $code, nothing left"
        }
        Case 'This Windows' 'Published Setup through the installer''s window (local.exe): installs the real launcher' {
            $p = Start-Installer -Exe $LocalExe -Arguments 'install', $Setup, "`"$($Private[0])`"", "`"$($Private[1])`"", 'en', 'none'
            for ($i = 0; -not $p.HasExited -and $i -lt 100; $i++) { if ($i % 10 -eq 5) { Save-Screen "vm-setup-$i" }; Start-Sleep 3 }
            Assert ($p.HasExited -and $p.ExitCode -eq 0) "ended: $($p.HasExited), exit code $($p.ExitCode)"; Assert-Clean
            Assert (Test-Path "$Root\current\resurgence-launcher.exe") 'the launcher is not installed'
            Start-Sleep 20; Save-Screen 'vm-launcher'
            $runs = @(Get-Process resurgence-launcher -ErrorAction Ignore).Count
            "installed; launcher processes after 20 s: $runs (picture vm-launcher)"
        }
        Case 'Uninstall' 'Uninstall of that launcher' {
            Get-Process resurgence-launcher -ErrorAction Ignore | Stop-Process -Force; Start-Sleep 2
            $p = Start-Process "$Root\Update.exe" -ArgumentList '--uninstall', '--silent' -Wait -PassThru; Start-Sleep 5
            Assert ($p.ExitCode -eq 0 -and -not (Test-Path "$Root\current")) "exit code $($p.ExitCode)"; 'exit code 0, program folder gone'
        }
        Case 'Windows warning' 'What Windows shows for the unsigned test build, marked as downloaded' {
            Copy-Item $TestExe "$Work\downloaded.exe"
            Set-Content "$Work\downloaded.exe" -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://github.com/x"
            $before = [Native]::Windows(0); Start-Process explorer.exe "$Work\downloaded.exe"; Start-Sleep 15; Save-Screen 'vm-downloaded-mark'
            $new = [Native]::Windows(0) | Where-Object { $_ -notin $before }; Close-Questions
            "windows after 15 s: $(($new | ForEach-Object { ($_ -split '\|', 2)[1] }) -join ', ') (picture vm-downloaded-mark)"
        }
        # a real restart in the middle
        $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w 'of \d\d+ MB' 60)
        Set-Content "$Work\before-restart.txt" "$(Get-Text $w) | $((Get-Left).Name -join ', ')"
        Set-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce installertest "`"$PSHOME\pwsh.exe`" -ExecutionPolicy Bypass -File `"$PSCommandPath`" second"
        Copy-Item "$Out\*" $Share -Force
        ConvertTo-Json @($Rows) | Set-Content "$Share\rows-vm-first.json"
        Restart-Computer -Force
        exit 0
    }
    Start-Sleep 20
    Case 'Cut off' 'Windows restarted in the middle of a download' {
        $before = Get-Content "$Work\before-restart.txt"; $left = Get-Left
        $p = Start-Installer; $w = Get-Window $p.Id; $end = Wait-Text $w 'failed the check' 600; Push-Button $w '^Close$'; $code = Wait-End $p 20
        $left | ForEach-Object { $_.LastWriteTime = (Get-Date).AddHours(-25) }
        $p = Start-Installer; $w = Get-Window $p.Id; [void](Wait-Text $w 'of \d\d+ MB' 60); Push-Button $w '^Cancel$'; [void](Wait-End $p 20); Assert-Clean
        "at the restart: $before; after it: $($left.Count) folder left, nothing starts by itself; a new start downloaded everything (`"$end`"); $($left ? 'a start 25 h later (folder date set back) deleted the leftover' : 'the clean-up of a leftover is not tested here: this Windows left none')"
    }
    $modes = [Native]::Modes(); $languages = 'en', 'de', 'ru', 'fi', 'pt-BR'
    foreach ($s in @('1024x768', 100), @('1920x1080', 150), @('2560x1440', 200), @('3840x2160', 300)) {
        Case 'Scaling' "$($s[1]) % at $($s[0]): pictures of the longest page in $($languages -join ', ')" {
            if ($s[0] -notin $modes) { return "not tested: this screen has no $($s[0])" }
            $size = $s[0] -split 'x'; $e = [Native]::SetMode($size[0], $size[1]); if ($e) { return "not tested: Windows refused the screen size ($e)" }
            Start-Sleep 2; $why = [Native]::SetScale($s[1]); if ($why) { return "not tested: $why" }; Start-Sleep 2
            foreach ($l in $languages) {
                $p = Start-Installer -Exe $LocalExe -Arguments 'install', "$Work\good.exe", '"somebody else"', '"ci ours"', $l, 'none'; $w = Get-Window $p.Id
                for ($i = 0; @(Get-Elements $w | Where-Object { $_.id -match '^CommandButton' }).Count -ne 3 -and $i -lt 100; $i++) { Start-Sleep -Milliseconds 100 }
                $r = [Native]::Rect($w); Save-Picture $w "vm-$($s[1])-$l"; $p.Kill()
                Assert ($r[0] -ge 0 -and $r[1] -ge 0 -and $r[2] -le $size[0] -and $r[3] -le $size[1]) "${l}: window $r outside the screen"
            }
            "inside the screen; last window $($r[2] - $r[0])x$($r[3] - $r[1])"
        }
    }
} finally {
    Copy-Item "$Out\*" $Share -Force
    ConvertTo-Json @($Rows) | Set-Content "$Share\rows-vm-$Part.json"
    if ($Part -eq 'second' -or -not (Test-Path "$Work\before-restart.txt")) { "$($Error | Select-Object -First 3)" | Set-Content "$Share\done.txt" }
}
