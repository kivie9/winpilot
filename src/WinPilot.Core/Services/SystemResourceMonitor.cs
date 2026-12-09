using System.Globalization;
using System.Text;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

public enum ResourceAlertKind
{
    LowDiskSpace = 0,
    HighCpu = 1,
    HighRam = 2
}

public sealed record ResourceAlertTrigger(
    ResourceAlertKind Kind,
    string EventLabel,
    string HtmlMessage);

/// <summary>
/// Periodically monitors CPU, RAM, and disk free space and triggers Telegram/Webhook alerts
/// when thresholds are breached continuously (CPU/RAM) or below minimum GB (Disk), with per-resource cooldown.
/// </summary>
public sealed class SystemResourceMonitor : IDisposable
{
    private readonly Func<AppConfig> _configProvider;
    private readonly IRemoteSystemController _system;
    private readonly AutomationOrchestrator _orchestrator;
    private readonly ActivityLogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly Func<string> _systemDriveProvider;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _loopCts;
    private DateTimeOffset? _cpuHighSinceUtc;
    private DateTimeOffset? _ramHighSinceUtc;
    private DateTimeOffset? _lastCpuAlertUtc;
    private DateTimeOffset? _lastRamAlertUtc;
    private readonly Dictionary<string, DateTimeOffset> _lastDiskAlertUtc = new(StringComparer.OrdinalIgnoreCase);

