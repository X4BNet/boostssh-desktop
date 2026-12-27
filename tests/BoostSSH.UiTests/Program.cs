using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Application = FlaUI.Core.Application;
using Window = FlaUI.Core.AutomationElements.Window;
using Button = FlaUI.Core.AutomationElements.Button;

// Exercise the packaged executable in an isolated user-data directory on a real interactive
// desktop. Only processes parented by this test's supervisor can be controlled or stopped.
if (args.Length == 0) throw new ArgumentException("Pass the path to the x64 BoostSSH.exe.");
string path = Path.GetFullPath(args[0]);
StoreActivation? installed = args switch
{
    [_, "--store-disposable", var aumid, var package] => new(path, aumid, package),
    _ when args.Contains("--store-disposable") => throw new ArgumentException("Expected Store AUMID and package full name."),
    _ => null
};
string root = installed?.Root ?? Path.Combine(Path.GetTempPath(), "boostssh-test-" + Guid.NewGuid().ToString("N"));
var start = new ProcessStartInfo(path) { UseShellExecute = false };
start.Environment["BOOSTSSH_DATA_DIR"] = root;
string? codexCli = args switch
{
    [_, "--codex", var cli] => Path.GetFullPath(cli),
    _ when args.Contains("--codex") => throw new ArgumentException("Expected --codex and the full path to codex.exe."),
    _ => null
};
string codexHome = Path.Combine(root, "codex");
if (codexCli != null)
{
    if (!File.Exists(codexCli) || Path.GetFileName(codexCli) != "codex.exe")
        throw new ArgumentException("Pass the path to codex.exe.");
    Directory.CreateDirectory(codexHome);
    start.Environment["CODEX_HOME"] = codexHome;
    start.Environment["PATH"] = Path.GetDirectoryName(codexCli) + Path.PathSeparator + start.Environment["PATH"];
}
bool testTabs = !args.Contains("--capacity") && !args.Contains("--ssh") && !args.Contains("--separate");
if (testTabs) start.Environment["PROMPT"] = "BoostSSH$G"; // Keep the local home path out of review images.
// Never open an account chooser or request real credentials during an automated run.
start.Environment["BOOSTSSH_GOOGLE_CLIENT"] = Path.Combine(root, "unconfigured.json");
bool launchMode = args.Contains("--launch");
string launchId = Guid.NewGuid().ToString();
if (launchMode)
{
    if (installed != null) throw new ArgumentException("Use the portable isolated launch test.");
    var state = BoostSSH.Sync.SyncState.CreateLocal();
    state.Upsert(new BoostSSH.Sync.SyncedConnection(launchId, "CLI local", "cmd", Protocol: "local"));
    using var fixture = new BoostSSH.LocalProfiles(root);
    fixture.Set("vault", state.Export());
    var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
    fixture.Set("pin", new { Salt = salt, Hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
        "1234", salt, 600000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32), Tries = 0, Until = 0L });
    start.ArgumentList.Add("--connect");
    start.ArgumentList.Add(launchId);
}
using var ssh = args.Contains("--ssh") ? new CapacityServer(root) : null;
using var supervisor = installed?.Start() ?? Process.Start(start)!;
using var automation = new UIA3Automation();
var desktop = automation.GetDesktop();

T Wait<T>(Func<T?> query, string what) where T : class
{
    var watch = Stopwatch.StartNew();
    Exception? error = null;
    // The first launch expands a new single-file build before UI Automation can see it.
    var timeout = args.Contains("--capacity") ? 100 : what == "BoostSSH" ? 60 : 30;
    while (watch.Elapsed < TimeSpan.FromSeconds(timeout))
    {
        try { if (query() is { } value) return value; }
        catch (Exception ex) { error = ex; }
        if (supervisor.HasExited && what != "SSH shutdown") break;
        Thread.Sleep(110);
    }
    throw new TimeoutException("Waiting for " + what, error);
}

int[] Children()
{
    var ids = new List<int>();
    foreach (string name in new[] { Path.GetFileNameWithoutExtension(path), "BoostSSH.Worker" })
    foreach (var process in Process.GetProcessesByName(name))
        using (process)
            if (IsChild(process, supervisor.Id)) ids.Add(process.Id);
    return ids.ToArray();
}

Window Find(string name, int? except = null, bool byId = false) => Wait(() =>
{
    int[] owned = Children();
    foreach (var window in desktop.FindAllChildren())
    {
        if (!window.Properties.ProcessId.TryGetValue(out var p) || p == except || !owned.Contains(p)) continue;
        if (byId)
        {
            if (window.Properties.AutomationId.ValueOrDefault == name) return window.AsWindow();
            if (window.FindFirstDescendant(name) is { } dialog) return dialog.AsWindow();
            continue;
        }
        if (window.Properties.Name.ValueOrDefault?.StartsWith(name, StringComparison.Ordinal) == true) return window.AsWindow();
        var modal = window.FindFirstDescendant(c => c.ByName(name));
        if (modal != null) return modal.AsWindow();
    }
    return null;
}, name);

