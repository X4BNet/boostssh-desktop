using BoostSSH.Transport;

namespace BoostSSH;

// Shared by the managed desktop and NativeAOT worker. This allowlist deliberately
// excludes StartSpec, login data, environment blocks and the Mosh session key.
internal sealed record SessionDetails(string Protocol, string State, long BytesReceived = 0,
    long BytesSent = 0, SshConnectionInfo? Ssh = null, string? MoshEndpoint = null,
    long StartedUnixMilliseconds = 0);

internal sealed partial class Worker
{
    private StartSpec? infoSpec;
    private SshShell? infoSsh;
    private SshConnectionInfo? negotiatedInfo;
    private SshConnectionInfo? moshBootstrap;
    private string? moshEndpoint;
    private long receivedBytes, sentBytes;
    private readonly long startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private SessionDetails SnapshotInfo(bool refreshEncryption = true)
    {
        if (refreshEncryption) negotiatedInfo = infoSsh?.GetConnectionInfo() ?? moshBootstrap;
        return new(infoSpec?.Protocol ?? "", ready ? "Connected" : "Connecting",
            Interlocked.Read(ref receivedBytes), Interlocked.Read(ref sentBytes), negotiatedInfo, moshEndpoint, startedAt);
    }
}
