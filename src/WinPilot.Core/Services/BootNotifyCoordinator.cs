using System.Diagnostics;
using System.Xml.Linq;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

/// <summary>
/// Coordinates boot session identification, cross-session deduplication, locking,
/// and effective user resolution between pre-logon (--boot-notify) and user logon (--startup).
/// </summary>
public static class BootNotifyCoordinator
{
    public const string MarkerFileName = "last-boot-notify.txt";
    public const string LockFileName = "boot-notify.lock";
    public const string ForceRunFlagFileName = "boot-notify-force.flag";

    public static string GetCurrentBootSessionId(Func<string?>? eventXmlProvider = null)
    {
        string? xml = (eventXmlProvider ?? QueryLatestKernelBootEvent27Xml)();
        string? parsed = ParseKernelBootEvent27Id(xml);
        if (!string.IsNullOrWhiteSpace(parsed))
        {
            return parsed;
        }

        long bootUtcTicks = (DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64)).UtcTicks;
        return $"tick:{bootUtcTicks}";
    }

    public static string? ParseKernelBootEvent27Id(string? eventXml)
    {
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Parse(eventXml);
            var bootTypeEl = doc.Descendants()
                .FirstOrDefault(e =>
                    string.Equals(e.Name.LocalName, "Data", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.Attribute("Name")?.Value, "BootType", StringComparison.OrdinalIgnoreCase));

            string? bootType = bootTypeEl?.Value.Trim();
            if (!string.Equals(bootType, "0", StringComparison.Ordinal) &&
                !string.Equals(bootType, "1", StringComparison.Ordinal))
            {
                return null;
            }

            var recordIdEl = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "EventRecordID", StringComparison.OrdinalIgnoreCase));

            string? rawId = recordIdEl?.Value.Trim();
            if (long.TryParse(rawId, out long recordId) && recordId > 0)
            {
                return $"evt27:{recordId}";
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string? QueryLatestKernelBootEvent27Xml()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = "qe System /q:\"*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27] and EventData[(Data[@Name='BootType']='0' or Data[@Name='BootType']='1')]]\" /c:1 /rd:true /f:xml",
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

    public static bool WasSentForBoot(string configDir, string bootSessionId)
    {
        if (string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(bootSessionId))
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
            if (string.IsNullOrWhiteSpace(saved))
            {
                return false;
            }

            if (string.Equals(saved, bootSessionId, StringComparison.Ordinal))
            {
                return true;
            }

            if (TryParseTickMarker(saved, out long savedTicks) &&
                TryParseTickMarker(bootSessionId, out long currentTicks))
            {
                return Math.Abs(currentTicks - savedTicks) < TimeSpan.FromMinutes(2).Ticks;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static void MarkSentForBoot(string configDir, string bootSessionId)
    {
        if (string.IsNullOrWhiteSpace(configDir) || string.IsNullOrWhiteSpace(bootSessionId))
        {
            return;
        }

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(configDir);
            string markerPath = Path.Combine(configDir, MarkerFileName);
            tempPath = Path.Combine(configDir, $"{MarkerFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, bootSessionId);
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

    public static async Task<IDisposable?> AcquireLockAsync(
        string configDir,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(configDir);
        }
        catch
        {
            return null;
        }

        string lockPath = Path.Combine(configDir, LockFileName);
        DateTime deadline = DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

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

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void WriteForceRunFlag(string configDir)
    {
        if (string.IsNullOrWhiteSpace(configDir))
        {
            return;
        }

        Directory.CreateDirectory(configDir);
        string flagPath = Path.Combine(configDir, ForceRunFlagFileName);
        File.WriteAllText(flagPath, DateTimeOffset.UtcNow.ToString("O"));
    }

    public static bool ConsumeForceRunFlag(string configDir)
    {
        if (string.IsNullOrWhiteSpace(configDir))
        {
            return false;
        }

        string flagPath = Path.Combine(configDir, ForceRunFlagFileName);
        if (!File.Exists(flagPath))
        {
            return false;
        }

        try
        {
            File.Delete(flagPath);
        }
        catch
        {
            // Non-fatal
        }

        return true;
    }

    public static string ResolveEffectiveUserName(AppConfig config, string? configFilePath)
    {
        if (!string.IsNullOrWhiteSpace(config.General.OwnerUserName))
        {
            return config.General.OwnerUserName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(configFilePath))
        {
            string[] parts = configFilePath.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (string.Equals(parts[i], "Users", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(parts[i + 1]))
                {
                    return parts[i + 1];
                }
            }
        }

        return Environment.UserName;
    }

    private static bool TryParseTickMarker(string value, out long ticks)
    {
        if (value.StartsWith("tick:", StringComparison.Ordinal))
        {
            return long.TryParse(value["tick:".Length..], out ticks);
        }

        return long.TryParse(value, out ticks);
    }
}
