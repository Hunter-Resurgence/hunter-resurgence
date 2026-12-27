# Which files are refused, and temp folders that do not work or are unusual.
$Base = 'fake'; Use-Fake

# --- signatures. "listed" and "revoked" name a list of revoked certificates; first while that list cannot be reached
Case 'Signature' 'Signed by us, the list of revoked certificates cannot be reached: accepted' { Set-Plan @{ file = "$Work\listed.exe"; crl = $false }; Assert-Installs; Assert (Get-Asked | Where-Object url -EQ '/ca.crl') 'Windows never asked for the list'; 'Windows asked for the list and got no answer' }
certutil.exe -urlcache * delete | Out-Null
Case 'Signature' 'Signed by us, not on the list: accepted' { Set-Plan @{ file = "$Work\listed.exe" }; Assert-Installs; Assert (Get-Asked | Where-Object url -EQ '/ca.crl') 'Windows never asked for the list'; 'Windows read the list' }
Case 'Signature' 'Certificate revoked: refused' { Set-Plan @{ file = "$Work\revoked.exe" }; Assert-Error 'failed the check.*0x800B010C' -Picture 'refused-revoked' }
Case 'Signature' 'Renewed certificate, same names: accepted' { Set-Plan @{ file = "$Work\renewed.exe" }; Assert-Installs }
foreach ($f in @('unsigned', 'Not signed', '0x800B0100'), @('changed', 'One bit changed', '0x80096010'), @('short', 'The last 100 KB missing', '0x'), @('other-name', 'Signed by somebody else', 'somebody else'), @('other-authority', 'Our name from another authority', 'ci other'), @('self-made', 'Our names on a certificate made at home', '0x800B0109'), @('expired', 'Certificate expired, no timestamp', '0x800B0101'), @('page', 'A web page instead of the file (Wi-Fi sign-in)', '0x')) {
    Case 'Signature' "$($f[1]): refused" {
        if ($f[0] -eq 'expired') { Start-Sleep -Seconds ([Math]::Max(0, ((Get-AuthenticodeSignature "$Work\expired.exe").SignerCertificate.NotAfter - (Get-Date)).TotalSeconds + 2)) }
        Set-Plan @{ file = "$Work\$($f[0]).exe" }; Assert-Error "failed the check.*$($f[2])" -Picture "refused-$($f[0])"
    }
}
Case 'Signature' 'Signed by Microsoft: refused' { Set-Plan @{ file = (Get-Command pwsh).Source }; Assert-Error 'failed the check.*Microsoft' }
Case 'Signature' 'Refused, then the right file: Try again installs' {
    Set-Plan @{ file = "$Work\changed.exe" }
    $p = Start-Installer; $w = Get-Window $p.Id
    [void](Wait-Text $w 'failed the check'); Set-Plan @{ file = "$Work\good.exe" }
    Push-Button $w '^Try again$'
    Assert ((Wait-End $p) -eq 0 -and (Get-Ran).Count -eq 1) 'did not install'; Assert-Clean; 'exit code 0, the Setup ran'
}

