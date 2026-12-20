using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Dart.UI.Avalonia;

public sealed partial class DartApp : Application
{
    private readonly IDartStudioBridge bridge;

    public DartApp()
        : this(NoOpStudioBridge.Instance)
    {
    }

    public DartApp(IDartStudioBridge studioBridge)
    {
        bridge = studioBridge;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new StudioWindow(bridge);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
