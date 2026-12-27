#Requires -Version 7.0
[CmdletBinding()]
param([switch] $NativeWorker, [switch] $CollectOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$previousWorker = $env:BOOSTSSH_TEST_NATIVE_WORKER
Push-Location $root
try {
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or !($IsWindows -or $IsLinux)) {
        throw 'Run on x64 Windows or Linux.'
    }
    if ($IsWindows -and !(Test-Path -LiteralPath "$root/native/out/win-x64/ssh.dll")) {
        throw 'Build libssh first with native/Build-Libssh.ps1.'
    }
    $env:BOOSTSSH_TEST_NATIVE_WORKER = $null
    if ($NativeWorker) {
        $worker = if ($IsWindows) { "$root/artifacts/worker/win-x64/BoostSSH.Worker.exe" }
                  else { "$root/artifacts/linux-x64/BoostSSH.Worker" }
        if (!(Test-Path -LiteralPath $worker -PathType Leaf)) { throw 'Publish the x64 application before the native worker test.' }
        $env:BOOSTSSH_TEST_NATIVE_WORKER = $worker
    }
    $dest = "$root/artifacts/coverage"
    if (Test-Path -LiteralPath $dest) {
        Move-Item -LiteralPath $dest -Destination "$root/artifacts/coverage-$([guid]::NewGuid())"
    }
    $build = @()
    if ($IsWindows) {
        # The solution also builds the Windows-only FlaUI harness.
        dotnet build BoostSSH.sln -c Release --nologo -p:BaseOutputPath=bin/qa/
        if ($LASTEXITCODE) { throw 'Compilation failed.' }
        $build = @('--no-build')
    }
    $failures = @()
    foreach ($project in Get-ChildItem "$root/tests/*.Tests/*.csproj" | Sort-Object Name) {
        if (!$IsWindows -and $project.BaseName -like "*.Windows.Tests") { continue }
        dotnet test $project.FullName @build -c Release -p:BaseOutputPath=bin/qa/ --settings coverage.runsettings --results-directory "$dest/$($project.BaseName)" --logger trx
        if ($LASTEXITCODE) { $failures += $project.Name }
    }
    $options = @()
    if ($CollectOnly) { $options += '--collect-only' }
    python scripts/coverage.py @options
    if ($LASTEXITCODE) { $failures += '90% global branch coverage' }
    if ($failures) { throw "Failed checks: $($failures -join ', ')" }
}
finally {
    $env:BOOSTSSH_TEST_NATIVE_WORKER = $previousWorker
    Pop-Location
}
