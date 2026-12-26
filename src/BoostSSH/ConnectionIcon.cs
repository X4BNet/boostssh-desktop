using System.Globalization;
using System.Text;
using Avalonia.Media.TextFormatting.Unicode;
using BoostSSH.Sync;

namespace BoostSSH;

/// <summary>Matches core/addressbook's ConnectionIcon. An empty symbol restores
/// the connection kind's default. "none" explicitly hides the symbol.</summary>
internal sealed record ConnectionIcon(string Symbol = "", string Emoji = "")
{
    internal static readonly string[] Symbols =
        ["none", "terminal", "server", "database", "cloud", "network", "computer", "folder",
         "kubernetes", "linux", "windows", "apple", "firewall", "telephone", "internet"];

    internal string Resolved(bool cluster) =>
        Symbol == "" ? (cluster ? "kubernetes" : "server") :
        Symbol.StartsWith(ConnectionIconImage.Prefix, StringComparison.Ordinal) ? "custom" : Symbol;

    internal string Encode() => Symbol.Length == 0 && Emoji.Length == 0 ? "" : Symbol + "|" + Emoji;

    internal static ConnectionIcon Decode(string? value)
    {
        if (value is null || value.Length > ConnectionIconImage.MaxSymbolLength + 65 ||
            value.Length > 80 && !value.StartsWith(ConnectionIconImage.Prefix, StringComparison.Ordinal)) return new();
        var split = value.IndexOf('|');
        if (split < 0) return new();
        string symbol = value[..split], emoji = value[(split + 1)..];
        return new(Symbols.Contains(symbol) || ConnectionIconImage.Valid(symbol) ? symbol : "",
            ValidEmoji(emoji) ? emoji : "");
    }

    internal static ConnectionIcon Read(SyncState state, string id, bool cluster = false) =>
        Decode(state.GetPreference(SyncState.ConnectionIconKey(id, cluster)));

    internal void Save(SyncState state, string id, bool cluster = false)
    {
        var key = SyncState.ConnectionIconKey(id, cluster);
        var encoded = Encode();
        if ((state.GetPreference(key) ?? "") == encoded) return;
        if (Decode(encoded) != this) throw new ArgumentException("Invalid connection icon.");
        state.SetPreference(key, encoded);
    }

    // The bundled Android catalog can be newer than Avalonia or .NET's Unicode tables.
    // Keep only the exact sequences that those tables miss, without retaining a second index.
    private static readonly Lazy<HashSet<string>> AdditionalEmoji = new(() =>
        EmojiSearch.EnglishRows.Select(row => row.Emoji).Where(emoji => !PlatformEmoji(emoji))
            .ToHashSet(StringComparer.Ordinal));

    internal static bool ValidEmoji(string text)
    {
        if (text.Length == 0) return true;
        if (text.Length > 64) return false;
        return PlatformEmoji(text) || text[0] > 127 && AdditionalEmoji.Value.Contains(text);
    }

    // Keep the single-grapheme check for pasted variants, including unqualified emoji
    // and regional pairs outside the catalog. ASCII keycaps are handled here as well.
    private static bool PlatformEmoji(string text)
    {
        if (!Rune.TryGetRuneAt(text, 0, out var first)) return false;
        static bool Regional(Rune r) => r.Value is >= 0x1f1e6 and <= 0x1f1ff;
        static bool EmojiPoint(Rune r) => new Codepoint((uint)r.Value).IsEmoji;
        if (Regional(first)) return text.Length == 4 && Rune.TryGetRuneAt(text, 2, out var second) && Regional(second);
        if (first.Value is '#' or '*' or >= '0' and <= '9')
            return text[1..] is "\u20e3" or "\ufe0f\u20e3";
        if (!EmojiPoint(first) || first.Value is >= 0x1f3fb and <= 0x1f3ff ||
            StringInfo.GetNextTextElementLength(text) != text.Length || text.EndsWith('\u200d')) return false;
        foreach (var r in text.EnumerateRunes())
            if (!EmojiPoint(r) && r.Value is not (0xfe0f or 0x200d or >= 0xe0020 and <= 0xe007f))
                return false;
        return true;
    }
}
