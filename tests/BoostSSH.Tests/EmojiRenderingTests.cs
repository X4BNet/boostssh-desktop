using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace BoostSSH.Tests;

public sealed class EmojiRenderingTests
{
    [AvaloniaFact]
    public void EveryAndroidSearchEntryShapesAsOneVisibleGlyphFromTheEmbeddedFont()
    {
        using var catalog = typeof(EmojiSearch).Assembly.GetManifestResourceStream("BoostSSH.EmojiSearch.en.data")!;
        using var input = new StreamReader(new GZipStream(catalog, CompressionMode.Decompress), Encoding.UTF8);
        int count = 0;
        var failures = new List<string>();
        var face = new Typeface(ConnectionIconPicker.EmojiFont);
        while (input.ReadLine() is { } row)
        {
            string emoji = row[..row.IndexOf('\t')];
            using var layout = new TextLayout(emoji, face, 16, Brushes.Black);
            int visible = 0;
            foreach (var run in layout.TextLines.SelectMany(line => line.TextRuns).OfType<ShapedTextRun>())
            {
                var buffer = run.ShapedBuffer;
                for (int i = 0; i < buffer.Length; i++)
                {
                    var glyph = buffer[i];
                    if (glyph.GlyphAdvance <= 0) continue;
                    Assert.NotEqual(0, glyph.GlyphIndex);
                    Assert.Equal("Noto Color Emoji", buffer.GlyphTypeface.FamilyName);
                    visible++;
                }
            }
            if (visible != 1) failures.Add(emoji);
            count++;
        }
        Assert.Equal(3944, count);
        Assert.True(failures.Count == 0, $"{failures.Count} missing or split emoji. First examples {string.Join(" ", failures.Take(12))}");
    }
}
