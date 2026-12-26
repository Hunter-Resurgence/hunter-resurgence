# Signs one file for vpk (publish.cmd passes this script as vpk's --signTemplate, once per file) with the signtool parameters of $env:SIGN_PARAMS,
# except DXVK's d3d9.dll: the launcher checks that file against the SHA-256 of the official release (src/Launcher/Dxvk.cs), and a signature changes it. That file is checked by hash instead (check-dxvk.ps1).
# vpk 1.2.161 has no option to leave a file out of signing, hence a script.
param([Parameter(Mandatory)][string]$File)
$ErrorActionPreference = 'Stop'
if ($File -match '[\\/]dxvk[\\/]d3d9\.dll$') { Write-Host "not signed (checked by SHA-256): $File"; return }
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1).FullName
Invoke-Expression "& `"$signtool`" sign $env:SIGN_PARAMS `"$File`""
if ($LASTEXITCODE -ne 0) { throw "signtool sign exited with $LASTEXITCODE for $File" }
