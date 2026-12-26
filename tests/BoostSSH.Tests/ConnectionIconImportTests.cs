using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using SkiaSharp;

namespace BoostSSH.Tests;

public partial class ConnectionIconTests
{
    [AvaloniaFact]
    public async Task ImportedImageCanBeCancelledPreviewedResetOrSaved()
    {
        using var d = new WindowTests.Desktop();
        string symbol = SyntheticIcon();
        var pending = new TaskCompletionSource<string?>();
        Task<ConnectionIcon?> Open() => ConnectionIconPicker.Open(d.Main, "Development", "dev.example.test",
            new ConnectionIcon("computer", "⭐"), pickImage: _ => pending.Task);
        var result = Open();
        Pump();
        var picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "IconCustom");
        Assert.False(Find<Button>(picker, "SaveIcon").IsEnabled);
        pending.SetResult(null);
        await Task.Yield();
        Pump();
        Assert.True(Find<Button>(picker, "SaveIcon").IsEnabled);
        Assert.Contains("chosen", Find<Button>(picker, "IconComputer").Classes);
        pending = new();
        pending.SetResult(symbol);
        Click(picker, "IconCustom");
        Assert.Contains("chosen", Find<Button>(picker, "IconCustom").Classes);
        var preview = Find<Grid>(picker, "ConnectionIconPreview");
        Assert.NotNull(Assert.Single(preview.Children.OfType<Image>()).Source);
        Capture(picker, "connection-custom");
        Click(picker, "ResetIcon");
        Assert.Empty(Find<Grid>(picker, "ConnectionIconPreview").Children.OfType<Image>());
        Click(picker, "Cancel");
        Assert.Null(await result);
        result = Open();
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "IconCustom");
        Click(picker, "SaveIcon");
        Assert.Equal(new ConnectionIcon(symbol, "⭐"), await result);
        pending = new();
        result = Open();
        Pump();
        picker = Assert.Single(d.Main.OwnedWindows);
        Click(picker, "IconCustom");
        Click(picker, "Cancel");
        pending.SetResult(symbol);
        await Task.Yield();
        Assert.Null(await result);
        Assert.Empty(d.Main.OwnedWindows);
    }

    private static string SyntheticIcon()
    {
        using var icon = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(icon);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColor.Parse("#076876") };
        canvas.DrawRoundRect(SKRect.Create(0, 0, 64, 64), 12, 12, paint);
        paint.Color = SKColors.White;
        paint.StrokeWidth = 6;
        paint.StrokeCap = SKStrokeCap.Round;
        canvas.DrawLine(14, 19, 26, 31, paint);
        canvas.DrawLine(26, 31, 14, 43, paint);
        canvas.DrawLine(32, 43, 48, 43, paint);
        using var data = icon.Encode(SKEncodedImageFormat.Png, 100);
        return ConnectionIconImage.Import(new MemoryStream(data.ToArray()));
    }
}
