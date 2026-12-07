using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using DocuLife.App.Services;
using DocuLife.Core;
using DocuLife.Core.Export;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using DocuLife.Sync;
using DocuLife.Sync.Engine;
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

        CliOptions cli = ParseArgs(e.Args);
        AppPaths paths = string.IsNullOrWhiteSpace(cli.DataDir)
            ? AppPaths.Default()
            : new AppPaths(Path.GetFullPath(cli.DataDir));
        paths.EnsureDirectoriesExist();

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(paths.LogsDirectory, "doculife-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        Log.Information("DocuLife starting up (PID {Pid}, DataDir {DataDir})", Environment.ProcessId, paths.RootDirectory);

        var sc = new ServiceCollection();
        sc.AddDocuLifeCore(paths);
        sc.AddDocuLifeSync();
        sc.AddSingleton<FileAssociationService>();
        sc.AddSingleton<MainWindow>();
        _services = sc.BuildServiceProvider();

        var index = _services.GetRequiredService<IDocumentIndex>();
        index.Initialize();

        var exportHistory = _services.GetRequiredService<IExportHistoryStore>();
        exportHistory.Initialize();

        if (string.IsNullOrWhiteSpace(cli.BenchmarkOut))
        {
            _services.GetRequiredService<ISyncQueueStore>().Initialize();
        }

        AppSettings settings = _services.GetRequiredService<ISettingsStore>().Load();
        MicaHelper.ApplyApplicationTheme(settings.Theme);

        var mainWindow = _services.GetRequiredService<MainWindow>();
        mainWindow.ConfigureStartup(cli.BenchmarkOut is not null, cli.StartupFilePath);

        if (!string.IsNullOrWhiteSpace(cli.BenchmarkOut))
        {
            string benchmarkOut = cli.BenchmarkOut;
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

                File.WriteAllText(
                    benchmarkOut,
                    JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
                Log.Information("Cold-start benchmark complete: {ElapsedMs} ms", elapsedMs);
                Shutdown(0);
            };
        }

        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("DocuLife shutting down");
        Log.CloseAndFlush();
        _services?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI dispatcher exception");
    }

    private static CliOptions ParseArgs(string[] args)
    {
        string? benchmarkOut = null;
        string? dataDir = null;
        string? startupFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--benchmark-startup", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                benchmarkOut = args[++i];
                continue;
            }

            if (arg.StartsWith("--benchmark-startup=", StringComparison.OrdinalIgnoreCase))
            {
                benchmarkOut = arg["--benchmark-startup=".Length..];
                continue;
            }

            if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                dataDir = args[++i];
                continue;
            }

            if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
            {
                dataDir = arg["--data-dir=".Length..];
                continue;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal) && startupFile is null)
            {
                startupFile = arg;
            }
        }

        return new CliOptions(benchmarkOut, dataDir, startupFile);
    }

    private sealed record CliOptions(string? BenchmarkOut, string? DataDir, string? StartupFilePath);
}
