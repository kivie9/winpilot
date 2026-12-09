using System.IO;
using System.Threading;
using System.Windows;
using WinPilot.App.Services;
using WinPilot.Core.Models;
using WinPilot.Core.Services;
using Application = System.Windows.Application;

namespace WinPilot.App;

public partial class App : Application
{
    private const string MutexName = @"Local\WinPilot_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\WinPilot_ActivateWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _appCts;
    private readonly SemaphoreSlim _remoteLeaseSyncGate = new(1, 1);
    private IDisposable? _trayRemoteLease;

    private ConfigService _configService = null!;
    private ActivityLogger _logger = null!;
    private WindowsStartupManager _startupManager = null!;
    private WindowsScheduledTaskService _taskService = null!;
    private AppLauncherService _launcher = null!;
    private TelegramNotificationService _telegram = null!;
    private WebhookNotificationService _webhooks = null!;
    private VmwareService _vmware = null!;
    private AutomationOrchestrator _orchestrator = null!;
    private TelegramCommandListener _commandListener = null!;
    private WindowsRemoteSystemController _systemController = null!;
    private SystemResourceMonitor _resourceMonitor = null!;

    private TrayIconService? _trayService;
    private ShutdownListenerWindow? _shutdownListener;
    private MainWindow? _mainWindow;
    private AppConfig _config = null!;

