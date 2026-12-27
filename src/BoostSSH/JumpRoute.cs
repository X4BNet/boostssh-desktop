using BoostSSH.Sync;

namespace BoostSSH;

internal sealed record JumpHop(string Id, string Host, int Port, string Protocol, string Username,
    string? IdentityId, string? ViaId);

internal static class JumpRoute
{
    internal static JumpHop[]? Capture(SyncedConnection target, IReadOnlyList<SyncedConnection> connections)
    {
        try
        {
            return App.Route(target, connections).Select(hop => new JumpHop(hop.Id, hop.Host, hop.Port,
                hop.Protocol, hop.Username, hop.IdentityId, hop.ViaId)).ToArray();
        }
        catch (InvalidOperationException) { return null; }
    }

    internal static bool Same(JumpHop[]? before, JumpHop[]? after) =>
        before != null && after != null && before.SequenceEqual(after);
}
