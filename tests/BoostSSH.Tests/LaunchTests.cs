using System.Buffers.Binary;
using System.Text.Json;
using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class LaunchTests
{
    [Fact]
    public void CommandDotNetParsesSavedAdHocAndAgentRequests()
    {
        var saved = CommandLine.Parse(["open", "saved-id", "--new-window", "--snippet", "snippet-id"]);
        Assert.Equal(0, saved.Code);
        Assert.Equal("saved-id", saved.Request!.ConnectionId);
        Assert.True(saved.Request.NewWindow);
        Assert.Equal("snippet-id", saved.Request.SnippetId);
        var quick = CommandLine.Parse(["ssh", "alice@[::1]:2200", "--tab", "--name", "Development"]);
        Assert.Equal("alice@[::1]:2200", quick.Request!.Destination);
        Assert.True(quick.Request.Tab);
        Assert.Equal("Development", quick.Request.Name);
        Assert.True(CommandLine.Parse(["start-agent"]).Request!.Agent);
        Assert.True(CommandLine.Parse(["--agent"]).Request!.Agent);
        Assert.NotNull(CommandLine.Parse([]).Request);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--unknown")]
    [InlineData("--connect")]
    public void HelpAndInvalidSyntaxDoNotLaunch(string arg) => Assert.Null(CommandLine.Parse([arg]).Request);

    [Fact]
    public void CliRejectsConflictingAndInvalidOverrides()
    {
        foreach (var args in new[] {
            new[] { "--connect", "id", "--destination", "host" },
            new[] { "--connect", "id", "--username", "other" },
            new[] { "--destination", "host", "--port", "0" },
            new[] { "--destination", "host", "--protocol", "ftp" },
            new[] { "--destination", "host", "--new-window", "--tab" },
            new[] { "--agent", "--destination", "host" },
            new[] { "--connect", "bad" + (char)10 + "id" } })
        {
            var parsed = CommandLine.Parse(args);
            Assert.NotEqual(0, parsed.Code);
            Assert.Null(parsed.Request);
        }
    }

    [Fact]
    public async Task RequestsRoundTripAndBoundFraming()
    {
        var request = new LaunchRequest(Guid.NewGuid(), Destination: "user@host", Port: 2222, Tab: true);
        using var stream = new MemoryStream();
        await LaunchRequest.Write(stream, request, TestContext.Current.CancellationToken);
        stream.Position = 0;
        Assert.Equal(request, await LaunchRequest.Read(stream, TestContext.Current.CancellationToken));
        using var empty = new MemoryStream();
        Assert.Null(await LaunchRequest.Read(empty, TestContext.Current.CancellationToken));
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, LaunchRequest.Limit + 1);
        using var invalid = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => LaunchRequest.Read(invalid, TestContext.Current.CancellationToken));
        using var truncated = new MemoryStream(new byte[] { 1 });
        await Assert.ThrowsAsync<EndOfStreamException>(() => LaunchRequest.Read(truncated, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => new LaunchRequest(Guid.Empty).Encode());
        Assert.Throws<ArgumentException>(() => new LaunchRequest(Guid.NewGuid(), Destination: new string('a', 1025)).Encode());
    }

    [Fact]
    public void CatalogueProjectsOnlyAllowedMetadataAndWithdrawsOnLockOrDisable()
    {
        using var fixture = new ProfileFixture();
        var state = SyncState.CreateLocal();
        var group = new SyncedGroup(Guid.NewGuid().ToString(), "Development");
        var identity = new SyncedIdentity(Guid.NewGuid().ToString(), "Login", "alice",
            Password: "PASSWORD-MUST-NOT-APPEAR", PrivateKey: "PRIVATE-KEY-MUST-NOT-APPEAR", Passphrase: "PHRASE-MUST-NOT-APPEAR");
        state.Upsert(group);
        state.Upsert(identity);
        state.Upsert(new SyncedSnippet(Guid.NewGuid().ToString(), "Secret script", "SCRIPT-MUST-NOT-APPEAR"));
        var connection = new SyncedConnection(Guid.NewGuid().ToString(), "Database", "db.invalid", 2200,
            "alice", IdentityId: identity.Id, GroupId: group.Id, MoshCommand: "COMMAND-MUST-NOT-APPEAR");
        state.Upsert(connection);
        var target = new SearchTarget(Path.Combine(fixture.Folder, "BoostSSH.exe"), null);
        const string profile = "0123456789ABCDEF";
        var publisher = new SearchPublisher(profile, target, Path.Combine(fixture.Folder, "search"));
        publisher.Publish(true, state, false);
        var text = File.ReadAllText(publisher.FilePath);
        Assert.DoesNotContain("MUST-NOT-APPEAR", text);
        var catalogue = SearchCatalogue.Read(publisher.FilePath);
        var item = Assert.Single(catalogue.Connections);
        Assert.Equal("Development", item.Group);
        Assert.Equal("alice", item.Username);
        Assert.Equal(new[] { "--connect", connection.Id, "--profile-id", profile, "--vault", state.VaultId },
            catalogue.Arguments(connection.Id));
        publisher.Publish(true, state, true);
        Assert.Empty(SearchCatalogue.Read(publisher.FilePath).Connections);
        Assert.True(SearchCatalogue.Read(publisher.FilePath).Locked);
        state.DeleteConnection(connection.Id);
        publisher.Publish(true, state, false);
        Assert.Empty(SearchCatalogue.Read(publisher.FilePath).Connections);
        publisher.Publish(false, state, false);
        Assert.False(File.Exists(publisher.FilePath));
    }

    [Fact]
    public void ImportedLocalShellWithoutAPortKeepsTheCatalogueReadable()
    {
        using var fixture = new ProfileFixture();
        var state = SyncState.CreateLocal();
        var shell = new SyncedConnection(Guid.NewGuid().ToString(), "Shell", "pwsh", 0, Protocol: "local");
        state.Upsert(shell);
        state.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Server", "server.invalid"));
        var publisher = new SearchPublisher("0123456789ABCDEF", new(Path.Combine(fixture.Folder, "BoostSSH.exe"), null),
            Path.Combine(fixture.Folder, "search"));
        publisher.Publish(true, state, false);

        var entries = SearchCatalogue.Read(publisher.FilePath).Connections;
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, e => e.Id == shell.Id && e.Protocol == "local");
        Assert.Equal(0, state.Connections.Single(c => c.Id == shell.Id).Port);
    }

    [Fact]
    public void UnrepresentableSearchMetadataDoesNotHideOtherProfiles()
    {
        using var fixture = new ProfileFixture();
        var state = SyncState.CreateLocal();
        var valid = new SyncedConnection(Guid.NewGuid().ToString(), "Server", "server.invalid");
        state.Upsert(valid);
        state.Upsert(valid with { Id = Guid.NewGuid().ToString(), Name = new string('x', 1025) });
        state.Upsert(valid with { Id = Guid.NewGuid().ToString(), Name = "two\nlines" });
        var publisher = new SearchPublisher("0123456789ABCDEF", new(Path.Combine(fixture.Folder, "BoostSSH.exe"), null),
            Path.Combine(fixture.Folder, "search"));
        publisher.Publish(true, state, false);

        Assert.Equal(valid.Id, Assert.Single(SearchCatalogue.Read(publisher.FilePath).Connections).Id);
        Assert.Equal(3, state.Connections.Count);
    }

    [Theory]
    [InlineData(10001, "x")]
    [InlineData(400, "界")]
    public void LargeCataloguesStayWithinTheReadersRowAndByteLimits(int count, string character)
    {
        using var fixture = new ProfileFixture();
        var state = SyncState.CreateLocal();
        var name = character == "x" ? character : new string(character[0], 1024);
        for (int i = 0; i < count; i++)
        {
            var id = Guid.NewGuid().ToString();
            state.Snapshot.Write("Connection:" + id,
                new(id, 0, new() { ["nickname"] = name, ["address"] = "host" }), state.Data.Device);
        }
        var publisher = new SearchPublisher("0123456789ABCDEF", new(Path.Combine(fixture.Folder, "BoostSSH.exe"), null),
            Path.Combine(fixture.Folder, "search"));
        publisher.Publish(true, state, false);
        var listed = SearchCatalogue.Read(publisher.FilePath).Connections;
        Assert.InRange(listed.Length, 1, count - 1);
        if (count == 10001) Assert.Equal(10000, listed.Length);
    }

    [Fact]
    public void CatalogueRejectsArbitraryExecutablesAndAmbiguousTargets()
    {
        Assert.Throws<InvalidDataException>(() => new SearchCatalogue("profile", "vault",
            new("cmd.exe", null), []).ValidateTarget());
        Assert.Throws<InvalidDataException>(() => new SearchCatalogue("profile", "vault",
            new(null, "other!Bad"), []).ValidateTarget());
        Assert.Throws<InvalidDataException>(() => new SearchCatalogue("profile", "vault",
            new("BoostSSH.exe", "package!BoostSSH"), []).ValidateTarget());
        new SearchCatalogue("profile", "vault", new(null, "BoostSSH.Test_abcdef!BoostSSH"), []).ValidateTarget();
    }
}
