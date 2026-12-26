using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;

namespace BoostSSH;

/// <summary>Shape the whole Unicode sequence before shrinking it into an icon.
/// Regional indicators, skin tones and joiners must all use one font run.</summary>
internal sealed class EmojiBadge : Control
{
    // Noto Color Emoji has a 109 ppem bitmap strike. Cache only glyphs that
    // have been drawn, never a bitmap for every row in the search catalog.
    private const int Strike = 109;
    private const int Capacity = 48;
    private static readonly Dictionary<string, RenderTargetBitmap> cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> order = new();
    internal string Text { get; }

    public EmojiBadge(string text, double size)
    {
        Text = text;
        Width = Height = size;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, text);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    private static RenderTargetBitmap Glyph(string text)
    {
        if (cache.TryGetValue(text, out var image)) return image;
        using var layout = new TextLayout(text, new Typeface(ConnectionIconPicker.EmojiFont), Strike, Brushes.Black);
        // A pasted grapheme outside the Android catalog can shape as multiple
        // glyphs. Keep the complete run within one 136 px cell even then.
        const int cell = 136;
        // Avalonia treats the trailing tags in subdivision flags as whitespace.
        // Width alone can report zero even for a visible flag.
        var scale = Math.Min(1, cell / Math.Max(layout.WidthIncludingTrailingWhitespace, layout.Height));
        var width = Math.Clamp((int)Math.Ceiling(layout.WidthIncludingTrailingWhitespace * scale), 1, cell);
        var height = Math.Clamp((int)Math.Ceiling(layout.Height * scale), 1, cell);
        image = new RenderTargetBitmap(new PixelSize(width, height));
        using (var context = image.CreateDrawingContext())
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            layout.Draw(context, default);
        if (cache.Count >= Capacity && cache.Remove(order.Dequeue(), out var old)) old.Dispose();
        cache.Add(text, image);
        order.Enqueue(text);
        return image;
    }

    public override void Render(DrawingContext context)
    {
        var image = Glyph(Text);
        var bounds = new Rect(Bounds.Size);
        var ratio = Math.Min(bounds.Width / image.Size.Width, bounds.Height / image.Size.Height);
        context.DrawImage(image, bounds.CenterRect(new Rect(image.Size * ratio)));
    }
}
