using System.Globalization;

namespace BoostSSH.Tests;

public sealed class EmojiSearchTests
{
    private static EmojiSearch Load(string tag) => EmojiSearch.Load(CultureInfo.GetCultureInfo(tag));

    private static void Contains(EmojiSearch index, string query, string glyph) =>
        Assert.Contains(index.Search(query), hit => hit.Emoji == glyph && hit.Name == index.Name(glyph));

    [Fact]
    public void AustralianNamesAndSynonymsKeepEnglishResults()
    {
        var index = Load("en-AU");
        Assert.Equal("petrol pump", index.Name("⛽"));
        Contains(index, "petrol", "⛽");
        Contains(index, "gas", "⛽");
        Contains(index, "football", "⚽");
        Contains(index, "australia", "🇦🇺");
        Contains(index, "computer", "💻");
        Assert.Equal("⭐", index.Search("star")[0].Emoji);
        Assert.Empty(index.Search("no-such-emoji-xyzzy"));
        Assert.Empty(index.Search(" : _ "));
        Assert.Empty(index.Search("\ud800"));
    }

    [Fact]
    public void AccentInsensitiveNamesAndEnglishExactMatchesOutrankKeywordMatches()
    {
        var index = Load("fr-FR");
        var dog = new EmojiSearch.Match("🐕", "chien");
        Assert.Equal(dog, index.Search("Chien")[0]);
        Assert.Equal(dog, index.Search("DOG")[0]);
        Assert.Equal("⭐", index.Search("etoile")[0].Emoji);
        Assert.Equal("⭐", index.Search("ÉTOILE")[0].Emoji);
        Contains(index, "ETOILE,star", "⭐");
        Contains(index, "fuse\u0301e", "🚀");
        var matches = index.Search("chi");
        // English "chicken" and French "chien" both match a name prefix.
        // Android preserves source order for ties and displays the localized name.
        Assert.Equal(new EmojiSearch.Match("🐔", "poule"), matches[0]);
        Assert.Contains(dog, matches);
        Assert.All(matches, item => Assert.True(ConnectionIcon.ValidEmoji(item.Emoji)));
    }

    [Fact]
    public void MissingLocaleFallsBackToEnglishAndUnqualifiedNamesAreAccessible()
    {
        var index = EmojiSearch.Load(CultureInfo.InvariantCulture);
        Contains(index, "flag australia", "🇦🇺");
        Contains(index, "woman technologist", "👩‍💻");
        Contains(index, "thumbs up medium skin", "👍🏽");
        Assert.Equal("cloud", index.Name("☁️"));
        Assert.Equal(index.Name("☁️"), index.Name("☁"));
        Assert.Equal("unknown", index.Name("unknown"));
        Assert.False(index.Search("cloud").SequenceEqual(index.Search("cloud storm")));
    }

    [Fact]
    public void RegionalParentsSupplyAdditionalTermsAlongsideLocalAndEnglishWords()
    {
        var index = Load("es-MX");
        Assert.Equal("cohete", index.Name("🚀"));
        // Terms from es-MX, es-419 and en must all match the same icon.
        Contains(index, "espacial nasa launch", "🚀");
        Assert.Empty(index.Search("espacial nasa australian"));
    }

    [Theory]
    [InlineData("zh-TW", "電腦", "💻", "筆電")]
    [InlineData("zh-HK", "油站", "⛽", "油站")]
    [InlineData("zh-MO", "電腦", "💻", "筆電")]
    [InlineData("yue-CN", "电脑", "💻", "笔记本电脑")]
    [InlineData("kk-CN", "يت", "🐕", "يت")]
    [InlineData("pa-PK", "کتا", "🐕", "کتا")]
    [InlineData("sr-BA", "вријеме", "☁️", "облак")]
    [InlineData("sr-ME", "vreme", "☁️", "oblak")]
    [InlineData("sr-Latn-RS", "vreme", "☁️", "oblak")]
    [InlineData("en-Latn-AU", "petrol", "⛽", "petrol pump")]
    [InlineData("en-AU-u-hc-h12", "petrol", "⛽", "petrol pump")]
    public void LocaleSelectsRegionalScriptAndDialect(string locale, string word, string emoji, string expected)
    {
        var index = Load(locale);
        Assert.Equal(expected, index.Name(emoji));
        Contains(index, word, emoji);
        Contains(index, "computer", "💻");
    }
}