AutomationElement Get(AutomationElement win, string id) =>
    Wait(() => win.FindFirstDescendant(id), id);
void Click(AutomationElement win, string id) => Get(win, id).AsButton().Invoke();

nint TerminalHandle(Window terminal, int uiPid)
{
    var hwnd = (nint)terminal.Properties.NativeWindowHandle.Value;
    if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid != uiPid || !Children().Contains(uiPid))
        throw new InvalidOperationException("Expected the isolated test terminal.");
    return hwnd;
}

Window ReopenLauncher(int uiPid)
{
    // A second invocation with this exact temporary profile forwards Launch to
    // its supervisor. No keyboard shortcut or foreground window is required.
    if (supervisor.HasExited || !Children().Contains(uiPid)) throw new InvalidOperationException("Test desktop exited.");
    if (installed != null) installed.Activate();
    else
    {
        using var request = Process.Start(start)!;
        if (!request.WaitForExit(15000) || request.ExitCode != 0)
            throw new InvalidOperationException("Failed to reopen the isolated launcher.");
    }
    return Wait(() => desktop.FindAllChildren().FirstOrDefault(w =>
        w.Properties.ProcessId.TryGetValue(out var pid) && pid == uiPid &&
        w.FindFirstDescendant("Connections") != null && w.FindFirstDescendant("Exit") != null)?.AsWindow(),
        "launcher for the recovered desktop");
}

void VerifyTerminalLayout(Window terminal, bool tabbed)
{
    string[] toolbar = ["Paste", "RunSnippet", "Files", "Detach", "Background", "NewConnection", "MoreTerminal"];
    var old = terminal.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Button))
        .FirstOrDefault(b => toolbar.Contains(b.Properties.AutomationId.ValueOrDefault));
    if (old != null) throw new InvalidDataException("Unexpected terminal toolbar button " + old.AutomationId);
    if (!tabbed) return;
    // Also catch an empty toolbar-sized gap, including in the native review image.
    var tabs = Get(terminal, "AllTabs").BoundingRectangle;
    int gap = Get(terminal, "Terminal").BoundingRectangle.Top - tabs.Bottom;
    if (gap < -1 || gap > Math.Max(8, tabs.Height / 2))
        throw new InvalidDataException($"Expected the terminal directly under the tab strip. Gap was {gap} pixels.");
}

void DetachFromContextMenu(Window terminal, int uiPid)
{
    var hwnd = TerminalHandle(terminal, uiPid);
    void Send(uint message, nint key, nint data)
    {
        if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid != uiPid ||
            SendMessageTimeout(hwnd, message, key, data, 2, 2000, out _) == 0)
            throw new InvalidOperationException("Could not request the isolated terminal's menu.");
    }

    // VK_APPS follows the same command path as Shift+F10 without holding any
    // system modifiers. No SendInput, cursor movement or foreground targeting.
    Send(0x100, 0x5d, 0x015d0001); // WM_KEYDOWN
    Send(0x101, 0x5d, unchecked((int)0xc15d0001)); // WM_KEYUP
    var opened = Stopwatch.StartNew();
    var menu = Wait(() =>
    {
        foreach (var w in desktop.FindAllChildren())
        {
            if (!w.Properties.ProcessId.TryGetValue(out var pid) || pid != uiPid) continue;
            var items = w.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.MenuItem));
            var detach = items.FirstOrDefault(i => i.Properties.AutomationId.ValueOrDefault == "Detach" && i.IsEnabled);
            if (detach != null) return new { Window = w, Items = items, Detach = detach };
        }
        // An inactive terminal may have no keyboard focus. Deliver a right-click
        // directly to that same HWND instead of clicking the shared desktop.
        if (opened.IsRunning && opened.Elapsed > TimeSpan.FromSeconds(2))
        {
            opened.Stop();
            var bounds = Get(terminal, "Terminal").BoundingRectangle;
            var point = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            if (bounds.IsEmpty || !ScreenToClient(hwnd, ref point)) throw new InvalidOperationException("No terminal bounds.");
            nint location = (point.X & 0xffff) | (point.Y << 16);
            Send(0x204, 2, location); // WM_RBUTTONDOWN
            Send(0x205, 0, location); // WM_RBUTTONUP
        }
        return null;
    }, "terminal context menu with Detach");
    var ids = menu.Items.Select(i => i.Properties.AutomationId.ValueOrDefault).ToArray();
    foreach (var id in new[] { "Copy", "SelectAll", "Paste", "RunSnippet", "MoveTab", "CloseTab" })
        if (!ids.Contains(id)) throw new InvalidDataException($"Missing terminal menu command {id}.");
    if (ids.Contains("Files") != (ssh != null) || ids.Contains("Ports") != (ssh != null))
        throw new InvalidDataException("Expected Files and Ports only on SSH sessions.");
    if (ids.Any(id => id is "NewConnection" or "NewFromMenu" or "Background"))
        throw new InvalidDataException("Launcher and Hide must not appear in the terminal menu.");
    if (menu.Items.Single(i => i.Properties.AutomationId.ValueOrDefault == "MoveTab").IsEnabled)
        throw new InvalidDataException("Move to window must be disabled without another terminal window.");
    if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1")
    {
        if (!menu.Window.Properties.NativeWindowHandle.TryGetValue(out var popup) || popup == hwnd ||
            !CaptureWindow(menu.Window, popup, uiPid, "native-terminal-menu.png"))
            Console.WriteLine("Terminal menu has no separately printable test window.");
    }
    menu.Detach.Patterns.Invoke.Pattern.Invoke();
    Console.WriteLine("PASS terminal context menu and Detach");
}

