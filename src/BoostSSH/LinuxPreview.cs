using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;

namespace BoostSSH;

/// <summary>The Linux build is a local viewer. No supervisor, profiles or live connections.</summary>
internal static class LinuxPreview
{
    public static int Run(string[] args)
    {
        if (args.Length != 0 && args is not ["--smoke-test"])
        {
            Console.WriteLine("BoostSSH Linux preview · read-only ANSI terminal captures\nUsage: BoostSSH [--smoke-test]");
            return args is ["--help"] ? 0 : 2;
        }
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Console.Error.WriteLine("BoostSSH requires an X11 display or XWayland.");
            return 1;
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    public static Window CreateWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = new Window { Title = "BoostSSH · Linux preview", Width = 840, Height = 500,
                                  MinWidth = 420, MinHeight = 240 };
        var engine = new TerminalEngine();
        var terminal = new TerminalControl();
        var status = Ui.Label("Read-only terminal viewer · SSH sessions are not available on Linux yet.");
        var open = new Button { Content = "Open capture…" }.Id("OpenCapture");
        open.Classes.Add("accent");
        open.Click += (_, _) => Open();
        var bar = new Border { Padding = new Thickness(12, 8), Child = Ui.Across(status, open) };
        DockPanel.SetDock(bar, Dock.Top);
        window.Content = new DockPanel { Children = { bar, terminal } };
        window.Closed += (_, _) => engine.Dispose();
        terminal.ResizeRequested += (columns, rows) =>
        {
            engine.Resize(columns, rows);
            Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
        };
        terminal.ScrollRequested += Refresh;
        engine.Feed("\e[1;33mBoostSSH\e[0m\r\n\r\nOpen a UTF-8 terminal capture with ANSI colors (up to 2 MiB).\r\nScroll to review output. Select text and press Ctrl+Shift+C to copy."u8);
        Refresh(0);

        // Terminal reports and keyboard input have no destination in the viewer.
        void Refresh(int offset) =>
            terminal.Snapshot = engine.Snapshot(offset) with { CursorVisible = false, MouseMode = 0 };

        async void Open()
        {
            open.IsEnabled = false;
            try
            {
                var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Open terminal capture", AllowMultiple = false
                });
                if (files.Count == 0) return;
                using var file = files[0];
                await using var stream = await file.OpenReadAsync();
                const int limit = 2 * 1024 * 1024;
                var bytes = new byte[limit + 1];
                int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
                if (!window.IsVisible) return;
                if (count > limit) { status.Text = "Choose a capture up to 2 MiB."; return; }
                var frame = terminal.Snapshot!;
                var replacement = new TerminalEngine(frame.Columns, frame.Rows);
                try { replacement.Feed(bytes.AsSpan(0, count)); }
                catch { replacement.Dispose(); throw; }
                engine.Dispose();
                engine = replacement;
                Refresh(0);
                status.Text = $"Read-only · {file.Name}";
            }
            catch (Exception) { status.Text = "Could not open the capture. Choose a readable UTF-8 file."; }
            finally { open.IsEnabled = true; }
        }

        if (desktop.Args is ["--smoke-test"])
        {
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                using var target = new RenderTargetBitmap(PixelSize.FromSize(terminal.Bounds.Size, 1));
                target.Render(terminal);
                if (terminal.Snapshot?.VisibleText().Contains("BoostSSH", StringComparison.Ordinal) != true)
                    throw new InvalidOperationException("The Linux terminal did not display the welcome text.");
                Console.WriteLine("PASS Linux terminal render");
                desktop.Shutdown();
            }, DispatcherPriority.Background);
        }
        return window;
    }
}
