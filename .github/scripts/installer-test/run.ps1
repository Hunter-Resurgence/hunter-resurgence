# The small installer (native/installer) tested as a player would use it, with a table of what was measured (docs/deploy.md, "The small installer"; workflow installer-test).
# ONLY on a test PC that is thrown away afterwards: it changes trusted certificates, the hosts file, proxy, screen, Windows users and the network, and installs and removes the launcher.
#   pwsh run.ps1 prepare            builds the program twice, makes certificates and test files
#   pwsh run.ps1 <part>             network, files, people, window, real, offline: each starts the fake GitHub and writes its rows to C:\installer-test\out
# Two builds of the same sources: "real" accepts the published Setup (its publisher's names are read from it), "test" the ones signed here. Both have the shipped address of the Setup; the hosts file decides who answers it.
param([Parameter(Mandatory)][ValidateSet('prepare', 'network', 'files', 'people', 'window', 'real', 'offline')][string]$Part)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'only for a ci runner' }
$Work = 'C:\installer-test'; $Out = "$Work\out"
$Repo = Resolve-Path "$PSScriptRoot\..\..\.."
$TestExe = "$Work\test\HunterResurgence-Installer.exe"; $RealExe = "$Work\real\HunterResurgence-Installer.exe"; $LocalExe = "$Work\local.exe"
$Where = $env:TEST_WHERE ?? 'this PC'
$Private = @()

