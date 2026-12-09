using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace WinPilot.Core.Services;

/// <summary>
/// Represents a Windows Kernel-Power Event 41 record indicating an unexpected shutdown (power loss or BSOD).
/// </summary>
public sealed record UncleanShutdownInfo(
    long RecordId,
    DateTimeOffset TimeCreatedUtc,
    long BugcheckCode,
    bool LongPowerButtonPressDetected,
    long PowerButtonTimestamp)
{
    public string CauseSummary =>
        BugcheckCode != 0
            ? $"Màn hình xanh BSOD (Bugcheck 0x{BugcheckCode:X8})"
            : (LongPowerButtonPressDetected || PowerButtonTimestamp > 0
                ? "Tắt nguồn cưỡng bức / Giữ nút nguồn / Mất điện"
                : "Mất điện / Sập nguồn đột ngột");
}

/// <summary>
/// Queries Windows System Event Log for Kernel-Power Event 41 on startup,
/// deduplicates across pre-logon/post-logon sessions, and formats warning notices.
/// </summary>
public static class UncleanShutdownDetector
{
    public const string MarkerFileName = "last-unclean-shutdown.txt";

    public static UncleanShutdownInfo? DetectCurrentBootUncleanShutdown(
        string configDir,
        Func<string?>? eventXmlProvider = null,
        DateTimeOffset? currentBootUtcOverride = null)
    {
        if (string.IsNullOrWhiteSpace(configDir))
        {
            return null;
        }

        string? xml = (eventXmlProvider ?? QueryLatestKernelPowerEvent41Xml)();
        UncleanShutdownInfo? info = ParseKernelPowerEvent41Xml(xml);
        if (info is null)
        {
            return null;
        }

        DateTimeOffset currentBootUtc = currentBootUtcOverride
            ?? (DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));

        if (!IsForCurrentBoot(info, currentBootUtc))
        {
            return null;
        }

        if (WasReported(configDir, info.RecordId))
        {
            return null;
        }

        return info;
    }

    public static bool IsForCurrentBoot(UncleanShutdownInfo info, DateTimeOffset currentBootUtc) =>
        info.TimeCreatedUtc >= currentBootUtc - TimeSpan.FromMinutes(3);

    public static UncleanShutdownInfo? ParseKernelPowerEvent41Xml(string? eventXml)
    {
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Parse(eventXml);

            var recordIdEl = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "EventRecordID", StringComparison.OrdinalIgnoreCase));
            if (recordIdEl is null ||
                !long.TryParse(recordIdEl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long recordId) ||
                recordId <= 0)
            {
                return null;
            }

            var timeCreatedEl = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "TimeCreated", StringComparison.OrdinalIgnoreCase));
            string? systemTimeRaw = timeCreatedEl?.Attribute("SystemTime")?.Value.Trim();
            if (string.IsNullOrWhiteSpace(systemTimeRaw) ||
                !DateTimeOffset.TryParse(systemTimeRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset timeCreatedUtc))
            {
                return null;
            }

            long bugcheckCode = ParseLongEventData(doc, "BugcheckCode");
            bool longPress = ParseBoolEventData(doc, "LongPowerButtonPressDetected");
            long powerButtonTs = ParseLongEventData(doc, "PowerButtonTimestamp");

            return new UncleanShutdownInfo(
                RecordId: recordId,
                TimeCreatedUtc: timeCreatedUtc.ToUniversalTime(),
                BugcheckCode: bugcheckCode,
                LongPowerButtonPressDetected: longPress,
                PowerButtonTimestamp: powerButtonTs);
        }
        catch
        {
            return null;
        }
    }

    public static string? QueryLatestKernelPowerEvent41Xml()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = "qe System /q:\"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41]]\" /c:1 /rd:true /f:xml",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            string stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool WasReported(string configDir, long recordId)
    {
        if (string.IsNullOrWhiteSpace(configDir) || recordId <= 0)
        {
            return false;
        }

        try
        {
            string markerPath = Path.Combine(configDir, MarkerFileName);
            if (!File.Exists(markerPath))
            {
                return false;
            }

            string saved = File.ReadAllText(markerPath).Trim();
            return long.TryParse(saved, NumberStyles.Integer, CultureInfo.InvariantCulture, out long savedId) &&
                   savedId >= recordId;
        }
        catch
        {
            return false;
        }
    }

    public static void MarkReported(string configDir, long recordId)
    {
        if (string.IsNullOrWhiteSpace(configDir) || recordId <= 0)
        {
            return;
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(configDir);
            string markerPath = Path.Combine(configDir, MarkerFileName);
            tempPath = Path.Combine(configDir, $"{MarkerFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, recordId.ToString(CultureInfo.InvariantCulture));
            File.Move(tempPath, markerPath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Non-fatal
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }

    public static string AppendUncleanShutdownWarning(
        string baseMessage,
        UncleanShutdownInfo? info,
        string parseMode = "HTML")
    {
        if (info is null)
        {
            return baseMessage;
        }

        DateTimeOffset local = info.TimeCreatedUtc.ToLocalTime();
        bool isHtml = string.Equals(parseMode, "HTML", StringComparison.OrdinalIgnoreCase);

        if (isHtml)
        {
            return baseMessage +
                   "\n\n🚨 <b>CẢNH BÁO: Phiên trước máy tắt đột ngột (mất điện / BSOD)</b>" +
                   $"\n• Nguyên nhân: <i>{EscapeTelegramHtml(info.CauseSummary)}</i> (<code>Kernel-Power Event 41</code>)" +
                   $"\n• Ghi nhận lúc: <code>{local:HH:mm:ss - dd/MM/yyyy}</code>";
        }

        return baseMessage +
               "\n\n🚨 CẢNH BÁO: Phiên trước máy tắt đột ngột (mất điện / BSOD)" +
               $"\n• Nguyên nhân: {info.CauseSummary} (Kernel-Power Event 41)" +
               $"\n• Ghi nhận lúc: {local:HH:mm:ss - dd/MM/yyyy}";
    }

    private static long ParseLongEventData(XDocument doc, string dataName)
    {
        var el = doc.Descendants()
            .FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, "Data", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Attribute("Name")?.Value, dataName, StringComparison.OrdinalIgnoreCase));

        if (el is null)
        {
            return 0;
        }

        string raw = el.Value.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hexVal))
        {
            return hexVal;
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) ? val : 0;
    }

    private static bool ParseBoolEventData(XDocument doc, string dataName)
    {
        var el = doc.Descendants()
            .FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, "Data", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Attribute("Name")?.Value, dataName, StringComparison.OrdinalIgnoreCase));

        return el is not null &&
               bool.TryParse(el.Value.Trim(), out bool parsed) &&
               parsed;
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
