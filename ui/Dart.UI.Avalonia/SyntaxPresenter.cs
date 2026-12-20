using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Dart.UI.Contracts;

namespace Dart.UI.Avalonia;

/// <summary>Keep native TextBox editing, scrolling, selection, automation and input methods.</summary>
public sealed class SourceEditor : TextBox
{
    private SyntaxPresenter? presenter;
    private TextBlock? gutter;
    private int displayedLineCount;

    protected override Type StyleKeyOverride => typeof(TextBox);

    internal HighlightSource Highlighter { get; private set; } = static (_, _, _) => [];
    internal CanonFlowPalette Palette { get; private set; } = CanonFlowPalette.Dark;

    internal void Configure(HighlightSource highlighter, CanonFlowPalette palette)
    {
        if (Palette == palette && Highlighter == highlighter)
        {
            return;
        }

        Palette = palette;
        Highlighter = highlighter;
        Background = A2UiVisualBuilder.BrushOf(palette.CanvasHex);
        Foreground = A2UiVisualBuilder.BrushOf(palette.TextHex);
        UpdateOutline();
        CaretBrush = A2UiVisualBuilder.BrushOf(palette.TextHex);
        SelectionBrush = A2UiVisualBuilder.BrushOf(palette.InfoSurfaceHex);
        UpdateGutter();
        presenter?.RefreshColors();
    }

    private void UpdateOutline() =>
        BorderBrush = A2UiVisualBuilder.BrushOf(IsKeyboardFocusWithin ? Palette.FocusHex : Palette.OutlineHex);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        presenter = e.NameScope.Find<SyntaxPresenter>("PART_TextPresenter");
        gutter = e.NameScope.Find<TextBlock>("LineNumbers");
        displayedLineCount = 0;
        UpdateGutter();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsKeyboardFocusWithinProperty)
        {
            UpdateOutline();
        }

        if (change.Property == TextProperty)
        {
            UpdateGutter();
        }
    }

    private void UpdateGutter()
    {
        if (gutter is null)
        {
            return;
        }

        gutter.Foreground = A2UiVisualBuilder.BrushOf(Palette.TextSecondaryHex);
        var count = 0;
        foreach (var _ in (Text ?? string.Empty).AsSpan().EnumerateLines())
        {
            count++;
        }

        if (count != displayedLineCount)
        {
            displayedLineCount = count;
            gutter.Text = string.Join("\n", Enumerable.Range(1, count)
                .Select(i => i.ToString(CultureInfo.InvariantCulture)));
        }
    }
}

/// <summary>Color the native glyph runs. No overlay, duplicate editor or source rewriting.</summary>
public sealed class SyntaxPresenter : TextPresenter
{
    private string styledSource = string.Empty;
    private ImmutableArray<SyntaxRun> styledRuns = [];

    internal void RefreshColors()
    {
        styledSource = string.Empty;
        InvalidateTextLayout();
        InvalidateVisual();
    }

    protected override TextLayout CreateTextLayout()
    {
        if (TemplatedParent is not SourceEditor editor || string.IsNullOrEmpty(Text)
            || !string.IsNullOrEmpty(PreeditText) || PasswordChar != default)
        {
            return base.CreateTextLayout();
        }

        var source = Text;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        // Moving the caret or changing the selection can rebuild the layout without an edit.
        if (!string.Equals(source, styledSource, StringComparison.Ordinal))
        {
            styledRuns = editor.Highlighter(source, editor.Palette, false);
            styledSource = source;
        }
        var properties = new Dictionary<string, TextRunProperties>(StringComparer.Ordinal);
        var styles = new List<ValueSpan<TextRunProperties>>(styledRuns.Length);
        foreach (var run in styledRuns)
        {
            if (!properties.TryGetValue(run.Color, out var style))
            {
                style = new GenericTextRunProperties(typeface, FontSize,
                    foregroundBrush: A2UiVisualBuilder.BrushOf(run.Color), fontFeatures: FontFeatures);
                properties.Add(run.Color, style);
            }

            styles.Add(new ValueSpan<TextRunProperties>(run.Start, run.Length, style));
        }

        return new TextLayout(source, typeface, FontSize, Foreground, TextAlignment, TextWrapping,
            flowDirection: FlowDirection, lineHeight: LineHeight, letterSpacing: LetterSpacing,
            fontFeatures: FontFeatures, textStyleOverrides: styles);
    }

    internal static TextBlock CodeText(string text, CanonFlowPalette palette, HighlightSource highlight, bool snippet = true)
    {
        var block = new SelectableTextBlock
        {
            FontFamily = new FontFamily("IBM Plex Mono, DejaVu Sans Mono, Consolas, Menlo, monospace"),
            FontSize = 13,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            Foreground = A2UiVisualBuilder.BrushOf(palette.TextHex),
        };

        var inlines = new InlineCollection();
        var cursor = 0;
        foreach (var run in highlight(text, palette, snippet))
        {
            if (cursor < run.Start)
            {
                inlines.Add(new Run(text[cursor..run.Start]));
            }

            inlines.Add(new Run(text.Substring(run.Start, run.Length))
            {
                Foreground = A2UiVisualBuilder.BrushOf(run.Color),
            });
            cursor = run.Start + run.Length;
        }

        if (cursor < text.Length)
        {
            inlines.Add(new Run(text[cursor..]));
        }

        block.Inlines = inlines;
        return block;
    }
}
