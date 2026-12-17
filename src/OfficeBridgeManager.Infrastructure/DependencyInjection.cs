using Microsoft.Extensions.DependencyInjection;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Infrastructure.Crypto;
using OfficeBridgeManager.Infrastructure.Diagnostics;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Reporting;
using OfficeBridgeManager.Infrastructure.Ssh;
using OfficeBridgeManager.Infrastructure.Storage;
using OfficeBridgeManager.Infrastructure.Windows;
using Serilog;

namespace OfficeBridgeManager.Infrastructure;

/// <summary>Composition root of the infrastructure layer (DI registrations).</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers every infrastructure service. <paramref name="programDataRootOverride"/>
    /// redirects the ProgramData root (used by tests).
    /// </summary>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        string? programDataRootOverride = null)
    {
        services.AddSingleton<IPathProvider>(_ => new PathProvider(programDataRootOverride));
        services.AddSingleton<ISshService, SshService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<ISecretStore, DpapiSecretStore>();
        services.AddSingleton<IXrayConfigService, XrayConfigService>();
        services.AddSingleton<IVpsDeploymentService, VpsDeploymentService>();
        services.AddSingleton<IBridgeDeploymentService, WindowsBridgeController>();
        services.AddSingleton<ITaskSchedulerService, TaskSchedulerService>();
        services.AddSingleton<ITcpProbe, TcpProbe>();
        services.AddSingleton<ICertificateInspector, CertificateInspector>();
        services.AddSingleton<IEndToEndTester, EndToEndTester>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IReportService, ReportService>();
        services.AddSingleton<ISystemProbe, SystemProbe>();
        services.AddSingleton<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<DeploymentOrchestrator>();

        // Path-dependent bits (log file) are configured once the provider resolves.
        services.AddSingleton(_ =>
        {
            var paths = new PathProvider(programDataRootOverride);
            paths.EnsureDirectories();
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    Path.Combine(paths.LogsDir, "app-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    shared: true)
                .CreateLogger();
            return Log.Logger;
        });

        return services;
    }
}
