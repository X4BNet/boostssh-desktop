#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $RuntimeIdentifier = 'win-x64'
)
$ErrorActionPreference = 'Stop'
$version = '69ec07cccbefc8b3b475a35d0c356557d9a55f58'
$checksum = '9378547200718C63EFAF6F45CC6A868D0521B1CEEE5C7BCA556DFA2FB99BA0D6'
$cache = Join-Path $PSScriptRoot '.cache'
$root = Join-Path $cache 'v'
$marker = Join-Path $root 'boostssh-vcpkg-version'
$archive = Join-Path $cache "$version.tar.gz"
$exe = Join-Path $root 'vcpkg.exe'
$triplet = $RuntimeIdentifier.Substring(4) + '-boostssh'
$patch = Join-Path $PSScriptRoot 'patches/libssh-client-agent.patch'
$patchHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $patch).Hash
# Keep the old, unpatched classic-mode install from satisfying this request.
$installRoot = Join-Path $cache ('i-' + $patchHash.Substring(0, 12))
$installed = Join-Path $installRoot $triplet
$output = Join-Path $PSScriptRoot "out/$RuntimeIdentifier"
$overlay = Join-Path $PSScriptRoot 'triplets'
$priorRoot = $env:VCPKG_ROOT
$priorMetrics = $env:VCPKG_DISABLE_METRICS
try {
    $env:VCPKG_ROOT = $root
    $env:VCPKG_DISABLE_METRICS = '1'
    if ((Test-Path -LiteralPath $marker) -and (Get-Content -LiteralPath $marker) -ne $version) {
        throw 'The vcpkg source version changed. Clear native/.cache and rebuild.'
    }
    if (!(Test-Path -LiteralPath $marker) -or !(Test-Path -LiteralPath $exe)) {
        New-Item -ItemType Directory -Force -Path $root | Out-Null
        Invoke-WebRequest "https://codeload.github.com/microsoft/vcpkg/tar.gz/$version" -OutFile $archive
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash -ne $checksum) {
            throw 'Unexpected vcpkg source archive checksum.'
        }
        & tar.exe -xf $archive -C $root --strip-components 1
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract vcpkg.' }
        & (Join-Path $root 'bootstrap-vcpkg.bat') -disableMetrics
        if ($LASTEXITCODE -ne 0) { throw 'Could not bootstrap vcpkg.' }
        $version | Set-Content -LiteralPath $marker -Encoding ascii
    }

    # Start from the checksum-pinned port, preserving its own patches and archive hash.
    $port = Join-Path $cache 'ports/libssh'
    New-Item -ItemType Directory -Force -Path $port | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $root 'ports/libssh') -File |
        Copy-Item -Destination $port -Force
    Copy-Item -LiteralPath $patch -Destination $port -Force
    $recipe = Join-Path $port 'portfile.cmake'
    $cmake = Get-Content -LiteralPath $recipe -Raw
    $lastPatch = 'android-glob-tilde.diff'
    if (!$cmake.Contains($lastPatch)) { throw 'Review the updated libssh patch list.' }
    $cmake.Replace($lastPatch, "$lastPatch`n        libssh-client-agent.patch") |
        Set-Content -LiteralPath $recipe -NoNewline -Encoding utf8
    & $exe install --classic "--overlay-triplets=$overlay" "--overlay-ports=$port" `
        "--x-install-root=$installRoot" "libssh[core,zlib]:$triplet"
    if ($LASTEXITCODE -ne 0) { throw "libssh build for $RuntimeIdentifier failed." }
    $binary = Join-Path $installed 'bin/ssh.dll'
    if (!(Test-Path -LiteralPath $binary)) { throw "Missing $binary" }

    New-Item -ItemType Directory -Force -Path $output | Out-Null

    # Only mosh-client is launched. SSH authentication and bootstrap stay in libssh.
    if ($RuntimeIdentifier -eq 'win-x64') {
        $moshArch = 'x86_64'
        $moshHash = '899E4ADE3BDF817AA6417D53D1A5C3241E9BEAC655B93A5403C9FBE39394CEC2'
    } else {
        $moshArch = 'aarch64'
        $moshHash = '554D74142F8D6AF25BB3FF169EC5C7B326DF87C736D63D469D9A3461BF148573'
    }
    $moshBase = "mosh-rs-v0.2.0-$moshArch-pc-windows-msvc"
    $moshZip = Join-Path $cache "$moshBase.zip"
    $moshUrl = "https://github.com/Arunjay4213/mosh-rs/releases/download/v0.2.0/$moshBase.zip"
    if (!(Test-Path -LiteralPath $moshZip)) {
        Invoke-WebRequest $moshUrl -OutFile $moshZip
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $moshZip).Hash -ne $moshHash) {
        throw 'Unexpected mosh-rs package checksum.'
    }
    & tar.exe -xf $moshZip -C $cache "$moshBase/mosh-client.exe" "$moshBase/LICENSE"
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract mosh-client.' }
    Copy-Item -LiteralPath (Join-Path $cache "$moshBase/mosh-client.exe") -Destination $output -Force
    $notices = foreach ($port in 'libssh', 'openssl', 'zlib') {
        "=== $port ==="
        Get-Content -LiteralPath (Join-Path $installed "share/$port/copyright") -Raw
    }
    $notices += "libssh 0.12.2 modified by BoostSSH for client-only agent forwarding. Patch SHA-256 $patchHash"
    $notices += 'Source: https://github.com/X4BNet/boostssh-desktop/tree/main/native/patches'
    $notices += '=== mosh-rs v0.2.0, unmodified mosh-client.exe ==='
    $notices += 'Source: https://github.com/Arunjay4213/mosh-rs/tree/v0.2.0'
    $notices += Get-Content -LiteralPath (Join-Path $cache "$moshBase/LICENSE") -Raw
    $notices | Set-Content -LiteralPath (Join-Path $output 'NOTICES.txt') -Encoding utf8
    Copy-Item -LiteralPath $binary -Destination $output -Force
    Write-Host "Built $RuntimeIdentifier libssh in $output"
}
finally {
    $env:VCPKG_ROOT = $priorRoot
    $env:VCPKG_DISABLE_METRICS = $priorMetrics
}
