using Microsoft.UI.Xaml;

namespace LyricsStudio;

public partial class App : Application
{
    private Window? window;
    private Mutex? instance;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogFailure(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var port = Environment.GetEnvironmentVariable("LYRICS_STUDIO_PORT") ?? "8789";
            instance = new Mutex(true, $@"Local\LyricsStudio-{port}", out bool first);
            if (!first) { instance.Dispose(); Exit(); return; }
            window = new StudioWindow();
            window.Activate();
        }
        catch (Exception ex)
        {
            LogFailure(ex);
            throw;
        }
    }

    private static void LogFailure(Exception exception) => File.WriteAllText(
        Path.Combine(AppContext.BaseDirectory, "startup-error.log"), exception.ToString());
}
