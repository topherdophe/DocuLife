using Microsoft.UI.Xaml;

namespace ShellSpike.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cliArgs = Environment.GetCommandLineArgs();
        bool verifyMode = cliArgs.Contains("--verify-shell");
        string? distDir = null;
        string? sampleDocx = null;
        string? outJson = null;

        for (int i = 0; i < cliArgs.Length - 1; i++)
        {
            if (cliArgs[i] == "--dist") distDir = cliArgs[i + 1];
            else if (cliArgs[i] == "--docx") sampleDocx = cliArgs[i + 1];
            else if (cliArgs[i] == "--out") outJson = cliArgs[i + 1];
        }

        _window = new MainWindow(verifyMode, distDir, sampleDocx, outJson);
        _window.Activate();
    }
}