void CheckTitleBarTabs(Window launcher, Window terminal, int uiPid, Func<string, AutomationElement> lookup)
{
    var hwnd = TerminalHandle(terminal, uiPid);

    // Invoke alone bypasses native caption handling. Check the button center
    // really belongs to the client area without moving the desktop pointer.
    void InvokeHeader(string id)
    {
        var control = Get(terminal, id);
        var bounds = control.BoundingRectangle;
        int x = bounds.Left + bounds.Width / 2, y = bounds.Top + bounds.Height / 2;
        nint point = (x & 0xffff) | (y << 16);
        if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Bottom > Get(terminal, "Terminal").BoundingRectangle.Top + 1)
            throw new InvalidDataException($"{id} was outside the tab strip at {bounds}.");
        if (SendMessageTimeout(hwnd, 0x84 /* WM_NCHITTEST */, 0, point, 2, 2000, out var hit) == 0 ||
            hit != 1 /* HTCLIENT */)
            throw new InvalidDataException($"Native title bar hit test for {id} at ({x}, {y}) returned {hit}, expected HTCLIENT.");
        control.AsButton().Invoke();
    }

    AutomationElement[] Tabs() => terminal.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Button))
        .Where(b => b.Properties.AutomationId.ValueOrDefault is string id && id.StartsWith("Tab-", StringComparison.Ordinal) &&
            Guid.TryParse(id[4..], out _))
        .ToArray();
    var pair = Wait(() => Tabs() is { Length: 2 } tabs && tabs.All(t => t.Name == "cmd") ? tabs : null, "two named cmd tabs");
    string[] originals = pair.Select(t => t.AutomationId).ToArray();
    InvokeHeader("NewTab");
    Get(launcher, "CancelNewTab");
    // Use a distinct display name for the same local cmd executable. Selecting
    // the tab and the menu entry must both change this very window's caption.
    Click(launcher, "SaveQuick");
    var editor = Find("ProfileDialog", byId: true);
    var name = Get(editor, "ProfileName").AsTextBox();
    name.Text = "Build shell";
    Wait(() => name.Text == "Build shell" && Get(editor, "SaveProfile").IsEnabled ? "ok" : null, "local shell profile");
    Click(editor, "EditConnectionIcon");
    lookup("IconNetwork").AsButton().Invoke();
    var badge = lookup("IconEmoji").AsTextBox();
    badge.Text = "🇺🇸";
    Wait(() => badge.Text == "🇺🇸" && lookup("SaveIcon").IsEnabled ? "ok" : null, "network and US flag");
    lookup("SaveIcon").AsButton().Invoke();
    Click(editor, "SaveProfile");
    var saved = Wait(() => Get(launcher, "Connections").FindFirstDescendant(c => c.ByName("Build shell, cmd")),
        "saved local shell");
    saved.Patterns.SelectionItem.Pattern.Select();
    Click(launcher, "Connect-" + saved.AutomationId["Profile-".Length..]);
    var added = Wait(() => Tabs().SingleOrDefault(t => t.Name == "Build shell"), "named tab in the original window");
    Wait(() => terminal.Name.StartsWith("Build shell ·", StringComparison.Ordinal) &&
        Get(terminal, "Terminal").Patterns.Value.Pattern.Value.Value.Contains("BoostSSH>") ? "ok" : null, "third shell ready");
    string addedId = added.AutomationId;
    VerifyTerminalLayout(terminal, tabbed: true);
    if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1")
        CaptureTerminal(terminal, hwnd, uiPid);

    InvokeHeader(originals[0]);
    Wait(() => terminal.Name.StartsWith("cmd ·", StringComparison.Ordinal) ? "ok" : null, "first tab activated");
    InvokeHeader("AllTabs");
    // A native popup can be dismissed by focus changes on a shared desktop.
    // Reopen it once if it disappears. Always require selection via the menu.
    var opened = Stopwatch.StartNew();
    var menuEntry = Wait(() =>
    {
        var items = desktop.FindAllChildren()
            .Where(w => w.Properties.ProcessId.TryGetValue(out var owner) && owner == uiPid)
            .SelectMany(w => w.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.MenuItem)))
            .ToArray();
        if (items.Length == 0 && opened.IsRunning && opened.Elapsed > TimeSpan.FromSeconds(2))
        {
            opened.Stop();
            InvokeHeader("AllTabs");
        }
        return items.FirstOrDefault(item => item.Name.Contains("Build shell", StringComparison.Ordinal));
    }, "All tabs menu entry");
    menuEntry.Patterns.Invoke.Pattern.Invoke();
    Wait(() => terminal.Name.StartsWith("Build shell ·", StringComparison.Ordinal) ? "ok" : null, "menu selected named tab");
    InvokeHeader("Close" + addedId);
    Wait(() => Tabs().Select(t => t.AutomationId).SequenceEqual(originals) && Children().Length == 3 ? "ok" : null,
        "close exactly the named tab and worker");
    Console.WriteLine("PASS native title bar hit testing, new tab, tab selection, All tabs and close");
}

