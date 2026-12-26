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
