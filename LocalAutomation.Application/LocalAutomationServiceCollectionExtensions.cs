using System;
using System.IO;
using System.Linq;
using LocalAutomation.Extensions.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace LocalAutomation.Application;

/// <summary>
/// Registers the LocalAutomation application service graph with the Microsoft dependency injection container.
/// </summary>
public static class LocalAutomationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the process-wide LocalAutomation application services used by the desktop shell.
    /// </summary>
    public static IServiceCollection AddLocalAutomationApplication(
        this IServiceCollection services,
        ExtensionCatalog catalog,
        LocalAutomationHostOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(catalog);

        // The populated catalog and resolved options are process-wide inputs to the desktop application graph.
        services.AddSingleton(catalog);
        services.AddSingleton(options ?? new LocalAutomationHostOptions());
        services.AddSingleton<ContextActionService>();
        services.AddSingleton<OptionEditorService>();
        services.AddSingleton<TargetDiscoveryService>();
        services.AddSingleton<OperationCatalogService>();
        services.AddSingleton<OptionSettingsPersistence>();

        // Factories build the services whose constructors are internal or need values that the container does not hold.
        services.AddSingleton(CreateExecutionSessionService);
        services.AddSingleton(CreateSettingsLayerDefinitionProvider);
        services.AddSingleton(CreateApplicationSettingsService);
        services.AddSingleton(provider => new LayeredSettingsPersistenceEngine(
            provider.GetRequiredService<ExtensionCatalog>().SettingValueConverters));
        services.AddSingleton(provider => new PersistedSettingsBatchSaver(
            provider.GetRequiredService<LayeredSettingsPersistenceEngine>()));
        services.AddSingleton(provider => new OperationSessionService(
            provider.GetRequiredService<OptionSettingsPersistence>()));
        return services;
    }

    /// <summary>
    /// Builds a service provider with validation enabled so composition failures surface during startup.
    /// </summary>
    public static ServiceProvider BuildLocalAutomationServiceProvider(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
    }

    /// <summary>
    /// Validates generated persisted-setting keys after the application settings service applies persisted startup paths.
    /// </summary>
    public static void ValidateLocalAutomationPersistedSettingKeys(this ServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Resolving application settings first applies persisted path settings before any later startup action uses OutputPaths.
        ApplicationSettingsService applicationSettings = services.GetRequiredService<ApplicationSettingsService>();
        PersistedSettingKeyValidator.Validate(
            services.GetRequiredService<OperationSessionService>().GetGeneratedKeyDescriptors()
                .Concat(applicationSettings.GetGeneratedKeyDescriptors()));
    }

    /// <summary>
    /// Creates the execution session service with the host-owned execution log directory.
    /// </summary>
    private static ExecutionSessionService CreateExecutionSessionService(IServiceProvider services)
    {
        LocalAutomationHostOptions options = services.GetRequiredService<LocalAutomationHostOptions>();
        string executionLogDirectory = Path.Combine(options.AppDataRootPath, "Logs", "Executions");
        return new ExecutionSessionService(executionLogDirectory);
    }

    /// <summary>
    /// Creates the settings layer provider from resolved host storage options.
    /// </summary>
    private static SettingsLayerDefinitionProvider CreateSettingsLayerDefinitionProvider(IServiceProvider services)
    {
        LocalAutomationHostOptions options = services.GetRequiredService<LocalAutomationHostOptions>();
        return new SettingsLayerDefinitionProvider(
            options.AppDataRootPath,
            options.TargetSettingsFileName,
            services.GetRequiredService<TargetDiscoveryService>());
    }

    /// <summary>
    /// Creates the application settings system from persistence plumbing and launcher defaults.
    /// </summary>
    private static ApplicationSettingsService CreateApplicationSettingsService(IServiceProvider services)
    {
        LocalAutomationHostOptions options = services.GetRequiredService<LocalAutomationHostOptions>();
        return new ApplicationSettingsService(
            services.GetRequiredService<LayeredSettingsPersistenceEngine>(),
            services.GetRequiredService<SettingsLayerDefinitionProvider>(),
            options.DefaultOutputRootPath,
            options.DefaultTempRootPath);
    }
}
