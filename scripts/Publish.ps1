#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('win-x64','win-arm64')][string] $RuntimeIdentifier='win-x64',
    [string] $GoogleDesktopClient
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
# Only distribute the two public desktop-client fields. Never copy an input
# document into the app, build logs, workers or distributed sidecar files.
$resource = $null
if ($PSBoundParameters.ContainsKey('GoogleDesktopClient')) {
    try {
        $config = Get-Content -LiteralPath $GoogleDesktopClient -Raw | ConvertFrom-Json -AsHashtable
        $installed = $config.installed
        if ($installed.client_id -isnot [string] -or
            $installed.client_id -cnotmatch '^697894035503-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com$' -or
            $installed.project_id -cne 'boostssh' -or
            $installed.client_secret -isnot [string] -or
            [string]::IsNullOrWhiteSpace($installed.client_secret)) { throw 'Unexpected client.' }
        $payload = @{ installed = [ordered]@{
            client_id = $installed.client_id
            client_secret = $installed.client_secret
        }} | ConvertTo-Json -Compress
    }
    catch { throw 'Expected the BoostSSH Google Desktop OAuth client file.' }
}
Push-Location $root
try {
    function Confirm-BinaryArchitecture([string] $file) {
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($file))
        try {
            $reader.BaseStream.Position = 60
            $reader.BaseStream.Position = $reader.ReadUInt32() + 4L
            $cpu = $reader.ReadUInt16()
            $target = if ($RuntimeIdentifier -eq 'win-arm64') { 0xaa64 } else { 0x8664 }
            if ($cpu -ne $target) { throw "Architecture mismatch in $file" }
        }
        finally { $reader.Dispose() }
    }
    Confirm-BinaryArchitecture "$root/native/out/$RuntimeIdentifier/ssh.dll"
    Confirm-BinaryArchitecture "$root/native/out/$RuntimeIdentifier/mosh-client.exe"
    # Publish the headless worker separately. It links the same sources that
    # the managed tests instrument and needs no Avalonia or Google components.
    $runtime = '10.0.16'
    $workerDir = "$root/artifacts/worker/$RuntimeIdentifier"
    $worker = "$workerDir/BoostSSH.Worker.exe"
    dotnet publish native/worker/BoostSSH.Worker.csproj -c Release -r $RuntimeIdentifier --self-contained true `
        "-p:RuntimeFrameworkVersion=$runtime" "-p:LibsshRid=$RuntimeIdentifier" -o $workerDir
    if ($LASTEXITCODE) { throw 'Worker publish failed.' }
    Confirm-BinaryArchitecture $worker
    $engine = "$root/artifacts/kubernetes/$RuntimeIdentifier"
    python -B native/kubernetes/package.py $RuntimeIdentifier $engine
    if ($LASTEXITCODE) { throw 'Kubernetes engine build failed.' }
    foreach ($minor in 35..38) { Confirm-BinaryArchitecture "$engine/boostssh-kube-engine-1.$minor.exe" }
    $dir = "$root/artifacts/$RuntimeIdentifier"
    if ($payload) {
        $resource = [IO.Path]::GetTempFileName()
        [IO.File]::WriteAllText($resource, $payload)
    }
    dotnet publish src/BoostSSH/BoostSSH.csproj -c Release -r $RuntimeIdentifier --self-contained true `
        "-p:KubeEngineDirectory=$engine" `
        "-p:RuntimeFrameworkVersion=$runtime" "-p:LibsshRid=$RuntimeIdentifier" "-p:WorkerImage=$worker" `
        "-p:BoostSshDesktopClientResource=$resource" `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:DebugType=embedded -p:PublishTrimmed=false -o $dir
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    $exe = "$dir/BoostSSH.exe"
    Confirm-BinaryArchitecture $exe
    # RuntimeIdentifier may not propagate to a referenced project. Check the exact
    # native payload in the uncompressed bundle without ever starting the executable.
    if (!('BoostSshBundleCheck' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.IO;
public static class BoostSshBundleCheck
{
    public static void Verify(string executable, string directory, string worker, string icon, string client)
    {
        byte[] package = File.ReadAllBytes(executable);
        bool bundled = package.AsSpan().IndexOf("BoostSSH.GoogleDesktop"u8) >= 0;
        if (bundled != !string.IsNullOrEmpty(client) ||
            (bundled && package.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(client)) < 0))
            throw new InvalidDataException("Unexpected Google desktop client packaging.");
        // PE resources store each PNG separately, without the ICO directory.
        byte[] ico = File.ReadAllBytes(icon);
        int count = BitConverter.ToUInt16(ico, 4);
        if (count != 9) throw new InvalidDataException("Unexpected number of application icon frames.");
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            int length = BitConverter.ToInt32(ico, entry + 8);
            int offset = BitConverter.ToInt32(ico, entry + 12);
            if (length <= 0 || package.AsSpan().IndexOf(ico.AsSpan(offset, length)) < 0)
                throw new InvalidDataException("Missing application icon frame " + i);
        }
        foreach (var path in new[] { Path.Combine(directory, "ssh.dll"), Path.Combine(directory, "mosh-client.exe"), worker })
        {
            byte[] native = File.ReadAllBytes(path);
            if (package.AsSpan().IndexOf(native.AsSpan()) < 0)
                throw new InvalidDataException("Missing or incorrect bundled " + Path.GetFileName(path));
        }
    }
}
"@
    }
    [BoostSshBundleCheck]::Verify($exe, "$root/native/out/$RuntimeIdentifier", $worker, "$root/src/BoostSSH/AppIcon.ico", $payload)
    $symbols = New-Item -ItemType Directory -Force -Path "$root/artifacts/symbols/$RuntimeIdentifier"
    foreach ($pdb in Get-ChildItem -LiteralPath $dir -File -Filter '*.pdb') {
        Move-Item -LiteralPath $pdb.FullName -Destination $symbols.FullName -Force
    }
    if ((Get-ChildItem -LiteralPath $dir -File -Recurse).Count -ne 1) { throw 'Unexpected sidecar files' }
    # Keep the executable standalone. Ship the matching managed and AOT
    # redistribution notices alongside the release archive, outside the app.
    $assets = Get-Content "$root/native/worker/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($pack in "microsoft.netcore.app.runtime.$RuntimeIdentifier", "microsoft.netcore.app.runtime.nativeaot.$RuntimeIdentifier") {
        $source = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ "$pack/$runtime" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$source) { throw "Missing runtime notices for $pack $runtime" }
        $notices = New-Item -ItemType Directory -Force -Path "$root/artifacts/notices/$RuntimeIdentifier/$pack"
        foreach ($file in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
            Copy-Item -LiteralPath (Join-Path $source $file) -Destination $notices.FullName -Force
        }
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath $exe
    if ($RuntimeIdentifier -eq 'win-arm64') { Write-Warning 'ARM64 is build-only and untested.' }
}
finally {
    Pop-Location
    if ($resource) { Remove-Item -LiteralPath $resource -Force }
}
