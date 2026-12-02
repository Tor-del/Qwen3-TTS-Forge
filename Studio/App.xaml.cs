using Microsoft.UI.Xaml;

namespace QwenTtsStudio;

public partial class App : Application
{
    private MainWindow? window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var preferences = Preferences.Load();
        Localization.Initialize(Resources, preferences.Language);
        var path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(argument =>
            Path.GetExtension(argument).ToLowerInvariant() is ".q3fp" or ".q3fv");
        window = new MainWindow(preferences, path);
        window.Activate();
    }
}