if ($Part -eq 'prepare') {
    foreach ($d in 'ran', 'out', 'test', 'real', 'latest', 'previous', 'web') { [void](New-Item -ItemType Directory -Force "$Work\$d") }
    icacls $Work /grant '*S-1-1-0:(OI)(CI)M' | Out-Null # everyone: the other Windows users of the test
    $releases = gh release list --exclude-pre-releases --exclude-drafts --limit 30 --json tagName | ConvertFrom-Json | ForEach-Object tagName | Where-Object { $_ -match '^v\d' }
    gh release download $releases[0] --pattern HunterResurgence-win-Setup.exe --dir "$Work\latest" --clobber
    gh release download $releases[1] --pattern HunterResurgence-win-Setup.exe --dir "$Work\previous" --clobber
    $c = (Get-AuthenticodeSignature "$Work\latest\HunterResurgence-win-Setup.exe").SignerCertificate
    $names = foreach ($n in @(@($c.SubjectName, '2.5.4.3'), @($c.IssuerName, '2.5.4.10'))) { ($n[0].EnumerateRelativeDistinguishedNames() | Where-Object { $_.GetSingleElementType().Value -eq $n[1] } | Select-Object -First 1).GetSingleElementValue() }
    $names | ForEach-Object { Write-Host "::add-mask::$_" }
    @{ latest = $releases[0]; previous = $releases[1]; private = $names } | ConvertTo-Json | Set-Content "$Work\state.json"

    Push-Location "$Repo\native\installer"
    foreach ($build in @('real', $names[0], $names[1]), @('test', 'ci publisher', 'ci ours')) {
        $env:INSTALLER_PUBLISHER = $build[1]; $env:INSTALLER_ISSUER = $build[2]; $env:INSTALLER_VERSION = '0.0.1'
        cargo build --release --locked --example local --bin HunterResurgence-Installer
        if ($LASTEXITCODE -ne 0) { throw 'the build failed' }
        Copy-Item target\release\HunterResurgence-Installer.exe "$Work\$($build[0])\"
    }
    Copy-Item target\release\examples\local.exe $LocalExe
    Pop-Location

    # certificates: an authority this PC trusts, with a list of revoked certificates; signers that are and are not ours
    function New-Authority([string]$organisation) {
        $ca = New-SelfSignedCertificate -Type Custom -Subject "CN=ci authority, O=$organisation" -KeyUsage CertSign, CRLSign -TextExtension '2.5.29.19={critical}{text}ca=1' -CertStoreLocation Cert:\CurrentUser\My
        Export-Certificate -Cert $ca -FilePath "$Work\ca.cer" | Out-Null
        Import-Certificate -FilePath "$Work\ca.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        $ca
    }
    $ours = New-Authority 'ci ours'; $other = New-Authority 'ci other'
    # where the list is; Windows takes this extension only in its encoded form
    $list = '2.5.29.31={hex}' + [Convert]::ToHexString([Security.Cryptography.X509Certificates.CertificateRevocationListBuilder]::BuildCrlDistributionPointExtension([string[]]'http://127.0.0.1:8082/ca.crl', $false).RawData)
    function New-Signer([string]$name, $authority, [hashtable]$more = @{}) { New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=$name" -Signer $authority -CertStoreLocation Cert:\CurrentUser\My @more }
    $listed = New-Signer 'ci publisher' $ours @{ TextExtension = $list }
    $revoked = New-Signer 'ci publisher' $ours @{ TextExtension = $list }
    $short = New-Signer 'ci publisher' $ours @{ NotAfter = (Get-Date).AddMinutes(2) }
    $signers = @{ good = (New-Signer 'ci publisher' $ours); renewed = (New-Signer 'ci publisher' $ours); 'other-name' = (New-Signer 'somebody else' $ours); 'other-authority' = (New-Signer 'ci publisher' $other); listed = $listed; revoked = $revoked; expired = $short }
    $signers['self-made'] = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=ci publisher, O=ci ours' -CertStoreLocation Cert:\CurrentUser\My
    $crl = [Security.Cryptography.X509Certificates.CertificateRevocationListBuilder]::new()
    $crl.AddEntry($revoked)
    $bytes = $crl.Build($ours, 1, [DateTimeOffset]::Now.AddDays(2), [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    [IO.File]::WriteAllBytes("$Work\web\ca.crl", $bytes)
    $password = ConvertTo-SecureString test -AsPlainText -Force
    $tls = New-SelfSignedCertificate -DnsName github.com, release-assets.githubusercontent.com -Signer $ours -CertStoreLocation Cert:\CurrentUser\My
    Export-PfxCertificate -Cert $tls -FilePath "$Work\web\github.pfx" -Password $password -CryptoAlgorithmOption AES256_SHA256 | Out-Null
    $tls = New-SelfSignedCertificate -DnsName github.com, release-assets.githubusercontent.com -CertStoreLocation Cert:\CurrentUser\My
    Export-PfxCertificate -Cert $tls -FilePath "$Work\web\untrusted.pfx" -Password $password -CryptoAlgorithmOption AES256_SHA256 | Out-Null

    # the harmless Setup of 3 MB, signed by each of them
    powershell.exe -NoProfile -Command "Add-Type -TypeDefinition (Get-Content -Raw '$PSScriptRoot\payload.cs') -OutputAssembly '$Work\plain.exe' -OutputType WindowsApplication"
    $exe = [IO.File]::ReadAllBytes("$Work\plain.exe"); $padding = [byte[]]::new(3MB); [Random]::new(1).NextBytes($padding)
    [IO.File]::WriteAllBytes("$Work\unsigned.exe", $exe + $padding)
    foreach ($s in $signers.GetEnumerator()) {
        Copy-Item "$Work\unsigned.exe" "$Work\$($s.Key).exe"
        $env:SIGN_PARAMS = "/sha1 $($s.Value.Thumbprint) /fd sha256"
        & "$Repo\.github\scripts\sign-file.ps1" "$Work\$($s.Key).exe" | Out-Null
    }
    $bytes = [IO.File]::ReadAllBytes("$Work\good.exe")
    [IO.File]::WriteAllBytes("$Work\short.exe", $bytes[0..($bytes.Length - 100001)])
    $bytes[2MB] = $bytes[2MB] -bxor 1; [IO.File]::WriteAllBytes("$Work\changed.exe", $bytes)
    # large ones: a signed one whose check takes long enough to be interrupted, and one whose download never ends within a test
    Copy-Item "$Work\unsigned.exe" "$Work\big.exe"
    $f = [IO.File]::OpenWrite("$Work\big.exe"); $f.SetLength(800MB); $f.Close()
    $env:SIGN_PARAMS = "/sha1 $($signers.good.Thumbprint) /fd sha256"
    & "$Repo\.github\scripts\sign-file.ps1" "$Work\big.exe" | Out-Null
    [IO.File]::WriteAllBytes("$Work\medium.exe", [byte[]]::new(60MB))
    '<html><body>Sign in to this Wi-Fi</body></html>' | Set-Content "$Work\page.exe"

    Write-Host "prepared: latest $($releases[0]), previous $($releases[1])"
    exit 0
}

$State = Get-Content "$Work\state.json" -Raw | ConvertFrom-Json
$Private = @($State.private)
. "$PSScriptRoot\common.ps1"
# the fake GitHub, for this part only
$Server = Start-Process node -ArgumentList "`"$PSScriptRoot\server.mjs`"", "$Work\web" -RedirectStandardOutput "$Work\server.log" -RedirectStandardError "$Out\server-errors-$Part.log" -WindowStyle Hidden -PassThru
for ($i = 0; -not (Select-String ready "$Work\server.log" -Quiet -ErrorAction Ignore); $i++) { if ($i -gt 100) { Get-Content "$Out\server-errors-$Part.log"; throw 'the fake GitHub did not start' }; Start-Sleep -Milliseconds 200 }
try { . "$PSScriptRoot\$Part.ps1" } finally {
    Use-Real
    Stop-Process $Server -ErrorAction Ignore
    ConvertTo-Json @($Rows) | Set-Content "$Out\rows-$Part.json"
}
$failed = @($Rows | Where-Object result -EQ FAILED)
Write-Host "$($Rows.Count) rows, $($failed.Count) failed"
exit ($failed.Count -gt 0 ? 1 : 0)
