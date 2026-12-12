# Builds a test image of FunscriptToolbox from this working copy (uncommitted changes included) and saves it, gzipped, in a folder
# of another machine (ex. the folder of docker-compose.yml on a server), to be loaded there with 'docker load'.
# See docker/README.md, 'Test a build on another machine'.
#
# Ex. powershell -NoProfile -ExecutionPolicy Bypass -File docker\build-test-image.ps1 -Destination "Q:\Dockers\FunscriptToolBoxSubtitles"
[CmdletBinding()]
param (
    # The folder where funscripttoolbox-local.tar.gz is written (required: no default folder).
    [Parameter(Mandatory = $true)]
    [string]$Destination,
    # The version shown by the application (empty: 'git describe --tags --long', ex. '4.0.1-1-g0c4f069'; '--long': a test build
    # never looks like a release, even on a tagged commit ('4.0.1-0-g...', not '4.0.1')).
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

$Tag = "funscripttoolbox:local"
$FileName = "funscripttoolbox-local.tar.gz"

# Repository root is the parent directory of this script's directory
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
    throw "The destination folder '$Destination' does not exist (a drive not connected?)."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (& git -C $repoRoot describe --tags --long).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($Version)) {
        throw "'git describe --tags --long' failed: give the version with -Version."
    }
}

Write-Host "Building $Tag (version $Version)..."
& docker build -f (Join-Path $repoRoot "docker\Dockerfile") --build-arg "VERSION=$Version" -t $Tag $repoRoot
if ($LASTEXITCODE -ne 0) { throw "docker build failed." }

# 'docker save' to a .tar first (a pipe of PowerShell 5.1 would change the bytes), then gzipped into a temporary file next to the
# destination, renamed at the end: a failure leaves the previous image in place.
$tar = Join-Path ([System.IO.Path]::GetTempPath()) ("fstb-" + [guid]::NewGuid().ToString("N") + ".tar")
$final = Join-Path $Destination $FileName
$tmp = "$final.tmp"
try {
    Write-Host "Saving the image..."
    & docker save -o $tar $Tag
    if ($LASTEXITCODE -ne 0) { throw "docker save failed." }

    Write-Host "Writing $final..."
    $in = [System.IO.File]::OpenRead($tar)
    try {
        $out = [System.IO.File]::Create($tmp)
        try {
            $gz = New-Object System.IO.Compression.GZipStream($out, [System.IO.Compression.CompressionMode]::Compress)
            try { $in.CopyTo($gz) } finally { $gz.Dispose() }
        } finally { $out.Dispose() }
    } finally { $in.Dispose() }
    Move-Item -LiteralPath $tmp -Destination $final -Force
}
finally {
    if (Test-Path -LiteralPath $tar) { Remove-Item -LiteralPath $tar -Force }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
}

$size = [math]::Round((Get-Item -LiteralPath $final).Length / 1MB, 1)
Write-Host "Done: $final ($size MB, $Tag, version $Version)."
Write-Host "On the other machine: 'docker load -i $FileName', then start it with docker-compose.local.yml (see docker/README.md)."
