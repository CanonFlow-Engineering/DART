using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Dart.UI.Contracts;
using static Dart.UI.Avalonia.A2UiVisualBuilder;

namespace Dart.UI.Avalonia;

public sealed partial class StudioWindow
{
    private RunEvidence? Latest => history.Find(entry => entry.Path == snapshot.ActiveTabPath);

    private TextBlock Code(string text, bool snippet = true) =>
        SyntaxPresenter.CodeText(text, palette, bridge.Highlighter, snippet);

    private string Ink(string outcome) => outcome switch
    {
        "PASS" => palette.SuccessHex,
        "FAIL" or "TOOL_FAILURE" => palette.DangerHex,
        _ => palette.WarningHex,
    };

    private void SelectPage(string page)
    {
        currentPage = page;
        if (Center.RowDefinitions[5].ActualHeight < 60) ToggleResults();
        EvidenceScroll.Offset = default;
        RenderEvidence();
    }

    private void RenderEvidence()
    {
        var plan = snapshot.Plan;
        var result = Latest;
        EvidenceTabs.Children.Clear();
        EvidenceContent.Children.Clear();
        string[] pages = plan.IsTrace
            ? ["Timeline", "Evidence", "Receipt", "History", "Compare"]
            : ["Timeline", "Response", "Headers", "Captures", "Receipt", "History", "Compare"];
        if (!pages.Contains(currentPage)) currentPage = "Timeline";
        foreach (var name in pages)
        {
            var active = currentPage == name;
            var button = new Button
            {
                Content = name, FontSize = 12, Padding = new Thickness(10, 5),
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = BrushOf(active ? palette.ActionHex : palette.TextSecondaryHex),
                Background = active ? BrushOf(palette.CanvasHex) : Brushes.Transparent,
            };
            button.Click += (_, _) => SelectPage(name);
            EvidenceTabs.Children.Add(button);
        }
        if (currentPage == "Compare") { RenderCompare(); return; }
        if (currentPage == "History") { RenderHistory(); return; }
        if (result != null && sourceChanged)
        {
            EvidenceContent.Children.Add(Label("Stale result   ·   Source, inputs or bundle changed. Run again to refresh.", palette.WarningHex, 13, true));
            if (currentPage != "Timeline") return;
            RenderTimeline(sourceChanged);
            return;
        }
        if (currentPage == "Timeline") { RenderTimeline(false); return; }
        if (result == null)
        {
            EvidenceContent.Children.Add(Label("Run this document to inspect its results.", palette.TextSecondaryHex));
            return;
        }
        switch (currentPage)
        {
            case "Response":
                RenderResponse(result.Body);
                break;
            case "Headers":
                foreach (var step in result.Results)
                {
                    EvidenceContent.Children.Add(Label(step.Id, bold: true));
                    EvidenceContent.Children.Add(Code(step.Headers.Length == 0 ? "No displayable response headers." : step.Headers));
                }
                break;
            case "Captures":
            case "Evidence":
                EvidenceContent.Children.Add(Code(result.Captures));
                foreach (var step in result.Results)
                    EvidenceContent.Children.Add(Label(step.Id + "   ·   " + step.Detail, Ink(step.Verdict)));
                break;
            case "Receipt":
                EvidenceContent.Children.Add(Label(result.Time + "   /   " + result.Path, palette.TextSecondaryHex));
                EvidenceContent.Children.Add(BuildSurfaceControl(result.Receipt, palette, HandleAction, bridge.Highlighter));
                break;
        }
    }

    private void RenderResponse(string body)
    {
        // The local runner already bounded and scrubbed the text. Never reopen the wire payload.
        EvidenceContent.Children.Add(Code(body.Length == 0 ? "No response body." : body));
        foreach (var step in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = step.IndexOf('\n');
            if (newline < 0 || !step[..newline].Contains(" · HTTP ", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(step.AsMemory(newline + 1));
                if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) continue;
                EvidenceContent.Children.Add(JsonBranch(step[..newline], doc.RootElement));
            }
            catch (JsonException)
            {
                // Partial and non-JSON results remain selectable as plain source.
            }
        }
    }

