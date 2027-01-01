using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoostSSH.Sync.Tests;

public class BackupTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static string Fixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Interop", "AndroidLocal.json"));
    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData("4.4.0-26100-Microsoft", true)]
    [InlineData("4.4.0-19041-Microsoft", true)]
    [InlineData("4.4.0-210-generic", false)]
    [InlineData("5.15.167.4-microsoft-standard-WSL2", false)]
    [InlineData("6.8.0-52-generic", false)]
    public void OnlyLegacyWslKernelsNeedTheBackupWorkaround(string release, bool expected) =>
        Assert.Equal(expected, WslBackup.IsWsl1(release));

    [Fact]
    public async Task AndroidBackupStillOpensDuringGarbageCollections()
    {
        // Simulate allocations elsewhere in the desktop while a single import runs.
        // No other backup operation or shared stream is needed to reproduce this.
        using var stop = new ManualResetEventSlim();
        var collector = new Thread(() =>
        {
            while (!stop.Wait(5)) GC.Collect(0);
        }) { IsBackground = true };
        var fixture = Fixture;
        collector.Start();
        try
        {
            for (int i = 0; i < 3; ++i)
            {
                using var input = Bytes(fixture);
                var restored = await LocalBackup.ImportAsync(SyncState.CreateLocal(), input, "fixture-π");
                Assert.Equal("app.test", Assert.Single(restored.Connections).Host);
            }
        }
        finally
        {
            stop.Set();
            collector.Join();
        }
    }

    [Fact]
    public async Task IndependentBackupsRoundTripWhenStartedTogether()
    {
        async Task RoundTrip(string name)
        {
            var state = SyncState.CreateLocal();
            state.Upsert(new SyncedConnection(Id(), name, "example.invalid"));
            using var output = new MemoryStream();
            await LocalBackup.ExportAsync(state, output, "fixture-π");
            output.Position = 0;
            var restored = await LocalBackup.ImportAsync(SyncState.CreateLocal(), output, "fixture-π");
            Assert.Equal(name, Assert.Single(restored.Connections).Name);
        }

        await Task.WhenAll(RoundTrip("first"), RoundTrip("second"));
    }

    [Fact]
    public async Task AuthenticatesBeforeReadingPlaintextAndRejectsWrongHeaders()
    {
        var initial = SyncState.CreateLocal();
        var before = initial.Export();
        Task<SyncState> Import(string text) => LocalBackup.ImportAsync(initial, Bytes(text), "wrong");
        var sample = Fixture;
        await Assert.ThrowsAsync<InvalidDataException>(() => Import(sample));
        foreach (var (field, value) in new (string, JsonNode)[]
        {
            ("formatVersion", 1), ("schemaVersion", 2), ("kdf.name", "unsupported"),
            ("kdf.memoryKiB", 1024), ("kdf.iterations", 5), ("kdf.parallelism", 0),
            ("cipher.name", "unsupported"), ("createdAt", "bad"), ("createdAt", "T"),
            ("createdAt", "TZ"), ("kdf.salt", "AA"), ("cipher.nonce", "AA")
        })
        {
            var header = JsonNode.Parse(sample)!;
            var parts = field.Split('.');
            var section = parts.Length > 1 ? header[parts[0]]! : header;
            section[parts[^1]] = value;
            await Assert.ThrowsAsync<InvalidDataException>(() => Import(header.ToJsonString()));
        }
        foreach (string malformed in new[]
        {
            "", "{}", "{\"ciphertext\":1}", "{\"ciphertext\"!}", "{\"ciphertext\":\"\"}",
            "{\"ciphertext\":\"a\",\"ciphertext\":\"b\"}", "{\"ciphertext\":\"\\u0",
            "{\"ciphertext\":\"\\uXXXX\"}", "{\"ciphertext\":\"\\n\"}", "{\"ciphertext\":\"AB C\"}",
            "{\"ciphertext\":\"A=BB\"}", "{\"ciphertext\":\"Aπ\"}", "{\"ciphertext\":\"!!\"}",
            "{\"ciphertext\":\"abcd", "{\"abc", new string(' ', 65537), sample + "{}",
            sample.Replace("\"formatVersion\":2", "\"formatVersion\":2,\"formatVersion\":2")
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => Import(malformed));
        Assert.Equal(before, initial.Export());
    }

    [Fact]
    public async Task AcceptsLegacyEscapesWhitespaceAndPadding()
    {
        var json = JsonNode.Parse(Fixture)!;
        string data = json["cipher"]!["ciphertext"]!.GetValue<string>();
        string padded = data.PadRight((data.Length + 3) / 4 * 4, '=');
        string escaped = "\\u" + ((int)padded[0]).ToString("X4") + padded[1..].Replace("/", "\\/").Replace("=", "\\u003d");
        string legacy = Fixture.Replace(data, escaped).Replace("\"ciphertext\":", "\"ciphertext\"\r\n:\t ");
        var imported = await LocalBackup.ImportAsync(SyncState.CreateLocal(), Bytes(legacy), "fixture-π");
        Assert.Single(imported.Connections);
    }

    private static JsonObject Payload()
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        BackupRows.Write(SyncState.CreateLocal(), writer, 1024, default);
        return JsonNode.Parse(stream.ToArray())!.AsObject();
    }

    private static void Add(JsonObject payload, string section, string id, long modified,
        params (string, string?)[] values)
    {
        var record = new VaultRow(id, modified, values.ToDictionary(v => v.Item1, v => v.Item2));
        payload[section]!.AsArray().Add(JsonNode.Parse(Wire.Encode(record)));
    }

    private static SyncState Merge(SyncState state, JsonObject value) =>
        BackupRows.Merge(state, Bytes(value.ToJsonString()), default);

    private static SyncState RestoreBackup(SyncState state)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            BackupRows.Write(state, writer, 1024 * 1024, default);
        stream.Position = 0;
        return BackupRows.Merge(SyncState.CreateLocal(), stream, default);
    }

    [Fact]
    public async Task RemoteConnectionDeletionDoesNotLeaveDanglingCountersInBackups()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        string code = DriveSyncClient.NewRecoveryCode(), deleted = Id(), retained = Id();
        var payload = Payload();
        foreach (string id in new[] { deleted, retained })
        {
            Add(payload, "connections", id, 1, ("address", "host.test"), ("type", "0"));
            Add(payload, "connectionCounters", Id(), 2, ("connection", id), ("count", "4"));
        }
        var first = await client.CreateAsync(code, Merge(SyncState.CreateLocal(), payload));
        var second = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync()), code);
        second.DeleteConnection(deleted);
        await client.SyncAsync(second);

        var restored = RestoreBackup(await client.SyncAsync(first));
        Assert.Equal(retained, Assert.Single(restored.Connections).Id);
        Assert.Equal(retained, Assert.Single(restored.Data.DeviceRows.Values).Get("connection"));
    }

    [Fact]
    public async Task RemoteIconRestorationDoesNotExportBothLiveAndDeletedRows()
    {
        using var drive = new TestDrive();
        var client = drive.Client;
        string code = DriveSyncClient.NewRecoveryCode(), profile = Id(), name = SyncState.ConnectionIconKey(profile);
        var first = await client.CreateAsync(code);
        first.Upsert(new SyncedConnection(profile, "Host", "host.test"));
        first.SetPreference(name, "server|⭐");
        first = await client.SyncAsync(first);
        first.RemoveConnectionIcon(profile);
        first = await client.SyncAsync(first);
        var second = await client.RestoreAsync(Assert.Single(await client.DiscoverAsync()), code);
        second.SetPreference(name, "server|🚀");
        await client.SyncAsync(second);

        var restored = RestoreBackup(await client.SyncAsync(first));
        Assert.Equal("server|🚀", restored.GetPreference(name));
    }

    [Fact]
    public void PartialBackupCanUpdateValuesForExistingFields()
    {
        var first = Payload();
        string personal = VaultSnapshot.FieldId("terminal:backspace"), device = Id(), value = Id();
        Add(first, "configFields", personal, 1, ("name", "terminal:backspace"));
        Add(first, "configFields", device, 1, ("name", "notifications:enabled"));
        Add(first, "configValues", value, 1, ("field", device), ("value", "true"));
        var state = Merge(SyncState.CreateLocal(), first);
        var changes = Payload();
        Add(changes, "configValues", Id(), 2, ("field", personal), ("value", "8"));
        Add(changes, "configValues", value, 2, ("field", device), ("value", "false"));
        var restored = RestoreBackup(Merge(state, changes));
        Assert.Equal("8", restored.GetPreference("terminal:backspace"));
        Assert.Equal("false", restored.Data.DeviceRows["ConfigValue:" + value].Get("value"));
    }

    [Theory]
    [InlineData("notifications:enabled")]
    [InlineData("terminal:backspace")]
    public void DeletingAFieldCannotOrphanTheValueInTheNextBackup(string name)
    {
        var first = Payload();
        string field = VaultSnapshot.FieldId(name), value = VaultSnapshot.ValueId(name);
        Add(first, "configFields", field, 1, ("name", name));
        Add(first, "configValues", value, 1, ("field", field), ("value", "8"));
        var state = Merge(SyncState.CreateLocal(), first);
        var changes = Payload();
        Add(changes, "deletedItems", field, 2);
        var restored = RestoreBackup(Merge(state, changes));
        Assert.Null(restored.GetPreference(name));
        Assert.DoesNotContain("ConfigValue:" + value, restored.Data.DeviceRows.Keys);
        Assert.Contains("DeletedItem:" + value, restored.Data.DeviceRows.Keys);
    }

    [Theory]
    [InlineData("portForwards", "connection")]
    [InlineData("connectionCounters", "connection")]
    [InlineData("connectionIdentities", "connection")]
    [InlineData("connectionIdentities", "identity")]
    [InlineData("groupMemberships", "connection")]
    [InlineData("groupMemberships", "group")]
    [InlineData("configValues", "field")]
    public void UnsetRequiredParentsDoNotSpoilOtherBackupRows(string section, string missing)
    {
        var payload = Payload();
        string host = Id(), login = Id(), group = Id(), omitted = Id(), absent = Id();
        Add(payload, "connections", host, 1, ("address", "host.test"));
        Add(payload, "identities", login, 1, ("username", "test"));
        Add(payload, "groups", group, 1, ("name", "Test"));
        (string, string?)[] remaining = (section, missing) switch
        {
            ("connectionIdentities", "connection") => [("identity", login)],
            ("groupMemberships", "connection") => [("group", group)],
            (_, "identity" or "group") => [("connection", host)],
            _ => []
        };
        Add(payload, section, omitted, 2, remaining);
        Add(payload, section, absent, 2, remaining);
        payload[section]![1]!["values"]![missing] = null;

        var result = Merge(SyncState.CreateLocal(), payload);
        var restored = RestoreBackup(result);
        Assert.Equal(host, Assert.Single(restored.Connections).Id);
        Assert.Equal(login, Assert.Single(restored.Identities).Id);
        Assert.Equal(group, Assert.Single(restored.Groups).Id);
        foreach (string id in new[] { omitted, absent })
        {
            // Android ignores unbound preferences and retires other orphaned rows.
            if (section != "configValues") Assert.Contains("DeletedItem:" + id, restored.Data.DeviceRows.Keys);
            Assert.DoesNotContain(result.Data.DeviceRows, pair => pair.Value.Id == id && VaultSnapshot.Kind(pair.Key) != "DeletedItem");
            Assert.DoesNotContain(result.Snapshot.Records.Keys, key => VaultSnapshot.Id(key) == id && result.Snapshot.Get(key) != null);
        }
    }

    [Fact]
    public void MissingOneParentDoesNotExcuseAnExplicitlyWrongOtherParent()
    {
        var payload = Payload();
        string group = Id();
        Add(payload, "groups", group, 1, ("name", "Test"));
        Add(payload, "connectionIdentities", Id(), 2, ("connection", group));
        Assert.Throws<InvalidDataException>(() => Merge(SyncState.CreateLocal(), payload));
    }

    [Fact]
    public void OnlyWinningBackupDeletionsRetireDependentConnectionRows()
    {
        string connection = Id(), group = Id(), identity = Id(), membership = Id(), login = Id(), forward = Id(), counter = Id();
        var first = Payload();
        Add(first, "groups", group, 1, ("name", "Production"));
        Add(first, "identities", identity, 1, ("username", "example"));
        Add(first, "connections", connection, 2, ("address", "host.test"));
        Add(first, "groupMemberships", membership, 3, ("group", group), ("connection", connection));
        Add(first, "connectionIdentities", login, 3, ("identity", identity), ("connection", connection));
        Add(first, "portForwards", forward, 3, ("connection", connection), ("localPort", "2222"), ("remotePort", "22"));
        Add(first, "connectionCounters", counter, 3, ("connection", connection), ("count", "1"));
        var state = Merge(SyncState.CreateLocal(), first);
        var old = Payload();
        Add(old, "deletedItems", connection, 1);
        Assert.Equal(state.Export(), Merge(state, old).Export());
        var newer = Payload();
        Add(newer, "deletedItems", connection, 4);
        var restored = RestoreBackup(Merge(state, newer));
        Assert.Empty(restored.Connections);
        Assert.Single(restored.Groups);
        Assert.Single(restored.Identities);
        foreach (var child in new[] { membership, login, forward, counter })
            Assert.Contains("DeletedItem:" + child, restored.Data.DeviceRows.Keys);
    }

    [Fact]
    public void RemovingABackupUserDoesNotLeaveAnUnrestorableOwnerReference()
    {
        var first = Payload();
        string owner = Id(), field = Id();
        Add(first, "users", owner, 1, ("name", "Original"));
        Add(first, "configFields", field, 1, ("name", "notifications:enabled"));
        var row = first["configFields"]![0]!;
        row["ownerId"] = owner;
        row["lastUpdatedById"] = owner;
        var state = Merge(SyncState.CreateLocal(), first);
        var changes = Payload();
        Add(changes, "deletedItems", owner, 2);
        var restored = RestoreBackup(Merge(state, changes));
        var kept = restored.Data.DeviceRows["ConfigField:" + field];
        Assert.Equal(SyncState.Owner, kept.OwnerId);
        Assert.Equal(SyncState.Owner, kept.LastUpdatedById);
    }

    [Fact]
    public void WinningBackupDeletionRetiresTheConnectionsTerminalSnapshot()
    {
        string id = Id(), shared = Id();
        var initial = Payload();
        Add(initial, "connections", id, 12, ("nickname", "Host"));
        var original = Merge(SyncState.CreateLocal(), initial);
        var profile = new ConnectionTerminalProfile(false, new() { ["theme"] = "1" });
        profile.Save(original, id);
        profile.Save(original, shared);

        foreach (int time in new[] { 10, 12, 14 })
        {
            var changes = Payload();
            Add(changes, "deletedItems", id, time);
            var merged = Merge(original, changes);
            var name = ConnectionTerminalProfile.Key(id);
            Assert.Equal(time < 12, merged.GetPreference(name) != null);
            Assert.Equal(time < 12, merged.Snapshot.Get("ConfigField:" + VaultSnapshot.FieldId(name)) != null);
            var restored = RestoreBackup(merged);
            Assert.Equal(time < 12, restored.GetPreference(name) != null);
            Assert.Equal("1", ConnectionTerminalProfile.Read(restored, shared).Values["theme"]);
        }
    }

    [Fact]
    public void OnlyWinningConnectionDeletionsRemoveIconsFromPersonalBackups()
    {
        string profile = Id(), shared = Id(), cluster = Id();
        var first = Payload();
        Add(first, "connections", profile, 12, ("nickname", "Server"), ("type", "0"));
        foreach (var name in new[] { SyncState.ConnectionIconKey(profile), SyncState.ConnectionIconKey(shared),
                     SyncState.ConnectionIconKey(cluster, true) })
        {
            var field = Id();
            Add(first, "configFields", field, 11, ("name", name));
            Add(first, "configValues", Id(), 11, ("field", field), ("value", "server|⭐"));
        }
        var state = Merge(SyncState.CreateLocal(), first);
        foreach (int time in new[] { 10, 14 })
        {
            var deletion = Payload();
            Add(deletion, "deletedItems", profile, time);
            state = Merge(state, deletion);
            Assert.Equal(time == 10 ? "server|⭐" : null, state.GetPreference(SyncState.ConnectionIconKey(profile)));
            Assert.Equal("server|⭐", state.GetPreference(SyncState.ConnectionIconKey(shared)));
            Assert.Equal("server|⭐", state.GetPreference(SyncState.ConnectionIconKey(cluster, true)));
        }
    }

    [Fact]
    public void PersonalMergeProtectsDeviceMetadataAndNewerRows()
    {
        var first = Payload();
        string user = Id(), profile = Id(), counter = Id(), config = Id(), ignored = Id(), snippet = Id();
        Add(first, "users", user, 1, ("name", "Personal"), ("disabled", "false"));
        Add(first, "connections", profile, 9, ("nickname", "Main"), ("type", "0"), ("port", "22"));
        Add(first, "connectionCounters", counter, 6, ("connection", profile), ("count", "4"));
        Add(first, "configFields", config, 8, ("name", "notifications:enabled"));
        Add(first, "configValues", Id(), 9, ("field", config), ("value", "true"));
        Add(first, "configFields", ignored, 2, ("name", "pinlock:pin"));
        Add(first, "configValues", Id(), 9, ("field", ignored), ("value", "never"));
        Add(first, "configFields", Id(), 0, ("name", "terminal:font_size"));
        Add(first, "configValues", Id(), 1);
        Add(first, "snippets", snippet, 10, ("name", "keep"));
        var state = Merge(SyncState.CreateLocal(), first);
        Assert.Equal(4, state.Data.DeviceRows.Count);
        Assert.Equal(2, state.Snapshot.Records.Count);
        Assert.DoesNotContain("never", Encoding.UTF8.GetString(state.Export()));
        var original = state.Export();
        Assert.Equal(original, Merge(state, first).Export());
        var deletions = Payload();
        Add(deletions, "deletedItems", profile, 9);
        Add(deletions, "deletedItems", counter, 6);
        Add(deletions, "deletedItems", snippet, 8);
        Add(deletions, "deletedItems", Id(), 2);
        Add(deletions, "deletedItems", SyncState.Owner, 2);
        state = Merge(state, deletions);
        Assert.Empty(state.Connections);
        Assert.Single(state.Snippets);
        Assert.Equal(state.Export(), Merge(state, deletions).Export());
        Assert.Empty(Merge(state, first).Connections);
        var restore = Payload();
        Add(restore, "connections", profile, 10, ("nickname", "Restored"));
        Assert.Equal("Restored", Assert.Single(Merge(state, restore).Connections).Name);
    }

    [Fact]
    public void RejectsDuplicateIdsWrongScalarTypesAndDanglingReferences()
    {
        var state = SyncState.CreateLocal();
        string id = Id();
        state.Upsert(new SyncedGroup(id, "Existing"));
        void Invalid(Action<JsonObject> change)
        {
            var invalid = Payload();
            change(invalid);
            Assert.Throws<InvalidDataException>(() => Merge(state, invalid));
        }
        Invalid(p => p["payloadVersion"] = 3);
        Invalid(p => p.Remove("hosts"));
        Invalid(p => p["unknown"] = new JsonArray());
        Invalid(p => p["users"]!.AsArray().Add((JsonNode?)null));
        Invalid(p => Add(p, "snippets", id, 5));
        Invalid(p => { Add(p, "snippets", id, 1); Add(p, "groups", id, 1); });
        Invalid(p => Add(p, "identities", Id(), -1));
        Invalid(p => Add(p, "identities", Id(), 2, ("unknown", "anything")));
        Invalid(p => Add(p, "identities", Id(), 2, ("snippet", Id())));
        Invalid(p => Add(p, "identities", Id(), 2, ("passUpdated", "invalid")));
        Invalid(p => Add(p, "connections", Id(), 0, ("port", "invalid")));
        Invalid(p => Add(p, "connections", Id(), 0, ("type", "4")));
        Invalid(p => Add(p, "connections", Id(), 0, ("agentForwardingPolicy", "ALL:")));
        Invalid(p => Add(p, "portForwards", Id(), 0, ("autoStart", "yes")));
        Invalid(p => Add(p, "portForwards", Id(), 0, ("autoStart", null)));
        Invalid(p => Add(p, "portForwards", Id(), 0, ("openInBrowser", "yes")));
        Invalid(p => { var self = Id(); Add(p, "connections", self, 0, ("via", self)); });
        Assert.Throws<InvalidDataException>(() => BackupRows.Merge(state, Bytes("null"), default));
        Assert.Throws<InvalidDataException>(() => BackupRows.Write(state, new Utf8JsonWriter(Stream.Null), 2, default));
        Assert.Throws<InvalidDataException>(() =>
            BackupRows.Write(SyncState.CreateLocal(), new Utf8JsonWriter(Stream.Null), 2, default));
        var valid = Payload();
        Add(valid, "connections", Id(), 1, ("group", id));
        Assert.Single(Merge(state, valid).Connections);
    }

    [Fact]
    public async Task DoesNotFlattenUnresolvedConflictsIntoOfflineBackups()
    {
        var state = SyncState.CreateLocal();
        string id = Id();
        state.Snapshot.Write("Connection:" + id, new(id, 1, new() { ["via"] = Id() }), state.Data.Device);
        Assert.Throws<InvalidOperationException>(() => Merge(state, Payload()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalBackup.ExportAsync(state, Stream.Null, "pw"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalBackup.ImportAsync(state, Bytes(Fixture), "pw", cancellation.Token));
    }
}
