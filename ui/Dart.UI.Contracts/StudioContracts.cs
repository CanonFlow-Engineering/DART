using System;
using System.Collections.Immutable;

namespace Dart.UI.Contracts;

/// <summary>
/// Semantic light and dark tokens mapped directly from CanonFlow DESIGN.md.
/// </summary>
public sealed record CanonFlowPalette(
    string ThemeName,
    string CanvasHex,
    string SurfaceHex,
    string TextHex,
    string TextSecondaryHex,
    string BorderHex,
    string OutlineHex,
    string ActionHex,
    string ActionTextHex,
    string FocusHex,
    string SuccessHex,
    string SuccessSurfaceHex,
    string WarningHex,
    string WarningSurfaceHex,
    string DangerHex,
    string DangerSurfaceHex,
    string InfoHex,
    string InfoSurfaceHex)
{
    public static CanonFlowPalette Light { get; } = new(
        ThemeName: "light",
        CanvasHex: "#F8FAFC",
        SurfaceHex: "#FFFFFF",
        TextHex: "#0F172A",
        TextSecondaryHex: "#475569",
        BorderHex: "#CBD5E1",
        OutlineHex: "#64748B",
        ActionHex: "#1D4ED8",
        ActionTextHex: "#FFFFFF",
        FocusHex: "#1D4ED8",
        SuccessHex: "#166534",
        SuccessSurfaceHex: "#F0FDF4",
        WarningHex: "#854D0E",
        WarningSurfaceHex: "#FEFCE8",
        DangerHex: "#991B1B",
        DangerSurfaceHex: "#FEF2F2",
        InfoHex: "#1E40AF",
        InfoSurfaceHex: "#EFF6FF");

    public static CanonFlowPalette Dark { get; } = new(
        ThemeName: "dark",
        CanvasHex: "#0F172A",
        SurfaceHex: "#1E293B",
        TextHex: "#F1F5F9",
        TextSecondaryHex: "#CBD5E1",
        BorderHex: "#475569",
        OutlineHex: "#94A3B8",
        ActionHex: "#7DD3FC",
        ActionTextHex: "#0F172A",
        FocusHex: "#7DD3FC",
        SuccessHex: "#BBF7D0",
        SuccessSurfaceHex: "#14532D",
        WarningHex: "#FDE68A",
        WarningSurfaceHex: "#422006",
        DangerHex: "#FECACA",
        DangerSurfaceHex: "#450A0A",
        InfoHex: "#BFDBFE",
        InfoSurfaceHex: "#172554");

    public static CanonFlowPalette ForDarkTheme(bool useDarkTheme) =>
        useDarkTheme ? Dark : Light;
}

public enum EditorTokenCategory
{
    Frontmatter,
    Heading,
    FenceHeader,
    SectionHeader,
    HttpVerbLine,
    SqlKeywordLine,
    AssertionLine,
    TemplateVariableLine,
    PlainText,
}

public sealed record HighlightedLineView(
    int LineNumber,
    EditorTokenCategory Category,
    string LineText,
    string AccentHex);

/// <summary>
/// Closed 8-state operational envelope required by ux-behavioral-contracts.
/// </summary>
public abstract record OperationalBannerView
{
    private OperationalBannerView()
    {
    }

    public sealed record FirstRunEmpty(string Guidance) : OperationalBannerView;

    public sealed record LoadingBounded(string Operation, int TimeoutMs) : OperationalBannerView;

    public sealed record PartialOrStale(string ProvenanceSummary) : OperationalBannerView;

    public sealed record UserFixableError(string InlineDiagnostic) : OperationalBannerView;

    public sealed record SystemRetryableError(string FaultSummary) : OperationalBannerView;

    public sealed record OfflineLocalReady(string EndpointSummary) : OperationalBannerView;

    public sealed record AuthOrSealRequired(string SealGuidance) : OperationalBannerView;

    public sealed record ExtremePayloadTruncated(int TotalBytes, int PreviewBytes) : OperationalBannerView;
}

public abstract record A2UiComponentNode
{
    private A2UiComponentNode()
    {
    }

    public sealed record Card(string Id, string ChildId) : A2UiComponentNode;

    public sealed record Column(string Id, ImmutableArray<string> ChildrenIds) : A2UiComponentNode;

    public sealed record Row(string Id, ImmutableArray<string> ChildrenIds) : A2UiComponentNode;

    public sealed record Text(string Id, string ResolvedValue) : A2UiComponentNode;

    public sealed record StatusPill(string Id, string ResolvedBadge) : A2UiComponentNode;

    public sealed record CodeBlock(string Id, string ResolvedCode) : A2UiComponentNode;

    public sealed record PrimaryButton(
        string Id,
        string ResolvedLabel,
        string AccessibleLabel,
        string ActionId,
        int MinTargetPx) : A2UiComponentNode;
}

public sealed record A2UiSurfaceView(
    string SurfaceId,
    string CatalogId,
    string RootId,
    ImmutableArray<A2UiComponentNode> Nodes);

public abstract record A2UiDecodeOutcome
{
    private A2UiDecodeOutcome()
    {
    }

    public sealed record Valid(A2UiSurfaceView Surface) : A2UiDecodeOutcome;

    public sealed record Invalid(string Reason) : A2UiDecodeOutcome;
}

public enum TabSyncStatus
{
    CleanSaved,
    DirtyHumanDraft,
    AgentMergePending,
}

public sealed record WorkspaceTabItemView(
    string RelativePath,
    TabSyncStatus SyncStatus,
    string ActorBadge,
    string DigestShort);

public sealed record StarterTemplateItemView(
    string TemplateId,
    string Title,
    string SuggestedPath)
{
    public string Source { get; init; } = string.Empty;
}

