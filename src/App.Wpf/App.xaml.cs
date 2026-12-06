using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using DocuLife.Core;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using DocuLife.Sync;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace DocuLife.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private readonly Stopwatch _startupTimer = Stopwatch.StartNew();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var paths = AppPaths.Default();
        paths.EnsureDirectoriesExist();

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(paths.LogsDirectory, "doculife-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();

        Log.Information("DocuLife starting up (PID {Pid})", Environment.ProcessId);

        var sc = new ServiceCollection();
        sc.AddDocuLifeCore(paths);
        sc.AddDocuLifeSync();
        sc.AddSingleton<MainWindow>();
        _services = sc.BuildServiceProvider();

        var index = _services.GetRequiredService<IDocumentIndex>();
        index.Initialize();

        var settings = _services.GetRequiredService<ISettingsStore>().Load();
        ApplyTheme(settings.Theme);

        string? benchmarkOut = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] == "--benchmark-startup")
            {
                benchmarkOut = e.Args[i + 1];
            }
        }

        var mainWindow = _services.GetRequiredService<MainWindow>();
        if (!string.IsNullOrWhiteSpace(benchmarkOut))
        {
            mainWindow.ContentRendered += (_, _) =>
            {
                _startupTimer.Stop();
                double elapsedMs = Math.Round(_startupTimer.Elapsed.TotalMilliseconds, 2);
                var payload = new
                {
                    ColdStartMs = elapsedMs,
                    Under1500Ms = elapsedMs < 1500.0,
                    DatabaseInitialized = File.Exists(paths.DatabasePath),
                    LogsDirectoryExists = Directory.Exists(paths.LogsDirectory)
                };
                string? dir = Path.GetDirectoryName(benchmarkOut);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(benchmarkOut, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
                Log.Information("Cold-start benchmark complete: {ElapsedMs} ms", elapsedMs);
                Shutdown(0);
            };
        }

        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void ApplyTheme(AppThemePreference pref)
    {
        ThemeMode = pref switch
        {
            AppThemePreference.Light => ThemeMode.Light,
            AppThemePreference.Dark => ThemeMode.Dark,
            _ => ThemeMode.System
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("DocuLife shutting down");
        Log.CloseAndFlush();
        _services?.Dispose();
        base.OnExit(e);
    }
}
