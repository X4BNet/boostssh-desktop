using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using SkiaSharp;

namespace BoostSSH.Tests;

public sealed class ConnectionIconImageTests
{
    private static byte[] Sample(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 100);
        return data.ToArray();
    }

    [Theory]
    [InlineData(SKEncodedOrigin.TopLeft, "RGBY")]
    [InlineData(SKEncodedOrigin.TopRight, "GRYB")]
    [InlineData(SKEncodedOrigin.BottomRight, "YBGR")]
    [InlineData(SKEncodedOrigin.BottomLeft, "BYRG")]
    [InlineData(SKEncodedOrigin.LeftTop, "RBGY")]
    [InlineData(SKEncodedOrigin.RightTop, "BRYG")]
    [InlineData(SKEncodedOrigin.RightBottom, "YGBR")]
    [InlineData(SKEncodedOrigin.LeftBottom, "GYRB")]
    public void ImportAppliesPhotoOrientationBeforeDiscardingMetadata(SKEncodedOrigin origin, string quadrants)
    {
        using var photo = new SKBitmap(80, 40);
        photo.Erase(SKColors.Red);
        photo.Erase(SKColors.Lime, new SKRectI(40, 0, 80, 20));
        photo.Erase(SKColors.Blue, new SKRectI(0, 20, 40, 40));
        photo.Erase(SKColors.Yellow, new SKRectI(40, 20, 80, 40));
        using var encoded = photo.Encode(SKEncodedImageFormat.Jpeg, 100);
        byte[] jpeg = encoded.ToArray();
        // APP1 with one big-endian EXIF Orientation (0x0112) entry.
        var exif = Convert.FromHexString($"FFE100224578696600004D4D002A0000000800010112000300000001{(int)origin:X4}000000000000");
        using var input = new MemoryStream([.. jpeg[..2], .. exif, .. jpeg[2..]]);
        var symbol = ConnectionIconImage.Import(input);
        using var icon = SKBitmap.Decode(Convert.FromBase64String(symbol[ConnectionIconImage.Prefix.Length..]));
        bool portrait = origin >= SKEncodedOrigin.LeftTop;
        Assert.Equal(portrait, icon.GetPixel(32, 5).Alpha == 255);
        Assert.Equal(!portrait, icon.GetPixel(5, 32).Alpha == 255);
        // Use color thresholds because JPEG is lossy.
        static char Color(SKColor c) => (c.Red > 127, c.Green > 127, c.Blue > 127) switch
        {
            (true, false, false) => 'R', (false, true, false) => 'G',
            (false, false, true) => 'B', (true, true, false) => 'Y',
            _ => '?'
        };
        Assert.Equal(quadrants, new string([Color(icon.GetPixel(20, 20)), Color(icon.GetPixel(44, 20)),
            Color(icon.GetPixel(20, 44)), Color(icon.GetPixel(44, 44))]));
    }

    [Fact]
    public void ImportRetainsAspectTransparencyAndBadgeThroughBackup()
    {
        using var source = new MemoryStream(Sample(1024, 512));
        var symbol = ConnectionIconImage.Import(source);
        Assert.StartsWith("custom:", symbol);
        var icon = new ConnectionIcon(symbol, "⭐");
        Assert.Equal(icon, ConnectionIcon.Decode(icon.Encode()));
        using var png = SKBitmap.Decode(Convert.FromBase64String(symbol["custom:".Length..]));
        Assert.Equal(64, png.Width);
        Assert.Equal(64, png.Height);
        Assert.Equal(SKColors.Red, png.GetPixel(32, 32));
        Assert.Equal(0, png.GetPixel(32, 0).Alpha);
        var state = SyncState.CreateLocal();
        string id = Guid.NewGuid().ToString();
        state.Upsert(new SyncedConnection(id, "Test server", "test.example"));
        icon.Save(state, id);
        using var bytes = new MemoryStream();
        using (var json = new System.Text.Json.Utf8JsonWriter(bytes))
            BackupRows.Write(state, json, 65536, TestContext.Current.CancellationToken);
        bytes.Position = 0;
        var restored = BackupRows.Merge(SyncState.CreateLocal(), bytes, TestContext.Current.CancellationToken);
        Assert.Equal(icon, ConnectionIcon.Read(restored, id));
        using var jpeg = new MemoryStream(Sample(480, 960, SKEncodedImageFormat.Jpeg));
        Assert.True(ConnectionIconImage.Valid(ConnectionIconImage.Import(jpeg)));
    }

    [AvaloniaFact]
    public void DetachedWindowArtworkContainsTheImportedImageAndItsEmoji()
    {
        using var source = new MemoryStream(Sample(80, 80));
        var symbol = ConnectionIconImage.Import(source);
        using var artwork = SessionWindow.RenderArtwork(new ConnectionIcon(symbol, "⭐"), false);
        using var output = new MemoryStream();
        artwork.Save(output, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        using var bitmap = SKBitmap.Decode(output.ToArray());
        Assert.Contains(bitmap.Pixels, p => p == SKColors.Red);
        Assert.Contains(bitmap.Pixels, p => p.Red > 220 && p.Green > 160 && p.Blue < 110);
        Assert.Throws<InvalidDataException>(() => ConnectionIconImage.Load("invalid"));
        Assert.Throws<InvalidDataException>(() => ConnectionIconImage.Preview("invalid"));
    }

    [Fact]
    public void RejectsMalformedOrExternalReferencesAndOversizedImages()
    {
        string Custom(byte[] bytes) => "custom:" + Convert.ToBase64String(bytes);
        foreach (var invalid in new[]
        {
            "custom:not-base64", "file:///icon.png", "content://external/icon.png",
            Custom(Sample(128, 1)), Custom(Sample(1, 128)), Custom(Sample(32, 32, SKEncodedImageFormat.Jpeg)),
            Custom(Sample(8, 8)) + "   ", Custom(Sample(8, 8)[..35]), Custom(new byte[55]),
            "custom:" + new string('A', ConnectionIconImage.MaxSymbolLength)
        })
        {
            Assert.False(ConnectionIconImage.Valid(invalid));
            Assert.Equal("", ConnectionIcon.Decode(invalid + "|⭐").Symbol);
        }
        Assert.Throws<InvalidDataException>(() => ConnectionIconImage.Preview("ftp://test"));
        foreach (var input in new[] { new byte[] { 1, 2, 3 }, new byte[8 * 1024 * 1024 + 1], Sample(16385, 1) })
            Assert.Throws<InvalidDataException>(() => ConnectionIconImage.Import(new MemoryStream(input)));
    }

    [AvaloniaFact]
    public async Task CancellingLeavesNoImageAndPreviewFollowsItsVisualTree()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            Assert.Null(await ConnectionIconImage.Pick(owner, () => Task.FromResult<Stream?>(null)));
            string? symbol = await ConnectionIconImage.Pick(owner,
                () => Task.FromResult<Stream?>(new MemoryStream(Sample(12, 15))));
            Assert.NotNull(symbol);
            var image = Assert.IsType<Image>(ConnectionIconImage.Preview(symbol));
            owner.Content = image;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(24, image.Width);
            Assert.NotNull(image.Source);
            owner.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(image.Source);
            owner.Content = image;
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(image.Source);
            foreach (var error in new Exception[] { new IOException("Private path"), new InvalidDataException("Unsupported image") })
            {
                var failed = ConnectionIconImage.Pick(owner, () => throw error);
                Dispatcher.UIThread.RunJobs();
                var warning = Assert.Single(owner.OwnedWindows);
                var action = warning.GetVisualDescendants().OfType<Button>().Single(b => Equals("OK", b.Content));
                action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(await failed);
            }
        }
        finally { owner.Close(); }
    }
}
