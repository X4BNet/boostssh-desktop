using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoostSSH;

/// <summary>Offline search using the same CLDR data, ranking and result order as Android.</summary>
internal sealed class EmojiSearch
{
    internal sealed record Match(string Emoji, string Name);
    private sealed record Entry(Match Match, string Local, string English, string Keywords)
    {
        public int Rank(string query) =>
            Local == query ? 0 : English == query ? 1 :
            Local.StartsWith(query, StringComparison.Ordinal) || English.StartsWith(query, StringComparison.Ordinal) ? 2 : 3;
    }

    private static readonly Regex Marks = new(@"\p{M}+");
    private static readonly Regex Separators = new(@"[\p{P}\p{Z}\s]+");
    private readonly List<Entry> entries = [];
    private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);

    private static Stream Asset(string file) =>
        typeof(EmojiSearch).Assembly.GetManifestResourceStream("BoostSSH.EmojiSearch." + file)
        ?? throw new InvalidDataException($"Missing emoji search data for {file}.");

    private static IEnumerable<(string Emoji, string Name, string Keywords)> Rows(string tag)
    {
        using var gzip = new GZipStream(Asset(tag + ".data"), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length != 3) throw new InvalidDataException("Invalid emoji search row.");
            yield return (fields[0], fields[1], fields[2]);
        }
    }

    // The generator uses fully qualified Emoji sequences as keys for every locale.
    internal static IEnumerable<(string Emoji, string Name, string Keywords)> EnglishRows => Rows("en");

    // CultureInfo does not expose ICU addLikelySubtags. These are the regional script
    // differences relevant to the packaged locales. Explicit scripts always win.
    private static string[] Chain(CultureInfo culture)
    {
        using var stream = Asset("locales.json");
        // BCP 47 subtags are case-insensitive. Windows uppercases variants such as VALENCIA.
        var locales = new Dictionary<string, string[]>(
            JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!, StringComparer.OrdinalIgnoreCase);
        var parts = culture.Name.Split('-').TakeWhile(part => part.Length != 1).ToArray();
        string tag = string.Join('-', parts);
        if (locales.TryGetValue(tag, out var exact)) return exact;
        string language = parts[0];
        string script = parts.Skip(1).FirstOrDefault(p => p.Length == 4) ?? tag switch
        {
            "zh-HK" or "zh-MO" or "zh-TW" => "Hant",
            "yue-CN" => "Hans",
            "kk-CN" or "pa-PK" => "Arab",
            "sr-BA" => "Cyrl",
            "sr-ME" => "Latn",
            _ => ""
        };
        string? region = parts.Skip(1).FirstOrDefault(p => p.Length is 2 or 3);
        return locales.GetValueOrDefault($"{language}-{script}-{region}")
            ?? locales.GetValueOrDefault($"{language}-{region}")
            ?? locales.GetValueOrDefault($"{language}-{script}")
            ?? locales.GetValueOrDefault(language) ?? [];
    }

    internal static EmojiSearch Load(CultureInfo culture)
    {
        var localized = new Dictionary<string, (string Name, string Keywords)>(StringComparer.Ordinal);
        foreach (var tag in Chain(culture))
        {
            if (tag == "en") continue; // English is included for every language below.
            foreach (var row in Rows(tag))
            {
                var parent = localized.GetValueOrDefault(row.Emoji);
                localized[row.Emoji] = (row.Name.Length == 0 ? parent.Name : row.Name,
                    parent.Keywords + " | " + row.Keywords);
            }
        }

        var index = new EmojiSearch();
        foreach (var row in EnglishRows)
        {
            var local = localized.GetValueOrDefault(row.Emoji);
            string name = local.Name ?? row.Name;
            string english = Normalize(row.Name);
            string display = name == row.Name ? english : Normalize(name);
            string keywords = Normalize($"{name} | {local.Keywords} | {row.Name} | {row.Keywords}");
            index.names[Unqualified(row.Emoji)] = name;
            index.entries.Add(new Entry(new Match(row.Emoji, name), display, english, keywords));
        }
        return index;
    }

    private static string Unqualified(string emoji) => emoji.Replace("\ufe0f", "");
    internal string Name(string emoji) => names.GetValueOrDefault(Unqualified(emoji), emoji);

    private static string Normalize(string text)
    {
        string plain = Marks.Replace(text.Normalize(NormalizationForm.FormD), "");
        return Separators.Replace(plain.ToLowerInvariant(), " ").Trim();
    }

    internal IReadOnlyList<Match> Search(string query)
    {
        string normalized;
        try { normalized = Normalize(query); }
        catch (ArgumentException) { return []; } // An incomplete surrogate can arrive during text composition.
        if (normalized.Length == 0) return [];
        string[] words = normalized.Split(' ');
        bool IncludesAll(Entry entry)
        {
            foreach (string word in words)
                if (!entry.Keywords.Contains(word, StringComparison.Ordinal)) return false;
            return true;
        }

        // OrderBy is stable, so ties retain the original English asset order.
        return entries.Where(IncludesAll).OrderBy(entry => entry.Rank(normalized)).Select(entry => entry.Match).ToArray();
    }
}
