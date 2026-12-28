# The small installer (native/installer) with real signatures, on a ci runner only: it makes a certificate authority this PC trusts, signs copies of the Setup and installs the launcher.
# - A renewed certificate (another key and thumbprint, the same names) is accepted; another name, the same name from another authority and a changed file are refused.
# - A whole run downloads the Setup from a local server, checks it, starts it and leaves nothing behind.
param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'only for a ci runner: it changes the trusted certificates and installs the launcher' }
$Setup = Resolve-Path $Setup
$work = New-Item -ItemType Directory "$env:RUNNER_TEMP\small-installer"

function New-Authority([string]$organisation) {
    $ca = New-SelfSignedCertificate -Type Custom -Subject "CN=ci authority, O=$organisation" -KeyUsage CertSign -TextExtension '2.5.29.19={critical}{text}ca=1' -CertStoreLocation Cert:\CurrentUser\My
    Export-Certificate -Cert $ca -FilePath "$work\ca.cer" | Out-Null
    Import-Certificate -FilePath "$work\ca.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    $ca
}
function New-Signed([string]$file, $authority, [string]$name) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=$name" -Signer $authority -CertStoreLocation Cert:\CurrentUser\My
    Copy-Item $Setup "$work\$file"
    $env:SIGN_PARAMS = "/sha1 $($cert.Thumbprint) /fd sha256"
    & "$PSScriptRoot\sign-file.ps1" "$work\$file" | Out-Null
}
$ours = New-Authority 'ci ours'
$other = New-Authority 'ci other'
New-Signed 'first.exe' $ours 'ci publisher'
New-Signed 'renewed.exe' $ours 'ci publisher'
New-Signed 'name.exe' $ours 'somebody else'
New-Signed 'authority.exe' $other 'ci publisher'
$bytes = [IO.File]::ReadAllBytes("$work\first.exe")
$bytes[$bytes.Length / 2] = $bytes[$bytes.Length / 2] -bxor 1
[IO.File]::WriteAllBytes("$work\changed.exe", $bytes)

Push-Location "$PSScriptRoot\..\..\native\installer"
cargo build --release --locked --example local
if ($LASTEXITCODE -ne 0) { throw 'the example does not build' }
$local = Resolve-Path 'target\release\examples\local.exe'
Pop-Location
foreach ($case in @('first.exe', 0), @('renewed.exe', 0), @('name.exe', 1), @('authority.exe', 1), @('changed.exe', 1)) {
    $answer = & $local check "$work\$($case[0])" 'ci publisher' 'ci ours'
    Write-Host "$($case[0]): $answer"
    if ($LASTEXITCODE -ne $case[1]) { throw "$($case[0]): exit code $LASTEXITCODE, not $($case[1])" }
}

$root = "$env:LOCALAPPDATA\HunterResurgence"
if (Test-Path "$root\current") { throw 'the launcher is installed already' }
$p = Start-Process $local -ArgumentList 'install', "$work\renewed.exe", '"ci publisher"', '"ci ours"', 'de', 'none', '--silent', '--nolaunch' -PassThru
if (-not $p.WaitForExit(120000)) { $p.Kill(); throw 'the small installer did not end within two minutes' }
if ($p.ExitCode -ne 0) { throw "the small installer exited with $($p.ExitCode)" }
if (-not (Test-Path "$root\current\resurgence-launcher.exe")) { throw 'the launcher is not installed' }
if (Test-Path "$env:TEMP\HunterResurgence-Installer-*") { throw 'the download is still there' }
$p = Start-Process "$root\Update.exe" -ArgumentList '--uninstall', '--silent' -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "uninstall exited with $($p.ExitCode)" }
Write-Host 'the small installer installed the launcher'
exit 0 # not the exit code of the last refused file