    private Control JsonBranch(string key, JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            return Code(JsonSerializer.Serialize(key) + ": " + value.GetRawText());
        var children = new StackPanel { Spacing = 4, Margin = new Thickness(8, 0, 0, 0) };
        var node = new Expander
        {
            Header = Code(key), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = children,
        };
        var copy = value.Clone();
        node.Expanded += (_, _) =>
        {
            if (children.Children.Count > 0) return;
            if (copy.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in copy.EnumerateArray()) children.Children.Add(JsonBranch($"[{index++}]", item));
            }
            else
            {
                foreach (var property in copy.EnumerateObject()) children.Children.Add(JsonBranch(property.Name, property.Value));
            }
        };
        return node;
    }

    private async void HandleAction(string action)
    {
        if (sourceChanged) return;
        switch (action)
        {
            case "verify_linked_sonde" when snapshot.Plan.LinkedTrace.Length > 0:
                await Send(new UiIntent.SelectDocument(snapshot.Plan.LinkedTrace));
                break;
            case "verify_linked_sonde":
                Notice("The linked trace is unavailable in this workspace.");
                break;
            case "send_context_to_agent":
                await Send(new UiIntent.InvokeA2UiAction(action));
                if (message.Length == 0) Notice("Receipt marked in the local terminal context.");
                break;
            case "seal_sonde_bundle":
                Notice("Use Review bundle in the inspector to approve a saved digest.");
                break;
        }
    }

    private void RenderTimeline(bool stale)
    {
        var evidence = history.Find(e => !stale && e.Path == snapshot.ActiveTabPath);
        var plan = snapshot.Plan;
        if (plan.Stages.IsEmpty)
        {
            EvidenceContent.Children.Add(Label(snapshot.Diagnostics.IsEmpty ? "Choose a template to start." : "Resolve the diagnostic above to see the plan."));
            return;
        }
        var summary = evidence == null ? "Execution plan    /    No current run" :
            $"{evidence.Verdict}    /    {evidence.Time}    /    {evidence.Summary}";
        EvidenceContent.Children.Add(Label(summary, evidence == null ? palette.TextSecondaryHex : Ink(evidence.Verdict), 13, true));
        var flow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        var index = 0;
        foreach (var stage in plan.Stages)
        {
            var observed = evidence?.Results.FirstOrDefault(r => r.Id == stage.Id);
            var status = observed?.Verdict ?? (evidence == null ? "Planned" : "Unobserved");
            var accent = observed == null ? palette.ActionHex : Ink(status);
            if (index > 0) flow.Children.Add(Label("→", palette.TextSecondaryHex, 17));
            var detail = observed is { Line: 0 } ? observed.Detail :
                observed != null ? $"Mismatch on line {observed.Line}" : $"{stage.Target}   ·   {stage.Checks} checks";
            var card = new Button
            {
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        Label($"{++index:00}    {stage.Kind}    /    {status}", accent, 11, true),
                        Label(stage.Id, size: 14, bold: true),
                        Label(detail, palette.TextSecondaryHex, 12),
                    },
                },
                Background = BrushOf(palette.SurfaceHex), BorderBrush = BrushOf(accent),
                BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 9), MinWidth = 194, MaxWidth = 295,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            var line = observed is { Line: > 0 } ? observed.Line : stage.Line;
            AutomationProperties.SetName(card, $"{stage.Id}. {status}. {detail}. Go to line {line}.");
            card.Click += (_, _) => Jump(line);
            flow.Children.Add(card);
        }
        EvidenceContent.Children.Add(flow);
    }

    private void RenderHistory()
    {
        EvidenceContent.Children.Add(Label("Session history   /   Up to 12 recent runs", palette.TextSecondaryHex));
        foreach (var entry in history)
        {
            var item = new Expander
            {
                Header = Label($"{entry.Time}     {entry.Verdict}     {entry.Path}", Ink(entry.Verdict), 13, true),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 6, Children = { Label(entry.Summary), Code(entry.Digest), Code(entry.Captures) } },
            };
            EvidenceContent.Children.Add(item);
        }
    }

    private void RenderCompare()
    {
        var pending = snapshot.HasProposal;
        var path = snapshot.ActiveTabPath;
        var mine = snapshot.ActiveEditorText;
        var other = pending ? snapshot.Proposal : snapshot.BaseText;
        if (!pending && mine == other)
        {
            EvidenceContent.Children.Add(Label("Your editor matches the saved file. No incoming change is pending.", palette.TextSecondaryHex));
            return;
        }
        if (pending)
        {
            var keep = ActionButton("Keep mine and save");
            var accept = ActionButton("Accept incoming and save");
            keep.Click += async (_, _) => await Send(new UiIntent.ResolveAgentConflict(false, path, other, mine));
            accept.Click += async (_, _) => await Send(new UiIntent.ResolveAgentConflict(true, path, other, mine));
            EvidenceContent.Children.Add(new WrapPanel { ItemSpacing = 8, Children = { keep, accept } });
        }
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        columns.Children.Add(new StackPanel { Spacing = 5, Children = { Caption("YOUR EDITOR"), Code(mine, false) } });
        var right = new StackPanel { Spacing = 5, Children = { Caption(pending ? "INCOMING" : "SAVED"), Code(other, false) } };
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        EvidenceContent.Children.Add(columns);
    }
}
