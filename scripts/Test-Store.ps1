#Requires -Version 7.3
#Requires -RunAsAdministrator
<#
.SYNOPSIS
Runs installed-package FlaUI and Windows App Certification Kit checks.
.DESCRIPTION
Use a fresh, disposable interactive Windows x64 VM with WACK and .NET 10.
Install the candidate through a private Store flight first or pass an already
signed MSIX whose certificate the VM trusts. This script never imports a
certificate or removes an application or profile.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9.-]{3,50}$')][string] $PackageName,
    [switch] $DisposableProfile,
    [string] $PackagePath,
    [string] $WslDistro
)

$ErrorActionPreference = 'Stop'
if (!$DisposableProfile -or ![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    throw 'Use -DisposableProfile on an unlocked disposable VM. The test writes a sample profile and terminates its test desktop.'
}
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Use Windows 10 or 11 x64.'
}
$local = [Environment]::GetFolderPath('LocalApplicationData')
if (Test-Path -LiteralPath "$local\BoostSSH") { throw 'A portable profile already exists. Use a fresh test account.' }
foreach ($target in 'Process','User','Machine') {
    if ([Environment]::GetEnvironmentVariable('BOOSTSSH_DATA_DIR', $target)) {
        throw 'A data directory override would invalidate the default-profile test.'
    }
}
$wack = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\App Certification Kit\appcert.exe'
if (!(Test-Path -LiteralPath $wack -PathType Leaf)) { throw 'Install Windows App Certification Kit on the test VM.' }

function Confirm-BoostSshManifest([xml] $Manifest) {
    $applications = @($Manifest.Package.Applications.Application)
    if ($Manifest.Package.Identity.Name -cne $PackageName -or $Manifest.Package.Identity.ProcessorArchitecture -ne 'x64' -or
        $applications.Count -ne 1 -or $applications[0].Id -cne 'BoostSSH' -or $applications[0].Executable -ne 'BoostSSH.exe') {
        throw 'Unexpected BoostSSH package identity, architecture or entry point.'
    }
}

Import-Module Appx -UseWindowsPowerShell
$installed = @(Get-AppxPackage -Name $PackageName)
if ($PackagePath) {
    if ($installed.Count) { throw 'The package is already installed. Omit -PackagePath or use a new VM.' }
    $candidate = (Get-Item -LiteralPath $PackagePath).FullName
    if ([IO.Path]::GetExtension($candidate) -ne '.msix') { throw 'Expected an x64 MSIX.' }
    $archive = [IO.Compression.ZipFile]::OpenRead($candidate)
    try {
        $manifest = [xml]::new()
        $manifest.Load($archive.GetEntry('AppxManifest.xml').Open())
        Confirm-BoostSshManifest $manifest
    } finally { $archive.Dispose() }
    # Windows enforces signature and trust. No development-mode registration.
    Add-AppxPackage -Path $candidate
    $installed = @(Get-AppxPackage -Name $PackageName)
}
if ($installed.Count -ne 1) { throw 'Expected one installed package for the current user.' }
$package = $installed[0]
$manifest = [xml]::new()
$manifest.Load((Join-Path $package.InstallLocation 'AppxManifest.xml'))
Confirm-BoostSshManifest $manifest
$exe = Join-Path $package.InstallLocation 'BoostSSH.exe'
$family = $package.PackageFamilyName
$data = Join-Path $local "Packages\$family\LocalState\BoostSSH"
if (Test-Path -LiteralPath $data) { throw 'A Store profile already exists. Use a fresh test account.' }
$project = Join-Path $PSScriptRoot '..\tests\BoostSSH.UiTests\BoostSSH.UiTests.csproj'
& dotnet run -c Release --project $project -- $exe --store-disposable "$family!BoostSSH" $package.PackageFullName
if ($LASTEXITCODE) { throw 'Installed Store launch, activation or recovery failed.' }
if (!(Test-Path -LiteralPath "$data\profiles.db") -or (Test-Path -LiteralPath "$local\BoostSSH")) {
    throw 'The app did not isolate the installed profile.'
}
if ($WslDistro) {
    # Exercise the exported helper's mount points and interop. EOF closes the
    # relay before any key request or broker connection.
    $probe = @'
import os, subprocess, sys
def mounted(path):
    return subprocess.check_output(['/usr/bin/wslpath', '-u', path], text=True).rstrip('\n')
exe, lock = map(mounted, sys.argv[1:])
if not os.path.isfile(lock) or not os.access(exe, os.X_OK):
    raise SystemExit('Package LocalState or installed EXE inaccessible from WSL.')
subprocess.run([exe, '--wsl-agent'], stdin=subprocess.DEVNULL, check=True, timeout=15)
'@
    & wsl.exe --distribution $WslDistro --exec /usr/bin/python3 -I -B -c $probe $exe "$data\writer.lock"
    if ($LASTEXITCODE) { throw 'WSL path visibility or relay activation failed.' }
    Write-Host 'PASS WSL access to package profile and relay.'
}

# https://learn.microsoft.com/windows/uwp/debug-test-perf/windows-app-certification-kit
$output = Join-Path $PSScriptRoot '..\artifacts\store-tests'
$null = [IO.Directory]::CreateDirectory($output)
$report = [IO.Path]::GetFullPath((Join-Path $output ("wack-" + [guid]::NewGuid().ToString('N') + '.xml')))
& $wack reset | Out-Host
if ($LASTEXITCODE) { throw 'WACK reset failed.' }
& $wack test -packagefullname $package.PackageFullName -reportoutputpath $report | Out-Host
if ($LASTEXITCODE -or !(Test-Path -LiteralPath $report)) { throw "WACK failed. Check $report" }
$result = [xml]::new()
$result.Load($report)
if ($result.REPORT.OVERALL_RESULT -ne 'PASS' -or $result.REPORT.PARTIAL_RUN -eq 'TRUE') {
    throw "WACK did not report a full pass. Check $report"
}
Write-Host "PASS WACK for $($package.PackageFullName). Review warnings in $report"
