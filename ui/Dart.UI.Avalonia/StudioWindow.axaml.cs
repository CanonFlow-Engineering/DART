using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Dart.UI.Contracts;
using static Dart.UI.Avalonia.A2UiVisualBuilder;

namespace Dart.UI.Avalonia;

public sealed partial class StudioWindow : Window
{
    private readonly IDartStudioBridge bridge;
    private readonly IDisposable subscription;
    private readonly Dictionary<string, Dictionary<string, string>> fields = new(StringComparer.Ordinal);
    private readonly List<RunEvidence> history = [];
    private readonly Dictionary<string, string> recentInputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> carets = new(StringComparer.Ordinal);
    private StudioViewSnapshot snapshot;
    private CanonFlowPalette palette = CanonFlowPalette.Dark;
    private string currentPage = "Timeline";
    private bool switching;
    private bool awaitingSnippetRelease;
    private bool running;
    private bool sourceChanged;
    private bool initial = true;
    private int editing;
    private string message = string.Empty;
    private string inputsKey = string.Empty;
    private string filesKey = string.Empty;

    public StudioWindow() : this(NoOpStudioBridge.Instance) { }

    public StudioWindow(IDartStudioBridge studioBridge)
    {
        ArgumentNullException.ThrowIfNull(studioBridge);
        bridge = studioBridge;
        snapshot = bridge.CurrentSnapshot;
        InitializeComponent();
        WireControls();
        ApplySnapshot(snapshot);
        subscription = bridge.SubscribeSnapshots(next => Dispatcher.UIThread.Post(() => ApplySnapshot(next)));
    }

    protected override void OnClosed(EventArgs e)
    {
        subscription.Dispose();
        base.OnClosed(e);
    }


