# Starts the packed closed file once: hr_closed.dll as the version's full package holds it (signed when the release is), loaded by `hr_core_probe.exe closed`
# as hr_core loads it. Only the answer "ran" passes: a file that does not load, has another build id than the probe (built from the same lock as hr_core), lacks one of the awake fixes or hangs stops the release.
param(
    [Parameter(Mandatory)][string]$Releases,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Probe,
    [string]$Folder = "$env:RUNNER_TEMP\closed-start"
)
$ErrorActionPreference = 'Stop'
$Folder = (New-Item -ItemType Directory -Path $Folder).FullName
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path "$Releases\HunterResurgence-$Version-full.nupkg"))
try {
    $entry = $zip.GetEntry('lib/app/hr_closed.dll')
    if (-not $entry) { throw "the package has no lib/app/hr_closed.dll" }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, "$Folder\hr_closed.dll")
} finally { $zip.Dispose() }
$said = ((& $Probe closed "$Folder\hr_closed.dll") -join "`n").Trim()
if ($LASTEXITCODE -ne 0 -or $said -cne 'ran') { throw "the packed closed file did not answer 'ran' (exit code $LASTEXITCODE): $said" }
Write-Host "the packed closed file answered: ran"
