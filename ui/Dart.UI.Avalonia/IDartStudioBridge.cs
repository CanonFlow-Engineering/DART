using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Dart.UI.Contracts;

namespace Dart.UI.Avalonia;

/// <summary>
/// Narrow non-nullable boundary port connecting the minimal Avalonia C# UI shell to the F# Studio engine.
/// </summary>
public interface IDartStudioBridge
{
    StudioViewSnapshot CurrentSnapshot { get; }

    HighlightSource Highlighter => static (_, _, _) => ImmutableArray<SyntaxRun>.Empty;

    IDisposable SubscribeSnapshots(Action<StudioViewSnapshot> observer);

    Task<RunEvidence> RunAsync(RunRequest request);

    Task DispatchIntentAsync(UiIntent intent);

    Task NotifyWindowMinimizedAsync(bool isMinimized);
}

public sealed class NoOpStudioBridge : IDartStudioBridge
{
    public static NoOpStudioBridge Instance { get; } = new();

    public StudioViewSnapshot CurrentSnapshot { get; } = new(
        WorkspacePath: string.Empty,
        IpcEndpointLabel: "local-inactive",
        UseDarkTheme: true,
        MinimizedAgentBadgeCount: 0,
        Banner: new OperationalBannerView.FirstRunEmpty("No workspace attached."),
        Tabs: ImmutableArray<WorkspaceTabItemView>.Empty,
        ActiveTabPath: string.Empty,
        ActiveEditorText: string.Empty,
        HighlightedLines: ImmutableArray<HighlightedLineView>.Empty,
        Diagnostics: ImmutableArray<string>.Empty,
        Templates: ImmutableArray<StarterTemplateItemView>.Empty,
        ActiveSurface: new A2UiSurfaceView(
            "empty",
            A2UiJsonDecoder.ExpectedCatalogId,
            "root",
            ImmutableArray<A2UiComponentNode>.Empty));

    public IDisposable SubscribeSnapshots(Action<StudioViewSnapshot> observer) =>
        NoOpSubscription.Shared;

    public Task<RunEvidence> RunAsync(RunRequest request) =>
        Task.FromException<RunEvidence>(new InvalidOperationException("No workspace attached."));

    public Task DispatchIntentAsync(UiIntent intent) => Task.CompletedTask;

    public Task NotifyWindowMinimizedAsync(bool isMinimized) => Task.CompletedTask;

    private sealed class NoOpSubscription : IDisposable
    {
        public static NoOpSubscription Shared { get; } = new();

        public void Dispose()
        {
        }
    }
}
