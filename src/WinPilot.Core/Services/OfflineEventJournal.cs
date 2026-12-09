using System.Text;
using System.Text.Json;

namespace WinPilot.Core.Services;

/// <summary>
/// Represents a notification event recorded write-ahead on disk so it can be attached
/// to the next successful Telegram notification if delivery fails (e.g. offline boot/shutdown).
/// </summary>
public sealed class OfflineEventEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsStartup { get; set; }
    public string EventLabel { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.Now;
    public string FailureReason { get; set; } = OfflineEventJournal.DefaultFailureReason;
    public string? BootSessionId { get; set; }
}

/// <summary>
/// Persists write-ahead unsent notification events on disk across processes and restarts,
/// independent of the short-term network retry loop.
/// </summary>
public sealed class OfflineEventJournal
{
    public const string DefaultFileName = "unsent-events.json";
    public const string DefaultFailureReason = "Không có mạng / chưa gửi được";
    public const int MaxStoredEntries = 30;
    public const int MaxTelegramMessageLength = 3950;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();

    public string StoreFilePath { get; }

    public OfflineEventJournal(string? storeFilePath = null)
    {
        StoreFilePath = storeFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinPilot",
            DefaultFileName);
    }

    public List<OfflineEventEntry> LoadAll()
    {
        return ExecuteLocked(LoadAllUnlocked);
    }

    public List<OfflineEventEntry> LoadPriorUnsent(string? excludeId = null, string? excludeBootSessionId = null)
    {
        return ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            return items
                .Where(entry =>
                    !(!string.IsNullOrWhiteSpace(excludeId) &&
                      string.Equals(entry.Id, excludeId, StringComparison.Ordinal)) &&
                    !(!string.IsNullOrWhiteSpace(excludeBootSessionId) &&
                      entry.IsStartup &&
                      string.Equals(entry.BootSessionId, excludeBootSessionId, StringComparison.Ordinal)))
                .OrderBy(entry => entry.OccurredAt)
                .ToList();
        });
    }

    public OfflineEventEntry RecordAttempt(
        bool isStartup,
        string eventLabel,
        DateTimeOffset occurredAt,
        string? bootSessionId = null,
        string? initialReason = null)
    {
        return ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();

            if (isStartup && !string.IsNullOrWhiteSpace(bootSessionId))
            {
                var existing = items.FirstOrDefault(x =>
                    x.IsStartup &&
                    string.Equals(x.BootSessionId, bootSessionId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    return existing;
                }
            }

            var entry = new OfflineEventEntry
            {
                IsStartup = isStartup,
                EventLabel = eventLabel,
                OccurredAt = occurredAt,
                FailureReason = string.IsNullOrWhiteSpace(initialReason) ? DefaultFailureReason : initialReason,
                BootSessionId = bootSessionId
            };

            items.Add(entry);
            if (items.Count > MaxStoredEntries)
            {
                items = items
                    .OrderByDescending(x => x.OccurredAt)
                    .Take(MaxStoredEntries)
                    .OrderBy(x => x.OccurredAt)
                    .ToList();
            }

            SaveAllUnlocked(items);
            return entry;
        });
    }

    public void UpdateFailureReason(string id, string failureReason)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            var match = items.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (match is null)
            {
                return;
            }

            match.FailureReason = string.IsNullOrWhiteSpace(failureReason)
                ? DefaultFailureReason
                : failureReason;
            SaveAllUnlocked(items);
        });
    }

    public void Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            int removed = items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveAllUnlocked(items);
            }
        });
    }

    public void RemoveMany(IEnumerable<string> ids)
    {
        var idSet = new HashSet<string>(
            ids.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.Ordinal);
        if (idSet.Count == 0)
        {
            return;
        }

        ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            int removed = items.RemoveAll(x => idSet.Contains(x.Id));
            if (removed > 0)
            {
                SaveAllUnlocked(items);
            }
        });
    }

    public void RemoveStartupByBootSessionId(string? bootSessionId)
    {
        if (string.IsNullOrWhiteSpace(bootSessionId))
        {
            return;
        }

        ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            int removed = items.RemoveAll(x =>
                x.IsStartup && string.Equals(x.BootSessionId, bootSessionId, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveAllUnlocked(items);
            }
        });
    }

    public static string AppendUnsentDigest(
        string baseMessage,
        IReadOnlyList<OfflineEventEntry> priorEvents,
        string parseMode = "HTML",
        int maxTotalLength = MaxTelegramMessageLength)
    {
        if (priorEvents is null || priorEvents.Count == 0)
        {
            return baseMessage;
        }

        var ordered = priorEvents
            .OrderBy(e => e.OccurredAt)
            .ToList();

        bool isHtml = string.Equals(parseMode, "HTML", StringComparison.OrdinalIgnoreCase);
        string header = isHtml
            ? $"\n\n⚠️ <b>Nhật ký sự kiện trước đó chưa gửi được ({ordered.Count}):</b>"
            : $"\n\n⚠️ Nhật ký sự kiện trước đó chưa gửi được ({ordered.Count}):";

        var lines = new List<string>(ordered.Count);
        foreach (var e in ordered)
        {
            var local = e.OccurredAt.ToLocalTime();
            string reason = string.IsNullOrWhiteSpace(e.FailureReason) ? DefaultFailureReason : e.FailureReason;
            string line = isHtml
                ? $"\n• <b>{EscapeTelegramHtml(e.EventLabel)}</b> lúc <code>{local:HH:mm:ss - dd/MM/yyyy}</code> <i>({EscapeTelegramHtml(reason)})</i>"
                : $"\n• {e.EventLabel} lúc {local:HH:mm:ss - dd/MM/yyyy} ({reason})";
            lines.Add(line);
        }

        int totalAllLength = baseMessage.Length + header.Length + lines.Sum(l => l.Length);
        if (totalAllLength <= maxTotalLength)
        {
            var fullSb = new StringBuilder(totalAllLength);
            fullSb.Append(baseMessage);
            fullSb.Append(header);
            foreach (string line in lines)
            {
                fullSb.Append(line);
            }
            return fullSb.ToString();
        }

        // Fit as many of the most recent lines as possible alongside an overflow summary line.
        var selectedRecent = new List<string>();
        int selectedLength = 0;

        for (int i = lines.Count - 1; i >= 0; i--)
        {
            int remainingOlder = i;
            string overflowPreview = BuildOverflowLine(remainingOlder, isHtml);
            int candidateTotal = baseMessage.Length + header.Length + overflowPreview.Length + selectedLength + lines[i].Length;
            if (candidateTotal <= maxTotalLength)
            {
                selectedRecent.Add(lines[i]);
                selectedLength += lines[i].Length;
            }
            else
            {
                break;
            }
        }

        selectedRecent.Reverse();
        int omittedCount = lines.Count - selectedRecent.Count;
        string overflowLine = BuildOverflowLine(omittedCount, isHtml);

        if (baseMessage.Length + header.Length + overflowLine.Length + selectedLength > maxTotalLength)
        {
            return baseMessage;
        }

        var sb = new StringBuilder(baseMessage.Length + header.Length + overflowLine.Length + selectedLength);
        sb.Append(baseMessage);
        sb.Append(header);
        if (omittedCount > 0)
        {
            sb.Append(overflowLine);
        }
        foreach (string line in selectedRecent)
        {
            sb.Append(line);
        }
        return sb.ToString();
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

    private static string BuildOverflowLine(int omittedCount, bool isHtml)
    {
        if (omittedCount <= 0)
        {
            return string.Empty;
        }

        return isHtml
            ? $"\n• <i>... và {omittedCount} sự kiện cũ hơn trước đó</i>"
            : $"\n• ... và {omittedCount} sự kiện cũ hơn trước đó";
    }

    private T ExecuteLocked<T>(Func<T> action)
    {
        lock (_sync)
        {
            using var crossProcessLock = AcquireCrossProcessLock();
            return action();
        }
    }

    private void ExecuteLocked(Action action)
    {
        lock (_sync)
        {
            using var crossProcessLock = AcquireCrossProcessLock();
            action();
        }
    }

    private FileStream? AcquireCrossProcessLock()
    {
        string lockPath = $"{StoreFilePath}.lock";
        try
        {
            string? dir = Path.GetDirectoryName(StoreFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch
        {
            return null;
        }

        DateTime deadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return null;
                }

                Thread.Sleep(40);
            }
            catch
            {
                return null;
            }
        }
    }

    private List<OfflineEventEntry> LoadAllUnlocked()
    {
        if (!File.Exists(StoreFilePath))
        {
            return new List<OfflineEventEntry>();
        }

        try
        {
            string json = File.ReadAllText(StoreFilePath);
            return JsonSerializer.Deserialize<List<OfflineEventEntry>>(json, JsonOptions)
                ?? new List<OfflineEventEntry>();
        }
        catch
        {
            return new List<OfflineEventEntry>();
        }
    }

    private void SaveAllUnlocked(List<OfflineEventEntry> items)
    {
        string? dir = Path.GetDirectoryName(StoreFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{StoreFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(items, JsonOptions);
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, StoreFilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }
}
