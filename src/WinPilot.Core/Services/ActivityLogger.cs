using System.Globalization;
using System.Text;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

public sealed record LogStorageStats(int FileCount, long TotalBytes);

/// <summary>
/// Thread-safe activity logger writing daily log files and notifying live UI subscribers.
/// </summary>
public sealed class ActivityLogger
{
    public const int DefaultRetentionDays = 14;
    private const int MaxInMemoryEntries = 500;
    private readonly object _sync = new();
    private readonly List<LogEntry> _entries = new();
    private readonly string _logDirectory;
    private int _retentionDays = DefaultRetentionDays;
    private DateTime _lastPruneDate = DateTime.MinValue;

    public event Action<LogEntry>? EntryAdded;
    public event Action? Cleared;

    public ActivityLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinPilot",
            "logs");
    }

    public string LogDirectory => _logDirectory;

    public int RetentionDays
    {
        get
        {
            lock (_sync)
            {
                return _retentionDays;
            }
        }
        set
        {
            lock (_sync)
            {
                _retentionDays = Math.Clamp(value, 0, 365);
            }
        }
    }

    public IReadOnlyList<LogEntry> GetSnapshot()
    {
        lock (_sync)
        {
            return _entries.ToList();
        }
    }

    public void Info(LogCategory category, string message) => Log(LogLevel.Info, category, message);
    public void Success(LogCategory category, string message) => Log(LogLevel.Success, category, message);
    public void Warning(LogCategory category, string message) => Log(LogLevel.Warning, category, message);
    public void Error(LogCategory category, string message) => Log(LogLevel.Error, category, message);

    public void Log(LogLevel level, LogCategory category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message);

        lock (_sync)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxInMemoryEntries)
            {
                _entries.RemoveAt(0);
            }

            try
            {
                Directory.CreateDirectory(_logDirectory);
                string filePath = Path.Combine(_logDirectory, $"winpilot-{entry.Timestamp:yyyy-MM-dd}.log");
                File.AppendAllText(filePath, entry.FormattedLine + Environment.NewLine, Encoding.UTF8);

                if (_retentionDays > 0 && _lastPruneDate != entry.Timestamp.Date)
                {
                    _lastPruneDate = entry.Timestamp.Date;
                    PruneOldLogsUnlocked(_retentionDays, entry.Timestamp.Date);
                }
            }
            catch
            {
                // Logging to disk must never crash startup/shutdown flows.
            }
        }

        EntryAdded?.Invoke(entry);
    }

    public void LoadTodayLogsFromDisk()
    {
        try
        {
            string filePath = Path.Combine(_logDirectory, $"winpilot-{DateTime.Now:yyyy-MM-dd}.log");
            if (!File.Exists(filePath)) return;

            var lines = File.ReadAllLines(filePath, Encoding.UTF8);
            lock (_sync)
            {
                _entries.Clear();
                foreach (string line in lines.TakeLast(MaxInMemoryEntries))
                {
                    if (TryParseLine(line, out var parsed))
                    {
                        _entries.Add(parsed);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed disk log lines.
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }

        Cleared?.Invoke();
    }

    public int PruneOldLogs(int? retentionDaysOverride = null, DateTime? referenceDate = null)
    {
        lock (_sync)
        {
            int days = Math.Clamp(retentionDaysOverride ?? _retentionDays, 0, 365);
            DateTime today = (referenceDate ?? DateTime.Now).Date;
            _lastPruneDate = today;
            return PruneOldLogsUnlocked(days, today);
        }
    }

    public int DeleteAllLogFiles()
    {
        int deletedCount = 0;

        lock (_sync)
        {
            _entries.Clear();

            try
            {
                if (Directory.Exists(_logDirectory))
                {
                    foreach (string filePath in Directory.EnumerateFiles(_logDirectory, "winpilot-*.log"))
                    {
                        try
                        {
                            File.Delete(filePath);
                            deletedCount++;
                        }
                        catch
                        {
                            // Ignore locked or inaccessible log files.
                        }
                    }
                }
            }
            catch
            {
                // Ignore directory enumeration failures.
            }
        }

        Cleared?.Invoke();
        return deletedCount;
    }

    public LogStorageStats GetDiskLogStats()
    {
        lock (_sync)
        {
            if (!Directory.Exists(_logDirectory))
            {
                return new LogStorageStats(0, 0);
            }

            int count = 0;
            long totalBytes = 0;

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(_logDirectory, "winpilot-*.log"))
                {
                    try
                    {
                        var info = new FileInfo(filePath);
                        if (info.Exists)
                        {
                            count++;
                            totalBytes += info.Length;
                        }
                    }
                    catch
                    {
                        // Ignore per-file stat failures.
                    }
                }
            }
            catch
            {
                // Ignore directory enumeration failures.
            }

            return new LogStorageStats(count, totalBytes);
        }
    }

    private int PruneOldLogsUnlocked(int retentionDays, DateTime today)
    {
        if (retentionDays <= 0 || !Directory.Exists(_logDirectory))
        {
            return 0;
        }

        DateTime cutoffDate = today.AddDays(-retentionDays);
        int deletedCount = 0;

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(_logDirectory, "winpilot-*.log"))
            {
                try
                {
                    string fileName = Path.GetFileNameWithoutExtension(filePath);
                    DateTime fileDate;
                    if (fileName.StartsWith("winpilot-", StringComparison.OrdinalIgnoreCase) &&
                        DateTime.TryParseExact(
                            fileName["winpilot-".Length..],
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out DateTime parsedDate))
                    {
                        fileDate = parsedDate.Date;
                    }
                    else
                    {
                        fileDate = File.GetLastWriteTime(filePath).Date;
                    }

                    if (fileDate < cutoffDate)
                    {
                        File.Delete(filePath);
                        deletedCount++;
                    }
                }
                catch
                {
                    // Ignore locked or inaccessible log files.
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures.
        }

        return deletedCount;
    }

    private static bool TryParseLine(string line, out LogEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(line) || line.Length < 34 || line[0] != '[') return false;

        try
        {
            string timePart = line.Substring(1, 8);
            string levelPart = line.Substring(12, 7).Trim();
            string catPart = line.Substring(22, 8).Trim();
            string msg = line.Length > 32 ? line[32..] : string.Empty;

            if (!TimeSpan.TryParse(timePart, out var tod)) return false;
            if (!Enum.TryParse<LogLevel>(levelPart, true, out var level)) level = LogLevel.Info;
            if (!Enum.TryParse<LogCategory>(catPart, true, out var cat)) cat = LogCategory.System;

            entry = new LogEntry(DateTime.Today.Add(tod), level, cat, msg);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
