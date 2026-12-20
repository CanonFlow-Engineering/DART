using System;
using System.Collections.Immutable;
using System.IO;
using Avalonia.Automation;
using Avalonia.Controls;
using Dart.UI.Avalonia;
using Dart.UI.Contracts;
using Xunit;

namespace Dart.UI.Tests;

public sealed class UiContractsAndA2UiTests
{
    [Fact]
    public void CanonFlowPalette_Light_And_Dark_Match_Design_Tokens()
    {
        var light = CanonFlowPalette.ForDarkTheme(false);
        var dark = CanonFlowPalette.ForDarkTheme(true);

        Assert.Equal("light", light.ThemeName);
        Assert.Equal("#1D4ED8", light.ActionHex);
        Assert.Equal("#FFFFFF", light.SurfaceHex);
        Assert.Equal("#0F172A", light.TextHex);

        Assert.Equal("dark", dark.ThemeName);
        Assert.Equal("#7DD3FC", dark.ActionHex);
        Assert.Equal("#1E293B", dark.SurfaceHex);
        Assert.Equal("#F1F5F9", dark.TextHex);
    }

    [Fact]
    public void SyntaxPaletteMapper_Classifies_Frontmatter_And_Headings()
    {
        var p = CanonFlowPalette.Dark;
        var fm = SyntaxPaletteMapper.ClassifyLine(1, "---", p);
        var h1 = SyntaxPaletteMapper.ClassifyLine(7, "# Reserve Stock", p);

        Assert.Equal(EditorTokenCategory.Frontmatter, fm.Category);
        Assert.Equal(p.InfoHex, fm.AccentHex);
        Assert.Equal(EditorTokenCategory.Heading, h1.Category);
        Assert.Equal(p.ActionHex, h1.AccentHex);
    }

    [Fact]
    public void SyntaxPaletteMapper_Classifies_Http_Sql_Sections_And_Templates()
    {
        var p = CanonFlowPalette.Light;
        var fence = SyntaxPaletteMapper.ClassifyLine(10, "```http step=reserve", p);
        var verb = SyntaxPaletteMapper.ClassifyLine(11, "POST {{api_base}}/reservations", p);
        var sec = SyntaxPaletteMapper.ClassifyLine(15, "[Captures]", p);
        var sql = SyntaxPaletteMapper.ClassifyLine(20, "SELECT AMOUNT FROM RESERVATIONS", p);
        var assertion = SyntaxPaletteMapper.ClassifyLine(22, "jsonpath \"$.id\" exists", p);
        var tpl = SyntaxPaletteMapper.ClassifyLine(25, "Idempotency-Key: {{request_id}}", p);

        Assert.Equal(EditorTokenCategory.FenceHeader, fence.Category);
        Assert.Equal(EditorTokenCategory.HttpVerbLine, verb.Category);
        Assert.Equal(EditorTokenCategory.SectionHeader, sec.Category);
        Assert.Equal(EditorTokenCategory.SqlKeywordLine, sql.Category);
        Assert.Equal(EditorTokenCategory.AssertionLine, assertion.Category);
        Assert.Equal(EditorTokenCategory.TemplateVariableLine, tpl.Category);
    }

    [Fact]
    public void A2UiJsonDecoder_Decodes_Sonde_Cockpit_Stream()
    {
        var json = ReadRepoFile("a2ui/dart-sonde-cockpit.a2ui.json");
        var outcome = A2UiJsonDecoder.Decode(json);

        var valid = Assert.IsType<A2UiDecodeOutcome.Valid>(outcome);
        Assert.Equal("dart-sonde-cockpit", valid.Surface.SurfaceId);
        Assert.Equal(A2UiJsonDecoder.ExpectedCatalogId, valid.Surface.CatalogId);
        Assert.Equal("root", valid.Surface.RootId);
        Assert.Equal(9, valid.Surface.Nodes.Length);
    }

    [Fact]
    public void A2UiJsonDecoder_Decodes_Agent_Merge_Proposal_Stream()
    {
        var json = ReadRepoFile("a2ui/dart-agent-merge.a2ui.json");
        var outcome = A2UiJsonDecoder.Decode(json);

        var valid = Assert.IsType<A2UiDecodeOutcome.Valid>(outcome);
        Assert.Equal("dart-agent-merge", valid.Surface.SurfaceId);
        Assert.Contains(
            valid.Surface.Nodes,
            n => n is A2UiComponentNode.PrimaryButton btn
                && btn.ResolvedLabel == "Accept 3-Way Merge"
                && btn.MinTargetPx >= 48);
    }

