using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private readonly List<ToolSession> activeTools = [];
    private Window? sessions;
    private event Action? SessionsChanged, SessionProgress;

    private sealed class ToolSession(KubeWorkspaceWindow owner, PodTool tool, string kind,
        string target, Action stop) : IDisposable
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal PodTool Tool => tool;
        internal string Kind => kind;
        internal string Target => target;
        internal long Bytes { get; private set; }
        internal void Progress(long bytes)
        {
            Bytes = bytes;
            tool.Report($"{bytes:N0} bytes transferred");
        }

        internal void Stop()
        {
            // The operation might have finished or been replaced while the
            // confirmation was visible. Never stop its successor.
            if (owner.activeTools.Contains(this) && !tool.Stop.IsCancellationRequested) stop();
        }

        public override string ToString() => $"{kind} · {target}";
        public void Dispose()
        {
            if (owner.activeTools.Remove(this)) owner.SessionsChanged?.Invoke();
        }
    }

    private ToolSession TrackSession(PodTool tool, string kind, string target, Action stop)
    {
        var session = new ToolSession(this, tool, kind, target, stop);
        activeTools.Add(session);
        SessionsChanged?.Invoke();
        return session;
    }

    // Write intent before sending the operation. A crash leaves a review
    // marker, never a runnable request. No argv, output, file bytes or local
    // paths enter history. A review opening is bound to the original pod UID.
    private async Task TrackOperation(ToolSession session, PodContainer container,
        CancellationToken token, Func<Task<string>> run)
    {
        token.ThrowIfCancellationRequested();
        var entries = Preferences["history"] as JsonArray ?? new();
        if (entries.Parent == null) Preferences["history"] = entries;
        var item = new JsonObject
        {
            ["time"] = DateTimeOffset.UtcNow.ToString("u"), ["id"] = session.Id,
            ["action"] = session.Kind, ["target"] = session.Target, ["pod"] = container.Target(),
            ["outcome"] = "Interrupted or still running · verify before retrying"
        };
        entries.Insert(0, item);
        while (entries.Count > 150) entries.RemoveAt(entries.Count - 1);
        try { await SavePreferences(); }
        catch
        {
            entries.Remove(item);
            throw;
        }
        SessionsChanged?.Invoke();
        try
        {
            token.ThrowIfCancellationRequested();
            item["outcome"] = await run();
        }
        catch (Exception ex)
        {
            string reason = ex is OperationCanceledException ? "Cancelled" : "Failed";
            item["outcome"] = reason + (session.Kind == "Download"
                ? " · local file was not replaced" : " · check the remote state before retrying");
            throw;
        }
        finally
        {
            if (session.Kind is "Upload" or "Download") item["bytes"] = session.Bytes;
            SessionsChanged?.Invoke();
            try { await SavePreferences(); }
            catch (Exception)
            {
                // Keep the operation's actual outcome. If persistence failed,
                // the earlier marker still tells the next window to review it.
                Status("Could not update activity history. Check the operation before retrying.", true);
            }
        }
    }

    private sealed record ActivityItem(JsonObject Entry, string Outcome)
    {
        public override string ToString() =>
            $"{Entry.Str("time")}   {Entry.Str("action")} · {Entry.Str("target")}";
    }

    private Task ShowSessions()
    {
        static void BringForward(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
        if (sessions != null)
        {
            BringForward(sessions);
            return Task.CompletedTask;
        }
        var dialog = sessions = new Window
        {
            Title = $"Sessions · {profile.Name}", Icon = Icon, Width = 780, Height = 610, MinHeight = 460, MinWidth = 510,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var live = new ListBox();
        var history = new ListBox();
        var filter = new ComboBox { ItemsSource = new[] { "Transfers", "Needs review", "All activity" }, SelectedIndex = 0 };
        Identify(live, "ActiveSessions", "Active sessions");
        Identify(history, "SessionHistory", "Activity history");
        Identify(filter, "SessionFilter", "History filter");
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var outcome = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var focus = new Button { Content = "Show window", Classes = { "accent" } };
        var stop = new Button { Content = "Stop…" };
        var review = new Button { Content = "Open pod…" };
        var refresh = new Button { Content = "Refresh" };
        void UpdateLive()
        {
            var session = live.SelectedItem as ToolSession;
            focus.IsEnabled = stop.IsEnabled = session != null;
            detail.Text = session?.Tool.SessionStatus ?? "No active sessions in this workspace.";
        }
        void UpdateReview()
        {
            var item = history.SelectedItem as ActivityItem;
            outcome.Text = item?.Outcome ?? "No matching activity.";
            review.IsEnabled = item?.Entry["pod"] is JsonObject;
        }
        void Refresh()
        {
            var selected = live.SelectedItem;
            live.ItemsSource = activeTools.ToArray();
            live.SelectedItem = selected is ToolSession current && activeTools.Contains(current)
                ? current : activeTools.FirstOrDefault();
            var previous = (history.SelectedItem as ActivityItem)?.Entry;
            var items = new List<ActivityItem>();
            var laterResults = new Dictionary<(string Action, string Target), int>();
            foreach (var entry in Preferences["history"].Items().OfType<JsonObject>())
            {
                string action = entry.Str("action");
                var transfer = action is "Upload" or "Download";
                if (filter.SelectedIndex == 0 && !transfer) continue;
                string state = entry.Str("outcome");
                var active = activeTools.FirstOrDefault(s => s.Id == entry.Str("id"));
                if (active != null) state = "In progress · see Active sessions";
                // Existing mutation history uses a pair of newest-first records.
                // Only flag a submission if it has no later outcome to review.
                if (entry["id"] == null)
                {
                    var key = (action, entry.Str("target"));
                    int available = laterResults.GetValueOrDefault(key);
                    if (state is "Pending review of outcome" or "Started" || state.StartsWith("Submitted", StringComparison.Ordinal))
                    {
                        if (available != 0)
                        {
                            laterResults[key] = available - 1;
                            continue;
                        }
                        state = "Interrupted or still running · check the target before retrying";
                    }
                    else laterResults[key] = available + 1;
                }
                if (filter.SelectedIndex == 1 && !NeedsReview(state)) continue;
                if (transfer && entry["bytes"] != null) state += $" · {entry.Str("bytes")} bytes transferred";
                items.Add(new(entry, state));
            }
            history.ItemsSource = items;
            history.SelectedItem = items.FirstOrDefault(i => i.Entry == previous) ?? items.FirstOrDefault();
            UpdateLive();
            UpdateReview();
        }
        focus.Click += (_, _) =>
        {
            if (live.SelectedItem is ToolSession s) BringForward(s.Tool);
        };
        stop.Click += async (_, _) =>
        {
            if (live.SelectedItem is not ToolSession s) return;
            if (await Alert(dialog, "Stop this session?", $"{s}\n\nStopping does not undo remote changes.", true))
                s.Stop();
        };
        review.Click += async (_, _) =>
        {
            if (history.SelectedItem is not ActivityItem item || item.Entry["pod"] is not JsonObject pod) return;
            try { await Inspect(pod.Copy(), lifetime.Token); }
            catch (Exception ex)
            {
                if (dialog.IsVisible) await Alert(dialog, "Cannot open the original pod", Failure(ex), false);
            }
        };
        live.SelectionChanged += (_, _) => UpdateLive();
        history.SelectionChanged += (_, _) => UpdateReview();
        filter.SelectionChanged += (_, _) => Refresh();
        refresh.Click += (_, _) => Refresh();
        SessionsChanged += Refresh;
        SessionProgress += UpdateLive;
        dialog.Closed += (_, _) =>
        {
            SessionsChanged -= Refresh;
            SessionProgress -= UpdateLive;
            sessions = null;
        };
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        void Row(int row, Control control)
        {
            Grid.SetRow(control, row);
            layout.Children.Add(control);
        }
        Row(0, Heading("Active sessions"));
        Row(1, live);
        Row(2, detail);
        Row(3, Horizontal(focus, stop, refresh));
        Row(4, Horizontal(Heading("Activity history"), filter));
        Row(5, history);
        Row(6, outcome);
        var hint = new TextBlock { Text = "Review the target before retrying. Nothing is replayed.", TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(hint, 1);
        Row(7, new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Children = { review, hint } });
        dialog.Content = layout;
        Refresh();
        dialog.Show(this);
        return Task.CompletedTask;
    }

    private static bool NeedsReview(string state) =>
        state.StartsWith("Unconfirmed", StringComparison.Ordinal) ||
        state.StartsWith("Interrupted", StringComparison.Ordinal) ||
        state.StartsWith("Connection ended", StringComparison.Ordinal) ||
        state.StartsWith("Failed", StringComparison.Ordinal) ||
        state.StartsWith("Cancelled", StringComparison.Ordinal);
}
