using System;
using System.Windows;

namespace EngineBakeoff.Syncfusion;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 3 && e.Args[0] == "--bakeoff")
        {
            var corpusDir = e.Args[1];
            var outputRoot = e.Args[2];
            var eigenpalSavedDir = e.Args.Length >= 4 ? e.Args[3] : null;
            int code = BakeoffRunner.Run(corpusDir, outputRoot, eigenpalSavedDir);
            Shutdown(code);
            return;
        }
        base.OnStartup(e);
    }
}
