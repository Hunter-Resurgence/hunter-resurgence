# Tells publish.cmd which launcher a settings.json makes: exit 0 the real one, 1 a staging one (settings.json key "profile" = "staging", see src/Launcher/Settings.cs), 2 a file that cannot be read or is not a JSON object.
# It parses the file as the launcher does (BOM and UTF-16, escapes, any white space), so that a staging build is never packed under the real package id by way of how its file is written.
param([Parameter(Mandatory)][string]$Path)
try { $settings = Get-Content -Raw -LiteralPath $Path -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop }
catch { exit 2 }
if ($null -eq $settings -or $settings.psobject.TypeNames -notcontains 'System.Management.Automation.PSCustomObject') { exit 2 }
if ($settings.profile -ceq 'staging') { exit 1 }
exit 0