# --- the temp folder
Set-Plan @{ file = "$Work\good.exe" }
Case 'Temp folder' 'Disk full' {
    @"
create vdisk file=$Work\small.vhd maximum=40
attach vdisk
create partition primary
format fs=ntfs quick label=small
assign letter=T
"@ | Set-Content "$Work\disk.txt" -Encoding ascii
    diskpart.exe /s "$Work\disk.txt" | Out-Null
    [void](New-Item -ItemType Directory T:\temp)
    fsutil.exe file createnew T:\filler ((Get-Volume T).SizeRemaining - 1MB) | Out-Null
    Assert-Error 'Not enough free disk space.*needs 4 MB on drive T:' -Temp 'T:\temp' -Picture 'disk-full'
}
Case 'Temp folder' 'Space freed after the message: Try again installs' {
    $p = Start-Installer -Temp 'T:\temp'; $w = Get-Window $p.Id
    [void](Wait-Text $w 'Not enough free'); Remove-Item T:\filler
    Push-Button $w '^Try again$'
    Assert ((Wait-End $p) -eq 0 -and (Get-Ran).Count -eq 1) 'did not install'; Assert-Clean 'T:\temp'; "ran from $((Get-Ran)[0].path)"
}
Case 'Temp folder' 'Read-only drive' {
    "select vdisk file=$Work\small.vhd`r`nselect partition 1`r`nattributes volume set readonly" | Set-Content "$Work\disk.txt" -Encoding ascii
    diskpart.exe /s "$Work\disk.txt" | Out-Null
    Assert-Error 'Windows blocked the installer' -Temp 'T:\temp' -Picture 'blocked-read-only'
}
"select vdisk file=$Work\small.vhd`r`ndetach vdisk" | Set-Content "$Work\disk.txt" -Encoding ascii
diskpart.exe /s "$Work\disk.txt" | Out-Null
Case 'Temp folder' 'No right to write there' {
    [void](New-Item -ItemType Directory "$Work\closed")
    icacls.exe "$Work\closed" /deny "$($env:USERNAME):(OI)(CI)(W,AD,WD)" | Out-Null
    try { Assert-Error 'Windows blocked the installer.*Error code: 5' -Temp "$Work\closed" } finally { icacls.exe "$Work\closed" /remove:d $env:USERNAME | Out-Null }
}
Case 'Temp folder' 'Does not exist' { Assert-Error 'Windows blocked the installer.*Error code: 3' -Temp "$Work\nowhere" }
Case 'Temp folder' 'Redirected by a folder link (junction)' {
    [void](New-Item -ItemType Directory "$Work\elsewhere"); [void](New-Item -ItemType Junction "$Work\link" -Target "$Work\elsewhere")
    Assert-Installs -Temp "$Work\link"
}
Case 'Temp folder' 'On a network share' {
    [void](New-Item -ItemType Directory "$Work\share"); [void](New-SmbShare -Name installertest -Path "$Work\share" -FullAccess Everyone)
    Assert-Installs -Temp '\\localhost\installertest'
}
Case 'Temp folder' 'Spaces, accents, Cyrillic, Chinese and an emoji in the path' { $t = "$Work\Zoë & Ömer Папка 文件 🦌"; [void](New-Item -ItemType Directory $t); Assert-Installs -Temp $t }
foreach ($n in 150, 200, 240) {
    Case 'Temp folder' "Very long path ($n characters, the file's path $($n + 75))" {
        $t = $Work; while ($t.Length -lt $n - 41) { $t += '\' + ('a' * 39) }; $t += '\' + ('b' * ($n - $t.Length - 1))
        [void][IO.Directory]::CreateDirectory("\\?\$t")
        Assert-Installs -Temp $t
    }
}

# --- virus scanner and "downloaded" mark
Case 'Antivirus' 'Microsoft Defender with current definitions scans the program' {
    try { Update-MpSignature -ErrorAction Stop } catch { $why = $_.Exception.Message }
    try { $s = Get-MpComputerStatus -ErrorAction Stop } catch { return "not tested: Defender does not run here ($($_.Exception.Message.Trim()))" }
    $tool = (Get-ChildItem "$env:ProgramData\Microsoft\Windows Defender\Platform\*\MpCmdRun.exe", "$env:ProgramFiles\Windows Defender\MpCmdRun.exe" -ErrorAction Ignore | Select-Object -First 1).FullName
    if (-not $tool) { return 'not tested: no Defender here' }
    $answer = & $tool -Scan -ScanType 3 -File $RealExe -DisableRemediation | Out-String
    Assert ($LASTEXITCODE -eq 0 -and $answer -match 'found no threats') "exit code ${LASTEXITCODE}: $answer"
    "no threats; definitions $($s.AntivirusSignatureVersion) of $($s.AntivirusSignatureLastUpdated); $why"
}
Case 'Antivirus' 'Whole run with Defender watching (real-time protection on)' {
    Set-MpPreference -DisableRealtimeMonitoring $false -ErrorAction Ignore
    Get-MpPreference -ErrorAction Ignore | ForEach-Object ExclusionPath | Where-Object { $_ } | ForEach-Object { Remove-MpPreference -ExclusionPath $_ }
    Start-Sleep -Seconds 5
    if (-not (Get-MpComputerStatus -ErrorAction Ignore).RealTimeProtectionEnabled) { return 'not tested: real-time protection cannot be switched on here' }
    Assert-Installs
}
Case 'Windows warning' 'What Windows shows for the unsigned test build, marked as downloaded' {
    Copy-Item $TestExe "$Work\downloaded.exe"
    Set-Content "$Work\downloaded.exe" -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3`r`nHostUrl=https://github.com/x"
    New-Item "$Work\hold" | Out-Null
    $before = [Native]::Windows(0)
    Start-Process explorer.exe "$Work\downloaded.exe"
    Start-Sleep -Seconds 8
    Save-Screen 'downloaded-mark'
    $new = [Native]::Windows(0) | Where-Object { $_ -notin $before }
    Get-Process downloaded, smartscreen -ErrorAction Ignore | Where-Object Name -EQ downloaded | Stop-Process -Force
    "windows after 8 s: $(($new | ForEach-Object { ($_ -split '\|', 2)[1] }) -join ', ') (picture downloaded-mark; SmartScreen setting: $((Get-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer -Name SmartScreenEnabled -ErrorAction Ignore).SmartScreenEnabled ?? 'not set'))"
}
Case 'Windows warning' 'The Setup it downloads has no "downloaded" mark, so Windows does not ask a second time' {
    New-Item "$Work\hold" | Out-Null
    $p = Start-Installer; for ($i = 0; -not (Get-Ran) -and $i -lt 100; $i++) { Start-Sleep -Milliseconds 200 }
    $file = (Get-Ran)[0].path
    $mark = Get-Item $file -Stream * | ForEach-Object Stream
    Remove-Item "$Work\hold"; [void](Wait-End $p)
    Assert ('Zone.Identifier' -notin $mark) "streams: $mark"; "streams of the file: $mark"
}
