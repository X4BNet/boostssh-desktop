using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SkiaSharp;

namespace BoostSSH;

/// <summary>Only a bounded, self-contained PNG travels with the icon preference.
/// Never resolve a URI, file name or other external reference from a vault.</summary>
internal static class ConnectionIconImage
{
    internal const string Prefix = "custom:";
    internal const int MaxSymbolLength = 7 + 4 * ((MaxBytes + 2) / 3);
    private const int Size = 64;
    private const int MaxBytes = 24_000;
    private const int MaxInput = 8 * 1024 * 1024;
    private const int MaxCached = 512 * 1024;
    private static readonly LinkedList<(string Key, byte[] Bytes)> cache = new();
    private static int cachedBytes;

    internal static bool Valid(string symbol) => Decode(symbol) != null;

    private static byte[]? Decode(string symbol)
    {
        if (!symbol.StartsWith(Prefix, StringComparison.Ordinal) || symbol.Length > MaxSymbolLength) return null;
        lock (cache)
        {
            for (var node = cache.First; node != null; node = node.Next)
                if (node.Value.Key == symbol)
                {
                    cache.Remove(node);
                    cache.AddFirst(node);
                    return node.Value.Bytes;
                }
        }
        var encoded = symbol.AsSpan(Prefix.Length);
        byte[] png = new byte[encoded.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(encoded, png, out var count) || count is < 33 or > MaxBytes ||
            !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !encoded.SequenceEqual(Convert.ToBase64String(png, 0, count))) return null;
        Array.Resize(ref png, count);
        using var stream = new MemoryStream(png, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.Info.Width is < 1 or > Size || codec.Info.Height is < 1 or > Size)
            return null;
        using var check = new SKBitmap(codec.Info.Width, codec.Info.Height);
        if (codec.GetPixels(check.Info, check.GetPixels()) != SKCodecResult.Success) return null;

        // Cache validated bytes only. Live Avalonia images belong to their own
        // visual tree and may outlive an eviction or a theme change.
        lock (cache)
        {
            cache.AddFirst((symbol, png));
            cachedBytes += symbol.Length * 2 + png.Length;
            while (cachedBytes > MaxCached)
            {
                var oldest = cache.Last!.Value;
                cachedBytes -= oldest.Key.Length * 2 + oldest.Bytes.Length;
                cache.RemoveLast();
            }
        }
        return png;
    }

    internal static Bitmap Load(string symbol)
    {
        var png = Decode(symbol) ?? throw new InvalidDataException("Invalid connection image.");
        using var stream = new MemoryStream(png, writable: false);
        return new Bitmap(stream);
    }

    internal static Control Preview(string symbol, Bitmap? detached = null)
    {
        var png = Decode(symbol) ?? throw new InvalidDataException("Invalid connection image.");
        var image = new Image { Width = 24, Height = 24, Stretch = Stretch.Uniform };
        if (detached != null) { image.Source = detached; return image; }
        image.AttachedToVisualTree += (_, _) =>
        {
            using var stream = new MemoryStream(png, writable: false);
            image.Source = new Bitmap(stream);
        };
        image.DetachedFromVisualTree += (_, _) =>
        {
            var bitmap = image.Source as Bitmap;
            image.Source = null;
            bitmap?.Dispose();
        };
        return image;
    }

    internal static string Import(Stream input)
    {
        using var bytes = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            if (bytes.Length + read > MaxInput) throw new InvalidDataException("Choose an image of 8 MiB or less.");
            bytes.Write(buffer[..read]);
        }
        bytes.Position = 0;
        using var codec = SKCodec.Create(bytes);
        if (codec == null || codec.Info.Width is < 1 or > 16384 || codec.Info.Height is < 1 or > 16384)
            throw new InvalidDataException("Choose a supported image no larger than 16,384 pixels per side.");

        // Use native downsampling where available. Some codecs can only return
        // full-resolution pixels, so cap those allocations independently.
        var source = codec.Info;
        int edge = Math.Max(source.Width, source.Height);
        var sample = codec.GetScaledDimensions(Math.Min(1, Size * 2f / edge));
        if ((long)sample.Width * sample.Height > 32 * 1024 * 1024)
            throw new InvalidDataException("This image is too large to decode. Choose a smaller version.");
        using var pixels = new SKBitmap(sample.Width, sample.Height);
        if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Unable to decode this image.");
        using var original = SKImage.FromBitmap(pixels);
        using var icon = new SKBitmap(Size, Size);
        using var canvas = new SKCanvas(icon);
        canvas.Clear(SKColors.Transparent);
        float scale = (float)Size / edge;
        float width = source.Width * scale, height = source.Height * scale;
        // GetPixels returns the stored pixels. Apply the camera's orientation
        // around the center of the square before encoding a metadata-free PNG.
        canvas.Translate(Size / 2f, Size / 2f);
        switch (codec.EncodedOrigin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop: canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom: canvas.RotateDegrees(-90); break;
        }
        var target = SKRect.Create(-width / 2, -height / 2, width, height);
        canvas.DrawImage(original, target, new SKSamplingOptions(SKFilterMode.Linear));
        using var image = SKImage.FromBitmap(icon);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        if (png == null || png.Size > MaxBytes) throw new InvalidDataException("Unable to encode this image.");
        return Prefix + Convert.ToBase64String(png.AsSpan());
    }

    internal static async Task<string?> Pick(Window owner, Func<Task<Stream?>>? open = null)
    {
        async Task<Stream?> Select()
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a connection image",
                FileTypeFilter = [new FilePickerFileType("Images")
                    { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp", "*.ico"] }]
            });
            return files.Count == 0 ? null : await files[0].OpenReadAsync();
        }
        try
        {
            await using var input = await (open ?? Select)();
            return input == null ? null : await Task.Run(() => Import(input));
        }
        catch (InvalidDataException error) { await Ui.Warn(owner, error.Message); }
        catch (Exception) { await Ui.Warn(owner, "Cannot open this image. Check the file and try again."); }
        return null;
    }
}
