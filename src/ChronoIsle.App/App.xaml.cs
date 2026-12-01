using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using ChronoIsle.App.Services;
using ChronoIsle.App.Services.ImportExport;
using ChronoIsle.App.Services.Commanding;
using ChronoIsle.App.Services.Domain;
using ChronoIsle.App.Services.Persistence;
using ChronoIsle.App.Services.Productivity;
using ChronoIsle.App.Services.Reporting;
using ChronoIsle.App.Services.Media;
using ChronoIsle.App.Services.State;
using ChronoIsle.App.ViewModels;
using ChronoIsle.App.Views;

namespace ChronoIsle.App;

public partial class App : System.Windows.Application
{
    const string InstanceMutexName = @"Local\ChronoIsle.App";
    static Mutex? instanceMutex;
    ServiceProvider? services;
    LifeMainWindow? main;
    Window? standalonePage;
    bool restoreMainAfterStandalonePage;
    bool openingMain;

    protected override void OnStartup(StartupEventArgs e)
    {
        instanceMutex = new Mutex(true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            instanceMutex.Dispose();
            instanceMutex = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        StartupDiagnostic($"startup pid={Environment.ProcessId}; assembly={typeof(App).Assembly.Location}; open-main={e.Args.Contains("--open-main", StringComparer.Ordinal)}");
        base.OnStartup(e);

        LegacyDataMigration.Run();

        var collection = new ServiceCollection();
        collection.AddSingleton<LifeDataService>();
        collection.AddSingleton<ProviderSettingsService>();
        collection.AddSingleton<LifePreferencesService>();
        collection.AddSingleton<ChronoIsle.App.Services.Sync.CloudAccountClient>();
        collection.AddSingleton<ChronoIsle.App.Services.Sync.SmesWorkItemStore>();
        collection.AddSingleton(provider => new ChronoIsle.App.Services.Sync.Day21HabitClient(
            provider.GetRequiredService<ChronoIsle.App.Services.Sync.CloudAccountClient>(), provider.GetRequiredService<LifeDataService>()));
        collection.AddSingleton(provider => new ChronoIsle.App.Services.Sync.CloudSyncService(
            provider.GetRequiredService<ChronoIsle.App.Services.Sync.CloudAccountClient>(),
            provider.GetRequiredService<LifeDataService>(), provider.GetRequiredService<LifePreferencesService>()));
        collection.AddSingleton<OpenAiChatService>();
        collection.AddSingleton<MediaSessionService>();
        collection.AddSingleton<LyricsService>();
        collection.AddSingleton<AudioSpectrumService>();
        collection.AddSingleton<FullscreenAvoidanceService>();
        collection.AddSingleton<SystemTelemetryService>();
        collection.AddSingleton<ForegroundFpsService>();
        collection.AddSingleton<NetworkSpeedTestService>();
        collection.AddSingleton<ThemeService>();
        collection.AddSingleton<IChatCompletionClient>(provider => provider.GetRequiredService<OpenAiChatService>());
        collection.AddSingleton<ChinaStatutoryHolidayCalendar>();
        collection.AddSingleton<AssistantIntentService>();
        collection.AddSingleton<IIslandStateCoordinator, IslandStateCoordinator>();
        collection.AddSingleton(provider => new AssistantCommandPipeline(provider.GetRequiredService<LifeDataService>().DatabasePath));
        collection.AddSingleton<IConversationPlanner>(provider =>
            new ConversationPlannerV2(provider.GetRequiredService<IChatCompletionClient>()));
        collection.AddSingleton<IOperationArgumentParser>(provider =>
            new OperationArgumentParserV2(provider.GetRequiredService<IChatCompletionClient>()));
        collection.AddSingleton(provider => new AssistantPlanPipeline(
            provider.GetRequiredService<LifeDataService>().DatabasePath,
            provider.GetRequiredService<AssistantCommandPipeline>()));
        collection.AddSingleton<ConversationRouter>();
        collection.AddSingleton<LocalAgendaQueryService>();
        collection.AddSingleton<MarkdownItemTransferService>();
        collection.AddSingleton(provider => new TodayDashboardService(provider.GetRequiredService<LifeDataService>()));
        collection.AddSingleton(provider =>
        {
            var runtime = LifeDataStoreRuntimeRegistry.GetOrCreate(provider.GetRequiredService<LifeDataService>().DatabasePath);
            return new TaskAttributesService(runtime.ConnectionFactory, runtime.WriteQueue);
        });
        collection.AddSingleton(provider =>
        {
            var path = provider.GetRequiredService<LifeDataService>().DatabasePath;
            var runtime = LifeDataStoreRuntimeRegistry.GetOrCreate(path);
            new ProductivitySchemaInitializer(runtime.WriteQueue).Initialize();
            return new FocusService(runtime.WriteQueue, runtime.ConnectionFactory);
        });
        collection.AddSingleton(provider =>
        {
            var runtime = LifeDataStoreRuntimeRegistry.GetOrCreate(provider.GetRequiredService<LifeDataService>().DatabasePath);
            return new ReportService(runtime.WriteQueue);
        });
        collection.AddSingleton(provider => new AssistantActionService(
            provider.GetRequiredService<LifeDataService>(),
            provider.GetRequiredService<ChinaStatutoryHolidayCalendar>(),
            provider.GetRequiredService<ConversationRouter>(),
            provider.GetRequiredService<LocalAgendaQueryService>(),
            provider.GetRequiredService<IChatCompletionClient>(),
            pipeline: provider.GetRequiredService<AssistantCommandPipeline>(),
            preferences: provider.GetRequiredService<LifePreferencesService>(),
            planner: provider.GetRequiredService<IConversationPlanner>(),
            argumentParser: provider.GetRequiredService<IOperationArgumentParser>(),
            assistantPlanPipeline: provider.GetRequiredService<AssistantPlanPipeline>(),
            draftInterpreter: new AssistantDraftInterpreter(provider.GetRequiredService<IChatCompletionClient>())));
        collection.AddSingleton<NativeToastBannerService>();
        collection.AddSingleton<SystemToastInboxService>();
        collection.AddSingleton<WindowsNotificationService>();
        collection.AddSingleton<ReminderService>();
        collection.AddSingleton<LifeTrayService>();
        collection.AddSingleton<IAutoStartRegistry, CurrentUserRunRegistry>();
        collection.AddSingleton<IAutoStartTask, CurrentUserLogonTask>();
        collection.AddSingleton<AutoStartService>();
        collection.AddSingleton<NamingSuggestionService>();
        collection.AddSingleton<LifeViewModel>();
        collection.AddSingleton<LifeIslandWindow>();
        collection.AddTransient<LifeMainWindow>();
        collection.AddTransient<LifeSettingsWindow>();
        collection.AddTransient<LifeManagementWindow>();
        services = collection.BuildServiceProvider();
        services.GetRequiredService<ThemeService>().Start();

        var uiTestMode = string.Equals(Environment.GetEnvironmentVariable("CHRONOISLE_UI_TEST_MODE"), "1", StringComparison.Ordinal);
        if (!uiTestMode)
        {
            services.GetRequiredService<AutoStartService>().Initialize();
            StartSmesSync();
        }
        var notifications = services.GetRequiredService<WindowsNotificationService>();
        if (!uiTestMode)
            notifications.Register();
        notifications.Activated += (_, target) => Dispatcher.BeginInvoke(() =>
        {
            var island = services.GetRequiredService<LifeIslandWindow>();
            island.ShowReminder(target.Kind, target.Id);
            OpenMain();
        });

        var island = services.GetRequiredService<LifeIslandWindow>();
        var foregroundFps = services.GetRequiredService<ForegroundFpsService>();
        var toastInbox = services.GetRequiredService<SystemToastInboxService>();
        toastInbox.ToastReceived += message => Dispatcher.BeginInvoke(() => island.ShowSystemToast(message, toastInbox));
        toastInbox.AccessChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            if (!toastInbox.IsRunning) island.HideSystemToast();
        });
        island.OpenRequested += (_, _) => Dispatcher.BeginInvoke(OpenMain);
        island.SettingsRequested += (_, _) => Dispatcher.BeginInvoke(OpenLifeSettings);
        island.ManageRequested += (_, _) => Dispatcher.BeginInvoke(() => OpenLifeManagement());
        island.ReportsRequested += (_, _) => Dispatcher.BeginInvoke(OpenLifeReports);
        island.RecommendationsRequested += (_, _) => Dispatcher.BeginInvoke(OpenLifeRecommendations);
        island.ItemDetailsRequested += (_, target) => Dispatcher.BeginInvoke(() => OpenLifeManagement(target));
        island.ChatRequested += (_, text) => Dispatcher.BeginInvoke(() =>
        {
            OpenMain();
            main?.SubmitQuickInput(text);
        });
        services.GetRequiredService<ReminderService>().ReminderDue += (_, item) =>
            Dispatcher.BeginInvoke(() => island.ShowReminder(item.Kind, item.Id, item.StartsAt));
        var tray = services.GetRequiredService<LifeTrayService>();
        tray.OpenRequested += (_, _) => Dispatcher.BeginInvoke(OpenMain);
        tray.RestoreIslandRequested += (_, _) => Dispatcher.BeginInvoke(island.OpenDefaultExpanded);
        tray.SettingsRequested += (_, _) => Dispatcher.BeginInvoke(OpenLifeSettings);
        tray.ManageRequested += (_, _) => Dispatcher.BeginInvoke(() => OpenLifeManagement());
        tray.NamingRequested += (_, _) => Dispatcher.BeginInvoke(OpenNaming);
        tray.ExitRequested += (_, _) => Dispatcher.BeginInvoke(Shutdown);
        tray.Initialize();
        island.Show();
        if (!uiTestMode)
        {
            // Recover an interrupted previous session even if notification access is now disabled.
            services.GetRequiredService<NativeToastBannerService>().Restore();
            _ = StartToastInboxAsync();
            var media = services.GetRequiredService<MediaSessionService>();
            _ = media.StartAsync().ContinueWith(task =>
            {
                if (task.Exception is not null)
                    System.Diagnostics.Debug.WriteLine($"Media session start failed: {task.Exception.GetBaseException().Message}");
            }, TaskScheduler.Default);
            services.GetRequiredService<AudioSpectrumService>().Start();

            var fullscreen = services.GetRequiredService<FullscreenAvoidanceService>();
            fullscreen.ContextChanged += context =>
                Dispatcher.BeginInvoke(() => island.SetFullscreenAvoidance(context));
            services.GetRequiredService<LifePreferencesService>().Changed += () =>
                Dispatcher.BeginInvoke(() =>
                {
                    island.SetFullscreenAvoidance(fullscreen.Current);
                    _ = StartToastInboxAsync();
                    var currentPreferences = services.GetRequiredService<LifePreferencesService>().Load();
                    if (currentPreferences.TelemetryEnabled)
                    {
                        services.GetRequiredService<SystemTelemetryService>().Start();
                        foregroundFps.Start();
                    }
                    else
                        foregroundFps.Stop();
                });
            fullscreen.Start();

            if (services.GetRequiredService<LifePreferencesService>().Load().TelemetryEnabled)
            {
                services.GetRequiredService<SystemTelemetryService>().Start();
                foregroundFps.Start();
            }
        }
        services.GetRequiredService<ReminderService>().Start();
        StartupDiagnostic("startup-ready");
        if (e.Args.Contains("--open-main", StringComparer.Ordinal))
            Dispatcher.BeginInvoke(OpenMain);
        if (e.Args.Contains("--open-settings", StringComparer.Ordinal))
            Dispatcher.BeginInvoke(OpenLifeSettings);
    }

    async Task StartToastInboxAsync()
    {
        var provider = services!;
        var inbox = provider.GetRequiredService<SystemToastInboxService>();
        if (provider.GetRequiredService<LifePreferencesService>().Load().ToastInboxEnabled)
            await inbox.StartAsync();
        else
        {
            inbox.Stop();
            provider.GetRequiredService<LifeIslandWindow>().HideSystemToast();
        }
    }

    void OpenMain()
    {
        StartupDiagnostic("open-main-enter");
        CloseStandalonePage();
        if (openingMain) return;
        openingMain = true;
        try
        {
            if (main is null || !main.IsLoaded && !main.IsVisible)
            {
                main = services!.GetRequiredService<LifeMainWindow>();
                main.Closed += (_, _) => main = null;
            }
            if (!main.IsVisible) main.Show();
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            main.Activate();
            main.Focus();
            StartupDiagnostic($"main-visible={main.IsVisible}; loaded={main.IsLoaded}; state={main.WindowState}; bounds={main.Left},{main.Top},{main.Width},{main.Height}");
        }
        finally { openingMain = false; }
    }

    public void OpenLifeSettings()
    {
        var page = services!.GetRequiredService<LifeSettingsWindow>();
        OpenStandalonePage(page);
        StartupDiagnostic($"settings-visible={page.IsVisible}; loaded={page.IsLoaded}; state={page.WindowState}; bounds={page.Left},{page.Top},{page.Width},{page.Height}");
    }

    public void OpenNaming()
    {
        CloseStandalonePage();
        services!.GetRequiredService<LifeIslandWindow>().OpenNamingTool();
    }

    public void OpenLifeManagement(ItemNavigationTarget? target = null)
    {
        var page = services!.GetRequiredService<LifeManagementWindow>();
        if (target is not null) page.OpenItem(target);
        OpenStandalonePage(page);
    }

    void OpenLifeReports()
    {
        var data = services!.GetRequiredService<LifeDataService>();
        var runtime = LifeDataStoreRuntimeRegistry.GetOrCreate(data.DatabasePath);
        OpenStandalonePage(new HistoryReportWindow(new HistoryReportService(runtime.WriteQueue), services!.GetRequiredService<ChronoIsle.App.Services.Sync.Day21HabitClient>()));
    }

    void OpenLifeRecommendations()
    {
        var page = services!.GetRequiredService<LifeManagementWindow>();
        page.OpenRecommendations();
        OpenStandalonePage(page);
    }

    void OpenStandalonePage(Window page)
    {
        services!.GetRequiredService<LifeIslandWindow>().CollapsePanel();
        var shouldRestoreMain = main?.IsVisible == true || restoreMainAfterStandalonePage;
        CloseStandalonePage();
        if (main?.IsVisible == true) main.Hide();

        standalonePage = page;
        restoreMainAfterStandalonePage = shouldRestoreMain;
        page.Closed += (_, _) =>
        {
            if (!ReferenceEquals(standalonePage, page)) return;
            standalonePage = null;
            var restoreMain = restoreMainAfterStandalonePage;
            restoreMainAfterStandalonePage = false;
            if (restoreMain) OpenMain();
        };
        page.Show();
        page.Activate();
    }

    void CloseStandalonePage()
    {
        if (standalonePage is not { } page) return;
        standalonePage = null;
        restoreMainAfterStandalonePage = false;
        page.Close();
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChronoIsle");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "life-assistant-errors.log"), $"{DateTime.Now:O}{Environment.NewLine}{e.Exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
        e.Handled = true;
    }

    static void StartupDiagnostic(string message)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChronoIsle");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "startup-diagnostics.log"), $"{DateTimeOffset.Now:O} | {message}{Environment.NewLine}");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            smesSyncTimer?.Stop();
            smesSyncLifetime.Cancel();
            smesSyncLifetime.Dispose();
            (services?.GetService<ReminderService>() as IDisposable)?.Dispose();
            (services?.GetService<LifeTrayService>() as IDisposable)?.Dispose();
            (services as IDisposable)?.Dispose();
        }
        finally
        {
            instanceMutex?.Dispose();
            instanceMutex = null;
            base.OnExit(e);
        }
    }

    readonly CancellationTokenSource smesSyncLifetime = new();
    DispatcherTimer? smesSyncTimer;

    void StartSmesSync()
    {
        var store = services!.GetRequiredService<ChronoIsle.App.Services.Sync.SmesWorkItemStore>();
        var token = smesSyncLifetime.Token;
        services!.GetRequiredService<ChronoIsle.App.Services.Sync.CloudAccountClient>().SignedIn +=
            async (_, _) => await store.SynchronizeAutomaticallyAsync(token);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            timer.Interval = TimeSpan.FromMinutes(5);
            await store.SynchronizeAutomaticallyAsync(token);
            if (!token.IsCancellationRequested) timer.Start();
        };
        smesSyncTimer = timer;
        timer.Start();
    }
}
