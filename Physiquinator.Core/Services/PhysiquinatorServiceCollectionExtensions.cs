using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Physiquinator.Core.Data;
using Physiquinator.Core.Services.Ai;
using Physiquinator.Core.Services.Ai.Tools;
using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Core.Services;


/// <summary>
/// Registers the shared Physiquinator services used by both the MAUI and Blazor Web hosts.
/// Platform-specific services (notifications, vibration, file transfer) are registered by each host.
/// </summary>
public static class PhysiquinatorServiceCollectionExtensions
{
    public static IServiceCollection AddPhysiquinatorServices(
        this IServiceCollection services,
        IAppPreferences preferences,
        IDatabasePathProvider databasePathProvider,
        bool scopeStatefulServicesPerCircuit = false,
        Func<IServiceProvider, AppDatabase>? appDatabaseFactory = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(databasePathProvider);

        services.AddSingleton(TimeProvider.System);
        services.TryAddSingleton<DayService>();

        if (scopeStatefulServicesPerCircuit)
        {
            services.AddScoped<IAppPreferences>(_ => CreatePerScopeInstance(preferences));
            services.AddScoped<IDatabasePathProvider>(_ => CreatePerScopeInstance(databasePathProvider));
            services.AddScoped(sp => new AppDatabase(
                sp.GetRequiredService<IDatabasePathProvider>().GetDatabasePath(
                    GetActiveProfileId(sp.GetRequiredService<IAppPreferences>()))));
        }
        else if (appDatabaseFactory != null)
        {
            // Hosts that must defer opening the database, for example the
            // WebAssembly host restoring files into its virtual filesystem,
            // supply a factory. Construction then happens at first resolve.
            services.AddSingleton(preferences);
            services.AddSingleton(databasePathProvider);
            services.TryAddSingleton(appDatabaseFactory);
        }
        else
        {
            services.AddSingleton(preferences);
            services.AddSingleton(databasePathProvider);
            // Use TryAddSingleton so the MAUI host can pre-register AppDatabase
            // with the async SQLite-batteries task before reaching this helper.
            // Note: the eager argument is evaluated even when registration is
            // skipped, which is why deferred hosts pass appDatabaseFactory.
            services.TryAddSingleton(new AppDatabase(
                databasePathProvider.GetDatabasePath(GetActiveProfileId(preferences))));
        }

        AddStatefulService<SyncChangeNotifier>();
        AddStatefulService<WorkoutPlanRepository>();
        AddStatefulService<WorkoutHistoryRepository>();
        AddStatefulService<WorkoutHistoryService>();
        AddStatefulService<WorkoutPlanService>();
        AddStatefulService<WorkoutStatsService>();
        AddStatefulService<WorkoutSessionService>();
        AddStatefulService<WorkoutQuickActionService>();
        AddStatefulService<RestAlertSettingsService>();
        AddStatefulService<AppUpdateSettingsService>();
        AddStatefulService<WorkoutScheduleService>();
        AddStatefulService<RestTimerCoordinator>();
        AddStatefulServicePair<IDemoSeedPreferences, ScopedDemoSeedPreferences>();
        AddStatefulService<DemoDataSeeder>();
        services.AddScoped<AppDataResetService>();
        AddStatefulService<BackupRestoreService>();
        services.TryAddSingleton<IBackupSyncDestination, NoopBackupSyncDestination>();
        AddStatefulService<LocalAutoBackupService>();
        services.TryAddSingleton<IGoogleAuthProvider, NoopGoogleAuthProvider>();
        services.TryAddSingleton<ISyncConnectivityMonitor, NoopSyncConnectivityMonitor>();
        services.TryAddSingleton<IGoogleDriveClient>(_ => new GoogleDriveAppFolderClient(new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        }));
        if (scopeStatefulServicesPerCircuit)
        {
            services.TryAddScoped<ISecureTokenStore, PreferenceTokenStore>();
        }
        else
        {
            services.TryAddSingleton<ISecureTokenStore, PreferenceTokenStore>();
        }
        AddStatefulService<CloudSyncService>();
        services.AddScoped<ThemeService>();
        services.AddScoped<IThemeInitialization>(sp => sp.GetRequiredService<ThemeService>());
        services.AddScoped<AppInitializationService>();
        services.AddScoped<WorkoutTimerInterop>();
        services.AddScoped<ShareCardInterop>();
        AddStatefulService<UserProfileService>();
        AddStatefulService<WeightUnitService>();

        // Default no-op. Hosted builds (web) override with a real implementation.
        services.AddScoped<IAccountService, NoopAccountService>();

        // AI tools are scoped so they can use scoped dependencies such as ThemeService.
        // The AI client owns a dedicated HttpClient. The updater's shared client
        // uses a 15-second timeout, which is too short for model list requests.
        services.AddSingleton(_ => new OpenAiCompatibleClient(new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(100)
        }));

        services.AddScoped<IAiTool, GetWorkoutPlansTool>();
        services.AddScoped<IAiTool, CreateWorkoutPlanTool>();
        services.AddScoped<IAiTool, UpdateWorkoutPlanTool>();
        services.AddScoped<IAiTool, DeleteWorkoutPlanTool>();
        services.AddScoped<IAiTool, GetBodyweightHistoryTool>();
        services.AddScoped<IAiTool, LogBodyweightTool>();
        services.AddScoped<IAiTool, DeleteBodyweightTool>();
        services.AddScoped<IAiTool, GetWorkoutHistoryStatsTool>();
        services.AddScoped<IAiTool, GetExerciseProgressionTool>();
        services.AddScoped<IAiTool, GetAppSettingsTool>();
        services.AddScoped<IAiTool, ChangeAppThemeTool>();
        services.AddScoped<IAiTool, UpdateRestTimerSettingsTool>();
        services.AddScoped<IAiTool, UpdateWorkoutScheduleTool>();
        services.AddScoped<IAiTool, GenerateDeloadPlanWorkflowTool>();
        services.AddScoped<IAiTool, CalculateProgressiveOverloadWorkflowTool>();
        services.AddScoped<AiToolRegistry>();
        services.AddScoped<AiAssistantService>();
        services.AddScoped<AiClipboardBridgeService>();

        return services;

        void AddStatefulService<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService>() where TService : class
        {
            if (scopeStatefulServicesPerCircuit)
            {
                services.AddScoped<TService>();
            }
            else
            {
                services.AddSingleton<TService>();
            }
        }

        void AddStatefulServicePair<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>()
            where TService : class
            where TImplementation : class, TService
        {
            if (scopeStatefulServicesPerCircuit)
            {
                services.AddScoped<TService, TImplementation>();
            }
            else
            {
                services.AddSingleton<TService, TImplementation>();
            }
        }
    }

    private static TService CreatePerScopeInstance<TService>(TService seed) where TService : class
        => (TService)Activator.CreateInstance(seed.GetType())!;

    public static Guid GetActiveProfileId(IAppPreferences preferences)
    {
        var activeIdStr = preferences.Get(PreferenceKeys.ActiveProfileId, string.Empty);
        return Guid.TryParse(activeIdStr, out Guid g) ? g : UserProfileService.DemoProfileId;
    }
}
