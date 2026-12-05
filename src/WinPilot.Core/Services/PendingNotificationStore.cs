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
        lock (_fileLock)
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
    }

    public void Upsert(PendingNotificationItem item)
    {
        lock (_fileLock)
        {
            var items = LoadAllUnlocked();
            int index = items.FindIndex(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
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
        }
    }

    public void Remove(string id)
    {
        lock (_fileLock)
        {
            var items = LoadAllUnlocked();
            int removed = items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveAllUnlocked(items);
            }
        }
    }

    public void RemoveStartupByBootSessionId(string? bootSessionId)
    {
        if (string.IsNullOrWhiteSpace(bootSessionId))
        {
            return;
        }

        lock (_fileLock)
        {
            var items = LoadAllUnlocked();
            int removed = items.RemoveAll(x =>
                x.IsStartup && string.Equals(x.BootSessionId, bootSessionId, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveAllUnlocked(items);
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