    [Fact]
    public void ButtonIdentityIsIndependentOfPositionAndRestrictedToItsSurface()
    {
        var json = ReadRepoFile("a2ui/dart-sonde-cockpit.a2ui.json");
        var transaction = json.Replace("dart-sonde-cockpit", "dart-tx-receipt", StringComparison.Ordinal)
            .Replace("seal_sonde_bundle", "verify_linked_sonde", StringComparison.Ordinal);
        var surface = Assert.IsType<A2UiDecodeOutcome.Valid>(A2UiJsonDecoder.Decode(transaction)).Surface;
        Assert.Contains(surface.Nodes, n => n is A2UiComponentNode.PrimaryButton { ActionId: "verify_linked_sonde" });
        foreach (var invalid in new[] { "", "primaryCta", "seal_sonde_bundle" })
        {
            Assert.IsType<A2UiDecodeOutcome.Invalid>(A2UiJsonDecoder.Decode(
                transaction.Replace("verify_linked_sonde", invalid, StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void A2UiJsonDecoder_Rejects_Empty_Input()
    {
        var outcome = A2UiJsonDecoder.Decode("   ");
        Assert.IsType<A2UiDecodeOutcome.Invalid>(outcome);
    }

    [Fact]
    public void A2UiJsonDecoder_Rejects_Unadmitted_Catalog()
    {
        const string badCatalogJson = """
            [
              { "version": "1.0", "createSurface": { "surfaceId": "s1", "catalogId": "urn:unknown:1", "rootId": "root" } },
              { "version": "1.0", "updateComponents": { "surfaceId": "s1", "components": [ { "id": "root", "component": "Text", "text": "hi" } ] } }
            ]
            """;

        var outcome = A2UiJsonDecoder.Decode(badCatalogJson);
        var invalid = Assert.IsType<A2UiDecodeOutcome.Invalid>(outcome);
        Assert.Contains("Unsupported A2UI catalogId", invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A2UiJsonDecoder_Enforces_Single_Primary_Button_Budget()
    {
        const string twoButtonsJson = """
            [
              { "version": "1.0", "createSurface": { "surfaceId": "s1", "catalogId": "urn:canonflow:a2ui:dart-sonde:1", "rootId": "root" } },
              {
                "version": "1.0",
                "updateComponents": {
                  "surfaceId": "s1",
                  "components": [
                    { "id": "root", "component": "Column", "children": ["b1", "b2"] },
                    { "id": "b1", "component": "Button", "accessibleLabel": "First action", "label": "One" },
                    { "id": "b2", "component": "Button", "accessibleLabel": "Second action", "label": "Two" }
                  ]
                }
              }
            ]
            """;

        var outcome = A2UiJsonDecoder.Decode(twoButtonsJson);
        var invalid = Assert.IsType<A2UiDecodeOutcome.Invalid>(outcome);
        Assert.Contains("Cognitive budget", invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A2UiJsonDecoder_Requires_Button_AccessibleLabel()
    {
        const string noA11yJson = """
            [
              { "version": "1.0", "createSurface": { "surfaceId": "s1", "catalogId": "urn:canonflow:a2ui:dart-sonde:1", "rootId": "b1" } },
              {
                "version": "1.0",
                "updateComponents": {
                  "surfaceId": "s1",
                  "components": [
                    { "id": "b1", "component": "Button", "label": "Missing label" }
                  ]
                }
              }
            ]
            """;

        var outcome = A2UiJsonDecoder.Decode(noA11yJson);
        var invalid = Assert.IsType<A2UiDecodeOutcome.Invalid>(outcome);
        Assert.Contains("accessibleLabel", invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A2UiVisualBuilder_Constructs_Accessible_Control_Tree_With_48Px_Target()
    {
        var nodes = ImmutableArray.Create<A2UiComponentNode>(
            new A2UiComponentNode.Card("root", "col"),
            new A2UiComponentNode.Column("col", ImmutableArray.Create("title", "cta")),
            new A2UiComponentNode.Text("title", "Sonde Verification Ready"),
            new A2UiComponentNode.PrimaryButton(
                "cta",
                "Approve & Seal",
                "Approve Sonde bundle SHA-256 digest",
                "seal_sonde_bundle",
                48));

        var surface = new A2UiSurfaceView("test", A2UiJsonDecoder.ExpectedCatalogId, "root", nodes);
        var clickedAction = string.Empty;
        var control = A2UiVisualBuilder.BuildSurfaceControl(
            surface,
            CanonFlowPalette.Dark,
            act => clickedAction = act);

        var cardBorder = Assert.IsType<Border>(control);
        var colStack = Assert.IsType<StackPanel>(cardBorder.Child);
        Assert.Equal(2, colStack.Children.Count);

        var button = Assert.IsType<Button>(colStack.Children[1]);
        Assert.True(button.MinHeight >= 48);
        Assert.Equal("Approve Sonde bundle SHA-256 digest", AutomationProperties.GetName(button));
        Assert.Equal(string.Empty, clickedAction);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A2Ui_Code_And_Receipt_Runs_Preserve_Unicode_And_Whitespace(bool dark)
    {
        const string text = "+ SELECT 42\nதமிழ் 🚀";
        var palette = CanonFlowPalette.ForDarkTheme(dark);
        foreach (A2UiComponentNode node in new A2UiComponentNode[]
        {
            new A2UiComponentNode.CodeBlock("diffPreview", text),
            new A2UiComponentNode.Text("stepLine", text),
        })
        {
            var id = node is A2UiComponentNode.CodeBlock ? "diffPreview" : "stepLine";
            var surface = new A2UiSurfaceView("example", A2UiJsonDecoder.ExpectedCatalogId, id, [node]);
            var control = A2UiVisualBuilder.BuildSurfaceControl(surface, palette, _ => { }, (input, theme, snippet) =>
            {
                Assert.True(snippet);
                Assert.Equal(text, input);
                Assert.Equal(palette, theme);
                return [new SyntaxRun(2, 6, theme.ActionHex), new SyntaxRun(9, 2, theme.WarningHex)];
            });
            var block = Assert.IsType<SelectableTextBlock>(control is Border border ? border.Child : control);
            var runs = Assert.IsType<global::Avalonia.Controls.Documents.InlineCollection>(block.Inlines)
                .Cast<global::Avalonia.Controls.Documents.Run>().ToArray();
            Assert.Equal(text, string.Concat(runs.Select(r => r.Text)));
            Assert.Equal("SELECT", runs[1].Text);
            Assert.NotEqual(runs[1].Foreground, runs[3].Foreground);
        }
    }

    [Fact]
    public void OperationalBannerView_Covers_All_Eight_Required_Ux_States()
    {
        OperationalBannerView[] states =
        [
            new OperationalBannerView.FirstRunEmpty("Start with template"),
            new OperationalBannerView.LoadingBounded("Running HTTP", 5000),
            new OperationalBannerView.PartialOrStale("Agent updated sonde.md"),
            new OperationalBannerView.UserFixableError("Line 4: missing step"),
            new OperationalBannerView.SystemRetryableError("Connection refused"),
            new OperationalBannerView.OfflineLocalReady("unix:///run/user/1000/canonflow/dart.sock"),
            new OperationalBannerView.AuthOrSealRequired("Operator seal needed"),
            new OperationalBannerView.ExtremePayloadTruncated(2097152, 524288),
        ];

        Assert.Equal(8, states.Length);
        Assert.All(states, Assert.NotNull);
    }

    [Fact]
    public void UiIntent_Closed_Hierarchy_Preserves_Action_Payloads()
    {
        UiIntent select = new UiIntent.SelectDocument("sonde/sonde.md");
        UiIntent merge = new UiIntent.ResolveAgentConflict(true);

        var s = Assert.IsType<UiIntent.SelectDocument>(select);
        var m = Assert.IsType<UiIntent.ResolveAgentConflict>(merge);
        Assert.Equal("sonde/sonde.md", s.RelativePath);
        Assert.True(m.AcceptAgentProposal);
    }

    private static string ReadRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dart.CSharp.slnx")))
        {
            dir = dir.Parent;
        }

        var root = dir?.FullName ?? Directory.GetCurrentDirectory();
        return File.ReadAllText(Path.Combine(root, relativePath));
    }
}
