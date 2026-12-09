using System.Security.Cryptography;
using System.Text;

namespace WinPilot.Core.Services;

/// <summary>
/// Coordinates exclusive cross-session polling leases and Telegram update offset persistence
/// between the pre-logon SYSTEM remote agent and the interactive Tray instance.
/// </summary>
public static class RemoteAgentCoordinator
{
    public const string TrayRemoteLockFileName = "tray-remote.lock";
    public const string AgentInstanceLockFileName = "remote-agent.lock";
    public const string AgentPollingLockFileName = "remote-agent-polling.lock";
    public const string UpdateOffsetFileName = "telegram-update-offset.txt";

    /// <summary>
    /// Attempts to acquire an exclusive file lock in <paramref name="configDir"/>.
    /// Returns the open stream handle on success, or null if held elsewhere or inaccessible.
    /// </summary>
    public static IDisposable? TryAcquireExclusiveLock(string configDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(configDir);
            string lockPath = Path.Combine(configDir, fileName);
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Checks whether an exclusive file lock is currently held by another process/handle.
    /// </summary>
    public static bool IsLockHeld(string configDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        string lockPath = Path.Combine(configDir, fileName);
        if (!File.Exists(lockPath))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Waits until the specified file lock is released or <paramref name="timeout"/> elapses.
    /// </summary>
    public static async Task<bool> WaitForLockReleaseAsync(
        string configDir,
        string fileName,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        DateTime deadline = DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (!IsLockHeld(configDir, fileName))
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Loads the persisted Telegram update offset for the given bot token, or 0 if absent/mismatched.
    /// </summary>
    public static long LoadUpdateOffset(string configDir, string botToken)
    {
        if (string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(botToken))
        {
            return 0;
        }

        try
        {
            string path = Path.Combine(configDir, UpdateOffsetFileName);
            if (!File.Exists(path))
            {
                return 0;
            }

            string content = File.ReadAllText(path).Trim();
            int colonIdx = content.IndexOf(':');
            if (colonIdx <= 0 || colonIdx >= content.Length - 1)
            {
                return 0;
            }

            string storedHash = content[..colonIdx];
            string rawOffset = content[(colonIdx + 1)..];
            if (!string.Equals(storedHash, ComputeTokenFingerprint(botToken), StringComparison.Ordinal))
            {
                return 0;
            }

            return long.TryParse(rawOffset, out long offset) && offset > 0 ? offset : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Atomically persists the Telegram update offset scoped to the bot token fingerprint.
    /// </summary>
    public static void SaveUpdateOffset(string configDir, string botToken, long offset)
    {
        if (offset <= 0 || string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(botToken))
        {
            return;
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(configDir);
            string targetPath = Path.Combine(configDir, UpdateOffsetFileName);
            tempPath = Path.Combine(configDir, $"{UpdateOffsetFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            string payload = $"{ComputeTokenFingerprint(botToken)}:{offset}";
            File.WriteAllText(tempPath, payload);
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Non-fatal persistence failure.
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
    }

    private static string ComputeTokenFingerprint(string botToken)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(botToken.Trim()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }
}
