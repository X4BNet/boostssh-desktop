using System.Globalization;
using System.IO.Compression;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class EmojiCatalogTests
{
    [Fact]
    public void EveryAndroidCatalogRowIsIndexedAndRoundTripsThroughThePersonalVault()
    {
        // Read the actual Android asset independently of search so a filtered index cannot
        // accidentally define its own test cases.
        using var asset = typeof(EmojiSearch).Assembly.GetManifestResourceStream("BoostSSH.EmojiSearch.en.data");
        Assert.NotNull(asset);
        using var data = new GZipStream(asset, CompressionMode.Decompress);
        using var reader = new StreamReader(data);
        var search = EmojiSearch.Load(CultureInfo.InvariantCulture);
        var state = SyncState.CreateLocal();
        var id = Guid.NewGuid().ToString();
        state.Upsert(new SyncedConnection(id, "Example", "example.test"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            Assert.Equal(3, fields.Length);
            var emoji = fields[0];
            var name = fields[1];
            Assert.True(seen.Add(emoji), $"Duplicate catalog entry for {name}");
            Assert.True(ConnectionIcon.ValidEmoji(emoji), $"Rejected catalog entry for {name}");
            Assert.Equal(name, search.Name(emoji));
            var icon = new ConnectionIcon("server", emoji);
            icon.Save(state, id);
            Assert.Equal("server|" + emoji, state.GetPreference("terminal:connection_icon:" + id));
            Assert.Equal(icon, ConnectionIcon.Read(state, id));
        }
        Assert.Equal(3_944, seen.Count);
    }

    [Theory]
    [InlineData("landslide", "\U0001F6D8")]
    [InlineData("trombone", "\U0001FA8A")]
    [InlineData("treasure chest", "\U0001FA8E")]
    [InlineData("hairy creature", "\U0001FAC8")]
    [InlineData("orca", "\U0001FACD")]
    [InlineData("distorted face", "\U0001FAEA")]
    [InlineData("fight cloud", "\U0001FAEF")]
    [InlineData("ballet dancer medium skin tone", "\U0001F9D1\U0001F3FD\u200D\U0001FA70")]
    public void Emoji17RemainsSearchableWithOlderPlatformTables(string query, string expected)
    {
        var index = EmojiSearch.Load(CultureInfo.InvariantCulture);
        Assert.Contains(index.Search(query), match => match.Emoji == expected);
    }

    [Fact]
    public void CatalogFallbackPreservesPastedVariantsAndRejectsMalformedCombinations()
    {
        foreach (string pasted in new[] { "☁", "⚙", "#\u20e3", "🇿🇿", "👩‍💻" })
            Assert.Equal(new ConnectionIcon("none", pasted), ConnectionIcon.Decode("none|" + pasted));

        const string face = "\U0001FAEA";
        foreach (string invalid in new[] { face + "x", face + face, face + "\u200d", face + "\u0301",
                     face + "\ud800", "🇦" + face, "🏽", "1", "orca", new string('x', 65) })
        {
            Assert.False(ConnectionIcon.ValidEmoji(invalid));
            Assert.Equal(new ConnectionIcon("server"), ConnectionIcon.Decode("server|" + invalid));
        }
    }
}
