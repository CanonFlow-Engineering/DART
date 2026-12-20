using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Dart.UI.Contracts;

namespace Dart.UI.Avalonia;

/// <summary>
/// Renders immutable A2UI v1.0 surface projections into accessible Avalonia 12 visual controls
/// styled exclusively via CanonFlow DESIGN.md semantic tokens.
/// </summary>
public static class A2UiVisualBuilder
{
    public static Control BuildSurfaceControl(
        A2UiSurfaceView surface,
        CanonFlowPalette palette,
        Action<string> onActionTriggered) =>
        BuildSurfaceControl(surface, palette, onActionTriggered, static (_, _, _) => []);

    public static Control BuildSurfaceControl(
        A2UiSurfaceView surface,
        CanonFlowPalette palette,
        Action<string> onActionTriggered,
        HighlightSource highlight)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(onActionTriggered);
        ArgumentNullException.ThrowIfNull(highlight);

        var byId = new Dictionary<string, A2UiComponentNode>(StringComparer.Ordinal);
        foreach (var node in surface.Nodes)
        {
            var nodeId = ExtractId(node);
            byId[nodeId] = node;
        }

        if (!byId.TryGetValue(surface.RootId, out var rootNode))
        {
            return new TextBlock
            {
                Text = "A2UI root component unavailable.",
                Foreground = BrushOf(palette.DangerHex),
            };
        }

        return RenderNode(rootNode, byId, palette, onActionTriggered, highlight, new HashSet<string>(StringComparer.Ordinal));
    }

    private static string ExtractId(A2UiComponentNode node) =>
        node switch
        {
            A2UiComponentNode.Card c => c.Id,
            A2UiComponentNode.Column c => c.Id,
            A2UiComponentNode.Row r => r.Id,
            A2UiComponentNode.Text t => t.Id,
            A2UiComponentNode.StatusPill p => p.Id,
            A2UiComponentNode.CodeBlock cb => cb.Id,
            A2UiComponentNode.PrimaryButton b => b.Id,
            _ => string.Empty,
        };

    private static Control RenderNode(
        A2UiComponentNode node,
        IReadOnlyDictionary<string, A2UiComponentNode> byId,
        CanonFlowPalette palette,
        Action<string> onActionTriggered,
        HighlightSource highlight,
        ISet<string> visited)
    {
        var currentId = ExtractId(node);
        if (!visited.Add(currentId))
        {
            return new TextBlock
            {
                Text = $"Cycle blocked at '{currentId}'.",
                Foreground = BrushOf(palette.DangerHex),
            };
        }

        switch (node)
        {
            case A2UiComponentNode.Card card:
                var childControl = byId.TryGetValue(card.ChildId, out var childNode)
                    ? RenderNode(childNode, byId, palette, onActionTriggered, highlight, visited)
                    : new TextBlock { Text = string.Empty };

                return new Border
                {
                    Background = BrushOf(palette.SurfaceHex),
                    BorderBrush = BrushOf(palette.BorderHex),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(16),
                    Child = childControl,
                };

            case A2UiComponentNode.Column col:
                var vStack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 12,
                };
                foreach (var childId in col.ChildrenIds)
                {
                    if (byId.TryGetValue(childId, out var item))
                    {
                        vStack.Children.Add(RenderNode(item, byId, palette, onActionTriggered, highlight, visited));
                    }
                }

                return vStack;

            case A2UiComponentNode.Row row:
                var hStack = new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    ItemSpacing = 8,
                    LineSpacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                foreach (var childId in row.ChildrenIds)
                {
                    if (byId.TryGetValue(childId, out var item))
                    {
                        hStack.Children.Add(RenderNode(item, byId, palette, onActionTriggered, highlight, visited));
                    }
                }

                return hStack;

            case A2UiComponentNode.Text { Id: "stepLine" or "captureLine" or "diffPreview" } codeText:
                return SyntaxPresenter.CodeText(codeText.ResolvedValue, palette, highlight);

            case A2UiComponentNode.Text txt:
                return new TextBlock
                {
                    Text = txt.ResolvedValue,
                    Foreground = BrushOf(palette.TextHex),
                    FontSize = 14,
                    LineHeight = 23.1,
                    TextWrapping = TextWrapping.Wrap,
                };

            case A2UiComponentNode.StatusPill pill:
                var isDanger = pill.ResolvedBadge.Contains("FAIL", StringComparison.OrdinalIgnoreCase);
                var isWarn = pill.ResolvedBadge.Contains("UNSEALED", StringComparison.OrdinalIgnoreCase)
                    || pill.ResolvedBadge.Contains("PROPOSAL", StringComparison.OrdinalIgnoreCase)
                    || pill.ResolvedBadge.Contains("INCONCLUSIVE", StringComparison.OrdinalIgnoreCase);

                var pillFg = isDanger
                    ? palette.DangerHex
                    : isWarn
                        ? palette.WarningHex
                        : palette.SuccessHex;

                var pillBg = isDanger
                    ? palette.DangerSurfaceHex
                    : isWarn
                        ? palette.WarningSurfaceHex
                        : palette.SuccessSurfaceHex;

                return new Border
                {
                    Background = BrushOf(pillBg),
                    BorderBrush = BrushOf(pillFg),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(10, 4),
                    Child = new TextBlock
                    {
                        Text = pill.ResolvedBadge,
                        Foreground = BrushOf(pillFg),
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                    },
                };

            case A2UiComponentNode.CodeBlock code:
                return new Border
                {
                    Background = BrushOf(palette.CanvasHex),
                    BorderBrush = BrushOf(palette.BorderHex),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 8),
                    Child = SyntaxPresenter.CodeText(code.ResolvedCode, palette, highlight),
                };

            case A2UiComponentNode.PrimaryButton btn:
                var button = new Button
                {
                    Content = btn.ResolvedLabel,
                    MinHeight = Math.Max(48, btn.MinTargetPx),
                    MinWidth = 48,
                    Padding = new Thickness(16, 10),
                    Background = BrushOf(palette.ActionHex),
                    Foreground = BrushOf(palette.ActionTextHex),
                    BorderBrush = BrushOf(palette.FocusHex),
                    BorderThickness = new Thickness(2),
                    FontWeight = FontWeight.SemiBold,
                    Focusable = true,
                };
                AutomationProperties.SetName(button, btn.AccessibleLabel);
                button.Click += (_, _) => onActionTriggered(btn.ActionId);
                return button;

            default:
                return new TextBlock
                {
                    Text = string.Empty,
                    Foreground = BrushOf(palette.TextHex),
                };
        }
    }

    public static SolidColorBrush BrushOf(string hexColor) =>
        new(Color.Parse(hexColor));
}
