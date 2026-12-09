using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

/// <summary>
/// Coordinates startup app launching, condition checks, parallel/shutdown Telegram & webhook notifications.
/// </summary>
public sealed class AutomationOrchestrator
{
    private readonly ConfigService _configService;
    private readonly AppLauncherService _launcher;
    private readonly TelegramNotificationService _telegram;
    private readonly ActivityLogger _logger;
    private readonly WebhookNotificationService _webhooks;
    private readonly ConditionEvaluator _conditions;
    private readonly VmwareService _vmware;
    private readonly PendingNotificationStore _pendingStore;
    private readonly OfflineEventJournal _offlineJournal;
    private readonly Func<string> _bootSessionIdProvider;
    private readonly Func<UncleanShutdownInfo?> _uncleanShutdownProvider;
    private readonly ConcurrentDictionary<string, byte> _activeRecoveryIds = new(StringComparer.Ordinal);
    private int _shutdownGuard;

    public string LastStartupStatus { get; private set; } = "Chưa chạy phiên nào";
    public DateTime? LastStartupRunAt { get; private set; }
    public string LastShutdownStatus { get; private set; } = "Đang lắng nghe sự kiện tắt máy";

    public event Action? StateChanged;

    public AutomationOrchestrator(
        ConfigService configService,
        AppLauncherService launcher,
        TelegramNotificationService telegram,
        ActivityLogger logger,
        WebhookNotificationService? webhooks = null,
        ConditionEvaluator? conditions = null,
        VmwareService? vmware = null,
        PendingNotificationStore? pendingStore = null,
        Func<string>? bootSessionIdProvider = null,
        OfflineEventJournal? offlineJournal = null,
        Func<UncleanShutdownInfo?>? uncleanShutdownProvider = null)
    {
        _configService = configService;
        _launcher = launcher;
        _telegram = telegram;
        _logger = logger;
        _webhooks = webhooks ?? new WebhookNotificationService(logger: logger);
        _conditions = conditions ?? new ConditionEvaluator();
        _vmware = vmware ?? new VmwareService(logger);
        _pendingStore = pendingStore ?? new PendingNotificationStore(
            Path.Combine(configService.ConfigDirectory, "pending-notifications.json"));
        _bootSessionIdProvider = bootSessionIdProvider ?? (() => BootNotifyCoordinator.GetCurrentBootSessionId());
        _offlineJournal = offlineJournal ?? new OfflineEventJournal(
            Path.Combine(configService.ConfigDirectory, OfflineEventJournal.DefaultFileName));
        _uncleanShutdownProvider = uncleanShutdownProvider ??
            (() => UncleanShutdownDetector.DetectCurrentBootUncleanShutdown(configService.ConfigDirectory));
    }

