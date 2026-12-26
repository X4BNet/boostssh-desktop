using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace BoostSSH.Tests;

public sealed class BadgeRenderingTests
{
    private const string Scotland = "🏴\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F";
    private static readonly string[] Samples = ["🇺🇸", "🇦🇺", "🇬🇧", Scotland, "🇨🇭", "👨🏿‍💻", "👩‍🚀", "👨‍👩‍👧‍👦", "⭐"];

    private static Viewbox Icon(string text, int size, bool before = false)
    {
        var ink = new SolidColorBrush(Color.Parse("#475F66"));
        var icon = (Grid)ConnectionIconPicker.Preview(new("network", before ? "" : text), ink: ink);
        if (before)
        {
            // Reproduce the original 16 DIP TextBlock overlay for the visual comparison.
            icon.Children[0].HorizontalAlignment = HorizontalAlignment.Left;
            icon.Children[0].VerticalAlignment = VerticalAlignment.Top;
            icon.Children.Add(new TextBlock
            {
                Text = text, FontFamily = ConnectionIconPicker.EmojiFont, FontSize = 16, Foreground = ink,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom
            });
        }
        return new Viewbox { Child = icon, Width = size, Height = size };
    }

    private static RenderTargetBitmap Render(Control control, int width, int height)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        bitmap.Render(control);
        return bitmap;
    }

    private static SKBitmap Pixels(Control control, int size)
    {
        using var image = Render(control, size, size);
        using var bytes = new MemoryStream();
        image.Save(bytes, PngBitmapEncoderOptions.Default);
        return SKBitmap.Decode(bytes.ToArray());
    }

    [AvaloniaFact]
    public void FlagFillsMostOfItsCornerAndRetainsBothColoursAcrossScales()
    {
        foreach (var size in new[] { 16, 20, 24, 30, 36, 38, 45, 48, 60, 64 })
        {
            using var pixels = Pixels(Icon("🇺🇸", size), size);
            var red = new HashSet<int>();
            var blue = new HashSet<int>();
            for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++)
            {
                var pixel = pixels.GetPixel(x, y);
                if (pixel.Alpha <= 100) continue;
                if (pixel.Red > pixel.Blue + 40) red.Add(x);
                if (pixel.Blue > pixel.Red + 40) blue.Add(x);
            }
            Assert.True(red.Count >= size * 0.60, $"Only {red.Count} red columns at {size}px");
            Assert.True(blue.Count >= size * 0.18, $"Only {blue.Count} blue columns at {size}px");
            Assert.Equal(0, pixels.GetPixel(size - 1, size - 1).Alpha);
        }
        if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1") SaveComparison();
    }

    [AvaloniaFact]
    public void EveryCatalogBadgeDrawsVisiblePixelsEvenAfterCacheEviction()
    {
        var missing = new List<string>();
        foreach (string text in Samples.Concat(EmojiSearch.EnglishRows.Select(row => row.Emoji)).Concat(Samples))
        {
            using var pixels = Pixels(new EmojiBadge(text, 24), 24);
            if (pixels.Pixels.Count(p => p.Alpha > 100) < 10) missing.Add(text);
        }
        Assert.True(missing.Count == 0, $"{missing.Count} blank emoji. First examples {string.Join(" ", missing.Take(12))}");
    }

    private static void SaveComparison()
    {
        var sheet = new StackPanel { Background = Brushes.White };
        foreach (var (title, before, size) in new[]
        {
            ("Tabs before", true, 20), ("Tabs now", false, 24),
            ("Saved before", true, 30), ("Saved now", false, 30)
        })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 46 };
            row.Children.Add(new TextBlock
            {
                Text = title, FontFamily = new FontFamily("Segoe UI"), FontSize = 14,
                Foreground = Brushes.Black, Width = 102, Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            foreach (var sample in Samples)
                row.Children.Add(new Border { Width = 50, Child = Icon(sample, size, before) });
            sheet.Children.Add(row);
        }
        using var image = Render(sheet, 116 + 50 * Samples.Length + 8, 46 * 4);
        image.Save(Path.Combine(AppContext.BaseDirectory, "badge-comparison.png"), PngBitmapEncoderOptions.Default);
    }
}
