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

        // v0.2.0 — Sanaei / X-UI integration, Caddy, firewall, DNS.
        services.AddSingleton<ISanaeiService, SanaeiService>();
        services.AddSingleton<ICaddyService, CaddyService>();
        services.AddSingleton<IFirewallService, FirewallService>();
        services.AddSingleton<IDnsResolver, SystemDnsResolver>();
        services.AddSingleton<IDomainCheckService, DomainCheckService>();
        services.AddSingleton<IntegrationOrchestrator>();

        // The static Serilog logger is configured eagerly by the host
        // (App.OnStartup) BEFORE this container is built. Expose it for any
        // consumer that wants injected logging. It used to be hidden behind a
        // lazy factory that nothing ever resolved — which left Log.Logger as
        // the silent logger and produced no log files at all.
        services.AddSingleton(_ => Log.Logger);

        return services;
    }
}