static bool CaptureWindow(AutomationElement window, nint hwnd, int uiPid, string file)
{
    // Print only the test HWND, including non-client controls. Never fall back to a desktop capture.
    if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid != uiPid) return false;
    var bounds = window.BoundingRectangle;
    if (bounds.Width <= 0 || bounds.Height <= 0) return false;
    using var image = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    using (var graphics = System.Drawing.Graphics.FromImage(image))
    {
        var dc = graphics.GetHdc();
        try
        {
            if (!PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */)) return false;
        }
        finally { graphics.ReleaseHdc(dc); }
    }
    var output = Path.Combine(AppContext.BaseDirectory, file);
    image.Save(output, System.Drawing.Imaging.ImageFormat.Png);
    Console.WriteLine("Window review image " + output);
    return true;
}

static void CaptureTerminal(Window terminal, nint hwnd, int uiPid)
{
    if (!CaptureWindow(terminal, hwnd, uiPid, "native-tabs.png"))
        throw new InvalidOperationException("PrintWindow failed for the test terminal.");
    if (SendMessageTimeout(hwnd, 0x7F /* WM_GETICON */, 1 /* ICON_BIG */, 0, 2, 2000, out var handle) == 0 ||
        handle == 0) throw new InvalidOperationException("Active terminal has no window icon.");
    using var icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone();
    using var bitmap = icon.ToBitmap();
    bitmap.Save(Path.Combine(AppContext.BaseDirectory, "native-icon.png"), System.Drawing.Imaging.ImageFormat.Png);
}