    private void WireControls()
    {
        Panes.ColumnDefinitions[2].MinWidth = 370;
        Center.RowDefinitions[2].MinHeight = 112;
        Center.RowDefinitions[5].MinHeight = 90;
        SaveButton.Click += async (_, _) => await Send(new UiIntent.SaveActiveDocument());
        RunActionButton.Click += async (_, _) => await RunCurrent();
        ThemeToggleButton.Click += async (_, _) => await Send(new UiIntent.ToggleTheme());
        ExplorerToggle.Click += (_, _) => TogglePane(0);
        InspectorToggle.Click += (_, _) => TogglePane(4);
        FilesFilter.TextChanged += (_, _) => RenderFiles();
        FilesFilter.KeyDown += async (_, key) =>
        {
            if (key.Key == Key.Enter && MatchingFiles().FirstOrDefault() is { } first)
            {
                key.Handled = true;
                await Send(new UiIntent.SelectDocument(first.RelativePath));
                MarkdownEditorBox.Focus();
            }
        };
        FindNext.Click += (_, _) => FindMatch();
        Query.KeyDown += (_, key) =>
        {
            if (key.Key == Key.Enter)
            {
                key.Handled = true;
                FindMatch();
            }
        };
        ReplaceToggle.Click += (_, _) => ShowReplace();
        CloseFind.Click += (_, _) => SetFind(false);
        MarkdownEditorBox.PropertyChanged += async (_, change) =>
        {
            if (change.Property == TextBox.CaretIndexProperty) UpdatePosition();
            if (change.Property != TextBox.TextProperty || switching || initial || snapshot.ActiveTabPath.Length == 0) return;
            var text = MarkdownEditorBox.Text ?? string.Empty;
            if (snapshot.ActiveEditorText == text && editing == 0) return;
            editing++;
            try { await Send(new UiIntent.EditActiveDocument(text, snapshot.ActiveTabPath)); }
            finally { editing--; }
        };
        PropertyChanged += async (_, change) =>
        {
            if (change.Property == WindowStateProperty)
                await bridge.NotifyWindowMinimizedAsync(WindowState == WindowState.Minimized);
        };
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
        // Opening on key-down hands the matching Space release to the first button.
        // Wait until the editor has consumed both halves of the shortcut.
        AddHandler(KeyUpEvent, (_, key) =>
        {
            if (key.Key != Key.Space || !awaitingSnippetRelease) return;
            awaitingSnippetRelease = false;
            key.Handled = true;
            ShowCompletions();
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => awaitingSnippetRelease = false;
        SizeChanged += (_, change) =>
        {
            if (change.NewSize.Width < 1000 && Explorer.IsVisible && Inspector.IsVisible) TogglePane(0);
        };
    }

    private async void Shortcut(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && FindBar.IsVisible)
        {
            SetFind(false);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta)) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.S: if (SaveButton.IsEnabled) await Send(new UiIntent.SaveActiveDocument()); break;
            case Key.Enter: if (RunActionButton.IsEnabled) await RunCurrent(); break;
            case Key.B: TogglePane(0); break;
            case Key.I: TogglePane(4); break;
            case Key.J: ToggleResults(); break;
            case Key.P:
                if (!Explorer.IsVisible) TogglePane(0);
                FilesFilter.Focus();
                FilesFilter.SelectAll();
                break;
            case Key.F: SetFind(true); break;
            case Key.Space: awaitingSnippetRelease = MarkdownEditorBox.IsKeyboardFocusWithin; break;
            default: e.Handled = false; break;
        }
    }

    private void TogglePane(int index)
    {
        var left = index == 0;
        var pane = left ? Explorer : Inspector;
        var show = !pane.IsVisible;
        var other = left ? Inspector : Explorer;
        if (show && Bounds.Width < 1000 && other.IsVisible) TogglePane(left ? 4 : 0);
        pane.IsVisible = show;
        (left ? LeftSplit : RightSplit).IsVisible = show;
        Panes.ColumnDefinitions[index].Width = new GridLength(show ? (left ? 224 : 288) : 0);
        Panes.ColumnDefinitions[left ? 1 : 3].Width = new GridLength(show ? 4 : 0);
    }

    private void ToggleResults()
    {
        var row = Center.RowDefinitions[5];
        var show = row.ActualHeight < 60;
        row.MinHeight = show ? 90 : 42;
        row.Height = new GridLength(show ? 224 : 42);
    }

    private async Task Send(UiIntent intent)
    {
        try
        {
            message = string.Empty;
            await bridge.DispatchIntentAsync(intent);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            Notice(ex.Message);
        }
    }

    private void Notice(string text)
    {
        message = text;
        DiagnosticsText.Text = text;
        DiagnosticsText.Foreground = BrushOf(palette.WarningHex);
    }

    private void UpdatePosition()
    {
        var value = (MarkdownEditorBox.Text ?? string.Empty).AsSpan();
        var before = value[..Math.Min(MarkdownEditorBox.CaretIndex, value.Length)];
        CursorStatus.Text = $"Ln {before.Count('\n') + 1}, Col {before.Length - before.LastIndexOf('\n')}";
    }

    private void Jump(int number)
    {
        var text = MarkdownEditorBox.Text ?? string.Empty;
        var offset = 0;
        for (var line = 1; line < number; line++)
        {
            var next = text.IndexOf('\n', offset);
            if (next < 0) return;
            offset = next + 1;
        }
        var end = text.IndexOf('\n', offset);
        MarkdownEditorBox.Focus();
        MarkdownEditorBox.CaretIndex = offset;
        MarkdownEditorBox.SelectionStart = offset;
        MarkdownEditorBox.SelectionEnd = end < 0 ? text.Length : end;
    }

    private void ShowCompletions()
    {
        if (MarkdownEditorBox.IsReadOnly || !MarkdownEditorBox.IsKeyboardFocusWithin) return;
        var path = snapshot.ActiveTabPath;
        var source = MarkdownEditorBox.Text;
        var start = MarkdownEditorBox.SelectionStart;
        var end = MarkdownEditorBox.SelectionEnd;
        var items = new StackPanel { Spacing = 4, Width = 265 };
        var flyout = new Flyout { Content = new ScrollViewer { MaxHeight = 270, Content = items } };
        var snippets = snapshot.Plan.IsTrace
            ? new[] { "[Captures]", "[Asserts]", "rows == 1", "SELECT ", "WHERE " }
            : new[] { "[Options]", "[Captures]", "[Asserts]", "status == 200", "Content-Type: application/json" };
        foreach (var text in snapshot.Plan.Inputs.Select(field => "{{" + field.Name + "}}").Concat(snippets))
        {
            var item = new Button { Content = Code(text), HorizontalAlignment = HorizontalAlignment.Stretch };
            item.Click += (_, _) =>
            {
                flyout.Hide();
                if (path != snapshot.ActiveTabPath || source != MarkdownEditorBox.Text) return;
                MarkdownEditorBox.Focus();
                MarkdownEditorBox.SelectionStart = start;
                MarkdownEditorBox.SelectionEnd = end;
                MarkdownEditorBox.SelectedText = text;
            };
            items.Children.Add(item);
        }
        flyout.ShowAt(MarkdownEditorBox);
    }

    private void SetFind(bool open)
    {
        FindBar.IsVisible = open;
        if (open) { Query.Focus(); Query.SelectAll(); }
        else MarkdownEditorBox.Focus();
    }

    private void FindMatch()
    {
        if (string.IsNullOrEmpty(Query.Text)) return;
        var text = MarkdownEditorBox.Text ?? string.Empty;
        var match = text.IndexOf(Query.Text, MarkdownEditorBox.SelectionEnd, StringComparison.OrdinalIgnoreCase);
        if (match < 0) match = text.IndexOf(Query.Text, StringComparison.OrdinalIgnoreCase);
        if (match < 0) { Notice("No match in this document."); return; }
        MarkdownEditorBox.CaretIndex = match;
        MarkdownEditorBox.SelectionStart = match;
        MarkdownEditorBox.SelectionEnd = match + Query.Text.Length;
    }

    private void ShowReplace()
    {
        var box = new TextBox { PlaceholderText = "Replace selection with", Width = 248 };
        var apply = ActionButton("Replace selection");
        var popup = new Flyout { Content = new StackPanel { Spacing = 8, Children = { box, apply } } };
        apply.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(Query.Text) &&
                string.Equals(MarkdownEditorBox.SelectedText, Query.Text, StringComparison.OrdinalIgnoreCase))
                MarkdownEditorBox.SelectedText = box.Text ?? string.Empty;
            else Notice("Choose Next to select a match first.");
            popup.Hide();
        };
        popup.ShowAt(ReplaceToggle);
    }

    private async Task RunCurrent()
    {
        if (running || !RunActionButton.IsEnabled) return;
        var source = MarkdownEditorBox.Text ?? string.Empty;
        var path = snapshot.ActiveTabPath;
        var inputs = snapshot.Plan.Inputs.ToImmutableDictionary(field => field.Name,
            field => Values.GetValueOrDefault(field.Name, ""), StringComparer.Ordinal);
        running = true;
        RunActionButton.IsEnabled = false;
        RunActionButton.Content = "Running…";
        message = string.Empty;
        try
        {
            var evidence = await bridge.RunAsync(new RunRequest(path, source, inputs));
            history.Insert(0, evidence);
            if (history.Count > 12) history.RemoveAt(history.Count - 1);
            recentInputs[path] = source;
            sourceChanged = inputs.Any(p => Values.GetValueOrDefault(p.Key) != p.Value);
            if (sourceChanged) recentInputs.Remove(path);
            currentPage = "Timeline";
            if (Center.RowDefinitions[5].ActualHeight < 60) ToggleResults();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            message = ex.Message;
            if (!Inspector.IsVisible) TogglePane(4);
        }
        finally
        {
            running = false;
            ApplySnapshot(bridge.CurrentSnapshot);
        }
    }

    public void ApplySnapshot(StudioViewSnapshot next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Revision < snapshot.Revision) return;
        var changed = initial || snapshot.ActiveTabPath != next.ActiveTabPath;
        if (changed && !initial) carets[snapshot.ActiveTabPath] = MarkdownEditorBox.CaretIndex;
        var themeChanged = initial || snapshot.UseDarkTheme != next.UseDarkTheme;
        if (changed) { message = ""; currentPage = "Timeline"; }
        if (next.HasProposal && (changed || snapshot.Proposal != next.Proposal)) currentPage = "Compare";
        snapshot = next;
        palette = CanonFlowPalette.ForDarkTheme(next.UseDarkTheme);
        if (themeChanged) ApplyTheme();
        var active = next.Tabs.FirstOrDefault(t => t.RelativePath == next.ActiveTabPath);
        sourceChanged = !recentInputs.TryGetValue(next.ActiveTabPath, out var previous) || previous != next.ActiveEditorText;
        if (!sourceChanged && next.Plan.IsTrace) sourceChanged = Latest?.Digest != next.Plan.BundleDigest;
        var canEdit = active != null;
        SaveButton.IsEnabled = canEdit && !next.HasProposal;
        RunActionButton.IsEnabled = !running && canEdit && next.Diagnostics.IsEmpty && !next.HasProposal &&
            (!next.Plan.IsTrace || (next.Plan.BundleDigest != "" && next.Plan.Approved));
        RunActionButton.Content = running ? "Running…" : next.Plan.IsTrace ? "▶   Verify trace" : "▶   Run request";
        MarkdownEditorBox.IsReadOnly = !canEdit;
        MarkdownEditorBox.Configure(bridge.Highlighter, palette);
        if ((editing == 0 || changed) && MarkdownEditorBox.Text != next.ActiveEditorText)
        {
            switching = true;
            try
            {
                MarkdownEditorBox.Text = next.ActiveEditorText;
                if (changed) MarkdownEditorBox.CaretIndex = Math.Min(carets.GetValueOrDefault(next.ActiveTabPath), next.ActiveEditorText.Length);
            }
            finally { switching = false; }
        }
        UpdatePosition();
        var name = next.WorkspacePath.TrimEnd('/', '\\').Split('/', '\\').Last();
        WorkspaceName.Text = name;
        Title = "DART Studio  ·  " + name;
        Mode.Text = "●  Local workspace";
        Mode.Foreground = BrushOf(palette.SuccessHex);
        Status.Text = active == null ? "Choose a template to begin" :
            $"{active.RelativePath}    ·    {SyncLabel(active)}    ·    {active.DigestShort}";
        DiagnosticsText.Text = !next.Diagnostics.IsEmpty ? next.Diagnostics[0] :
            active == null ? "No document open" : next.HasProposal ? "An incoming change needs your decision." :
            next.Plan.IsTrace ? "Sonde v3   /   Syntax checked" : "DART v1   /   Syntax checked";
        DiagnosticsText.Foreground = BrushOf(!next.Diagnostics.IsEmpty ? palette.DangerHex : palette.TextSecondaryHex);
        if (message.Length > 0) Notice(message);
        RenderFiles();
        RenderInspector();
        RenderEvidence();
        initial = false;
    }

    private void ApplyTheme()
    {
        RequestedThemeVariant = snapshot.UseDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        Background = BrushOf(palette.CanvasHex);
        Foreground = BrushOf(palette.TextHex);
        Resources["PanelFill"] = BrushOf(palette.SurfaceHex);
        Resources["Rule"] = BrushOf(palette.BorderHex);
        Resources["MutedInk"] = BrushOf(palette.TextSecondaryHex);
        Resources["AccentInk"] = BrushOf(palette.ActionHex);
        ThemeToggleButton.Content = snapshot.UseDarkTheme ? "Light" : "Dark";
        RunActionButton.Background = BrushOf(palette.ActionHex);
        RunActionButton.Foreground = BrushOf(palette.ActionTextHex);
        filesKey = inputsKey = string.Empty;
        RenderTemplates();
    }
}
