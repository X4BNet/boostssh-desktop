using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;
using BoostSSH.Sync;
using BoostSSH.Terminal;

namespace BoostSSH.Tests;

// Real controls and a private fixture. No desktop capture, shell or network connection.
public sealed class StoreListingTests
{
    private static void Render(Window window, string file)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        if (Environment.GetEnvironmentVariable("BOOSTSSH_LISTING_DIR") is not { Length: > 0 } folder) return;
        Assert.True(Path.IsPathFullyQualified(folder));
        var size = PixelSize.FromSize(window.Bounds.Size, 2);
        Assert.InRange(size.Width, 1366, 3840);
        Assert.InRange(size.Height, 768, 2160);
        using var image = new RenderTargetBitmap(size, new Vector(192, 192));
        image.Render(window);
        Directory.CreateDirectory(folder);
        image.Save(Path.Combine(folder, file), PngBitmapEncoderOptions.Default);
    }

    [AvaloniaFact]
    public void AddressBookAndTabbedTerminalUseOnlySampleData()
    {
        using var desktop = new WindowTests.Desktop();
        var main = desktop.Main;
        main.Width = 800;
        main.Height = 724;
        var dev = new SyncedGroup(Guid.NewGuid().ToString(), "Development");
        var live = new SyncedGroup(Guid.NewGuid().ToString(), "Production");
        SyncedConnection Add(string name, string host, SyncedGroup group) =>
            new(Guid.NewGuid().ToString(), name, host + ".example.test", Username: "sam", GroupId: group.Id);
        var api = Add("Application server", "api", dev);
        var build = Add("Build host", "build", dev);
        var data = Add("Database", "db", dev);
        var edge = Add("Gateway", "edge", live);
        var web = Add("Web server", "web", live);
        desktop.Account.Edit(state =>
        {
            state.Upsert(dev);
            state.Upsert(live);
            foreach (var profile in new[] { api, build, data, edge, web }) state.Upsert(profile);
            new ConnectionIcon("linux").Save(state, api.Id);
            new ConnectionIcon("server", "⚙️").Save(state, build.Id);
            new ConnectionIcon("database").Save(state, data.Id);
            new ConnectionIcon("network", "🇺🇸").Save(state, edge.Id);
            new ConnectionIcon("cloud", "🇦🇺").Save(state, web.Id);
        });
        var profiles = main.GetVisualDescendants().OfType<ListBox>().Single(x =>
            AutomationProperties.GetAutomationId(x) == "Connections");
        profiles.SelectedItem = profiles.Items.OfType<ListBoxItem>().Single(i =>
            i.Tag is SyncedConnection p && p.Id == build.Id);
        profiles.Focus();
        Render(main, "01-saved-connections.png");
        desktop.App.Configure(desktop.App.Options with { Dark = true, Tabs = true });
        Render(main, "02-dark-theme.png");

        static SessionAddress Address(SyncedConnection p) => new("SSH", $"ssh://sam@{p.Host}", Guid.Parse(p.Id));
        var first = desktop.Add(build.Name, address: Address(build));
        var window = first.Window;
        window.Width = 960;
        window.Height = 540;
        desktop.Add(api.Name, window, false, address: Address(api)).ConnectionReady();
        desktop.Add(data.Name, window, false, address: Address(data)).ConnectionReady();
        Assert.Equal(3, window.LiveSessions.Count());
        using var terminal = new TerminalEngine(100, 24);
        const string prompt = "\e[1;32msam@build\e[0m:\e[1;34m~/projects/atlas\e[0m$ ";
        string[] lines =
        [
            prompt + "git status --short --branch",
            "## \e[32mmain\e[0m...\e[31morigin/main\e[0m",
            " \e[31mM\e[0m README.md",
            " \e[31mM\e[0m src/dashboard.ts",
            "",
            prompt + "git log --oneline -5",
            "\e[33m5bc0a1d\e[0m (\e[36mHEAD -> \e[32mmain\e[0m) Add the weekly activity chart",
            "\e[33m36f71ea\e[0m Keep filters when switching views",
            "\e[33m4d683b0\e[0m Support keyboard navigation in search",
            "\e[33m109be9f\e[0m Add tests for empty results",
            "\e[33m84b090a\e[0m Update the setup guide",
            "",
            prompt + "npm test",
            "",
            "> atlas@1.0.0 test",
            "> vitest run",
            "",
            " \e[32m✓\e[0m tests/dashboard.test.ts (8 tests) 12ms",
            " \e[32m✓\e[0m tests/search.test.ts (6 tests) 8ms",
            "",
            " Test Files  \e[1;32m2 passed\e[0m (2)",
            "      Tests  \e[1;32m14 passed\e[0m (14)",
            "",
            prompt
        ];
        terminal.Feed(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        first.View.Snapshot = terminal.Snapshot();
        first.ConnectionReady();
        Render(window, "03-tabbed-terminal.png");
    }

    [AvaloniaFact]
    public void ClusterBrowserUsesAnOfflineQuery()
    {
        using var desktop = new WindowTests.Desktop();
        using var folder = new ProfileFixture();
        const string pods = """
            NAME                        READY   STATUS    RESTARTS   AGE   IP           NODE
            atlas-api-7c55b4d49-42ngf   1/1     Running   0          2d    10.1.2.15    node-1
            atlas-api-7c55b4d49-gbx9w   1/1     Running   0          2d    10.1.3.27    node-2
            atlas-web-6d4df875c-9jszx   1/1     Running   0          5h    10.1.2.30    node-1
            atlas-web-6d4df875c-rz4rg   1/1     Running   0          5h    10.1.3.12    node-2
            redis-0                     1/1     Running   0          7d    10.1.2.10    node-1
            """;
        var store = new KubeProfiles(folder.Folder, (_, _, _, _, _) => Task.FromResult(pods));
        var profile = store.Import("""
            clusters:
            - name: development
              cluster: {server: 'https://cluster.example.test'}
            contexts:
            - name: development
              context: {cluster: development, namespace: atlas}
            """u8.ToArray());
        store.Save(new(profile.Id, "Development", profile.Context, profile.Namespace, profile.Pin));
        var window = new KubernetesWindow(store);
        window.Show();
        try
        {
            window.GetVisualDescendants().OfType<Button>().Single(x =>
                AutomationProperties.GetAutomationId(x) == "Kube.Run").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Render(window, "04-kubernetes.png");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), x => x.Text == pods);
        }
        finally { window.Close(); }
    }
}
