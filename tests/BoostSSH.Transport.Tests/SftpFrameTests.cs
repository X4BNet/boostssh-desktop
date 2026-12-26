using System.Buffers.Binary;
using System.Text;

namespace BoostSSH.Transport.Tests;

public sealed class SftpFrameTests
{
    [Fact]
    public void ReplyChecksVersionRequestIdPacketTypeAndLengthBeforeUse()
    {
        Assert.Throws<InvalidDataException>(() => SshFiles.Reply.Decode([2, 0, 0, 0, 4], 3, 2));
        Assert.Throws<InvalidDataException>(() => SshFiles.Reply.Decode([102, 0, 0, 0, 7], 6, 102));
        Assert.Throws<InvalidDataException>(() => SshFiles.Reply.Decode([104, 0, 0, 0, 1], 1, 103));
        Assert.Throws<InvalidDataException>(() => SshFiles.Reply.Decode([101, 0], 1, 101));
        Assert.Throws<IOException>(() => SshFiles.Reply.Decode([101, 0, 0, 0, 1, 0, 0, 0, 1], 1, 102));
        Assert.Null(SshFiles.Reply.Decode([101, 0, 0, 0, 0, 0, 0, 0, 1], 0, 103));
        var truncated = SshFiles.Reply.Decode([103, 0, 0, 0, 5, 255, 255, 255, 255], 5, 103);
        Assert.Throws<InvalidDataException>(() => truncated!.Bytes());
    }

    [Theory]
    [InlineData((ulong)long.MaxValue, long.MaxValue)]
    [InlineData((ulong)long.MaxValue + 1, null)]
    [InlineData(ulong.MaxValue, null)]
    public void ValidUnsignedSizesCannotBreakADirectoryListing(ulong wireSize, long? expected)
    {
        // One name, no long name, followed by size and permissions.
        byte[] frame = new byte[26];
        frame[0] = 104;
        frame[4] = 1;
        frame[5] = (byte)'d';
        frame[13] = 5;
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(14), wireSize);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(22), 0x4000);
        var entry = new SshFiles.Reply(frame).Entry();
        Assert.Equal(expected, entry.Size);
        Assert.Equal("d", entry.Name);
        Assert.True(entry.IsDirectory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\0name")]
    [InlineData("path/name")]
    public void DirectoryEntriesMustBeSingleFileNames(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        byte[] frame = new byte[bytes.Length + 13];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), bytes.Length);
        bytes.CopyTo(frame, 5);
        Assert.Throws<InvalidDataException>(() => new SshFiles.Reply(frame).Entry());
    }
}
