using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace BoostSSH;

// Look up UI literals only. Keep automation IDs, wire values, user data,
// server prompts and the return values from Choose in their original form.
internal static class Strings
{
    private static readonly ConcurrentDictionary<string, Dictionary<string, string>> Catalogs = new();

    internal static string Get(string english) => Get(english, CultureInfo.CurrentUICulture);

    internal static string Get(string english, CultureInfo culture)
    {
        for (var locale = culture; locale.Name.Length > 0; locale = locale.Parent)
        {
            if (locale.TwoLetterISOLanguageName == "en") break;
            string tag = locale.Name.ToLowerInvariant();
            var catalog = Catalogs.GetOrAdd(tag, Load);
            if (catalog.TryGetValue(english, out var translated)) return translated;
            // Menu actions that open a dialog share the verb with its button.
            if (english.EndsWith('…') && catalog.TryGetValue(english[..^1], out translated))
                return translated + "…";

            // Stop before falling back from a different script or written form.
            if (tag is "zh-hant" or "zh-cht" or "sr-latn" or "az-cyrl" or "bs-cyrl"
                or "cnr-cyrl" or "uz-cyrl" or "ku-arab" or "fa-af") break;
        }
        return english;
    }

    private static Dictionary<string, string> Load(string tag)
    {
        using var stream = typeof(Strings).Assembly.GetManifestResourceStream($"BoostSSH.Locales.{tag}.json");
        return stream == null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}
