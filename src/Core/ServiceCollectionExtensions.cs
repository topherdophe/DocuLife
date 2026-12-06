using DocuLife.Core.Export;
using DocuLife.Core.Formats;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace DocuLife.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDocuLifeCore(this IServiceCollection services, AppPaths? paths = null)
    {
        var resolvedPaths = paths ?? AppPaths.Default();
        resolvedPaths.EnsureDirectoriesExist();

        services.AddSingleton(resolvedPaths);
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<IDocumentIndex, SqliteDocumentIndex>();
        services.AddSingleton<IVersionHistoryStore, VersionHistoryStore>();
        services.AddSingleton<IRecoveryStore, RecoveryStore>();
        services.AddSingleton<ITrialService, TrialService>();
        services.AddSingleton<IDocumentFormatConverter, OpenXmlDocumentConverter>();
        services.AddSingleton<IExportHistoryStore, SqliteExportHistoryStore>();
        services.AddSingleton<IDocumentExporter, DocumentExporter>();
        return services;
    }
}
