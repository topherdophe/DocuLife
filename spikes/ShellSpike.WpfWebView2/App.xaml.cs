using System.Windows;

namespace ShellSpike.WpfWebView2;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool verifyMode = e.Args.Contains("--verify-shell");
        string? distDir = null;
        string? sampleDocx = null;
        string? outJson = null;

        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] == "--dist") distDir = e.Args[i + 1];
            else if (e.Args[i] == "--docx") sampleDocx = e.Args[i + 1];
            else if (e.Args[i] == "--out") outJson = e.Args[i + 1];
        }

        var win = new MainWindow(verifyMode, distDir, sampleDocx, outJson);
        MainWindow = win;
        win.Show();
    }
}
