using System;
using System.Collections.Generic;
using System.Linq;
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
    private Dictionary<string, string> Values
    {
        get
        {
            if (!fields.TryGetValue(snapshot.ActiveTabPath, out var values))
            {
                values = new Dictionary<string, string>(StringComparer.Ordinal);
                fields.Add(snapshot.ActiveTabPath, values);
            }
            return values;
        }
    }

    private TextBlock Label(string text, string ink = "", double size = 13, bool bold = false) =>
        new()
        {
            Text = text, Foreground = BrushOf(ink.Length == 0 ? palette.TextHex : ink), FontSize = size,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        };

    private TextBlock Caption(string text)
    {
        var label = Label(text, palette.TextSecondaryHex, 11, true);
        label.LetterSpacing = 1.1;
        label.Margin = new Thickness(0, 12, 0, 3);
        return label;
    }

    private Button ActionButton(string name, bool primary = false)
    {
        var button = new Button
        {
            Content = Label(name, primary ? palette.ActionTextHex : palette.ActionHex, 13, true),
            MinHeight = 38, Padding = new Thickness(11, 7),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = BrushOf(primary ? palette.ActionHex : palette.CanvasHex),
            BorderThickness = new Thickness(1), BorderBrush = BrushOf(primary ? palette.ActionHex : palette.BorderHex),
        };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private static string SyncLabel(WorkspaceTabItemView tab) => tab.SyncStatus switch
    {
        TabSyncStatus.AgentMergePending => "Review pending",
        TabSyncStatus.DirtyHumanDraft => "Unsaved",
        _ => "Saved",
    };

    private IEnumerable<WorkspaceTabItemView> MatchingFiles() =>
        snapshot.Tabs.Where(t => t.RelativePath.Contains(FilesFilter.Text ?? "", StringComparison.OrdinalIgnoreCase));

    private void RenderFiles()
    {
        var key = string.Join('|', snapshot.Tabs.Select(t => t.RelativePath + ":" + t.SyncStatus))
            + "|" + snapshot.ActiveTabPath + "|" + FilesFilter.Text;
        if (filesKey == key) return;
        filesKey = key;
        Documents.Children.Clear();
        DocumentTabs.Children.Clear();
        foreach (var tab in snapshot.Tabs) DocumentTabs.Children.Add(FileButton(tab, true));
        foreach (var group in MatchingFiles().GroupBy(t => t.RelativePath.Split('/')[0]))
        {
            var title = group.Key == "sonde" ? "Sonde traces" : "Collections";
            var caption = Label($"{title}    {group.Count()}", palette.TextSecondaryHex, 12, true);
            caption.Margin = new Thickness(6, 12, 4, 6);
            Documents.Children.Add(caption);
            foreach (var tab in group) Documents.Children.Add(FileButton(tab, false));
        }
        if (Documents.Children.Count == 0)
            Documents.Children.Add(Label(snapshot.Tabs.IsEmpty ? "Create a document below." : "No matching documents.", palette.TextSecondaryHex));
    }

    private Button FileButton(WorkspaceTabItemView tab, bool isTab)
    {
        var active = tab.RelativePath == snapshot.ActiveTabPath;
        var trace = tab.RelativePath.StartsWith("sonde/", StringComparison.Ordinal);
        var name = tab.RelativePath[(tab.RelativePath.IndexOf('/') + 1)..];
        var suffix = tab.SyncStatus switch
        {
            TabSyncStatus.AgentMergePending => "   !",
            TabSyncStatus.DirtyHumanDraft => "   ●",
            _ => string.Empty,
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var symbol = Label(trace ? "SQL" : "API", trace ? palette.WarningHex : palette.ActionHex, 10, true);
        symbol.Width = 32;
        var text = Label(name + suffix, active ? palette.TextHex : palette.TextSecondaryHex, 13, active);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(text, 1);
        row.Children.Add(symbol);
        row.Children.Add(text);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(isTab ? 15 : 9, 8), MinHeight = isTab ? 43 : 38,
            BorderThickness = isTab ? new Thickness(0, 0, 0, 2) : new Thickness(2, 0, 0, 0),
            BorderBrush = active ? BrushOf(palette.ActionHex) : Brushes.Transparent,
            CornerRadius = new CornerRadius(isTab ? 0 : 4),
            Background = active ? BrushOf(isTab ? palette.CanvasHex : palette.InfoSurfaceHex) : Brushes.Transparent,
        };
        var description = $"{tab.RelativePath} · {SyncLabel(tab)} · {tab.ActorBadge}";
        AutomationProperties.SetName(button, description);
        ToolTip.SetTip(button, description);
        button.Click += async (_, _) => await Send(new UiIntent.SelectDocument(tab.RelativePath));
        if (active && isTab) button.AttachedToVisualTree += (_, _) => button.BringIntoView();
        return button;
    }

    private void RenderTemplates()
    {
        Templates.Children.Clear();
        foreach (var item in snapshot.Templates)
        {
            var button = new Button
            {
                Content = Label("+   " + item.Title, palette.TextSecondaryHex, 12),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 8),
            };
            AutomationProperties.SetName(button, "Preview " + item.Title);
            button.Click += (_, _) =>
            {
                var exists = snapshot.Tabs.Any(t => t.RelativePath == item.SuggestedPath);
                var apply = ActionButton(exists ? "Open existing document" : "Create document", true);
                var popup = new Flyout
                {
                    Placement = PlacementMode.Right,
                    Content = new StackPanel
                    {
                        Width = Math.Min(480, Bounds.Width * 0.52), Spacing = 10,
                        Children =
                        {
                            Label(item.SuggestedPath, bold: true),
                            new ScrollViewer { MaxHeight = Bounds.Height * .55, Content = Code(item.Source, false) },
                            apply,
                        },
                    },
                };
                apply.Click += async (_, _) =>
                {
                    popup.Hide();
                    if (exists || snapshot.Tabs.Any(t => t.RelativePath == item.SuggestedPath))
                        await Send(new UiIntent.SelectDocument(item.SuggestedPath));
                    else await Send(new UiIntent.InstantiateTemplate(item.TemplateId));
                };
                popup.ShowAt(button);
            };
            Templates.Children.Add(button);
        }
    }

    private void RenderInspector()
    {
        var plan = snapshot.Plan;
        PlanTitle.Text = plan.Title.Length > 0 ? plan.Title : "Document setup";
        PlanMeta.Text = plan.Stages.IsEmpty ? "Choose a valid document to inspect." :
            $"{plan.Stages.Length} stages    /    {plan.Stages.Sum(s => s.Checks)} assertions";
        RenderInputs();
        Outline.Children.Clear();
        if (!plan.Stages.IsEmpty) Outline.Children.Add(Caption("JUMP TO SOURCE"));
        foreach (var stage in plan.Stages)
        {
            var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("46,*,Auto") };
            panel.Children.Add(Label(stage.Kind, palette.ActionHex, 11, true));
            var title = Label(stage.Id, size: 12, bold: true);
            Grid.SetColumn(title, 1);
            panel.Children.Add(title);
            var line = Label("L" + stage.Line, palette.TextSecondaryHex, 11);
            Grid.SetColumn(line, 2);
            panel.Children.Add(line);
            var link = new Button
            {
                Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8), Background = BrushOf(palette.CanvasHex),
            };
            AutomationProperties.SetName(link, $"Go to {stage.Id}, line {stage.Line}");
            link.Click += (_, _) => Jump(stage.Line);
            Outline.Children.Add(link);
        }
        Actions.Children.Clear();
        if (snapshot.HasProposal)
        {
            var review = ActionButton("Compare incoming edit");
            review.Click += (_, _) => SelectPage("Compare");
            Actions.Children.Add(review);
        }
        if (plan.IsTrace)
        {
            Actions.Children.Add(Caption("LOCAL APPROVAL"));
            if (plan.BundleDigest.Length == 0)
                Actions.Children.Add(Label("Save a valid sonde/sonde.md and resolve pending edits to review the bundle.", palette.WarningHex));
            else
            {
                Actions.Children.Add(Label(plan.Approved ? "Approved for verification" : "Approval required",
                    plan.Approved ? palette.SuccessHex : palette.WarningHex, bold: true));
                Actions.Children.Add(Label(plan.BundleDigest[..19] + "…", palette.TextSecondaryHex, 12));
                var review = ActionButton(plan.Approved ? "View approval" : "Review bundle");
                review.Click += (_, _) => ReviewDigest(review, plan);
                Actions.Children.Add(review);
            }
        }
        else if (plan.LinkedTrace.Length > 0)
        {
            Actions.Children.Add(Caption("LINKED INVESTIGATION"));
            var id = sourceChanged ? "" : Latest?.LinkedId ?? "";
            var open = ActionButton(id.Length > 0 ? "Trace request " + id + "   →" : "Open Sonde trace   →");
            open.Click += async (_, _) =>
            {
                if (id.Length > 0)
                {
                    if (!fields.TryGetValue(plan.LinkedTrace, out var target))
                        fields[plan.LinkedTrace] = target = new Dictionary<string, string>(StringComparer.Ordinal);
                    target["request_id"] = id;
                    recentInputs.Remove(plan.LinkedTrace);
                }
                await Send(new UiIntent.SelectDocument(plan.LinkedTrace));
            };
            Actions.Children.Add(open);
            Actions.Children.Add(Label("Opens the trace without approving or running it.", palette.TextSecondaryHex, 12));
        }
    }

    private void RenderInputs()
    {
        var key = snapshot.ActiveTabPath + "|" + string.Join('|', snapshot.Plan.Inputs.Select(i => i.Name));
        if (key == inputsKey) return;
        inputsKey = key;
        Inputs.Children.Clear();
        if (snapshot.Plan.Inputs.IsEmpty) return;
        Inputs.Children.Add(Caption("RUN INPUTS"));
        var values = Values;
        foreach (var field in snapshot.Plan.Inputs)
        {
            Inputs.Children.Add(Label(field.Name, palette.TextSecondaryHex, 12, true));
            var input = new TextBox
            {
                Text = values.GetValueOrDefault(field.Name, ""), PlaceholderText = "Enter value",
                PasswordChar = field.Secret ? '●' : default, FontSize = 13,
            };
            AutomationProperties.SetName(input, field.Name);
            input.PropertyChanged += (_, change) =>
            {
                if (change.Property != TextBox.TextProperty) return;
                values[field.Name] = input.Text ?? "";
                recentInputs.Remove(snapshot.ActiveTabPath);
                sourceChanged = true;
                RenderInspector();
                RenderEvidence();
            };
            Inputs.Children.Add(input);
        }
    }

    private void ReviewDigest(Button anchor, DocumentPlan plan)
    {
        var panel = new StackPanel { Width = 320, Spacing = 12 };
        panel.Children.Add(Label("sonde/sonde.md", size: 16, bold: true));
        panel.Children.Add(Label("This approval covers the saved local bundle. Verification is a separate action."));
        panel.Children.Add(Code(plan.BundleDigest));
        var flyout = new Flyout { Content = panel };
        if (!plan.Approved)
        {
            var confirm = ActionButton("Approve this digest", true);
            confirm.Click += async (_, _) =>
            {
                flyout.Hide();
                await Send(new UiIntent.ConfirmApproval(plan.BundleDigest));
            };
            panel.Children.Add(confirm);
        }
        flyout.ShowAt(anchor);
    }
}