    public async Task RunStartupWorkflowAsync(
        AppConfig config,
        bool isBootLaunch,
        string? profileIdOverride = null,
        CancellationToken cancellationToken = default)
    {
        string targetProfileId = profileIdOverride ?? config.ActiveProfileId;
        string profileName = config.Profiles.FirstOrDefault(p => p.Id == targetProfileId)?.Name ?? "Mặc định";

        _logger.Info(LogCategory.System, isBootLaunch
            ? $"WinPilot khởi động cùng Windows (Profile: {profileName}) — bắt đầu quy trình tự động."
            : $"Đang chạy quy trình khởi động (Profile: {profileName}).");

        if (isBootLaunch && config.General.StartupDelaySeconds > 0)
        {
            _logger.Info(LogCategory.System, $"Đợi {config.General.StartupDelaySeconds}s để hệ thống ổn định...");
            await Task.Delay(TimeSpan.FromSeconds(config.General.StartupDelaySeconds), cancellationToken)
                .ConfigureAwait(false);
        }

        bool allowLaunching = true;
        string? skippedConditionReason = null;
        if (isBootLaunch)
        {
            var cond = await EvaluateBootConditionsWithWifiWaitAsync(config, cancellationToken).ConfigureAwait(false);
            if (!cond.Allowed)
            {
                _logger.Warning(LogCategory.System, $"Bỏ qua mở ứng dụng do điều kiện chưa đạt: {cond.Reason}");
                allowLaunching = false;
                skippedConditionReason = cond.Reason;
            }
        }

        var profileApps = config.StartupApps
            .Where(a => a.ProfileId == targetProfileId)
            .OrderBy(a => a.Order)
            .ToList();

        var enabledApps = allowLaunching
            ? profileApps.Where(a => a.Enabled).ToList()
            : new List<StartupAppEntry>();
        var enabledVms = allowLaunching && config.Vmware.AutoStartEnabled
            ? config.Vmware.Vms.Where(v => v.Enabled).OrderBy(v => v.Order).ToList()
            : new List<VmwareVmEntry>();

        StartupLaunchSummary launchSummary;
        VmBatchSummary vmSummary;
        NotificationBatchResult? notifyResult = null;
        NotificationBatchResult? logonUnlockResult = null;
        bool alreadyNotifiedPreLogon = false;

        bool canAttemptTelegram = config.Telegram.Enabled &&
            (config.Telegram.NotifyOnStartup || (isBootLaunch && config.Telegram.NotifyOnUnlock));
        string? currentBootSessionId = isBootLaunch ? _bootSessionIdProvider() : null;

        if (canAttemptTelegram && config.Telegram.StartupSendMode == StartupNotificationMode.ParallelImmediate)
        {
            var initialNames = enabledApps.Select(a => a.Name)
                .Concat(enabledVms.Select(v => $"[VM] {v.Name}"))
                .ToList();

            Task<StartupLaunchSummary> launchTask = allowLaunching
                ? _launcher.LaunchEnabledAppsAsync(profileApps, cancellationToken)
                : Task.FromResult(new StartupLaunchSummary(0, 0, 0, 0, Array.Empty<AppLaunchItemResult>()));

            Task<VmBatchSummary> vmTask = allowLaunching
                ? _vmware.StartEnabledVmsAsync(config.Vmware, cancellationToken)
                : Task.FromResult(new VmBatchSummary(0, 0, 0, Array.Empty<VmLaunchResult>()));

            var notifyTask = SendBootAwareStartupTelegramAsync(
                config,
                initialNames,
                isBootLaunch,
                currentBootSessionId,
                cancellationToken);

            await Task.WhenAll(launchTask, vmTask, notifyTask).ConfigureAwait(false);
            launchSummary = await launchTask.ConfigureAwait(false);
            vmSummary = await vmTask.ConfigureAwait(false);
            (notifyResult, alreadyNotifiedPreLogon, logonUnlockResult) = await notifyTask.ConfigureAwait(false);
        }
        else
        {
            if (allowLaunching)
            {
                var launchTask = _launcher.LaunchEnabledAppsAsync(profileApps, cancellationToken);
                var vmTask = _vmware.StartEnabledVmsAsync(config.Vmware, cancellationToken);
                await Task.WhenAll(launchTask, vmTask).ConfigureAwait(false);

                launchSummary = await launchTask.ConfigureAwait(false);
                vmSummary = await vmTask.ConfigureAwait(false);
            }
            else
            {
                launchSummary = new StartupLaunchSummary(0, 0, 0, 0, Array.Empty<AppLaunchItemResult>());
                vmSummary = new VmBatchSummary(0, 0, 0, Array.Empty<VmLaunchResult>());
            }

            if (canAttemptTelegram)
            {
                var launchedNames = launchSummary.Results
                    .Where(r => r.Outcome is LaunchOutcome.Launched or LaunchOutcome.SkippedAlreadyRunning)
                    .Select(r => $"{r.App.Name} ({(r.Outcome == LaunchOutcome.Launched ? "Đã mở" : "Đang chạy")})")
                    .Concat(vmSummary.Results
                        .Where(r => r.Outcome is VmLaunchOutcome.Started or VmLaunchOutcome.SkippedAlreadyRunning)
                        .Select(r => $"[VM] {r.Vm.Name} ({(r.Outcome == VmLaunchOutcome.Started ? "Đã bật" : "Đang chạy")})"))
                    .ToList();

                (notifyResult, alreadyNotifiedPreLogon, logonUnlockResult) = await SendBootAwareStartupTelegramAsync(
                        config,
                        launchedNames,
                        isBootLaunch,
                        currentBootSessionId,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        LastStartupRunAt = DateTime.Now;
        string appPart = skippedConditionReason is not null
            ? $"Bỏ qua app ({skippedConditionReason})"
            : $"Mở {launchSummary.LaunchedCount} app" +
              (launchSummary.SkippedCount > 0 ? $", bỏ qua {launchSummary.SkippedCount}" : "") +
              (launchSummary.FailedCount > 0 ? $", lỗi {launchSummary.FailedCount}" : "");

        string vmPart = (vmSummary.StartedCount + vmSummary.SkippedCount + vmSummary.FailedCount) > 0
            ? $" • VM: {vmSummary.StartedCount} bật" +
              (vmSummary.SkippedCount > 0 ? $", {vmSummary.SkippedCount} đang chạy" : "") +
              (vmSummary.FailedCount > 0 ? $", {vmSummary.FailedCount} lỗi" : "")
            : "";

        string tgPart;
        if (alreadyNotifiedPreLogon)
        {
            tgPart = logonUnlockResult is null
                ? "Telegram đã gửi trước đăng nhập"
                : logonUnlockResult.AllSucceeded
                    ? "Telegram đã gửi trước đăng nhập + Mở khóa OK"
                    : "Telegram đã gửi trước đăng nhập + Mở khóa lỗi";
        }
        else if (logonUnlockResult is not null)
        {
            tgPart = logonUnlockResult.AllSucceeded ? "Telegram Mở khóa OK" : "Telegram Mở khóa lỗi";
        }
        else
        {
            tgPart = notifyResult is null
                ? "Telegram tắt"
                : notifyResult.AllSucceeded ? "Telegram OK" : "Telegram lỗi";
        }

        LastStartupStatus = $"{appPart}{vmPart} • {tgPart} ({LastStartupRunAt:HH:mm:ss})";
        config.Stats.LastStartupRunAt = LastStartupRunAt;
        config.Stats.LastStartupSummary = LastStartupStatus;
        TryPersistStats(config);

        _logger.Info(LogCategory.System, $"Hoàn tất quy trình khởi động: {LastStartupStatus}");
        StateChanged?.Invoke();
    }

    private async Task<(NotificationBatchResult? Result, bool AlreadyNotifiedPreLogon, NotificationBatchResult? LogonUnlockResult)> SendBootAwareStartupTelegramAsync(
        AppConfig config,
        IReadOnlyList<string> appNames,
        bool isBootLaunch,
        string? bootSessionId,
        CancellationToken cancellationToken)
    {
        if (!config.Telegram.Enabled)
        {
            return (null, false, null);
        }

        if (!config.Telegram.NotifyOnStartup)
        {
            if (isBootLaunch && config.Telegram.NotifyOnUnlock)
            {
                var unlockRes = await ExecuteUnlockNotificationAsync(
                    config,
                    "Đã mở khóa / đăng nhập Windows",
                    appNames,
                    cancellationToken).ConfigureAwait(false);
                return (null, false, unlockRes);
            }

            return (null, false, null);
        }

        if (isBootLaunch && !string.IsNullOrWhiteSpace(bootSessionId))
        {
            string configDir = _configService.ConfigDirectory;
            if (BootNotifyCoordinator.WasSentForBoot(configDir, bootSessionId))
            {
                _logger.Info(LogCategory.Telegram, "Thông báo bật máy đã được gửi ở chế độ nền trước khi đăng nhập (--boot-notify), bỏ qua gửi trùng.");
                _pendingStore.RemoveStartupByBootSessionId(bootSessionId);
                _offlineJournal.RemoveStartupByBootSessionId(bootSessionId);
                NotificationBatchResult? unlockRes = config.Telegram.NotifyOnUnlock
                    ? await ExecuteUnlockNotificationAsync(
                        config,
                        "Đã mở khóa / đăng nhập Windows",
                        appNames,
                        cancellationToken).ConfigureAwait(false)
                    : null;
                return (null, true, unlockRes);
            }

            TimeSpan lockWait = TimeSpan.FromSeconds(Math.Clamp(config.General.NetworkWaitTimeoutSeconds + 30, 45, 330));
            using var bootLock = await BootNotifyCoordinator.AcquireLockAsync(configDir, lockWait, cancellationToken)
                .ConfigureAwait(false);

            if (BootNotifyCoordinator.WasSentForBoot(configDir, bootSessionId))
            {
                _logger.Info(LogCategory.Telegram, "Thông báo bật máy đã được gửi ở chế độ nền trước khi đăng nhập (--boot-notify), bỏ qua gửi trùng.");
                _pendingStore.RemoveStartupByBootSessionId(bootSessionId);
                _offlineJournal.RemoveStartupByBootSessionId(bootSessionId);
                NotificationBatchResult? unlockRes = config.Telegram.NotifyOnUnlock
                    ? await ExecuteUnlockNotificationAsync(
                        config,
                        "Đã mở khóa / đăng nhập Windows",
                        appNames,
                        cancellationToken).ConfigureAwait(false)
                    : null;
                return (null, true, unlockRes);
            }

            var bootResult = await SendStartupTelegramAsync(
                config,
                appNames,
                cancellationToken,
                bootSessionId: bootSessionId).ConfigureAwait(false);

            if (bootResult.AllSucceeded)
            {
                BootNotifyCoordinator.MarkSentForBoot(configDir, bootSessionId);
                _pendingStore.RemoveStartupByBootSessionId(bootSessionId);
            }

            return (bootResult, false, null);
        }

        var manualResult = await SendStartupTelegramAsync(config, appNames, cancellationToken).ConfigureAwait(false);
        return (manualResult, false, null);
    }

    public Task RunStartupWorkflowAsync(AppConfig config, bool isBootLaunch, CancellationToken cancellationToken) =>
        RunStartupWorkflowAsync(config, isBootLaunch, null, cancellationToken);

    public async Task<NotificationBatchResult> SendStartupTelegramAsync(
        AppConfig config,
        IReadOnlyList<string> appNames,
        CancellationToken cancellationToken = default,
        bool scheduleOfflineRecovery = true,
        int? networkWaitTimeoutOverrideSeconds = null,
        bool persistStats = true,
        string? userNameOverride = null,
        string? bootSessionId = null,
        bool recordOfflineJournal = true)
    {
        DateTimeOffset bootTime = DateTimeOffset.Now;
        string effectiveUserName = string.IsNullOrWhiteSpace(userNameOverride)
            ? Environment.UserName
            : userNameOverride;

        OfflineEventEntry? journalEntry = null;
        IReadOnlyList<OfflineEventEntry> priorEvents = Array.Empty<OfflineEventEntry>();
        UncleanShutdownInfo? uncleanShutdown = null;
        if (recordOfflineJournal && IsTelegramConfigured(config))
        {
            journalEntry = _offlineJournal.RecordAttempt(
                isStartup: true,
                eventLabel: "Khởi động máy",
                occurredAt: bootTime,
                bootSessionId: bootSessionId);
            priorEvents = _offlineJournal.LoadPriorUnsent(
                excludeId: journalEntry.Id,
                excludeBootSessionId: bootSessionId);

            if (config.Telegram.NotifyOnUncleanShutdown && !string.IsNullOrWhiteSpace(bootSessionId))
            {
                uncleanShutdown = _uncleanShutdownProvider();
                if (uncleanShutdown is not null)
                {
                    _logger.Warning(
                        LogCategory.System,
                        $"Phát hiện phiên trước máy tắt đột ngột (Kernel-Power Event 41, Record #{uncleanShutdown.RecordId} — {uncleanShutdown.CauseSummary}).");
                }
            }
        }

        string RenderNow()
        {
            string baseRendered = TemplateRenderer.Render(
                config.Telegram.StartupTemplate,
                new TemplateContext
                {
                    UserName = effectiveUserName,
                    Now = bootTime,
                    EventLabel = "Khởi động máy",
                    AppNames = appNames
                },
                config.Telegram.ParseMode);
            string withUnclean = UncleanShutdownDetector.AppendUncleanShutdownWarning(
                baseRendered,
                uncleanShutdown,
                config.Telegram.ParseMode);
            return OfflineEventJournal.AppendUnsentDigest(withUnclean, priorEvents, config.Telegram.ParseMode);
        }

        int waitTimeout = networkWaitTimeoutOverrideSeconds ?? config.General.NetworkWaitTimeoutSeconds;
        NotificationBatchResult result;
        try
        {
            result = await _telegram.SendWithNetworkRetryAsync(
                config.Telegram.BotToken,
                config.Telegram.GetEffectiveChatIds(),
                RenderNow,
                config.Telegram.ParseMode,
                waitTimeout,
                cancellationToken,
                config.Telegram.GetEffectiveTopicId(),
                GetQuickMenuMarkup(config)).ConfigureAwait(false);
        }
        catch (Exception ex) when (journalEntry is not null)
        {
            _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(null, ex));
            PersistUncleanShutdownOfflineIfAny(uncleanShutdown);
            _logger.Info(LogCategory.Telegram, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            throw;
        }

        string renderedFinal = RenderNow();
        await _webhooks.SendToAllAsync(
            config.ExtraWebhooks,
            isStartup: true,
            "Khởi động máy",
            renderedFinal,
            appNames,
            cancellationToken).ConfigureAwait(false);

        if (persistStats)
        {
            config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
            config.Stats.LastTelegramStatus = result.Summary;
            TryPersistStats(config);
        }

        if (result.AllSucceeded)
        {
            if (uncleanShutdown is not null)
            {
                UncleanShutdownDetector.MarkReported(_configService.ConfigDirectory, uncleanShutdown.RecordId);
            }
            MarkDeliveredAndCleanup(journalEntry?.Id, priorEvents, bootSessionId);
            _logger.Success(LogCategory.Telegram, $"[Khởi động] {result.Summary}");
        }
        else
        {
            _logger.Warning(LogCategory.Telegram, $"[Khởi động] {result.Summary}");
            if (journalEntry is not null)
            {
                _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(result));
                PersistUncleanShutdownOfflineIfAny(uncleanShutdown);
                _logger.Info(LogCategory.Telegram, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            }
            if (IsTransientFailure(result))
            {
                var pending = new PendingNotificationItem
                {
                    Id = journalEntry?.Id ?? Guid.NewGuid().ToString("N"),
                    IsStartup = true,
                    EventLabel = "Khởi động máy",
                    CreatedAt = bootTime,
                    AppNames = appNames.ToList(),
                    LastError = result.Summary,
                    BootSessionId = bootSessionId
                };
                _pendingStore.Upsert(pending);
                if (scheduleOfflineRecovery && !cancellationToken.IsCancellationRequested)
                {
                    ScheduleOfflineRecovery(config, pending, "Khởi động (gửi bù khi có mạng)", cancellationToken);
                }
            }
        }

        return result;
    }

    public async Task<NotificationBatchResult?> ExecuteWakeNotificationAsync(
        AppConfig config,
        CancellationToken cancellationToken = default)
    {
        if (!config.Telegram.Enabled || !config.Telegram.NotifyOnWake)
        {
            return null;
        }

        DateTimeOffset wakeTime = DateTimeOffset.Now;
        var appNames = config.StartupApps
            .Where(a => a.ProfileId == config.ActiveProfileId && a.Enabled)
            .Select(a => a.Name)
            .ToList();

        OfflineEventEntry? journalEntry = null;
        IReadOnlyList<OfflineEventEntry> priorEvents = Array.Empty<OfflineEventEntry>();
        if (IsTelegramConfigured(config))
        {
            journalEntry = _offlineJournal.RecordAttempt(
                isStartup: false,
                eventLabel: "Máy tính vừa mở lại từ Sleep",
                occurredAt: wakeTime);
            priorEvents = _offlineJournal.LoadPriorUnsent(excludeId: journalEntry.Id);
        }

        string RenderWake()
        {
            string baseRendered = TemplateRenderer.Render(
                config.Telegram.ShutdownTemplate,
                new TemplateContext
                {
                    Now = wakeTime,
                    EventLabel = "Máy tính vừa mở lại từ Sleep",
                    AppNames = appNames
                },
                config.Telegram.ParseMode);
            return OfflineEventJournal.AppendUnsentDigest(baseRendered, priorEvents, config.Telegram.ParseMode);
        }

        NotificationBatchResult result;
        try
        {
            result = await _telegram.SendWithNetworkRetryAsync(
                config.Telegram.BotToken,
                config.Telegram.GetEffectiveChatIds(),
                RenderWake,
                config.Telegram.ParseMode,
                config.General.NetworkWaitTimeoutSeconds,
                cancellationToken,
                config.Telegram.GetEffectiveTopicId(),
                GetQuickMenuMarkup(config)).ConfigureAwait(false);
        }
        catch (Exception ex) when (journalEntry is not null)
        {
            _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(null, ex));
            _logger.Info(LogCategory.Session, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            throw;
        }

        if (result.AllSucceeded)
        {
            MarkDeliveredAndCleanup(journalEntry?.Id, priorEvents);
            _logger.Success(LogCategory.Session, $"[Wake] {result.Summary}");
        }
        else
        {
            _logger.Warning(LogCategory.Session, $"[Wake] {result.Summary}");
            if (journalEntry is not null)
            {
                _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(result));
                _logger.Info(LogCategory.Session, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            }
            if (IsTransientFailure(result) && !cancellationToken.IsCancellationRequested)
            {
                var pending = new PendingNotificationItem
                {
                    Id = journalEntry?.Id ?? Guid.NewGuid().ToString("N"),
                    IsStartup = false,
                    EventLabel = "Máy tính vừa mở lại từ Sleep",
                    CreatedAt = wakeTime,
                    AppNames = appNames,
                    LastError = result.Summary
                };
                _pendingStore.Upsert(pending);
                ScheduleOfflineRecovery(config, pending, "Wake (gửi bù khi có mạng)", cancellationToken);
            }
        }

        StateChanged?.Invoke();
        return result;
    }

    public async Task<NotificationBatchResult?> ExecuteUnlockNotificationAsync(
        AppConfig config,
        string eventLabel = "Đã mở khóa màn hình (Unlock)",
        IReadOnlyList<string>? appNamesOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!config.Telegram.Enabled || !config.Telegram.NotifyOnUnlock)
        {
            return null;
        }

        DateTimeOffset unlockTime = DateTimeOffset.Now;
        var appNames = appNamesOverride ?? config.StartupApps
            .Where(a => a.ProfileId == config.ActiveProfileId && a.Enabled)
            .Select(a => a.Name)
            .ToList();

        OfflineEventEntry? journalEntry = null;
        IReadOnlyList<OfflineEventEntry> priorEvents = Array.Empty<OfflineEventEntry>();
        if (IsTelegramConfigured(config))
        {
            journalEntry = _offlineJournal.RecordAttempt(
                isStartup: false,
                eventLabel: eventLabel,
                occurredAt: unlockTime);
            priorEvents = _offlineJournal.LoadPriorUnsent(excludeId: journalEntry.Id);
        }

        string RenderUnlock()
        {
            string baseRendered = TemplateRenderer.Render(
                config.Telegram.ShutdownTemplate,
                new TemplateContext
                {
                    Now = unlockTime,
                    EventLabel = eventLabel,
                    AppNames = appNames
                },
                config.Telegram.ParseMode);
            return OfflineEventJournal.AppendUnsentDigest(baseRendered, priorEvents, config.Telegram.ParseMode);
        }

        int waitSeconds = Math.Clamp(config.General.NetworkWaitTimeoutSeconds, 10, 30);
        NotificationBatchResult result;
        try
        {
            result = await _telegram.SendWithNetworkRetryAsync(
                config.Telegram.BotToken,
                config.Telegram.GetEffectiveChatIds(),
                RenderUnlock,
                config.Telegram.ParseMode,
                waitSeconds,
                cancellationToken,
                config.Telegram.GetEffectiveTopicId(),
                GetQuickMenuMarkup(config)).ConfigureAwait(false);
        }
        catch (Exception ex) when (journalEntry is not null)
        {
            _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(null, ex));
            _logger.Info(LogCategory.Session, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            throw;
        }

        await _webhooks.SendToAllAsync(
            config.ExtraWebhooks,
            isStartup: false,
            eventLabel,
            RenderUnlock(),
            appNames,
            cancellationToken).ConfigureAwait(false);

        if (result.AllSucceeded)
        {
            MarkDeliveredAndCleanup(journalEntry?.Id, priorEvents);
            LastShutdownStatus = $"Đã gửi ({eventLabel}) lúc {DateTime.Now:HH:mm:ss}";
            config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
            config.Stats.LastTelegramStatus = result.Summary;
            TryPersistStats(config);
            _logger.Success(LogCategory.Session, $"[{eventLabel}] {result.Summary}");
        }
        else
        {
            LastShutdownStatus = $"Lỗi gửi ({eventLabel}): {result.Summary}";
            _logger.Warning(LogCategory.Session, $"[{eventLabel}] {result.Summary}");
            if (journalEntry is not null)
            {
                _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(result));
                _logger.Info(LogCategory.Session, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            }
            if (IsTransientFailure(result) && !cancellationToken.IsCancellationRequested)
            {
                var pending = new PendingNotificationItem
                {
                    Id = journalEntry?.Id ?? Guid.NewGuid().ToString("N"),
                    IsStartup = false,
                    EventLabel = eventLabel,
                    CreatedAt = unlockTime,
                    AppNames = appNames.ToList(),
                    LastError = result.Summary
                };
                _pendingStore.Upsert(pending);
                ScheduleOfflineRecovery(config, pending, $"{eventLabel} (gửi bù khi có mạng)", cancellationToken);
            }
        }

        StateChanged?.Invoke();
        return result;
    }

    public async Task FlushPendingNotificationsAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        if (!config.Telegram.Enabled) return;

        var pendingItems = _pendingStore.LoadAll();
        if (pendingItems.Count == 0) return;

        _logger.Info(LogCategory.Telegram, $"Phát hiện {pendingItems.Count} tin nhắn đang chờ gửi bù từ phiên trước.");

        foreach (var item in pendingItems.OrderBy(x => x.CreatedAt))
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (!_pendingStore.Contains(item.Id))
            {
                continue;
            }

            if (item.IsStartup &&
                !string.IsNullOrWhiteSpace(item.BootSessionId) &&
                BootNotifyCoordinator.WasSentForBoot(_configService.ConfigDirectory, item.BootSessionId))
            {
                _pendingStore.Remove(item.Id);
                _offlineJournal.RemoveStartupByBootSessionId(item.BootSessionId);
                continue;
            }

            var priorEvents = _offlineJournal.LoadPriorUnsent(
                excludeId: item.Id,
                excludeBootSessionId: item.IsStartup ? item.BootSessionId : null);

            string msg = OfflineEventJournal.AppendUnsentDigest(
                RenderPendingMessage(config, item),
                priorEvents,
                config.Telegram.ParseMode);

            var retry = await _telegram.SendMessageAsync(
                config.Telegram.BotToken,
                config.Telegram.GetEffectiveChatIds(),
                msg,
                config.Telegram.ParseMode,
                cancellationToken,
                config.Telegram.GetEffectiveTopicId(),
                ShouldAttachQuickMenu(config, item) ? GetQuickMenuMarkup(config) : null).ConfigureAwait(false);

            if (retry.AllSucceeded)
            {
                MarkDeliveredAndCleanup(item.Id, priorEvents, item.IsStartup ? item.BootSessionId : null);
                if (item.IsStartup && !string.IsNullOrWhiteSpace(item.BootSessionId))
                {
                    BootNotifyCoordinator.MarkSentForBoot(_configService.ConfigDirectory, item.BootSessionId);
                }
                await _webhooks.SendToAllAsync(config.ExtraWebhooks, item.IsStartup, item.EventLabel, msg, item.AppNames, cancellationToken)
                    .ConfigureAwait(false);
                _logger.Success(LogCategory.Telegram, $"[{item.EventLabel}] Đã gửi bù thành công tin nhắn từ {item.CreatedAt:HH:mm:ss}.");
                config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
                config.Stats.LastTelegramStatus = retry.Summary;
                TryPersistStats(config);
                StateChanged?.Invoke();
            }
            else if (IsPermanentTelegramError(retry))
            {
                _pendingStore.Remove(item.Id);
                _offlineJournal.UpdateFailureReason(item.Id, FormatOfflineFailureReason(retry));
                _logger.Warning(LogCategory.Telegram, $"[{item.EventLabel}] Hủy tin gửi bù do lỗi cấu hình: {retry.Summary}");
            }
            else
            {
                _offlineJournal.UpdateFailureReason(item.Id, FormatOfflineFailureReason(retry));
                ScheduleOfflineRecovery(config, item, $"{item.EventLabel} (gửi bù)", cancellationToken);
            }
        }
    }

