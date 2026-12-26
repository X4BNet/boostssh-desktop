#Requires -Version 7.0
# The default path verifies pinned fixtures without an Android checkout or cloud account.
param(
    [string] $AndroidRoot,
    [string] $OutputDirectory,
    [string] $Python = 'python'
)
$ErrorActionPreference = 'Stop'
$project = "$PSScriptRoot/../tests/BoostSSH.Sync.Tests/BoostSSH.Sync.Tests.csproj"
$previous = $env:BOOSTSSH_INTEROP_DIR
try {
    $env:BOOSTSSH_INTEROP_DIR = $null
    dotnet test $project -c Release --filter 'FullyQualifiedName~AndroidInteropTests'
    if ($LASTEXITCODE) { throw 'Pinned Android and desktop fixtures failed.' }

    if (!$AndroidRoot) {
        if ($OutputDirectory) { throw 'OutputDirectory requires AndroidRoot.' }
        return
    }
    $verify = (Resolve-Path "$AndroidRoot/scripts/contracts/verify.py").Path
    if (!$OutputDirectory) {
        $OutputDirectory = "$PSScriptRoot/../artifacts/interop/$([guid]::NewGuid())"
    }
    $stage = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
    & $Python -B $verify --vectors $stage --generate
    if ($LASTEXITCODE) { throw 'Android fixture generation failed.' }
    $env:BOOSTSSH_INTEROP_DIR = $stage
    dotnet test $project -c Release --no-build --filter 'FullyQualifiedName~AndroidRoundTrip'
    if ($LASTEXITCODE) { throw 'Desktop failed to edit fresh Android snapshots or backups.' }
    & $Python -B $verify --vectors $stage
    if ($LASTEXITCODE) { throw 'Android failed to read fresh desktop edits.' }
    Write-Output "Verified synthetic fixtures in $stage"
} finally {
    $env:BOOSTSSH_INTEROP_DIR = $previous
}
