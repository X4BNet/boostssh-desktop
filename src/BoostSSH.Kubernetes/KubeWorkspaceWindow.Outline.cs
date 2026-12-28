using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace BoostSSH.Kubernetes;

internal readonly record struct ManifestPosition(int Offset, int Line, string Label)
{
    public override string ToString() => $"{Label} · line {Line}";
}

// A read-only view of the source. Never deserialize objects, expand aliases,
// display field values or rewrite text just to navigate an unfinished draft.
internal static class ManifestOutline
{
    internal static List<ManifestPosition> Read(string text)
    {
        if (text.Length > 2 * 1024 * 1024) throw new InvalidDataException("Choose a smaller manifest.");
        var entries = new List<ManifestPosition>();
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        int number = 0;
        while (parser.TryConsume<DocumentStart>(out _))
        {
            var start = parser.Current!.Start;
            var heading = entries.Count;
            var label = $"Document {++number}";
            Add(start, label);
            if (parser.TryConsume<MappingStart>(out _))
            {
                string kind = "", name = "";
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    var key = parser.Consume<Scalar>();
                    if (key.Value == "kind" && parser.TryConsume<Scalar>(out var type))
                        kind = Identifier(type.Value);
                    else
                    {
                        if (parser.Current is MappingStart or SequenceStart && Identifier(key.Value) != "")
                            Add(key.Start, "    " + key.Value);
                        if (key.Value == "metadata" && parser.TryConsume<MappingStart>(out _))
                        {
                            while (!parser.TryConsume<MappingEnd>(out _))
                            {
                                if (parser.Consume<Scalar>().Value == "name" && parser.TryConsume<Scalar>(out var id))
                                    name = Identifier(id.Value);
                                else parser.SkipThisAndNestedEvents();
                            }
                        }
                        else parser.SkipThisAndNestedEvents();
                    }
                }
                if (kind != "") label += " · " + kind;
                if (name != "") label += "/" + name;
                entries[heading] = entries[heading] with { Label = label };
            }
            else parser.SkipThisAndNestedEvents();
            parser.Consume<DocumentEnd>();
        }
        return entries;

        void Add(Mark mark, string title)
        {
            if (entries.Count == 4096) throw new InvalidDataException("Split the manifest into smaller sections.");
            entries.Add(new(checked((int)mark.Index), checked((int)mark.Line), title));
        }

        static string Identifier(string value) =>
            value.Length <= 253 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? value : "";
    }
}

internal sealed partial class KubeWorkspaceWindow
{
    private static Control OutlineTools(TextBox source, WrapPanel tools, TextBlock note)
    {
        var picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(picker, "Document or section");
        AutomationProperties.SetAutomationId(picker, "Kube.ManifestOutline");
        var bar = new Grid
        {
            IsVisible = false, ColumnDefinitions = new("*,Auto,Auto"),
            Margin = new Thickness(0, 4, 0, 8), ColumnSpacing = 6
        };
        void Hide()
        {
            bar.IsVisible = false;
            picker.ItemsSource = null;
        }
        source.TextChanging += (_, _) => Hide();
        var jump = Action("Go to", () =>
        {
            if (picker.SelectedItem is ManifestPosition destination)
            {
                source.Focus();
                source.CaretIndex = source.SelectionStart = source.SelectionEnd = destination.Offset;
            }
            return Task.CompletedTask;
        });
        var close = Action("Close outline", () =>
        {
            Hide();
            source.Focus();
            return Task.CompletedTask;
        });
        Grid.SetColumn(jump, 1);
        Grid.SetColumn(close, 2);
        bar.Children.Add(picker);
        bar.Children.Add(jump);
        bar.Children.Add(close);

        tools.Children.Add(Action("Outline", async () =>
        {
            var snapshot = source.Text ?? "";
            try
            {
                var entries = await Task.Run(() => ManifestOutline.Read(snapshot));
                if (source.Text != snapshot || TopLevel.GetTopLevel(source) == null) return;
                if (entries.Count == 0) { note.Text = "Enter a manifest to see its outline."; return; }
                picker.ItemsSource = entries;
                picker.SelectedIndex = Math.Max(0, entries.FindLastIndex(e => e.Offset <= source.CaretIndex));
                note.Text = "Select a document or section and choose Go to. Editing the draft closes its outline.";
                bar.IsVisible = true;
                picker.Focus();
            }
            catch (Exception e) when (e is YamlException or InvalidDataException)
            {
                if (source.Text == snapshot)
                    note.Text = e is InvalidDataException ? e.Message : "Check the YAML syntax before opening the outline.";
            }
        }));
        DockPanel.SetDock(bar, Dock.Top);
        return bar;
    }
}