    public SystemMetrics? LastMetrics { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public string LastAlertSummary { get; private set; } = "Chưa có cảnh báo nào";

    public event Action? StateChanged;

    public SystemResourceMonitor(
        Func<AppConfig> configProvider,
        IRemoteSystemController systemController,
        AutomationOrchestrator orchestrator,
        ActivityLogger logger,
        TimeSpan? pollInterval = null,
        Func<DateTimeOffset>? utcNowProvider = null,
        Func<string>? systemDriveProvider = null)
    {
        _configProvider = configProvider;
        _system = systemController;
        _orchestrator = orchestrator;
        _logger = logger;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(30);
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _systemDriveProvider = systemDriveProvider ?? (() => (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").TrimEnd('\\'));
    }

    public void Start(CancellationToken appToken = default)
    {
        lock (_stateLock)
        {
            if (_loopCts is not null)
            {
                return;
            }

            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(appToken);
            var ct = _loopCts.Token;

            _ = Task.Run(async () =>
            {
                // Initial short delay so startup workflow runs first.
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var cfg = _configProvider();
                        if (cfg.ResourceAlerts.Enabled)
                        {
                            await CheckNowAsync(sendAlerts: true, ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(LogCategory.System, $"Lỗi giám sát tài nguyên: {ex.Message}");
                    }

                    try
                    {
                        await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, ct);
        }
    }

    public void ResetTracking()
    {
        lock (_stateLock)
        {
            _cpuHighSinceUtc = null;
            _ramHighSinceUtc = null;
        }
    }

    public async Task<SystemMetrics> CheckNowAsync(
        bool sendAlerts = true,
        CancellationToken cancellationToken = default)
    {
        SystemMetrics metrics = await Task.Run(_system.GetSystemMetrics, cancellationToken).ConfigureAwait(false);
        DateTimeOffset nowUtc = _utcNowProvider();
        AppConfig config = _configProvider();

        IReadOnlyList<ResourceAlertTrigger> alerts;
        lock (_stateLock)
        {
            LastMetrics = metrics;
            LastCheckedAt = nowUtc;
            alerts = EvaluateSample(metrics, config.ResourceAlerts, nowUtc);
        }

        if (sendAlerts && alerts.Count > 0)
        {
            foreach (var alert in alerts)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var result = await _orchestrator.SendResourceAlertAsync(
                    config,
                    alert.EventLabel,
                    alert.HtmlMessage,
                    cancellationToken).ConfigureAwait(false);

                string status = result is null
                    ? "Telegram chưa bật"
                    : (result.AllSucceeded ? "Đã gửi" : $"Lỗi gửi ({result.Summary})");

                lock (_stateLock)
                {
                    LastAlertSummary = $"{alert.EventLabel} ({status}) lúc {nowUtc.ToLocalTime():HH:mm:ss}";
                }
            }
        }

        StateChanged?.Invoke();
        return metrics;
    }

    public IReadOnlyList<ResourceAlertTrigger> EvaluateSample(
        SystemMetrics metrics,
        ResourceAlertSettings settings,
        DateTimeOffset nowUtc,
        string? pcNameOverride = null,
        string? userNameOverride = null)
    {
        lock (_stateLock)
        {
            if (!settings.Enabled)
            {
                _cpuHighSinceUtc = null;
                _ramHighSinceUtc = null;
                return Array.Empty<ResourceAlertTrigger>();
            }

            int cpuThresh = Math.Clamp(settings.CpuThresholdPercent, 50, 100);
            int ramThresh = Math.Clamp(settings.RamThresholdPercent, 50, 100);
            int diskMinGb = Math.Clamp(settings.DiskMinFreeGb, 1, 500);
            TimeSpan sustained = TimeSpan.FromMinutes(Math.Clamp(settings.SustainedMinutes, 1, 60));
            TimeSpan cooldown = TimeSpan.FromMinutes(Math.Clamp(settings.CooldownMinutes, 5, 1440));

            string pcName = EscapeTelegramHtml(string.IsNullOrWhiteSpace(pcNameOverride) ? Environment.MachineName : pcNameOverride);
            string userName = EscapeTelegramHtml(string.IsNullOrWhiteSpace(userNameOverride) ? Environment.UserName : userNameOverride);
            DateTimeOffset localNow = nowUtc.ToLocalTime();

            var triggers = new List<ResourceAlertTrigger>();

            // 1. CPU sustained check
            if (!settings.CpuAlertEnabled)
            {
                _cpuHighSinceUtc = null;
            }
            else if (metrics.CpuUsagePercent >= cpuThresh)
            {
                _cpuHighSinceUtc ??= nowUtc;
                if (nowUtc - _cpuHighSinceUtc.Value >= sustained &&
                    (_lastCpuAlertUtc is null || nowUtc - _lastCpuAlertUtc.Value >= cooldown))
                {
                    _lastCpuAlertUtc = nowUtc;
                    int mins = Math.Max(1, (int)Math.Round((nowUtc - _cpuHighSinceUtc.Value).TotalMinutes));
                    string msg =
                        $"🔥 <b>CẢNH BÁO TÀI NGUYÊN: CPU quá tải</b>\n" +
                        $"👤 Thiết bị: <code>{pcName}</code> ({userName})\n" +
                        $"📊 CPU hiện tại: <b>{metrics.CpuUsagePercent}%</b> (ngưỡng ≥ {cpuThresh}% liên tục {mins} phút)\n" +
                        $"🧠 RAM: <b>{metrics.UsedRamMb:N0}/{metrics.TotalRamMb:N0} MB ({metrics.RamUsagePercent}%)</b>\n" +
                        $"🕒 Lúc: <b>{localNow:HH:mm:ss - dd/MM/yyyy}</b>";
                    triggers.Add(new ResourceAlertTrigger(ResourceAlertKind.HighCpu, "Cảnh báo CPU quá tải", msg));
                }
            }
            else
            {
                _cpuHighSinceUtc = null;
            }

            // 2. RAM sustained check
            if (!settings.RamAlertEnabled)
            {
                _ramHighSinceUtc = null;
            }
            else if (metrics.RamUsagePercent >= ramThresh)
            {
                _ramHighSinceUtc ??= nowUtc;
                if (nowUtc - _ramHighSinceUtc.Value >= sustained &&
                    (_lastRamAlertUtc is null || nowUtc - _lastRamAlertUtc.Value >= cooldown))
                {
                    _lastRamAlertUtc = nowUtc;
                    int mins = Math.Max(1, (int)Math.Round((nowUtc - _ramHighSinceUtc.Value).TotalMinutes));
                    string msg =
                        $"🧠 <b>CẢNH BÁO TÀI NGUYÊN: RAM sắp đầy</b>\n" +
                        $"👤 Thiết bị: <code>{pcName}</code> ({userName})\n" +
                        $"📊 RAM hiện tại: <b>{metrics.UsedRamMb:N0}/{metrics.TotalRamMb:N0} MB ({metrics.RamUsagePercent}%)</b> (ngưỡng ≥ {ramThresh}% liên tục {mins} phút)\n" +
                        $"⚙️ CPU: <b>{metrics.CpuUsagePercent}%</b>\n" +
                        $"🕒 Lúc: <b>{localNow:HH:mm:ss - dd/MM/yyyy}</b>";
                    triggers.Add(new ResourceAlertTrigger(ResourceAlertKind.HighRam, "Cảnh báo RAM sắp đầy", msg));
                }
            }
            else
            {
                _ramHighSinceUtc = null;
            }

            // 3. Disk low free space check
            if (settings.DiskAlertEnabled && metrics.Drives.Count > 0)
            {
                string sysDrive = _systemDriveProvider();
                var lowDrives = metrics.Drives
                    .Where(d =>
                        d.TotalGb > 0 &&
                        (!settings.DiskSystemDriveOnly || string.Equals(d.Name, sysDrive, StringComparison.OrdinalIgnoreCase)) &&
                        d.FreeGb < diskMinGb &&
                        (!_lastDiskAlertUtc.TryGetValue(d.Name, out var lastAlert) || nowUtc - lastAlert >= cooldown))
                    .ToList();

                if (lowDrives.Count > 0)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("💾 <b>CẢNH BÁO TÀI NGUYÊN: Ổ đĩa sắp đầy</b>");
                    sb.AppendLine($"👤 Thiết bị: <code>{pcName}</code> ({userName})");
                    sb.AppendLine($"⚠️ Ngưỡng cảnh báo: còn dưới <b>{diskMinGb} GB</b>:");
                    foreach (var d in lowDrives)
                    {
                        _lastDiskAlertUtc[d.Name] = nowUtc;
                        string freeStr = d.FreeGb.ToString("0.0", CultureInfo.InvariantCulture);
                        string totalStr = d.TotalGb.ToString("0.0", CultureInfo.InvariantCulture);
                        sb.AppendLine($"• Ổ <code>{EscapeTelegramHtml(d.Name)}</code>: còn <b>{freeStr} GB</b> / {totalStr} GB");
                    }
                    sb.Append($"🕒 Lúc: <b>{localNow:HH:mm:ss - dd/MM/yyyy}</b>");

                    triggers.Add(new ResourceAlertTrigger(ResourceAlertKind.LowDiskSpace, "Cảnh báo ổ đĩa sắp đầy", sb.ToString()));
                }
            }

            return triggers;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_loopCts is not null)
            {
                _loopCts.Cancel();
                _loopCts.Dispose();
                _loopCts = null;
            }
        }
    }

    private static string EscapeTelegramHtml(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