    public bool IsShuttingDownExplicitly { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, WindowsScheduledTaskService.WakePingArgument, StringComparison.OrdinalIgnoreCase)))
        {
            Shutdown();
            return;
        }

        if (e.Args.Any(a => string.Equals(a, UnlockCredentialElevationHelper.SaveCredArgument, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = UnlockCredentialElevationHelper.HandleElevatedSaveArgs(e.Args);
            Shutdown();
            return;
        }

        if (e.Args.Any(a => string.Equals(a, UnlockCredentialElevationHelper.ClearCredArgument, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = UnlockCredentialElevationHelper.HandleElevatedClearArgs(e.Args);
            Shutdown();
            return;
        }

        if (e.Args.Any(a => string.Equals(a, RdpLoopbackUnlockWorker.WorkerArgument, StringComparison.OrdinalIgnoreCase)))
        {
            string? configPathArg = ParseArgumentValue(e.Args, WindowsScheduledTaskService.ConfigArgument);
            string? resultPathArg = ParseArgumentValue(e.Args, RdpLoopbackUnlockWorker.ResultArgument);
            Environment.ExitCode = RdpLoopbackUnlockWorker.RunFromArgs(configPathArg, resultPathArg);
            Shutdown();
            return;
        }

        bool isBootNotify = e.Args.Any(a =>
            string.Equals(a, WindowsStartupManager.BootNotifyArgument, StringComparison.OrdinalIgnoreCase));

        if (isBootNotify)
        {
            string? configPathArg = ParseArgumentValue(e.Args, WindowsScheduledTaskService.ConfigArgument);
            await RunHeadlessBootNotifyAsync(configPathArg);
            Shutdown();
            return;
        }

        bool isRemoteAgent = e.Args.Any(a =>
            string.Equals(a, WindowsScheduledTaskService.RemoteAgentArgument, StringComparison.OrdinalIgnoreCase));

        if (isRemoteAgent)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string? configPathArg = ParseArgumentValue(e.Args, WindowsScheduledTaskService.ConfigArgument);
            await RunHeadlessRemoteAgentAsync(configPathArg);
            Shutdown();
            return;
        }

        bool isUninstall = e.Args.Any(a =>
            string.Equals(a, WindowsUninstallService.UninstallArgument, StringComparison.OrdinalIgnoreCase));

        if (isUninstall)
        {
            bool silent = e.Args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));
            RunUninstallAndExit(silent);
            Shutdown();
            return;
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the existing tray instance to bring its window to the foreground.
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ActivateEventName);
                evt.Set();
            }
            catch
            {
                // Ignore if already exiting.
            }

            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _appCts = new CancellationTokenSource();

        _configService = new ConfigService();
        _logger = new ActivityLogger();
        _logger.LoadTodayLogsFromDisk();
        _startupManager = new WindowsStartupManager();
        _taskService = new WindowsScheduledTaskService();
        _launcher = new AppLauncherService(_logger);
        _telegram = new TelegramNotificationService(logger: _logger);
        _webhooks = new WebhookNotificationService(logger: _logger);
        _vmware = new VmwareService(_logger);
        _orchestrator = new AutomationOrchestrator(_configService, _launcher, _telegram, _logger, _webhooks, vmware: _vmware);
        _systemController = new WindowsRemoteSystemController(
            ScreenCaptureHelper.CaptureScreenPng,
            unlockHandler: (passcode, ct) => SystemAgentPipeClient.RequestUnlockAsync(passcode, ct));
        _commandListener = new TelegramCommandListener(
            () => _config,
            _orchestrator,
            _logger,
            systemController: _systemController,
            offsetStoreDirectory: _configService.ConfigDirectory);
        _resourceMonitor = new SystemResourceMonitor(
            () => _config,
            _systemController,
            _orchestrator,
            _logger);

        _config = _configService.Load();
        _logger.RetentionDays = _config.General.LogRetentionDays;
        int prunedLogs = _logger.PruneOldLogs();
        if (prunedLogs > 0)
        {
            _logger.Info(LogCategory.System, $"Đã tự động dọn {prunedLogs} tệp nhật ký cũ hơn {_config.General.LogRetentionDays} ngày.");
        }
        _resourceMonitor.Start(_appCts.Token);
        _ = SyncRemoteCommandListenerAsync();

        // Keep Registry startup path synchronized if enabled.
        try
        {
            if (_config.General.AutoStartWithWindows && Environment.ProcessPath is string exePath)
            {
                _startupManager.SetEnabled(true, exePath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory.Settings, $"Không thể đồng bộ Registry Startup: {ex.Message}");
        }

        // Register WinPilot in Windows Settings -> Apps (HKCU, no elevation needed).
        try
        {
            if (Environment.ProcessPath is string uninstallExePath)
            {
                string? appVersion = typeof(App).Assembly.GetName().Version?.ToString(3);
                WindowsUninstallService.RegisterUninstallEntry(uninstallExePath, appVersion);
            }
        }
        catch
        {
            // Best-effort uninstall registration.
        }

        _shutdownListener = new ShutdownListenerWindow(() => _config, _orchestrator, _logger);

        _trayService = new TrayIconService();
        _trayService.UpdateState(_config);
        _trayService.OpenDashboardRequested += ShowMainWindow;
        _trayService.RunStartupAppsRequested += profileId => _ = RunStartupNowAsync(isBoot: false, profileId);
        _trayService.TestStartupTelegramRequested += () => _ = TestStartupTelegramAsync();
        _trayService.TestShutdownTelegramRequested += () => _ = Task.Run(() => _orchestrator.ExecuteShutdownNotificationSync(_config, ShutdownEventKind.Simulated));
        _trayService.ExitRequested += ExitApplication;

        _orchestrator.StateChanged += () => Dispatcher.InvokeAsync(() => _trayService?.UpdateState(_config));

        StartActivationListener(_appCts.Token);

        bool isStartupLaunch = e.Args.Any(a =>
            string.Equals(a, WindowsStartupManager.StartupArgument, StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow(
            _config,
            _configService,
            _logger,
            _startupManager,
            _taskService,
            _launcher,
            _telegram,
            _webhooks,
            _vmware,
            _orchestrator,
            _commandListener,
            _resourceMonitor,
            SyncRemoteCommandListenerAsync,
            () => _trayService?.UpdateState(_config),
            () => IsShuttingDownExplicitly,
            ExitApplication);

        if (isStartupLaunch && _config.General.StartMinimizedToTray)
        {
            _logger.Info(LogCategory.System, "WinPilot khởi động ở chế độ nền (System Tray).");
        }
        else
        {
            ShowMainWindow();
        }

        _ = RunStartupAndFlushPendingAsync(isStartupLaunch);
    }

    private async Task RunStartupAndFlushPendingAsync(bool isStartupLaunch)
    {
        if (isStartupLaunch || !_config.General.RunStartupTasksOnlyWithStartupArg)
        {
            await RunStartupNowAsync(isStartupLaunch);
        }

        try
        {
            await _orchestrator.FlushPendingNotificationsAsync(_config, _appCts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory.Telegram, $"Lỗi gửi bù tin nhắn tồn đọng: {ex.Message}");
        }
    }

    private void StartActivationListener(CancellationToken token)
    {
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(new[] { _activateEvent, token.WaitHandle });
                if (signaled == 0)
                {
                    Dispatcher.Invoke(ShowMainWindow);
                }
                else
                {
                    break;
                }
            }
        }, token);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.WindowState = WindowState.Maximized;
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Maximized;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    private async Task RunStartupNowAsync(bool isBoot, string? profileId = null)
    {
        try
        {
            await _orchestrator.RunStartupWorkflowAsync(_config, isBoot, profileId, _appCts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(LogCategory.System, $"Lỗi chạy quy trình khởi động: {ex.Message}");
        }
    }

    private async Task TestStartupTelegramAsync()
    {
        var enabledNames = _config.StartupApps
            .Where(a => a.ProfileId == _config.ActiveProfileId && a.Enabled)
            .Select(a => a.Name)
            .ToList();
        var result = await _orchestrator.SendStartupTelegramAsync(
            _config,
            enabledNames,
            recordOfflineJournal: false);
        _trayService?.ShowBalloon(
            result.AllSucceeded ? "Telegram thành công" : "Telegram có lỗi",
            result.Summary,
            result.AllSucceeded ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
    }

    private static string? ParseArgumentValue(string[] args, string flagName)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private async Task RunHeadlessBootNotifyAsync(string? configPathArg)
    {
        var configService = new ConfigService(configPathArg, preserveExistingUserSecrets: true);
        string configDir = configService.ConfigDirectory;
        var logger = new ActivityLogger(Path.Combine(configDir, "logs"));
        var pendingStore = new PendingNotificationStore(Path.Combine(configDir, "pending-notifications.json"));
        var offlineJournal = new OfflineEventJournal(Path.Combine(configDir, OfflineEventJournal.DefaultFileName));

        var config = configService.Load();
        logger.RetentionDays = config.General.LogRetentionDays;
        logger.PruneOldLogs();
        if (!config.Telegram.Enabled || !config.Telegram.NotifyOnStartup)
        {
            return;
        }

        bool isForcedTest = BootNotifyCoordinator.ConsumeForceRunFlag(configDir);
        string bootSessionId = BootNotifyCoordinator.GetCurrentBootSessionId();

        using var bootLock = await BootNotifyCoordinator.AcquireLockAsync(
            configDir,
            TimeSpan.FromSeconds(15),
            CancellationToken.None);

        if (bootLock is null && !isForcedTest)
        {
            logger.Info(LogCategory.System, "Một tiến trình thông báo bật máy khác đang chạy, bỏ qua phiên trùng.");
            return;
        }

        if (!isForcedTest && BootNotifyCoordinator.WasSentForBoot(configDir, bootSessionId))
        {
            logger.Info(LogCategory.Telegram, $"Thông báo bật máy cho phiên ({bootSessionId}) đã được gửi trước đó, bỏ qua gửi trùng.");
            return;
        }

        logger.Info(LogCategory.System, isForcedTest
            ? $"WinPilot (--boot-notify) đang chạy thử thông báo dưới quyền SYSTEM ({bootSessionId})..."
            : $"WinPilot (--boot-notify) đang gửi thông báo bật máy trước khi đăng nhập ({bootSessionId})...");

        var telegram = new TelegramNotificationService(logger: logger);
        var webhooks = new WebhookNotificationService(logger: logger);
        var launcher = new AppLauncherService(logger);
        var vmware = new VmwareService(logger);
        var orchestrator = new AutomationOrchestrator(
            configService,
            launcher,
            telegram,
            logger,
            webhooks,
            vmware: vmware,
            pendingStore: pendingStore,
            offlineJournal: offlineJournal);

        int waitSeconds = Math.Max(config.General.NetworkWaitTimeoutSeconds, 300);
        try
        {
            var appNames = config.StartupApps
                .Where(a => a.ProfileId == config.ActiveProfileId && a.Enabled)
                .OrderBy(a => a.Order)
                .Select(a => a.Name)
                .Concat(config.Vmware.AutoStartEnabled
                    ? config.Vmware.Vms
                        .Where(v => v.Enabled)
                        .OrderBy(v => v.Order)
                        .Select(v => $"[VM] {v.Name}")
                    : Enumerable.Empty<string>())
                .ToList();

            string effectiveUser = BootNotifyCoordinator.ResolveEffectiveUserName(config, configService.ConfigFilePath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(waitSeconds + 30));
            var result = await orchestrator.SendStartupTelegramAsync(
                config,
                appNames,
                cts.Token,
                scheduleOfflineRecovery: false,
                networkWaitTimeoutOverrideSeconds: waitSeconds,
                persistStats: false,
                userNameOverride: effectiveUser,
                bootSessionId: isForcedTest ? null : bootSessionId,
                recordOfflineJournal: !isForcedTest);

            if (result.AllSucceeded && !isForcedTest)
            {
                BootNotifyCoordinator.MarkSentForBoot(configDir, bootSessionId);
                pendingStore.RemoveStartupByBootSessionId(bootSessionId);
            }
        }
        catch (Exception ex)
        {
            logger.Error(LogCategory.System, $"Lỗi --boot-notify: {ex.Message}");
        }
    }

    private async Task SyncRemoteCommandListenerAsync()
    {
        await _remoteLeaseSyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            string token = (_config.Telegram.BotToken ?? string.Empty).Trim();
            bool wantPoll = _config.Telegram.Enabled &&
                            _config.Telegram.EnableRemoteCommands &&
                            !string.IsNullOrWhiteSpace(token);

            if (wantPoll)
            {
                // Claim the tray lease first so any running SYSTEM remote agent yields immediately.
                _trayRemoteLease ??= RemoteAgentCoordinator.TryAcquireExclusiveLock(
                    _configService.ConfigDirectory,
                    RemoteAgentCoordinator.TrayRemoteLockFileName);

                if (RemoteAgentCoordinator.IsLockHeld(
                        _configService.ConfigDirectory,
                        RemoteAgentCoordinator.AgentPollingLockFileName))
                {
                    await RemoteAgentCoordinator.WaitForLockReleaseAsync(
                        _configService.ConfigDirectory,
                        RemoteAgentCoordinator.AgentPollingLockFileName,
                        TimeSpan.FromSeconds(2.5),
                        _appCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                }

                _commandListener.SyncState();
            }
            else
            {
                _commandListener.SyncState();
                _trayRemoteLease?.Dispose();
                _trayRemoteLease = null;
            }
        }
        finally
        {
            _remoteLeaseSyncGate.Release();
        }
    }

    private async Task RunHeadlessRemoteAgentAsync(string? configPathArg)
    {
        var configService = new ConfigService(configPathArg, preserveExistingUserSecrets: true);
        string configDir = configService.ConfigDirectory;

        using var instanceLock = RemoteAgentCoordinator.TryAcquireExclusiveLock(
            configDir,
            RemoteAgentCoordinator.AgentInstanceLockFileName);
        if (instanceLock is null)
        {
            return;
        }

        var logger = new ActivityLogger(Path.Combine(configDir, "logs"));
        logger.LoadTodayLogsFromDisk();

        var telegram = new TelegramNotificationService(logger: logger);
        var webhooks = new WebhookNotificationService(logger: logger);
        var launcher = new AppLauncherService(logger);
        var vmware = new VmwareService(logger);
        var pendingStore = new PendingNotificationStore(Path.Combine(configDir, "pending-notifications.json"));
        var offlineJournal = new OfflineEventJournal(Path.Combine(configDir, OfflineEventJournal.DefaultFileName));
        var orchestrator = new AutomationOrchestrator(
            configService,
            launcher,
            telegram,
            logger,
            webhooks,
            vmware: vmware,
            pendingStore: pendingStore,
            offlineJournal: offlineJournal);

        AppConfig currentConfig = configService.Load();
        logger.RetentionDays = currentConfig.General.LogRetentionDays;
        logger.PruneOldLogs();
        DateTime lastConfigWriteUtc = GetFileLastWriteUtc(configService.ConfigFilePath);
        var agentUnlockRateLimiter = new UnlockRateLimiter();
        using var unlockGate = new SemaphoreSlim(1, 1);

        async Task<(bool Success, string Detail)> ExecuteSystemUnlockAsync(string passcode, CancellationToken ct)
        {
            await unlockGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                DateTime latestWriteUtc = GetFileLastWriteUtc(configService.ConfigFilePath);
                if (latestWriteUtc != lastConfigWriteUtc)
                {
                    lastConfigWriteUtc = latestWriteUtc;
                    currentConfig = configService.Load();
                }

                var unlockCfg = currentConfig.RemoteUnlock;
                if (!unlockCfg.Enabled)
                {
                    return (false, "🔒 Tính năng mở khóa từ xa (/unlock) hiện đang tắt.");
                }

                var (allowed, remainingLockout) = agentUnlockRateLimiter.CheckAllowed();
                if (!allowed)
                {
                    int mins = Math.Max(1, (int)Math.Ceiling(remainingLockout.TotalMinutes));
                    return (false, $"🚫 Lệnh /unlock đang bị tạm khóa. Vui lòng thử lại sau khoảng {mins} phút.");
                }

                if (!WinPilot.Core.Security.UnlockPasscodeHasher.Verify(passcode, unlockCfg.PasscodeHash))
                {
                    var (justLockedOut, remainingAttempts, lockoutDuration) = agentUnlockRateLimiter.RecordFailure();
                    logger.Warning(LogCategory.System, $"Từ chối yêu cầu mở khóa do sai mã bảo vệ (còn {remainingAttempts} lần).");
                    if (justLockedOut)
                    {
                        int mins = Math.Max(1, (int)Math.Ceiling(lockoutDuration.TotalMinutes));
                        return (false, $"🚨 Nhập sai mã mở khóa quá nhiều lần! Đã tạm khóa trong {mins} phút.");
                    }

                    return (false, $"❌ Sai mã mở khóa (còn {remainingAttempts} lần thử).");
                }

                agentUnlockRateLimiter.Reset();
                string exePath = Environment.ProcessPath ?? string.Empty;
                logger.Info(LogCategory.System, "Đang thực thi mở khóa màn hình qua RDP loopback (SYSTEM)...");
                var result = await RdpLoopbackUnlockWorker.SpawnWorkerAsync(exePath, configService.ConfigFilePath, ct)
                    .ConfigureAwait(false);

                if (result.Success)
                {
                    logger.Success(LogCategory.System, result.Detail);
                }
                else
                {
                    logger.Warning(LogCategory.System, result.Detail);
                }

                return result;
            }
            finally
            {
                unlockGate.Release();
            }
        }

        using var listener = new TelegramCommandListener(
            () => currentConfig,
            orchestrator,
            logger,
            systemController: new WindowsRemoteSystemController(
                screenCapturer: null,
                unlockHandler: ExecuteSystemUnlockAsync),
            isPreLogonMode: true,
            userNameProvider: () => BootNotifyCoordinator.ResolveEffectiveUserName(currentConfig, configService.ConfigFilePath),
            offsetStoreDirectory: configDir);

        using var agentCts = new CancellationTokenSource();
        void OnProcessExit(object? s, EventArgs ev) => agentCts.Cancel();
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        var pipeServer = new SystemAgentPipeServer(
            () => BootNotifyCoordinator.ResolveEffectiveUserName(currentConfig, configService.ConfigFilePath),
            ExecuteSystemUnlockAsync,
            logger);
        Task pipeServerTask = pipeServer.RunAsync(agentCts.Token);

        IDisposable? pollingLease = null;
        try
        {
            while (!agentCts.IsCancellationRequested)
            {
                DateTime latestWriteUtc = GetFileLastWriteUtc(configService.ConfigFilePath);
                bool configChanged = latestWriteUtc != lastConfigWriteUtc;
                if (configChanged)
                {
                    lastConfigWriteUtc = latestWriteUtc;
                    currentConfig = configService.Load();
                }

                if (!currentConfig.Telegram.EnablePreLogonRemoteCommands && !currentConfig.RemoteUnlock.Enabled)
                {
                    if (pollingLease is not null)
                    {
                        listener.Stop("Đang tắt");
                        pollingLease.Dispose();
                        pollingLease = null;
                    }
                    logger.Info(LogCategory.Telegram, "WinPilot (--remote-agent) dừng vì chế độ chạy trước mở khóa và mở khóa từ xa đều đã tắt.");
                    break;
                }

                bool trayActive = RemoteAgentCoordinator.IsLockHeld(
                    configDir,
                    RemoteAgentCoordinator.TrayRemoteLockFileName);

                bool shouldPoll = !trayActive &&
                                  currentConfig.Telegram.EnablePreLogonRemoteCommands &&
                                  currentConfig.Telegram.Enabled &&
                                  currentConfig.Telegram.EnableRemoteCommands &&
                                  !string.IsNullOrWhiteSpace(currentConfig.Telegram.BotToken);

                if (shouldPoll)
                {
                    if (pollingLease is null)
                    {
                        pollingLease = RemoteAgentCoordinator.TryAcquireExclusiveLock(
                            configDir,
                            RemoteAgentCoordinator.AgentPollingLockFileName);
                        if (pollingLease is not null)
                        {
                            logger.LoadTodayLogsFromDisk();
                            listener.SyncState();
                            logger.Info(LogCategory.Telegram, "WinPilot (--remote-agent) đang lắng nghe lệnh Telegram trước khi mở khóa (SYSTEM).");
                        }
                    }
                    else if (configChanged)
                    {
                        listener.SyncState();
                    }
                }
                else if (pollingLease is not null)
                {
                    listener.Stop(trayActive ? "Đang nhường khay hệ thống" : "Đang tạm dừng");
                    pollingLease.Dispose();
                    pollingLease = null;
                    logger.Info(
                        LogCategory.Telegram,
                        trayActive
                            ? "Phát hiện WinPilot khay hệ thống đang hoạt động — tạm nhường quyền lắng nghe Telegram."
                            : "Tạm dừng lắng nghe lệnh Telegram trước mở khóa theo cấu hình.");
                }

                try
                {
                    await Task.Delay(500, agentCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (agentCts.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            agentCts.Cancel();
            listener.Stop();
            pollingLease?.Dispose();
            try { await pipeServerTask.ConfigureAwait(false); } catch { /* ignore */ }
        }
    }

    private static DateTime GetFileLastWriteUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static void RunUninstallAndExit(bool silent)
    {
        if (!silent)
        {
            var confirm = System.Windows.Forms.MessageBox.Show(
                "Bạn có chắc muốn gỡ cài đặt hoàn toàn WinPilot?\n\n" +
                "Thao tác này sẽ tự động:\n" +
                "• Dừng mọi tiến trình nền (kể cả chế độ trước khi mở khóa)\n" +
                "• Xóa toàn bộ tác vụ trong Task Scheduler & Registry khởi động cùng Windows\n" +
                "• Xóa mục WinPilot khỏi Windows Apps\n" +
                "• Xóa cấu hình, nhật ký và tệp chương trình WinPilot",
                "Gỡ cài đặt WinPilot",
                System.Windows.Forms.MessageBoxButtons.YesNo,
                System.Windows.Forms.MessageBoxIcon.Warning,
                System.Windows.Forms.MessageBoxDefaultButton.Button2);

            if (confirm != System.Windows.Forms.DialogResult.Yes)
            {
                return;
            }
        }

        try
        {
            var res = WindowsUninstallService.ExecuteUninstall(new UninstallOptions(
                CurrentExecutablePath: Environment.ProcessPath ?? string.Empty,
                DeleteUserData: true,
                DeleteBinaries: true));

            if (!silent)
            {
                string note = res.PreservedDevelopmentBinaries
                    ? "\n\n(Phát hiện thư mục mã nguồn/build phát triển nên các tệp .exe trong thư mục dev được giữ lại.)"
                    : string.Empty;

                System.Windows.Forms.MessageBox.Show(
                    "Đã gỡ cài đặt WinPilot sạch sẽ khỏi hệ thống." + note,
                    "Gỡ cài đặt hoàn tất",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                System.Windows.Forms.MessageBox.Show(
                    $"Không thể hoàn tất gỡ cài đặt:\n{ex.Message}",
                    "Lỗi gỡ cài đặt WinPilot",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
            }
        }
    }

    private void ExitApplication()
    {
        IsShuttingDownExplicitly = true;
        _appCts?.Cancel();
        _resourceMonitor.Dispose();
        _commandListener.Dispose();
        _trayRemoteLease?.Dispose();
        _trayRemoteLease = null;
        _remoteLeaseSyncGate.Dispose();
        _trayService?.Dispose();
        _shutdownListener?.Dispose();
        _activateEvent?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
