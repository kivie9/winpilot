using System.Text.Json;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

public sealed class PendingNotificationItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsStartup { get; set; } = true;
    public string EventLabel { get; set; } = "Khởi động máy";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<string> AppNames { get; set; } = new();
    public int RetryCount { get; set; }
    public string LastError { get; set; } = string.Empty;
    public string? BootSessionId { get; set; }
}

/// <summary>
/// Persists undelivered startup/wake notifications on disk so they survive restarts
/// and are automatically flushed once internet connectivity is restored.
/// </summary>
public sealed class PendingNotificationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _fileLock = new();

    public string StoreFilePath { get; }

    public PendingNotificationStore(string? storeFilePath = null)
    {
        StoreFilePath = storeFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinPilot",
            "pending-notifications.json");
    }

    public List<PendingNotificationItem> LoadAll()
    {
        return ExecuteLocked(LoadAllUnlocked);
    }

    public bool Contains(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        return ExecuteLocked(() =>
            LoadAllUnlocked().Any(x => string.Equals(x.Id, id, StringComparison.Ordinal)));
    }

    public void Upsert(PendingNotificationItem item)
    {
        ExecuteLocked(() =>
        {
            var items = LoadAllUnlocked();
            int index = items.FindIndex(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
            if (index < 0 && item.IsStartup && !string.IsNullOrWhiteSpace(item.BootSessionId))
            {
                index = items.FindIndex(x =>
                    x.IsStartup && string.Equals(x.BootSessionId, item.BootSessionId, StringComparison.Ordinal));
            }

            if (index >= 0)
            {
                items[index] = item;
            }
            else
            {
                items.Add(item);
            }

            // Keep queue bounded so stale entries cannot grow indefinitely.
            if (items.Count > 20)
            {
                items = items.OrderByDescending(x => x.CreatedAt).Take(20).ToList();
            }

            SaveAllUnlocked(items);
        });
    }

    public void Remove(string id)
    {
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

    private T ExecuteLocked<T>(Func<T> action)
    {
        lock (_fileLock)
        {
            using var crossProcessLock = AcquireCrossProcessLock();
            return action();
        }
    }

    private void ExecuteLocked(Action action)
    {
        lock (_fileLock)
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

    private List<PendingNotificationItem> LoadAllUnlocked()
    {
        if (!File.Exists(StoreFilePath))
        {
            return new List<PendingNotificationItem>();
        }

        try
        {
            string json = File.ReadAllText(StoreFilePath);
            return JsonSerializer.Deserialize<List<PendingNotificationItem>>(json, JsonOptions)
                ?? new List<PendingNotificationItem>();
        }
        catch
        {
            return new List<PendingNotificationItem>();
        }
    }

    private void SaveAllUnlocked(List<PendingNotificationItem> items)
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
