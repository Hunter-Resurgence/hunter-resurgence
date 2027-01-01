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
# The launcher loads only the file with the SHA-256 it was built with (ClosedPart.cs), read here from the built assembly: with none in it the launcher would not look at the file's bytes, with another one no launcher would load its own.
$pe = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Resolve-Path "$Releases\..\resurgence-launcher.dll")))
try {
    $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    $expected = $null
    foreach ($attribute in $metadata.GetAssemblyDefinition().GetCustomAttributes()) {
        # an attribute's value: two bytes, then its arguments; AssemblyMetadata's are two strings, the key first
        $value = $metadata.GetBlobReader($metadata.GetCustomAttribute($attribute).Value)
        $null = $value.ReadUInt16()
        try { if ($value.ReadSerializedString() -ceq 'HrClosedSha256') { $expected = $value.ReadSerializedString() } }
        catch [BadImageFormatException] { }  # another attribute, whose value begins with no string
    }
} finally { $pe.Dispose() }
if (-not $expected) { throw "the built launcher holds no SHA-256 for the closed file" }
if ((Get-FileHash "$Folder\hr_closed.dll").Hash -ne $expected) { throw "the package's hr_closed.dll does not have the SHA-256 the launcher was built with" }
$said = ((& $Probe closed "$Folder\hr_closed.dll") -join "`n").Trim()
if ($LASTEXITCODE -ne 0 -or $said -cne 'ran') { throw "the packed closed file did not answer 'ran' (exit code $LASTEXITCODE): $said" }
Write-Host "the packed closed file answered: ran"