public sealed record StudioViewSnapshot(
    string WorkspacePath,
    string IpcEndpointLabel,
    bool UseDarkTheme,
    int MinimizedAgentBadgeCount,
    OperationalBannerView Banner,
    ImmutableArray<WorkspaceTabItemView> Tabs,
    string ActiveTabPath,
    string ActiveEditorText,
    ImmutableArray<HighlightedLineView> HighlightedLines,
    ImmutableArray<string> Diagnostics,
    ImmutableArray<StarterTemplateItemView> Templates,
    A2UiSurfaceView ActiveSurface)
{
    public DocumentPlan Plan { get; init; } = DocumentPlan.Empty;
    public bool HasProposal { get; init; }
    public string Proposal { get; init; } = string.Empty;
    public string BaseText { get; init; } = string.Empty;
    public long Revision { get; init; }
    public string ResponsePreview { get; init; } = string.Empty;
}

public abstract record UiIntent
{
    private UiIntent()
    {
    }

    public sealed record SelectDocument(string RelativePath) : UiIntent;

    public sealed record EditActiveDocument(string UpdatedText, string Path = "") : UiIntent;

    public sealed record SaveActiveDocument : UiIntent;

    public sealed record InstantiateTemplate(string TemplateId) : UiIntent;

    public sealed record ConfirmApproval(string Digest) : UiIntent;

    public sealed record VerifySondeBundle : UiIntent;

    public sealed record RunActiveTransaction : UiIntent;

    public sealed record ResolveAgentConflict(bool AcceptAgentProposal, string Path = "", string Proposed = "", string Draft = "") : UiIntent;

    public sealed record InvokeA2UiAction(string ActionId) : UiIntent;

    public sealed record ToggleTheme : UiIntent;
}

public static class SyntaxPaletteMapper
{
    public static string ResolveAccentHex(CanonFlowPalette palette, EditorTokenCategory category)
    {
        ArgumentNullException.ThrowIfNull(palette);
        return category switch
        {
            EditorTokenCategory.Frontmatter => palette.InfoHex,
            EditorTokenCategory.Heading => palette.ActionHex,
            EditorTokenCategory.FenceHeader => palette.WarningHex,
            EditorTokenCategory.SectionHeader => palette.WarningHex,
            EditorTokenCategory.HttpVerbLine => palette.SuccessHex,
            EditorTokenCategory.SqlKeywordLine => palette.InfoHex,
            EditorTokenCategory.AssertionLine => palette.SuccessHex,
            EditorTokenCategory.TemplateVariableLine => palette.ActionHex,
            EditorTokenCategory.PlainText => palette.TextHex,
            _ => palette.TextHex,
        };
    }

    public static HighlightedLineView ClassifyLine(int lineNumber, string rawLine, CanonFlowPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        var safeLine = rawLine ?? string.Empty;
        var trimmed = safeLine.Trim();

        var category = trimmed switch
        {
            "---" => EditorTokenCategory.Frontmatter,
            "[Options]" or "[Captures]" or "[Asserts]" => EditorTokenCategory.SectionHeader,
            _ when trimmed.StartsWith("```", StringComparison.Ordinal) => EditorTokenCategory.FenceHeader,
            _ when trimmed.StartsWith('#') => EditorTokenCategory.Heading,
            _ when trimmed.StartsWith("GET ", StringComparison.Ordinal)
                || trimmed.StartsWith("POST ", StringComparison.Ordinal)
                || trimmed.StartsWith("PUT ", StringComparison.Ordinal)
                || trimmed.StartsWith("PATCH ", StringComparison.Ordinal)
                || trimmed.StartsWith("DELETE ", StringComparison.Ordinal) => EditorTokenCategory.HttpVerbLine,
            _ when trimmed.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("WITH ", StringComparison.OrdinalIgnoreCase) => EditorTokenCategory.SqlKeywordLine,
            _ when trimmed.Contains("jsonpath ", StringComparison.Ordinal)
                || trimmed.Contains("column ", StringComparison.Ordinal)
                || trimmed.StartsWith("status ", StringComparison.Ordinal)
                || trimmed.StartsWith("rows ", StringComparison.Ordinal) => EditorTokenCategory.AssertionLine,
            _ when trimmed.Contains("{{", StringComparison.Ordinal)
                && trimmed.Contains("}}", StringComparison.Ordinal) => EditorTokenCategory.TemplateVariableLine,
            _ => EditorTokenCategory.PlainText,
        };

        return new HighlightedLineView(
            lineNumber,
            category,
            safeLine,
            ResolveAccentHex(palette, category));
    }
}

public readonly record struct SyntaxRun(int Start, int Length, string Color);

public delegate ImmutableArray<SyntaxRun> HighlightSource(string text, CanonFlowPalette palette, bool snippet);

public sealed record StageView(string Id, string Kind, string Target, int Line, int Checks);
public sealed record InputView(string Name, bool Secret);
public sealed record DocumentPlan(string Title, bool IsTrace, string LinkedTrace,
    ImmutableArray<InputView> Inputs, ImmutableArray<StageView> Stages, string BundleDigest, bool Approved)
{
    public static DocumentPlan Empty { get; } = new("", false, "", [], [], "", false);
}

public sealed record RunRequest(string Path, string Source, ImmutableDictionary<string, string> Inputs);
public sealed record StageResult(string Id, string Verdict, string Detail, string Headers, int Line);
public sealed record RunEvidence(string Path, string Digest, string Time, string Verdict,
    string Summary, string Body, string Captures, string LinkedId, ImmutableArray<StageResult> Results,
    A2UiSurfaceView Receipt);