    private async Task<ConditionCheckResult> EvaluateBootConditionsWithWifiWaitAsync(
        AppConfig config,
        CancellationToken cancellationToken)
    {
        var cond = _conditions.Evaluate(config.Conditions);
        if (cond.Allowed ||
            !config.Conditions.Enabled ||
            string.IsNullOrWhiteSpace(config.Conditions.AllowedWifiSsids))
        {
            return cond;
        }

        int waitSeconds = Math.Clamp(config.General.NetworkWaitTimeoutSeconds, 10, 30);
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        _logger.Info(LogCategory.System, $"Wi-Fi chưa sẵn sàng lúc khởi động, đợi tối đa {waitSeconds}s để kiểm tra lại điều kiện...");

        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            cond = _conditions.Evaluate(config.Conditions);
            if (cond.Allowed)
            {
                return cond;
            }
        }

        return cond;
    }

    private static bool IsTransientFailure(NotificationBatchResult result) =>
        result.HasAttempted && result.Recipients.Any(r => r.StatusCode is null or >= 500 or 429);

    private static bool IsPermanentTelegramError(NotificationBatchResult result) =>
        result.HasAttempted && result.Recipients.All(r => r.StatusCode is >= 400 and < 500 && r.StatusCode != 429);

    private static string RenderPendingMessage(AppConfig config, PendingNotificationItem item)
    {
        string template = item.IsStartup ? config.Telegram.StartupTemplate : config.Telegram.ShutdownTemplate;
        return TemplateRenderer.Render(
            template,
            new TemplateContext
            {
                Now = item.CreatedAt,
                EventLabel = item.EventLabel,
                AppNames = item.AppNames
            },
            config.Telegram.ParseMode);
    }

    private void ScheduleOfflineRecovery(
        AppConfig config,
        PendingNotificationItem item,
        string label,
        CancellationToken cancellationToken)
    {
        if (!_activeRecoveryIds.TryAdd(item.Id, 0))
        {
            return;
        }

        _logger.Info(LogCategory.Telegram, $"[{label}] Đưa vào hàng đợi bền vững — sẽ tự gửi ngay khi máy có kết nối Internet.");
        _ = Task.Run(async () =>
        {
            try
            {
                int[] backoffSeconds = { 5, 10, 15, 30 };
                int attempt = 0;

                while (!cancellationToken.IsCancellationRequested)
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnNetChanged(object? s, NetworkAvailabilityEventArgs e)
                    {
                        if (e.IsAvailable) tcs.TrySetResult(true);
                    }
                    void OnAddressChanged(object? s, EventArgs e)
                    {
                        if (NetworkInterface.GetIsNetworkAvailable()) tcs.TrySetResult(true);
                    }

                    NetworkChange.NetworkAvailabilityChanged += OnNetChanged;
                    NetworkChange.NetworkAddressChanged += OnAddressChanged;
                    try
                    {
                        int waitSec = backoffSeconds[Math.Min(attempt, backoffSeconds.Length - 1)];
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var waitTask = Task.Delay(TimeSpan.FromSeconds(waitSec), linked.Token);
                        await Task.WhenAny(waitTask, tcs.Task).ConfigureAwait(false);
                        linked.Cancel();
                    }
                    finally
                    {
                        NetworkChange.NetworkAvailabilityChanged -= OnNetChanged;
                        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
                    }

                    if (cancellationToken.IsCancellationRequested) break;
                    if (!_pendingStore.Contains(item.Id))
                    {
                        break;
                    }
                    if (item.IsStartup &&
                        !string.IsNullOrWhiteSpace(item.BootSessionId) &&
                        BootNotifyCoordinator.WasSentForBoot(_configService.ConfigDirectory, item.BootSessionId))
                    {
                        _pendingStore.Remove(item.Id);
                        _offlineJournal.RemoveStartupByBootSessionId(item.BootSessionId);
                        break;
                    }
                    if (!NetworkInterface.GetIsNetworkAvailable())
                    {
                        attempt++;
                        continue;
                    }

                    var priorEvents = _offlineJournal.LoadPriorUnsent(
                        excludeId: item.Id,
                        excludeBootSessionId: item.IsStartup ? item.BootSessionId : null);

                    string msg = OfflineEventJournal.AppendUnsentDigest(
                        RenderPendingMessage(config, item),
                        priorEvents,
                        config.Telegram.ParseMode);

                    var retry = await _telegram.SendMessageAsync(
                        config.Telegram.BotToken,
                        config.Telegram.GetEffectiveChatIds(),
                        msg,
                        config.Telegram.ParseMode,
                        cancellationToken,
                        config.Telegram.GetEffectiveTopicId(),
                        ShouldAttachQuickMenu(config, item) ? GetQuickMenuMarkup(config) : null).ConfigureAwait(false);

                    if (retry.AllSucceeded)
                    {
                        MarkDeliveredAndCleanup(item.Id, priorEvents, item.IsStartup ? item.BootSessionId : null);
                        if (item.IsStartup && !string.IsNullOrWhiteSpace(item.BootSessionId))
                        {
                            BootNotifyCoordinator.MarkSentForBoot(_configService.ConfigDirectory, item.BootSessionId);
                        }
                        await _webhooks.SendToAllAsync(config.ExtraWebhooks, item.IsStartup, label, msg, item.AppNames, cancellationToken)
                            .ConfigureAwait(false);
                        _logger.Success(LogCategory.Telegram, $"[{label}] Đã gửi bù thành công sau khi có mạng.");
                        config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
                        config.Stats.LastTelegramStatus = retry.Summary;
                        TryPersistStats(config);
                        StateChanged?.Invoke();
                        break;
                    }

                    if (IsPermanentTelegramError(retry))
                    {
                        _pendingStore.Remove(item.Id);
                        _offlineJournal.UpdateFailureReason(item.Id, FormatOfflineFailureReason(retry));
                        _logger.Warning(LogCategory.Telegram, $"[{label}] Hủy gửi bù do lỗi cấu hình: {retry.Summary}");
                        break;
                    }

                    attempt++;
                    item.RetryCount++;
                    item.LastError = retry.Summary;
                    _pendingStore.Upsert(item);
                    _offlineJournal.UpdateFailureReason(item.Id, FormatOfflineFailureReason(retry));
                }
            }
            finally
            {
                _activeRecoveryIds.TryRemove(item.Id, out _);
            }
        }, cancellationToken);
    }

    public void ResetShutdownGuard()
    {
        Interlocked.Exchange(ref _shutdownGuard, 0);
        LastShutdownStatus = "Đã hủy tắt máy — tiếp tục lắng nghe";
        _logger.Info(LogCategory.Shutdown, "Sự kiện tắt máy bị hủy; đặt lại bộ lắng nghe.");
        StateChanged?.Invoke();
    }

    public NotificationBatchResult? ExecuteShutdownNotificationSync(AppConfig config, ShutdownEventKind kind)
    {
        bool isShutdownSequence = kind is ShutdownEventKind.ShutdownOrRestart or ShutdownEventKind.Logoff;
        if (isShutdownSequence && Interlocked.Exchange(ref _shutdownGuard, 1) == 1)
        {
            return null;
        }

        if (isShutdownSequence && config.Vmware.StopVmsOnShutdown)
        {
            _vmware.StopManagedVmsOnShutdown(config.Vmware);
        }

        if (!config.Telegram.Enabled) return null;

        bool enabledForKind = kind switch
        {
            ShutdownEventKind.ShutdownOrRestart => config.Telegram.NotifyOnShutdown,
            ShutdownEventKind.Simulated => config.Telegram.NotifyOnShutdown,
            ShutdownEventKind.Logoff => config.Telegram.NotifyOnShutdown && config.Telegram.NotifyOnLogoff,
            ShutdownEventKind.Sleep => config.Telegram.NotifyOnSleep,
            ShutdownEventKind.Wake => config.Telegram.NotifyOnWake,
            ShutdownEventKind.Lock => config.Telegram.NotifyOnLock,
            ShutdownEventKind.Unlock => config.Telegram.NotifyOnUnlock,
            _ => false
        };

        if (!enabledForKind) return null;

        string eventLabel = kind switch
        {
            ShutdownEventKind.Logoff => "Đăng xuất Windows",
            ShutdownEventKind.Simulated => "Giả lập tắt máy (Test)",
            ShutdownEventKind.Sleep => "Máy tính đi vào chế độ Ngủ (Sleep)",
            ShutdownEventKind.Wake => "Máy tính vừa mở lại từ Sleep",
            ShutdownEventKind.Lock => "Màn hình đã bị khóa (Lock)",
            ShutdownEventKind.Unlock => "Đã mở khóa màn hình (Unlock)",
            _ => "Tắt máy / Khởi động lại"
        };

        var appNames = config.StartupApps
            .Where(a => a.ProfileId == config.ActiveProfileId && a.Enabled)
            .Select(a => a.Name)
            .ToList();

        DateTimeOffset eventTime = DateTimeOffset.Now;
        var context = new TemplateContext
        {
            Now = eventTime,
            EventLabel = eventLabel,
            AppNames = appNames
        };

        string message = TemplateRenderer.Render(
            config.Telegram.ShutdownTemplate,
            context,
            config.Telegram.ParseMode);

        LogCategory logCategory = kind is ShutdownEventKind.Sleep or ShutdownEventKind.Wake or ShutdownEventKind.Lock or ShutdownEventKind.Unlock
            ? LogCategory.Session
            : LogCategory.Shutdown;

        OfflineEventEntry? journalEntry = null;
        IReadOnlyList<OfflineEventEntry> priorEvents = Array.Empty<OfflineEventEntry>();
        if (kind != ShutdownEventKind.Simulated && IsTelegramConfigured(config))
        {
            journalEntry = _offlineJournal.RecordAttempt(
                isStartup: false,
                eventLabel: eventLabel,
                occurredAt: eventTime);
            priorEvents = _offlineJournal.LoadPriorUnsent(excludeId: journalEntry.Id);
            message = OfflineEventJournal.AppendUnsentDigest(message, priorEvents, config.Telegram.ParseMode);
        }

        int timeoutMs = Math.Clamp(config.Telegram.ShutdownTimeoutMs, 1000, 4500);
        using var cts = new CancellationTokenSource(timeoutMs);

        try
        {
            var result = Task.Run(async () =>
            {
                object? quickMenu = kind is ShutdownEventKind.Unlock or ShutdownEventKind.Wake
                    ? GetQuickMenuMarkup(config)
                    : null;

                var tgTask = _telegram.SendMessageAsync(
                    config.Telegram.BotToken,
                    config.Telegram.GetEffectiveChatIds(),
                    message,
                    config.Telegram.ParseMode,
                    cts.Token,
                    config.Telegram.GetEffectiveTopicId(),
                    quickMenu);

                var whTask = _webhooks.SendToAllAsync(
                    config.ExtraWebhooks,
                    isStartup: false,
                    eventLabel,
                    message,
                    appNames,
                    cts.Token);

                await Task.WhenAll(tgTask, whTask).ConfigureAwait(false);
                return await tgTask.ConfigureAwait(false);
            }, cts.Token).GetAwaiter().GetResult();

            if (result.AllSucceeded)
            {
                MarkDeliveredAndCleanup(journalEntry?.Id, priorEvents);
                LastShutdownStatus = $"Đã gửi ({eventLabel}) lúc {DateTime.Now:HH:mm:ss}";
                config.Stats.LastShutdownSentAt = DateTimeOffset.Now;
                config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
                config.Stats.LastTelegramStatus = result.Summary;
                TryPersistStats(config);
                _logger.Success(logCategory, $"[{eventLabel}] {result.Summary}");
            }
            else
            {
                LastShutdownStatus = $"Lỗi gửi ({eventLabel}): {result.Summary}";
                _logger.Warning(logCategory, $"[{eventLabel}] {result.Summary}");
                if (journalEntry is not null)
                {
                    _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(result));
                    _logger.Info(logCategory, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
                }
            }

            StateChanged?.Invoke();
            return result;
        }
        catch (Exception ex)
        {
            LastShutdownStatus = $"Timeout/Lỗi ({eventLabel}): {ex.Message}";
            _logger.Error(logCategory, $"[{eventLabel}] Thất bại: {ex.Message}");
            if (journalEntry is not null)
            {
                _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(null, ex));
                _logger.Info(logCategory, $"Đã lưu nhật ký sự kiện chưa gửi được ({journalEntry.EventLabel} lúc {journalEntry.OccurredAt.ToLocalTime():HH:mm:ss}) để gửi kèm lần sau.");
            }
            StateChanged?.Invoke();
            return new NotificationBatchResult(false, false, Array.Empty<RecipientSendResult>(), ex.Message);
        }
    }

    public async Task<NotificationBatchResult?> SendResourceAlertAsync(
        AppConfig config,
        string eventLabel,
        string htmlMessage,
        CancellationToken cancellationToken = default)
    {
        if (!IsTelegramConfigured(config))
        {
            return null;
        }

        OfflineEventEntry journalEntry = _offlineJournal.RecordAttempt(
            isStartup: false,
            eventLabel: eventLabel,
            occurredAt: DateTimeOffset.Now);
        IReadOnlyList<OfflineEventEntry> priorEvents = _offlineJournal.LoadPriorUnsent(excludeId: journalEntry.Id);
        string finalMessage = OfflineEventJournal.AppendUnsentDigest(htmlMessage, priorEvents, config.Telegram.ParseMode);

        NotificationBatchResult result;
        try
        {
            result = await _telegram.SendMessageAsync(
                config.Telegram.BotToken,
                config.Telegram.GetEffectiveChatIds(),
                finalMessage,
                config.Telegram.ParseMode,
                cancellationToken,
                config.Telegram.GetEffectiveTopicId(),
                GetQuickMenuMarkup(config)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(null, ex));
            _logger.Warning(LogCategory.System, $"[{eventLabel}] Gửi cảnh báo thất bại: {ex.Message}");
            StateChanged?.Invoke();
            return new NotificationBatchResult(false, false, Array.Empty<RecipientSendResult>(), ex.Message);
        }

        await _webhooks.SendToAllAsync(
            config.ExtraWebhooks,
            isStartup: false,
            eventLabel,
            finalMessage,
            Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);

        if (result.AllSucceeded)
        {
            MarkDeliveredAndCleanup(journalEntry.Id, priorEvents);
            config.Stats.LastTelegramSentAt = DateTimeOffset.Now;
            config.Stats.LastTelegramStatus = result.Summary;
            TryPersistStats(config);
            _logger.Warning(LogCategory.System, $"[{eventLabel}] {result.Summary}");
        }
        else
        {
            _offlineJournal.UpdateFailureReason(journalEntry.Id, FormatOfflineFailureReason(result));
            _logger.Warning(LogCategory.System, $"[{eventLabel}] Gửi cảnh báo thất bại: {result.Summary}");
        }

        StateChanged?.Invoke();
        return result;
    }

    private void PersistUncleanShutdownOfflineIfAny(UncleanShutdownInfo? uncleanShutdown)
    {
        if (uncleanShutdown is null)
        {
            return;
        }

        _offlineJournal.RecordAttempt(
            isStartup: false,
            eventLabel: $"Phiên trước máy tắt đột ngột ({uncleanShutdown.CauseSummary})",
            occurredAt: uncleanShutdown.TimeCreatedUtc,
            initialReason: "Kernel-Power Event 41 — chưa gửi được do mất mạng");
        UncleanShutdownDetector.MarkReported(_configService.ConfigDirectory, uncleanShutdown.RecordId);
    }

    private static bool IsTelegramConfigured(AppConfig config)
    {
        if (!config.Telegram.Enabled || string.IsNullOrWhiteSpace(config.Telegram.BotToken))
        {
            return false;
        }

        return TelegramNotificationService
            .ParseChatTargets(config.Telegram.GetEffectiveChatIds(), config.Telegram.GetEffectiveTopicId())
            .Count > 0;
    }

    private static string FormatOfflineFailureReason(NotificationBatchResult? result, Exception? ex = null)
    {
        if (ex is OperationCanceledException or TimeoutException)
        {
            return "Hết thời gian chờ kết nối";
        }

        if (ex is HttpRequestException)
        {
            return "Không có mạng / lỗi kết nối";
        }

        if (ex is not null)
        {
            string msg = ex.Message.Trim();
            return msg.Length > 80 ? msg[..77] + "..." : msg;
        }

        if (result is null)
        {
            return OfflineEventJournal.DefaultFailureReason;
        }

        var failed = result.Recipients.Where(r => !r.Success).ToList();
        if (!NetworkInterface.GetIsNetworkAvailable())
        {
            return "Không có mạng";
        }

        if (failed.Any(r => r.StatusCode is null))
        {
            bool timedOut = failed.Any(r =>
                r.StatusCode is null &&
                r.Detail.Contains("Hết thời gian", StringComparison.OrdinalIgnoreCase));
            return timedOut ? "Hết thời gian chờ kết nối" : "Không có mạng / lỗi kết nối";
        }

        string detail = (failed.FirstOrDefault()?.Detail ?? result.Summary ?? OfflineEventJournal.DefaultFailureReason).Trim();
        return detail.Length > 80 ? detail[..77] + "..." : detail;
    }

    private void MarkDeliveredAndCleanup(
        string? currentEntryId,
        IReadOnlyList<OfflineEventEntry> attachedPriorEvents,
        string? currentBootSessionId = null)
    {
        var deliveredIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(currentEntryId))
        {
            deliveredIds.Add(currentEntryId);
        }

        foreach (var prior in attachedPriorEvents)
        {
            if (!string.IsNullOrWhiteSpace(prior.Id))
            {
                deliveredIds.Add(prior.Id);
            }
        }

        if (deliveredIds.Count > 0)
        {
            _offlineJournal.RemoveMany(deliveredIds);
            _pendingStore.RemoveMany(deliveredIds);
        }

        if (!string.IsNullOrWhiteSpace(currentBootSessionId))
        {
            _offlineJournal.RemoveStartupByBootSessionId(currentBootSessionId);
            _pendingStore.RemoveStartupByBootSessionId(currentBootSessionId);
        }

        foreach (var prior in attachedPriorEvents)
        {
            if (prior.IsStartup && !string.IsNullOrWhiteSpace(prior.BootSessionId))
            {
                _pendingStore.RemoveStartupByBootSessionId(prior.BootSessionId);
                _offlineJournal.RemoveStartupByBootSessionId(prior.BootSessionId);
            }
        }

        if (attachedPriorEvents.Count > 0)
        {
            _logger.Info(LogCategory.Telegram, $"Đã gửi kèm nhật ký {attachedPriorEvents.Count} sự kiện chưa gửi được trước đó.");
        }
    }

    private static object? GetQuickMenuMarkup(AppConfig config) =>
        config.Telegram.EnableRemoteCommands ? TelegramNotificationService.CreateQuickMenuMarkup() : null;

    private static bool ShouldAttachQuickMenu(AppConfig config, PendingNotificationItem item) =>
        config.Telegram.EnableRemoteCommands &&
        (item.IsStartup ||
         item.EventLabel.Contains("mở khóa", StringComparison.OrdinalIgnoreCase) ||
         item.EventLabel.Contains("Unlock", StringComparison.OrdinalIgnoreCase) ||
         item.EventLabel.Contains("mở lại từ Sleep", StringComparison.OrdinalIgnoreCase) ||
         item.EventLabel.Contains("Wake", StringComparison.OrdinalIgnoreCase));

    private void TryPersistStats(AppConfig config)
    {
        try { _configService.Save(config); }
        catch { /* Non-fatal */ }
    }
}
