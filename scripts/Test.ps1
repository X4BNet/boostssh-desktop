#Requires -Version 7.0
[CmdletBinding()]
param([switch] $NativeWorker)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$previousWorker = $env:BOOSTSSH_TEST_NATIVE_WORKER
Push-Location $root
try {
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
        throw 'Test only on x64 Windows.'
    }
    if (!(Test-Path -LiteralPath "$root/native/out/win-x64/ssh.dll")) {
        throw 'Build libssh first with native/Build-Libssh.ps1.'
    }
    $env:BOOSTSSH_TEST_NATIVE_WORKER = $null
    if ($NativeWorker) {
        $worker = "$root/artifacts/worker/win-x64/BoostSSH.Worker.exe"
        if (!(Test-Path -LiteralPath $worker -PathType Leaf)) { throw 'Publish win-x64 before the native worker test.' }
        $env:BOOSTSSH_TEST_NATIVE_WORKER = $worker
    }
    $dest = "$root/artifacts/coverage"
    if (Test-Path -LiteralPath $dest) {
        Move-Item -LiteralPath $dest -Destination "$root/artifacts/coverage-$([guid]::NewGuid())"
    }
    dotnet build BoostSSH.sln -c Release --nologo -p:BaseOutputPath=bin/qa/
    if ($LASTEXITCODE) { throw 'Compilation failed.' }
    $failures = @()
    foreach ($project in Get-ChildItem "$root/tests/*.Tests/*.csproj" | Sort-Object Name) {
        dotnet test $project.FullName --no-build -c Release -p:BaseOutputPath=bin/qa/ --settings coverage.runsettings --results-directory "$dest/$($project.BaseName)" --logger trx
        if ($LASTEXITCODE) { $failures += $project.Name }
    }
    python scripts/coverage.py
    if ($LASTEXITCODE) { $failures += '90% global branch coverage' }
    if ($failures) { throw "Failed checks: $($failures -join ', ')" }
}
finally {
    $env:BOOSTSSH_TEST_NATIVE_WORKER = $previousWorker
    Pop-Location
}
