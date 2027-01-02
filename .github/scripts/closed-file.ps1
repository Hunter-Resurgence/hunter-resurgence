# The release's closed file hr_closed.dll (docs/deploy.md, "The closed file"): reads native/hr_closed.lock.json and, when that names a file, fetches it from a private repository
# and compares it with the lock. An empty lock (all three null) fetches nothing: the release packs no closed file. Anything that does not fit fails the run.
# With a filled lock the checkout needs the whole history (public_commit must be HEAD or an ancestor of it), HR_CLOSED_REPO is the private repository's git address and
# HR_CLOSED_KEY its read-only deploy key. The log of a public repository is public: neither is printed, nor anything git or ssh say.
# The file goes to <Folder>\hr_closed.dll and is named in the step's output `dll`. -LockOnly checks the lock's form alone (ci, no key).
param(
    [string]$Lock = 'native/hr_closed.lock.json',
    [string]$Folder = "$env:RUNNER_TEMP\closed",
    [switch]$LockOnly
)
$ErrorActionPreference = 'Stop'

$json = Get-Content -LiteralPath $Lock -Raw | ConvertFrom-Json
if ((@($json.psobject.Properties.Name | Sort-Object) -join ' ') -cne 'public_commit sha256 version') { throw "$Lock must hold exactly version, sha256 and public_commit" }
if ($null -eq $json.version -and $null -eq $json.sha256 -and $null -eq $json.public_commit) {
    Write-Host "no closed file in this release: $Lock is empty"
    return
}
# version: the build id, the same rule as native/hr_core/build.rs; also the folder's name in the private repository
if ($json.version -isnot [string] -or $json.version -cnotmatch '^[0-9A-Za-z][0-9A-Za-z._-]{0,31}\z') { throw "$Lock is neither empty nor complete: version must be 1 to 32 of letters, digits, . _ - (first a letter or digit)" }
if ($json.sha256 -isnot [string] -or $json.sha256 -notmatch '^[0-9a-f]{64}\z') { throw "$Lock is neither empty nor complete: sha256 must be 64 hex digits" }
if ($json.public_commit -isnot [string] -or $json.public_commit -cnotmatch '^[0-9a-f]{40}\z') { throw "$Lock is neither empty nor complete: public_commit must be a full commit SHA (40 lower-case hex digits)" }
if ($LockOnly) { Write-Host "$Lock names version $($json.version)"; return }

# a shallow checkout or a commit this repository does not have fails too
git merge-base --is-ancestor $json.public_commit HEAD 2>$null
if ($LASTEXITCODE -ne 0) { throw "public_commit $($json.public_commit) of $Lock is neither the commit being released nor an ancestor of it" }
# the closed file's build compared its fixes with the ones here at public_commit: a later one was compared with nothing
$fixes = 'native/hr_core/src/patches'
if (-not (Test-Path -LiteralPath $fixes)) { throw "$fixes is gone: name the folder that holds the game's fixes now" }
$changed = git diff --name-only $json.public_commit HEAD -- $fixes
if ($LASTEXITCODE -ne 0) { throw "the game's fixes cannot be compared with public_commit (git exit code $LASTEXITCODE)" }
if ($changed) { throw "the game's fixes changed since public_commit $($json.public_commit) of ${Lock}: $($changed -join ', '). docs/deploy.md, `"The closed file`": Update for a new version of it, Go back for an earlier one" }
if (-not $env:HR_CLOSED_REPO -or -not $env:HR_CLOSED_KEY) { throw "$Lock names a file, but the secrets HR_CLOSED_REPO and HR_CLOSED_KEY of the environment signing are not both set" }

if (Test-Path -LiteralPath $Folder) { throw "$Folder exists already" }
$Folder = (New-Item -ItemType Directory -Path $Folder).FullName
$repo = Join-Path $Folder 'repo'
$file = Join-Path $Folder 'hr_closed.dll'
try {
    # GitHub's published ed25519 host key, pinned: no trust on first use
    Set-Content -LiteralPath "$Folder\known_hosts" 'github.com ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl'
    # ssh reads a key with LF line ends and a last one only
    [IO.File]::WriteAllText("$Folder\key", ($env:HR_CLOSED_KEY -replace "`r", '').Trim() + "`n")
    $unix = $Folder -replace '\\', '/'
    $env:GIT_SSH_COMMAND = "ssh -i '$unix/key' -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=yes -o 'UserKnownHostsFile=$unix/known_hosts'"
    git init --quiet $repo
    git -C $repo fetch --quiet --depth 1 --no-tags $env:HR_CLOSED_REPO HEAD *> $null
    if ($LASTEXITCODE -ne 0) { throw "the private repository of the closed file cannot be fetched (git exit code $LASTEXITCODE): check the address, the key and the network" }
    git -C $repo -c core.autocrlf=false checkout --quiet FETCH_HEAD -- "$($json.version)/hr_closed.dll" *> $null
    if ($LASTEXITCODE -ne 0) { throw "the private repository has no $($json.version)/hr_closed.dll" }
    $sha = (Get-FileHash -LiteralPath "$repo\$($json.version)\hr_closed.dll" -Algorithm SHA256).Hash
    if ($sha -ne $json.sha256) { throw "the fetched closed file is not the locked one: its SHA-256 is $($sha.ToLower()), $Lock names $($json.sha256)" }
    Move-Item -LiteralPath "$repo\$($json.version)\hr_closed.dll" $file
} finally {
    Remove-Item -LiteralPath "$Folder\key", "$Folder\known_hosts", $repo -Recurse -Force -ErrorAction SilentlyContinue
    $env:GIT_SSH_COMMAND = $null
}
Write-Host "closed file $($json.version) fetched, SHA-256 as locked"
if ($env:GITHUB_OUTPUT) { "dll=$file" >> $env:GITHUB_OUTPUT }
