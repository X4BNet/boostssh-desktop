using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace BoostSSH;

internal sealed partial class SessionWindow
{
    // WindowIcon owns a native copy. Reuse it for identical artwork across
    // windows, without retaining every custom picture ever viewed.
    private static readonly Dictionary<(ConnectionIcon Icon, bool Dark), WindowIcon> icons = [];

    private static readonly ConnectionIcon QuickServer = new();
    private static readonly ConnectionIcon QuickTerminal = new("terminal");

    private ConnectionIcon? ArtworkFor(Session session)
    {
        if (session.Address?.ProfileId is not Guid profile)
            return string.Equals(session.Address?.Protocol, "Local", StringComparison.OrdinalIgnoreCase)
                ? QuickTerminal : QuickServer;
        if (session.Cluster != null) return ClusterArtwork(app, profile);
        var icon = ConnectionIcon.Read(app.Account.State, profile.ToString());
        return icon is { Symbol: "none", Emoji.Length: 0 } ? null : icon;
    }

    private void ApplyWindowIcon(ConnectionIcon? artwork)
    {
        if (artwork == null)
        {
            ClearValue(IconProperty);
            return;
        }
        Icon = CachedIcon(artwork, app.Options.Dark);
    }

    internal static WindowIcon? ClusterIcon(App app, Guid id) =>
        ClusterArtwork(app, id) is { } icon ? CachedIcon(icon, app.Options.Dark) : null;

    private static ConnectionIcon? ClusterArtwork(App app, Guid id)
    {
        var icon = ConnectionIcon.Read(app.Account.State, id.ToString(), true);
        if (icon is { Symbol: "none", Emoji.Length: 0 }) return null;
        return icon.Symbol == "" ? icon with { Symbol = "kubernetes" } : icon;
    }

    private static WindowIcon CachedIcon(ConnectionIcon artwork, bool dark)
    {
        var key = (artwork, Dark: dark);
        if (!icons.TryGetValue(key, out var icon))
        {
            using var bitmap = RenderArtwork(artwork, key.Dark);
            icon = new WindowIcon(bitmap);
            if (icons.Count >= 32) icons.Clear();
            icons.Add(key, icon);
        }
        return icon;
    }

    internal static RenderTargetBitmap RenderArtwork(ConnectionIcon artwork, bool dark)
    {
        // These visuals have no Window to resolve theme resources or attach a
        // custom image to. Supply those inputs explicitly to the shared picker.
        using var image = artwork.Resolved(false) == "custom" ? ConnectionIconImage.Load(artwork.Symbol) : null;
        var ink = new SolidColorBrush(Color.Parse(dark ? "#B0BEC5" : "#475F66"));
        var visual = new Viewbox
        {
            Child = ConnectionIconPicker.Preview(artwork, ink: ink, customImage: image),
            Width = 64, Height = 64
        };
        visual.Measure(new Size(64, 64));
        visual.Arrange(new Rect(0, 0, 64, 64));
        var bitmap = new RenderTargetBitmap(new PixelSize(64, 64));
        bitmap.Render(visual);
        return bitmap;
    }

    private static void ShowTabIcon(TabHeader header)
    {
        if (header.Icon.Child == null && header.Artwork is { } artwork)
        {
            header.Icon.Width = header.Icon.Height = artwork.Emoji.Length > 0 ? 24 : 20;
            header.Icon.Child = ConnectionIconPicker.Preview(artwork);
        }
    }

    internal void RefreshArtwork()
    {
        bool layoutChanged = false;
        foreach (var session in tabs)
        {
            var header = headers[session.Id];
            var saved = ArtworkFor(session);
            if (header.Artwork == saved) continue;
            layoutChanged |= (header.Artwork == null) != (saved == null);
            header.Artwork = saved;
            header.Icon.Child = null;
            if (header.Icon.IsAttachedToVisualTree()) ShowTabIcon(header);
        }
        if (layoutChanged) FitTabs();
        if (active != null) ApplyWindowIcon(headers[active.Id].Artwork);
    }
}
