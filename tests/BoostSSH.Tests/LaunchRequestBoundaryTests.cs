using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using BoostSSH.Launching;

namespace BoostSSH.Tests;

public sealed class LaunchRequestBoundaryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AgentAndSavedLaunchesRejectDestinationOverridesAndImplicitActions()
    {
        var empty = new LaunchRequest(Guid.NewGuid());
        LaunchRequest[] invalid =
        [
            empty with { Port = 65536 },
            empty with { Agent = true, ConnectionId = "saved" },
            empty with { Agent = true, NewWindow = true },
            empty with { Agent = true, Tab = true },
            empty with { Agent = true, SnippetId = "snippet" },
            empty with { ConnectionId = "saved", Username = "other" },
            empty with { ConnectionId = "saved", Port = 2222 },
            empty with { ConnectionId = "saved", Name = "other" },
            empty with { ConnectionId = "saved", Protocol = "local" },
            empty with { NewWindow = true }, empty with { Tab = true }, empty with { SnippetId = "snippet" }
        ];
        foreach (var request in invalid) Assert.Throws<ArgumentException>(request.Validate);
        (empty with { Agent = true }).Validate();
        foreach (string protocol in new[] { "ssh", "mosh", "telnet", "local" })
            (empty with { Destination = "host", Protocol = protocol, Port = 65535, Username = "alice", Name = "Review" }).Validate();
    }

    [Theory]
    [InlineData("ConnectionId")]
    [InlineData("Destination")]
    [InlineData("Username")]
    [InlineData("Name")]
    [InlineData("SnippetId")]
    [InlineData("ProfileId")]
    [InlineData("VaultId")]
    public void EveryExternalTextFieldIsBoundedAndRejectsControls(string field)
    {
        LaunchRequest Set(string value)
        {
            var request = new LaunchRequest(Guid.NewGuid(), Destination: "host");
            return field switch
            {
                "ConnectionId" => request with { Destination = null, ConnectionId = value },
                "Destination" => request with { Destination = value },
                "Username" => request with { Username = value },
                "Name" => request with { Name = value },
                "SnippetId" => request with { SnippetId = value },
                "ProfileId" => request with { ProfileId = value },
                "VaultId" => request with { VaultId = value },
                _ => throw new ArgumentException(nameof(field))
            };
        }
        foreach (string bad in new[] { "", "   ", "visible\0hidden", new string('x', 1025) })
            Assert.Throws<ArgumentException>(() => Set(bad).Encode());
        var boundary = Set(new string('x', 1024));
        Assert.Equal(boundary, LaunchRequest.Decode(boundary.Encode()));
    }

    [Fact]
    public async Task AggregateEncodingLimitsApplyBeforeAnyActivationFrameIsWritten()
    {
        string expanded = new('界', 1024);
        var request = new LaunchRequest(Guid.NewGuid(), Destination: expanded, Username: expanded, Name: expanded,
            SnippetId: expanded, ProfileId: expanded, VaultId: expanded);
        request.Validate();
        Assert.Throws<ArgumentException>(request.Encode);
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => LaunchRequest.Write(stream, request, Ct));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public void DecodingRejectsEmptyOversizeNullMalformedAndInvalidRequests()
    {
        Assert.Throws<InvalidDataException>(() => LaunchRequest.Decode([]));
        Assert.Throws<InvalidDataException>(() => LaunchRequest.Decode(new byte[LaunchRequest.Limit + 1]));
        Assert.Throws<InvalidDataException>(() => LaunchRequest.Decode("null"u8.ToArray()));
        Assert.Throws<JsonException>(() => LaunchRequest.Decode("{"u8.ToArray()));
        Assert.Throws<ArgumentException>(() => LaunchRequest.Decode(JsonSerializer.SerializeToUtf8Bytes(new LaunchRequest(Guid.Empty))));
        var request = new LaunchRequest(Guid.NewGuid(), ConnectionId: "saved-id");
        byte[] valid = Enumerable.Repeat((byte)' ', LaunchRequest.Limit).ToArray();
        request.Encode().CopyTo(valid, 0);
        Assert.Equal(request, LaunchRequest.Decode(valid));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(LaunchRequest.Limit + 1)]
    public async Task ExternalFrameLengthsAreValidatedBeforeAllocatingTheBody(int size)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, size);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => LaunchRequest.Read(stream, Ct));
    }

    [Fact]
    public async Task ATruncatedBodyCannotBecomeAPartialActivation()
    {
        byte[] body = Encoding.UTF8.GetBytes("{}");
        byte[] packet = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, body.Length + 1);
        body.CopyTo(packet, 4);
        using var stream = new MemoryStream(packet);
        await Assert.ThrowsAsync<EndOfStreamException>(() => LaunchRequest.Read(stream, Ct));
    }
}