try
{
    var main = Find("BoostSSH");
    if (launchMode)
    {
        if (Children().Length != 1) throw new InvalidOperationException("A CLI worker started before PIN unlock.");
        Get(main, "UnlockPin").AsTextBox().Text = "1234";
        Click(main, "Unlock");
        main = Wait(() => desktop.FindAllChildren().FirstOrDefault(w =>
            w.Properties.ProcessId.TryGetValue(out var pid) && Children().Contains(pid) &&
            w.FindFirstDescendant("Host") != null)?.AsWindow(), "unlocked CLI launcher");
        Console.WriteLine("PASS cold activation waits for PIN unlock");
    }
    if (installed != null && !File.Exists(Path.Combine(root, "profiles.db")))
        throw new InvalidOperationException("Package activation did not use its default LocalState profile.");
    Console.WriteLine("PASS launcher");
    if (launchMode)
    {
        int launchPid = main.Properties.ProcessId;
        void Terminals(int count) => Wait(() => desktop.FindAllChildren()
            .Count(w => w.Properties.ProcessId.TryGetValue(out var pid) && pid == launchPid &&
                w.FindFirstDescendant("Terminal") != null) == count ? "ok" : null, count + " CLI terminal windows");
        void Request(params string[] options)
        {
            var request = new ProcessStartInfo(path) { UseShellExecute = false };
            request.Environment["BOOSTSSH_DATA_DIR"] = root;
            foreach (var option in options) request.ArgumentList.Add(option);
            using var process = Process.Start(request)!;
            if (!process.WaitForExit(15000) || process.ExitCode != 0)
                throw new InvalidOperationException("CLI activation failed.");
        }
        Terminals(1);
        Console.WriteLine("PASS cold launch by saved ID");
        Request("--destination", "cmd", "--protocol", "local", "--name", "CLI ad hoc", "--new-window");
        Terminals(2);
        Console.WriteLine("PASS running-instance ad hoc launch in a separate window");
        Request("--connect", launchId, "--tab");
        Wait(() => Children().Count(pid => pid != launchPid) == 3 ? "ok" : null, "three CLI workers");
        Terminals(2);
        Console.WriteLine("PASS saved connection in an existing tab group");
        Request("--connect", "deleted");
        var warning = Wait(() => desktop.FindAllChildren()
            .Where(w => w.Properties.ProcessId.TryGetValue(out var pid) && pid == launchPid)
            .Select(w => w.FindFirstDescendant("OK")).FirstOrDefault(c => c != null), "deleted connection message");
        warning.AsButton().Invoke();
        Console.WriteLine("PASS stale connection message without launching a worker");
        Request("--agent");
        var agentSettings = Find("SSH agent");
        if (Get(agentSettings, "EnableWindowsAgent").AsCheckBox().IsChecked == true)
            throw new InvalidOperationException("Agent launch silently enabled permissions.");
        Click(agentSettings, "Close");
        Console.WriteLine("PASS unconfigured agent opens settings without enabling keys");
        Click(main, "Exit");
        var disconnect = Wait(() => desktop.FindAllChildren()
            .Where(w => w.Properties.ProcessId.TryGetValue(out var pid) && pid == launchPid)
            .Select(w => w.FindFirstDescendant("Disconnect")).FirstOrDefault(c => c != null), "CLI disconnect confirmation");
        disconnect.AsButton().Invoke();
        if (!supervisor.WaitForExit(10000) || supervisor.ExitCode != 0)
            throw new InvalidOperationException("CLI test shutdown failed.");
        return;
    }
    int uiPid = main.Properties.ProcessId;
    var host = Get(main, "Host").AsTextBox();
    host.Text = "user@localhost:2222";
    Wait(() => host.Text == "user@localhost:2222" && Get(main, "SaveQuick").IsEnabled ? "ok" : null,
        "completed quick connection address");
    Click(main, "SaveQuick");
    var editor = Find("ProfileDialog", byId: true);
    var profileName = Get(editor, "ProfileName").AsTextBox();
    profileName.Text = "Staging";
    Wait(() => profileName.Text == "Staging" && Get(editor, "SaveProfile").IsEnabled ? "ok" : null,
        "completed profile name");
    // Avalonia can expose a modal as a child of its owner. Identify it by its
    // controls and constrain the lookup to this test's desktop process.
    AutomationElement FindInDesktop(string id) => Wait(() =>
    {
        foreach (var w in desktop.FindAllChildren())
            if (w.Properties.ProcessId.TryGetValue(out var pid) && pid == uiPid &&
                w.FindFirstDescendant(id) is { } control) return control;
        return null;
    }, id);
    if (codexCli != null)
    {
        Click(editor, "SaveProfile");
        Wait(() => Get(main, "Settings").IsEnabled ? "ok" : null, "settings after profile save");
        Click(main, "Settings");
        var config = Find("Settings");
        Get(config, "SettingsAssistants").Patterns.SelectionItem.Pattern.Select();
        Get(config, "McpEnabled").AsCheckBox().Toggle();
        Click(config, "McpConnections");
        FindInDesktop("McpAlias").AsTextBox().Text = "Example";
        FindInDesktop("McpAliasesDone").AsButton().Invoke();
        Wait(() => Get(config, "McpInstall").IsEnabled ? "ok" : null, "Codex button");
        Click(config, "McpInstall");
        Wait(() => Get(config, "McpInstallStatus").Name.StartsWith("Installed in Codex") ? "ok" : null, "Codex setup");
        if (!File.Exists(Path.Combine(codexHome, "config.toml"))) throw new Exception("Missing test registration.");
        Click(config, "SaveSettings");
        Wait(() => Get(main, "Settings").IsEnabled ? "ok" : null, "saved MCP settings");
        Console.WriteLine("PASS isolated Codex registration");
        CodexSmoke.Run(codexCli, codexHome,
            () => FindInDesktop("McpAllow").AsButton().Invoke(),
            () => Click(Find("Open saved connection?"), "Cancel"),
            () =>
            {
                if (FindInDesktop("McpPreview").AsTextBox().Text != "Example suggestion")
                    throw new Exception("Wrong preview.");
                FindInDesktop("McpDismiss").AsButton().Invoke();
            },
            () =>
            {
                if (FindInDesktop("GroupName").AsTextBox().Text != "Example group")
                    throw new Exception("Wrong draft.");
                FindInDesktop("SaveGroup").AsButton().Invoke();
            });
        Click(main, "Exit");
        if (!supervisor.WaitForExit(8000) || supervisor.ExitCode != 0) throw new Exception("Exit failed.");
        return;
    }
    if (ssh == null)
    {
        AutomationElement OpenPicker()
        {
            Click(editor, "EditConnectionIcon");
            return FindInDesktop("IconEmoji");
        }
        var picker = OpenPicker();
        FindInDesktop("IconDatabase").AsButton().Invoke();
        picker.AsTextBox().Text = "star";
        Wait(() => !FindInDesktop("SaveIcon").IsEnabled ? "ok" : null, "choose a search result");
        FindInDesktop("IconStar").AsButton().Invoke();
        Wait(() => picker.AsTextBox().Text == "⭐" ? "ok" : null, "star badge");
        FindInDesktop("SaveIcon").AsButton().Invoke();
        Wait(() => Get(editor, "EditConnectionIcon").IsEnabled ? "ok" : null, "editor");
        picker = OpenPicker();
        Wait(() => FindInDesktop("SelectedSymbol").Name.EndsWith("Database", StringComparison.Ordinal)
            && picker.AsTextBox().Text == "⭐" ? "ok" : null, "staged database and star");
        FindInDesktop("SaveIcon").AsButton().Invoke();
        Wait(() => Get(editor, "SaveProfile").IsEnabled ? "ok" : null, "editor");
        Console.WriteLine("PASS icon builder and staged preview");
    }
    Click(editor, "SaveProfile");
    var row = Wait(() => Get(main, "Connections").FindFirstDescendant(c => c.ByName("Staging, ssh://user@localhost:2222")), "saved Staging");
    if (ssh == null)
    {
        row.Patterns.SelectionItem.Pattern.Select();
        Click(main, "More");
        FindInDesktop("ConnectionIcon").Patterns.Invoke.Pattern.Invoke();
        var savedIcon = FindInDesktop("IconEmoji");
        if (savedIcon.AsTextBox().Text != "⭐" || !FindInDesktop("SelectedSymbol").Name.EndsWith("Database", StringComparison.Ordinal))
            throw new InvalidDataException("Saved connection lost its icon.");
        FindInDesktop("SaveIcon").AsButton().Invoke();
        Wait(() => Get(main, "Settings").IsEnabled ? "ok" : null, "launcher after icon edit");
        Console.WriteLine("PASS offline emoji search, saved icon and connection menu");
    }
    Console.WriteLine("PASS profile");
    if (ssh == null && installed == null)
    {
        Click(main, "Sync");
        Click(main, "OK");
        Wait(() => Get(main, "Status").Name.Contains("Install the latest BoostSSH") ? "ok" : null,
            "unconfigured build guidance");
        Console.WriteLine("PASS isolated Google Drive sign-in guidance without a file picker");
    }
    Click(main, "Settings");
    var settings = Find("SettingsDialog", byId: true);
    if (settings.Patterns.Window.IsSupported && settings.Patterns.Window.Pattern.CanMaximize.Value ||
        settings.Patterns.Transform.IsSupported && settings.Patterns.Transform.Pattern.CanResize.Value)
        throw new Exception("Settings must be a fixed-size dialog.");
    Get(settings, "SettingsSync").Patterns.SelectionItem.Pattern.Select();
    if (!Get(settings, "ConnectDrive").IsEnabled || Get(settings, "SignOut").IsEnabled)
        throw new Exception("Unexpected Drive state on a new PC.");
    Get(settings, "SettingsAssistants").Patterns.SelectionItem.Pattern.Select();
    if (Get(settings, "McpEnabled").AsCheckBox().IsChecked != false)
        throw new Exception("Local assistant access must be opt-in.");
    Get(settings, "SettingsGeneral").Patterns.SelectionItem.Pattern.Select();
    var installPowerToys = Get(settings, "InstallPowerToys");
    if (!installPowerToys.IsEnabled || installPowerToys.IsOffscreen)
        throw new Exception("PowerToys installation must be available in Settings.");
    if (Get(settings, "SearchConnections").AsCheckBox().IsChecked != false)
        throw new Exception("Connection search must remain opt-in.");
    Console.WriteLine("PASS compact tabbed Settings, PowerToys setup, Drive and opt-in local assistant access");
    Get(settings, "Tabs").AsCheckBox().IsChecked = !args.Contains("--separate");
    if (testTabs)
    {
        var compact = Get(settings, "CompactTabs").AsCheckBox();
        if (compact.IsChecked != false) throw new InvalidDataException("Compact tabs must be opt-in.");
        compact.IsChecked = true;
        Wait(() => compact.IsChecked == true ? "ok" : null, "compact tabs enabled");
    }
    Get(settings, "AskBeforeClosing").AsCheckBox().IsChecked = false;
    Click(settings, "SaveSettings");
    if (testTabs)
    {
        Wait(() => Get(main, "Settings").IsEnabled ? "ok" : null, "launcher after tab settings");
        Click(main, "Settings");
        settings = Find("SettingsDialog", byId: true);
        if (Get(settings, "CompactTabs").AsCheckBox().IsChecked != true)
            throw new InvalidDataException("Compact tabs setting was not retained.");
        Click(settings, "SaveSettings");
    }

    string button = ssh == null ? "Connect" : "Connect-" + ssh.Id;
    string title = ssh == null ? "cmd ·" : "Load ·";
    if (ssh == null)
    {
        var mode = Get(main, "Protocol").AsComboBox();
        mode.Select(2);
        Get(main, "Host").AsTextBox().Text = "cmd";
    }
    else Get(main, "Profile-" + ssh.Id).Patterns.SelectionItem.Pattern.Select();
    Click(main, button);
    var first = Find(title);
    string ReadScreen(Window w) => Get(w, "Terminal").Patterns.Value.Pattern.Value.Value;
    Wait(() => ReadScreen(first).Contains('>') ? "ok" : null, "local terminal output");
    VerifyTerminalLayout(first, tabbed: false);
    Console.WriteLine("PASS terminal visible in UIA without a toolbar");
    Click(main, button);
    if (args.Contains("--capacity"))
    {
        // Each worker owns an authenticated loopback SSH shell or a local ConPTY.
        // Use --separate on a dedicated VM for the default one-window-per-connection layout.
        var connect = Get(main, button).AsButton();
        var started = Stopwatch.StartNew();
        for (int i = 3; i <= 100; i++)
        {
            connect.Invoke();
            if (i is 10 or 50 or 100)
            {
                int expected = i;
                Wait(() => Children().Length == expected + 1 ? "running" : null, $"{i} worker processes");
                Console.WriteLine($"{i} workers started in {started.Elapsed.TotalSeconds:0.0} seconds");
            }
        }
        // Count the workers and take their IDs from the same process snapshot.
        // A just-started process may be inaccessible in one enumeration.
        var workerIds = Wait(() => Children().Where(x => x != uiPid).Order().ToArray() is { Length: 100 } ids
            ? ids : null, "100 worker process IDs");
        foreach (int id in workerIds)
        {
            using var worker = Process.GetProcessById(id);
            if (!IsChild(worker, supervisor.Id) || worker.ProcessName != "BoostSSH.Worker")
                throw new Exception("Expected a native worker in the standalone build.");
        }
        if (ssh != null)
        {
            Wait(() => ssh.Active == 100 ? "ok" : null, "all server-side shells");
            Console.WriteLine("PASS 100 live SSH shells on the loopback server");
        }
        Thread.Sleep(5000);
        static (long Memory, long Ticks) Stats(int id)
        {
            using var p = Process.GetProcessById(id);
            return (p.PrivateMemorySize64, p.TotalProcessorTime.Ticks);
        }
        var all = workerIds.Append(uiPid).Append(supervisor.Id).ToArray();
        var begin = all.ToDictionary(id => id, Stats);
        var previous = begin;
        bool profile = args.Contains("--profile");
        int seconds = args.Contains("--five-minutes") ? 300 : profile ? 60 : 5;
        var idle = Stopwatch.StartNew();
        for (int elapsed = 0; elapsed < seconds;)
        {
            elapsed = Math.Min(seconds, elapsed + (profile ? 10 : seconds));
            int remaining = elapsed * 1000 - (int)idle.ElapsedMilliseconds;
            if (remaining > 0) Thread.Sleep(remaining);
            var current = all.ToDictionary(id => id, Stats);
            if (profile)
            {
                double Ms(int id) => (current[id].Ticks - previous[id].Ticks) / (double)TimeSpan.TicksPerMillisecond;
                Console.WriteLine($"At {elapsed}s · CPU ms since last sample · desktop {Ms(uiPid):F1} · supervisor {Ms(supervisor.Id):F1} · workers {workerIds.Sum(Ms):F1} · {workerIds.Count(id => Ms(id) > 0)} with ticks · busiest worker {workerIds.Max(Ms):F1}");
            }
            previous = current;
        }
        long dt = idle.Elapsed.Ticks;
        var end = previous;
        // A developer can cap .NET build parallelism with DOTNET_PROCESSOR_COUNT.
        // Always normalize process time to the machine, even in such a shell.
        uint processors = GetActiveProcessorCount(ushort.MaxValue);
        if (processors == 0) throw new InvalidOperationException("Cannot measure total processor capacity.");
        Console.WriteLine($"CPU measured across {processors} logical processors for {TimeSpan.FromTicks(dt).TotalSeconds:F2} seconds");
        double Usage(int id) => (double)(end[id].Ticks - begin[id].Ticks) / dt / processors;
        var privateBytes = end.Values.Sum(v => v.Memory);
        long workers = workerIds.Sum(id => end[id].Memory);
        Console.WriteLine($"Idle CPU {all.Sum(Usage):P3} · {privateBytes / 1048576} MiB private · BoostSSH processes only");
        Console.WriteLine($"CPU share of machine · desktop {Usage(uiPid):P4} · supervisor {Usage(supervisor.Id):P4} · workers {workerIds.Sum(Usage):P4}");
        Console.WriteLine($"Private bytes {privateBytes:N0} · desktop {end[uiPid].Memory:N0} · supervisor {end[supervisor.Id].Memory:N0} · workers {workers:N0} · average per worker {workers / workerIds.Length:N0}");
        if (profile && !args.Contains("--separate"))
        {
            // Deliberate UIA traversals belong outside the idle interval. Keep the
            // scope to this test's terminal so other open applications are untouched.
            const int passes = 10;
            var startCpu = Stats(uiPid);
            var scan = Stopwatch.StartNew();
            int count = 0;
            for (int i = 0; i < passes; i++)
                count = first.FindAllDescendants(c => c.ByControlType(FlaUI.Core.Definitions.ControlType.Button)).Length;
            var duration = scan.Elapsed;
            var cpu = TimeSpan.FromTicks(Stats(uiPid).Ticks - startCpu.Ticks);
            Console.WriteLine($"UIA · {passes} terminal traversals · {count} buttons · {duration.TotalMilliseconds:F1} ms elapsed · {cpu.TotalMilliseconds:F1} ms desktop CPU");
        }
        using (var ui = Process.GetProcessById(uiPid)) { ui.Kill(); ui.WaitForExit(); }
        var replacement = Find(title, uiPid);
        Wait(() => ReadScreen(replacement).Contains('>') ? "ok" : null, "recovered worker output");
        int replacementId = replacement.Properties.ProcessId;
        if (!Children().Where(x => x != replacementId).Order().SequenceEqual(workerIds))
            throw new Exception("Original worker set changed.");
        if (ssh != null && ssh.Active != 100) throw new Exception("SSH transports interrupted.");
        Console.WriteLine("PASS 100 workers after desktop failure");
        using (var single = Process.GetProcessById(workerIds[^1])) { single.Kill(); single.WaitForExit(); }
        Wait(() => Children().Length == 100 ? "ok" : null, "99 surviving sessions");
        if (!Children().Where(x => x != replacementId).Order().SequenceEqual(workerIds[..^1]))
            throw new Exception("Unexpected session disappeared.");
        if (ssh != null) Wait(() => ssh.Active == 99 ? "ok" : null, "99 live SSH shells");
        Console.WriteLine("PASS 99 workers after one worker failure");
        Click(ReopenLauncher(replacementId), "Exit");
        if (!supervisor.WaitForExit(14000) || supervisor.ExitCode != 0) throw new Exception("Capacity test shutdown failed.");
        if (Children().Length != 0) throw new Exception("A BoostSSH child survived explicit Exit.");
        if (ssh != null) Wait(() => ssh.Active == 0 ? "ok" : null, "SSH shutdown");
        Console.WriteLine("PASS shutdown cleaned up all workers and UI");
        return;
    }
    if (testTabs) CheckTitleBarTabs(main, first, uiPid, FindInDesktop);
    if (!args.Contains("--separate"))
    {
        Get(first, "AllTabs");
        DetachFromContextMenu(first, uiPid);
    }
    Wait(() => Application.Attach(uiPid).GetAllTopLevelWindows(automation)
        .Count(w => w.Name.StartsWith(title, StringComparison.Ordinal)) == 2 ? "ok" : null, "two terminal windows");
    var ids = Children().Where(x => x != uiPid).Order().ToArray();
    if (ids.Length != 2) throw new Exception("Expected two workers");
    Console.WriteLine("PASS detachable tabs and separate workers");
    using (var proc = Process.GetProcessById(uiPid))
    {
        if (!IsChild(proc, supervisor.Id)) throw new Exception("Unexpected process");
        proc.Kill();
        proc.WaitForExit();
    }
    var recovered = Find(title, uiPid);
    Wait(() => ReadScreen(recovered).Contains('>') ? "ok" : null, "recovered screen");
    int next = recovered.Properties.ProcessId;
    if (!Children().Where(x => x != next).Order().SequenceEqual(ids)) throw new Exception("Worker changed");
    Console.WriteLine("PASS desktop restart and worker continuity");
    main = ReopenLauncher(next);
    Wait(() => Get(main, "Connections").FindFirstDescendant(c => c.ByName("Staging, ssh://user@localhost:2222")), "persisted profile");
    Click(main, "Exit");
    if (!supervisor.WaitForExit(8000) || supervisor.ExitCode != 0) throw new Exception("Exit failed.");
    Console.WriteLine("PASS explicit exit");
}
catch
{
    string log = Path.Combine(root, "startup.log");
    if (installed == null && File.Exists(log)) Console.Error.WriteLine(File.ReadAllText(log));
    Console.Error.WriteLine("Profile " + root);
    throw;
}
finally
{
    if (!supervisor.HasExited) supervisor.Kill(true);
}

static bool IsChild(Process process, int parent)
{
    try
    {
        nint[] info = new nint[6];
        return NtQueryInformationProcess(process.Handle, 0, info, info.Length * IntPtr.Size, out _) == 0
            && info[5] == parent;
    }
    catch { return false; }
}

[DllImport("kernel32.dll")]
static extern uint GetActiveProcessorCount(ushort group);

[DllImport("user32.dll")]
static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

[DllImport("user32.dll")]
static extern bool ScreenToClient(nint hwnd, ref System.Drawing.Point point);

[DllImport("user32.dll")]
static extern nint SendMessageTimeout(nint hwnd, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

[DllImport("user32.dll")]
static extern bool PrintWindow(nint hwnd, nint dc, uint flags);

[DllImport("ntdll.dll")]
static extern int NtQueryInformationProcess(nint process, int type, [Out] nint[] info, int length, out int size);
