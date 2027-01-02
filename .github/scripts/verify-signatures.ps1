# Fails unless the Setup, every exe and dll of the version's full package and, with -Installed, every exe and dll of that
# install folder pass `signtool verify /pa` and are signed by the certificate with -Thumbprint (a file that came signed
# by someone else is not ours); with -Timestamp each must also carry a timestamp (a signature without one
# stops verifying when the certificate expires). The package is extracted to $env:RUNNER_TEMP\package: its lib\app holds
# the exes as shipped (vpk signs its own copies, the publish folder stays unsigned). hr_core.dll, which the game loads from the launcher's
# folder, must be in the package and the install folder: a package without it would pass with nothing to check.
# -Closed: the release's lock names a closed file, so hr_closed.dll must be in both as well (and is verified like every dll); without it there must be none.
# DXVK's d3d9.dll (dxvk\d3d9.dll) is left out: it is not signed, check-dxvk.ps1 checks its SHA-256.
param(
    [Parameter(Mandatory)][string]$Releases,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Thumbprint,
    [string]$Installed,
    [switch]$Timestamp,
    [switch]$Closed
)
$ErrorActionPreference = 'Stop'
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1).FullName
$package = "$env:RUNNER_TEMP\package"
[IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path "$Releases\HunterResurgence-$Version-full.nupkg"), $package)
$folders = @($package) + @($Installed | Where-Object { $_ })
foreach ($app in @("$package\lib\app") + @($Installed | Where-Object { $_ } | ForEach-Object { "$_\current" })) {
    foreach ($name in @('hr_core.dll', 'hr_dump.exe') + @(if ($Closed) { 'hr_closed.dll' })) { if (-not (Test-Path -LiteralPath "$app\$name")) { throw "$app\$name is missing" } }
}
if (-not $Closed) {
    $unwanted = Get-ChildItem $folders -Recurse -File -Filter hr_closed.dll | Select-Object -First 1
    if ($unwanted) { throw "$($unwanted.FullName) is there, but this release packs no closed file" }
}
$files = @(Get-Item "$Releases\HunterResurgence-win-Setup.exe") + @(Get-ChildItem $folders -Recurse -File -Include *.exe, *.dll) | Where-Object { $_.FullName -notmatch '[\\/]dxvk[\\/]d3d9\.dll$' } # DXVK's d3d9.dll is not signed (a signature would change it): check-dxvk.ps1 checks its SHA-256
$bad = 0
foreach ($f in $files) {
    $out = & $signtool verify /pa /v $f.FullName 2>&1
    $signature = Get-AuthenticodeSignature -LiteralPath $f.FullName
    $problem = if ($LASTEXITCODE -ne 0) { "signtool verify exited with $LASTEXITCODE`n$($out -join "`n")" }
    elseif ($signature.SignerCertificate.Thumbprint -ne $Thumbprint) { "signed by $($signature.SignerCertificate.Thumbprint), not by $Thumbprint" }
    elseif ($Timestamp -and -not $signature.TimeStamperCertificate) { "no timestamp" }
    if ($problem) { $bad++; Write-Host "::error::$($f.FullName): $problem" } else { Write-Host "signed: $($f.FullName)" }
}
if ($bad) { throw "$bad of $($files.Count) files are not validly signed" }
Write-Host "all $($files.Count) files are validly signed"
