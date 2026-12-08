# make-edl-toolchain.ps1 — builds edl-toolchain.zip for ArmadaInstaller (Windows x64).
#
# The installer (EdlToolchain.LoadAsync) only accepts archives whose FIRST entry is
# manifest.json (schemaVersion 1, platform windows-x64), whose remaining entries are
# exactly the manifest-declared files, and whose loader roles restate the device
# profile's reviewed pins (role/path/bytes/sha256) field-for-field. This script
# produces that layout and self-verifies it after writing.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tools\make-edl-toolchain.ps1 `
#     -ProfileJson profiles\my-device.json `
#     -MaterialsDir C:\reviewed\materials `
#     -OutputPath edl-toolchain.zip `
#     -ClientRelPath client/edl-ng.exe `
#     -UsbLibraryRelPath client/edlusb.dll
#
# MaterialsDir layout mirrors the archive-relative paths declared in the profile and
# the client arguments: every manifest path must resolve to a real file underneath it.

param(
    [Parameter(Mandatory = $true)][string]$ProfileJson,
    [Parameter(Mandatory = $true)][string]$MaterialsDir,
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [string]$ClientRelPath = 'client/edl-ng.exe',
    [string]$UsbLibraryRelPath = 'client/edlusb.dll'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Test-RelativeArchivePath([string]$Path) {
    if ($Path.Length -eq 0) { return $false }
    if ($Path.StartsWith('/') -or $Path.StartsWith('\')) { return $false }
    if ($Path.Contains('..') -or $Path.Contains(':')) { return $false }
    foreach ($part in $Path -split '/') { if ($part.Length -eq 0) { return $false } }
    return $true
}

function Get-FileSha256Lower([string]$LiteralPath) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $LiteralPath).Hash.ToLowerInvariant()
}

# ---------------------------------------------------------------- read the profile

if (-not (Test-Path -LiteralPath $ProfileJson -PathType Leaf)) {
    throw "Profile JSON not found: $ProfileJson"
}

$profile = Get-Content -LiteralPath $ProfileJson -Raw -Encoding UTF8 | ConvertFrom-Json
if ($profile.schemaVersion -ne 1) { throw "Profile schemaVersion must be 1." }
foreach ($field in 'profileId', 'model', 'fullHardwareId', 'loaderEntryPath') {
    if (-not $profile.$field -or $profile.$field -like 'TODO*') {
        throw "Profile field '$field' is missing or still a TODO placeholder."
    }
}
if (@($profile.materials).Count -eq 0) { throw "Profile carries no loader materials." }

if (-not (Test-Path -LiteralPath $MaterialsDir -PathType Container)) {
    throw "Materials directory not found: $MaterialsDir"
}
$materialsRoot = (Resolve-Path -LiteralPath $MaterialsDir).Path

# ---------------------------------------------------------------- build the manifest entries

$entries = New-Object System.Collections.Generic.List[object]
$rolesSeen = New-Object 'System.Collections.Generic.HashSet[string]'

function Add-Entry([string]$Role, [string]$RelPath, [bool]$PinnedBytes, [long]$PinnedBytesValue, [string]$PinnedSha) {
    if (-not (Test-RelativeArchivePath $RelPath)) {
        throw "Unsafe archive-relative path for role '${Role}': ${RelPath}"
    }
    if (-not $rolesSeen.Add($Role)) { throw "Duplicate role '${Role}'." }

    $sourcePath = Join-Path $materialsRoot ($RelPath -replace '/', [System.IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
        throw "Material file for role '${Role}' not found under ${materialsRoot}: ${RelPath}"
    }

    $item = Get-Item -LiteralPath $sourcePath
    $bytes = [long]$item.Length
    $sha = Get-FileSha256Lower $sourcePath

    if ($PinnedBytes -and ($bytes -ne $PinnedBytesValue)) {
        throw "Loader '${Role}' is ${bytes} bytes but the profile pins ${PinnedBytesValue}."
    }
    if ($PinnedSha -and ($sha -ne $PinnedSha.ToLowerInvariant())) {
        throw "Loader '${Role}' hashes to ${sha} but the profile pins ${PinnedSha}."
    }

    $entries.Add([ordered]@{
        role  = $Role
        path  = $RelPath
        bytes = $bytes
        sha256 = $sha
    })
}

Add-Entry -Role 'client' -RelPath $ClientRelPath -PinnedBytes $false -PinnedBytesValue 0 -PinnedSha $null
Add-Entry -Role 'usbLibrary' -RelPath $UsbLibraryRelPath -PinnedBytes $false -PinnedBytesValue 0 -PinnedSha $null

foreach ($material in @($profile.materials)) {
    Add-Entry -Role $material.role -RelPath $material.path `
        -PinnedBytes $true -PinnedBytesValue ([long]$material.bytes) -PinnedSha $material.sha256
}

if ($entries[2].path -ne $profile.loaderEntryPath) {
    # The firehose entry the installer launches is profile.loaderEntryPath; warn loudly when
    # the first material does not line up with it.
    Write-Warning ("The first loader material path '{0}' differs from profile loaderEntryPath '{1}'; " -f $entries[2].path, $profile.loaderEntryPath) +
        "the installer will launch the profile's path."
}

$manifest = [ordered]@{
    schemaVersion = 1
    platform      = 'windows-x64'
    profileId     = $profile.profileId
    model         = $profile.model
    hardwareId    = $profile.fullHardwareId
    entries       = $entries
}

$manifestJson = $manifest | ConvertTo-Json -Depth 5

# ---------------------------------------------------------------- write the zip (manifest first)

$OutputPath = [System.IO.Path]::GetFullPath($OutputPath)
$outDir = Split-Path -Parent $OutputPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir -PathType Container)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
if (Test-Path -LiteralPath $OutputPath) {
    Remove-Item -LiteralPath $OutputPath -Force
}

$deterministicTime = New-Object System.DateTime(1980, 1, 1, 0, 0, 0, [System.DateTimeKind]::Utc)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$zip = [System.IO.Compression.ZipFile]::Open($OutputPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $manifestEntry = $zip.CreateEntry('manifest.json')
    $manifestEntry.LastWriteTime = $deterministicTime
    $manifestStream = $manifestEntry.Open()
    try {
        $writer = New-Object System.IO.StreamWriter($manifestStream, $utf8NoBom)
        try { $writer.Write($manifestJson) } finally { $writer.Dispose() }
    } finally { $manifestStream.Dispose() }

    foreach ($entry in $entries) {
        $sourcePath = Join-Path $materialsRoot (($entry.path) -replace '/', [System.IO.Path]::DirectorySeparatorChar)
        $zipEntry = $zip.CreateEntry($entry.path)
        $zipEntry.LastWriteTime = $deterministicTime
        $zipStream = $zipEntry.Open()
        try {
            $fileStream = [System.IO.File]::OpenRead($sourcePath)
            try { $fileStream.CopyTo($zipStream) } finally { $fileStream.Dispose() }
        } finally { $zipStream.Dispose() }
    }
}
finally { $zip.Dispose() }

# ---------------------------------------------------------------- read back and self-verify

$verify = [System.IO.Compression.ZipFile]::OpenRead($OutputPath)
try {
    if ($verify.Entries.Count -lt 1 -or $verify.Entries[0].FullName -ne 'manifest.json') {
        throw "Verification failed: the first archive entry is not manifest.json."
    }

    $hasher = [System.Security.Cryptography.SHA256]::Create()
    try {
        $readEntries = @{}
        for ($i = 1; $i -lt $verify.Entries.Count; $i++) { $readEntries[$verify.Entries[$i].FullName] = $verify.Entries[$i] }

        foreach ($entry in $entries) {
            if (-not $readEntries.ContainsKey($entry.path)) {
                throw "Verification failed: entry '$($entry.path)' missing from the archive."
            }
            $actual = $readEntries[$entry.path]
            if ($actual.Length -ne [long]$entry.bytes) {
                throw "Verification failed: entry '$($entry.path)' stored $($actual.Length) bytes, expected $($entry.bytes)."
            }

            $stream = $actual.Open()
            try { $storedHash = [BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
            finally { $stream.Dispose() }
            if ($storedHash -ne [string]$entry.sha256) {
                throw "Verification failed: entry '$($entry.path)' hashes to $storedHash, expected $($entry.sha256)."
            }
        }

        if ($verify.Entries.Count -ne ($entries.Count + 1)) {
            throw "Verification failed: archive carries $($verify.Entries.Count) entries, expected $($entries.Count + 1)."
        }
    }
    finally { $hasher.Dispose() }
}
finally { $verify.Dispose() }

$zipBytes = (Get-Item -LiteralPath $OutputPath).Length
$zipSha = Get-FileSha256Lower $OutputPath
Write-Host ("wrote {0} ({1} bytes; manifest + {2} payload entries; SHA-256 {3})" -f $OutputPath, $zipBytes, $entries.Count, $zipSha)
Write-Host ("profile {0} / model {1} / hardware {2}" -f $profile.profileId, $profile.model, $profile.fullHardwareId)
