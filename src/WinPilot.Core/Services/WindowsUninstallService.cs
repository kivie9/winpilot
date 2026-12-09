using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using WinPilot.Core.Security;

namespace WinPilot.Core.Services;

public sealed record UninstallOptions(
    string CurrentExecutablePath,
    bool DeleteUserData = true,
    bool DeleteBinaries = true,
    bool AllowElevation = true,
    string? AppDataDirectory = null,
    string? LocalAppDataDirectory = null,
    string? UninstallRegistryPath = null);

public sealed record UninstallResult(
    bool RemovedScheduledTasks,
    bool RemovedStartupRegistry,
    bool RemovedUninstallRegistry,
    bool ScheduledPostExitCleanup,
    bool PreservedDevelopmentBinaries);

/// <summary>
/// Registers WinPilot in Windows Apps & Features and performs full, user-friendly uninstall cleanup.
/// </summary>
public static class WindowsUninstallService
{
    public const string UninstallArgument = "--uninstall";
    public const string DefaultUninstallRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinPilot";
    public const string MainExecutableFileName = "WinPilot.exe";
    public const string UninstallerExecutableFileName = "Uninstall-WinPilot.exe";

    public static string BuildUninstallCommand(string mainExecutablePath)
    {
        string clean = mainExecutablePath.Trim().Trim('"');
        string? dir = Path.GetDirectoryName(clean);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            string sideBySideUninstaller = Path.Combine(dir, UninstallerExecutableFileName);
            if (File.Exists(sideBySideUninstaller))
            {
                return $"\"{sideBySideUninstaller}\"";
            }
        }

        return $"\"{clean}\" {UninstallArgument}";
    }

    public static void RegisterUninstallEntry(
        string mainExecutablePath,
        string? version = null,
        string registrySubKey = DefaultUninstallRegistryPath)
    {
        if (string.IsNullOrWhiteSpace(mainExecutablePath))
        {
            return;
        }

        string cleanExe = mainExecutablePath.Trim().Trim('"');
        string installDir = Path.GetDirectoryName(cleanExe) ?? string.Empty;
        string displayVersion = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();

        int estimatedSizeKb = 2500;
        try
        {
            if (File.Exists(cleanExe))
            {
                long bytes = new FileInfo(cleanExe).Length;
                estimatedSizeKb = Math.Max(500, (int)Math.Ceiling(bytes / 1024.0));
            }
        }
        catch
        {
            // Keep default estimated size.
        }

        using var key = Registry.CurrentUser.CreateSubKey(registrySubKey, writable: true);
        if (key is null)
        {
            return;
        }

        key.SetValue("DisplayName", "WinPilot", RegistryValueKind.String);
        key.SetValue("DisplayVersion", displayVersion, RegistryValueKind.String);
        key.SetValue("Publisher", "WinPilot", RegistryValueKind.String);
        key.SetValue("DisplayIcon", cleanExe, RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", BuildUninstallCommand(cleanExe), RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", estimatedSizeKb, RegistryValueKind.DWord);
    }

    public static void UnregisterUninstallEntry(string registrySubKey = DefaultUninstallRegistryPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(registrySubKey, throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    public static bool IsDevelopmentBuildDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return true;
        }

        string normalized = directoryPath.Trim().Replace('/', '\\');
        if (normalized.Contains(@"\bin\Debug", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\bin\Release", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(@"\obj", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            string? current = Path.GetFullPath(normalized);
            for (int i = 0; i < 3 && !string.IsNullOrWhiteSpace(current); i++)
            {
                if (Directory.Exists(current) &&
                    (Directory.EnumerateFiles(current, "*.sln").Any() ||
                     Directory.EnumerateFiles(current, "*.csproj").Any()))
                {
                    return true;
                }

                current = Directory.GetParent(current)?.FullName;
            }
        }
        catch
        {
            // Ignore probe failure.
        }

        return false;
    }

    public static bool NeedsAdminCleanup(WindowsScheduledTaskService taskService, string appDataDir)
    {
        string[] taskNames =
        {
            WindowsScheduledTaskService.BootNotifyTaskName,
            WindowsScheduledTaskService.PreLogonRemoteTaskName,
            WindowsScheduledTaskService.WakeScheduleTaskName
        };

        foreach (string taskName in taskNames)
        {
            bool? registered = taskService.QueryTaskRegistered(taskName);
            if (registered is true or null)
            {
                return true;
            }
        }

        if (RemoteAgentCoordinator.IsLockHeld(appDataDir, RemoteAgentCoordinator.AgentInstanceLockFileName))
        {
            return true;
        }

        try
        {
            string cfgPath = Path.Combine(appDataDir, "config.json");
            if (File.Exists(cfgPath))
            {
                var cfg = new ConfigService(cfgPath, preserveExistingUserSecrets: true).Load();
                if (cfg.General.PreLogonBootNotifyEnabled ||
                    cfg.Telegram.EnablePreLogonRemoteCommands ||
                    cfg.WakeSchedule.Enabled ||
                    cfg.RemoteUnlock.CredentialsStoredInLsa)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable config during uninstall probe.
        }

        return false;
    }

    public static string BuildPostExitCleanupScript(
        IEnumerable<string> filesToDelete,
        IEnumerable<string> directoriesToDelete)
    {
        var files = filesToDelete
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var dirs = directoriesToDelete
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("for /L %%i in (1,1,5) do (");
        sb.AppendLine("  ping 127.0.0.1 -n 2 >nul");
        foreach (string file in files)
        {
            sb.AppendLine($"  if exist \"{file}\" del /F /Q \"{file}\" >nul 2>&1");
        }
        foreach (string dir in dirs)
        {
            sb.AppendLine($"  if exist \"{dir}\" rd /S /Q \"{dir}\" >nul 2>&1");
        }
        sb.AppendLine(")");
        sb.AppendLine("del /F /Q \"%~f0\" >nul 2>&1");
        return sb.ToString();
    }

    public static UninstallResult ExecuteUninstall(
        UninstallOptions options,
        WindowsStartupManager? startupManager = null,
        WindowsScheduledTaskService? taskService = null)
    {
        startupManager ??= new WindowsStartupManager();
        taskService ??= new WindowsScheduledTaskService();

        string appDataDir = string.IsNullOrWhiteSpace(options.AppDataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinPilot")
            : options.AppDataDirectory;
        string localAppDataDir = string.IsNullOrWhiteSpace(options.LocalAppDataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPilot")
            : options.LocalAppDataDirectory;
        string regPath = string.IsNullOrWhiteSpace(options.UninstallRegistryPath)
            ? DefaultUninstallRegistryPath
            : options.UninstallRegistryPath;

        bool removedTasks = false;
        if (options.AllowElevation && NeedsAdminCleanup(taskService, appDataDir))
        {
            bool clearLsa = HasStoredLsaUnlockCredentials(appDataDir);
            string[]? extraCmds = null;
            if (clearLsa)
            {
                string cleanExe = options.CurrentExecutablePath?.Trim().Trim('"') ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(cleanExe) && File.Exists(cleanExe))
                {
                    extraCmds = new[] { $"(\"{cleanExe}\" --clear-unlock-cred >nul 2>&1) || (ver >nul)" };
                }
            }

            taskService.RemoveAllScheduledTasks(Environment.ProcessId, extraCmds);
            removedTasks = true;
        }
        else if (Environment.IsPrivilegedProcess && HasStoredLsaUnlockCredentials(appDataDir))
        {
            try { LsaSecretStore.DeleteUnlockCredential(); } catch { /* best-effort */ }
        }

        StopOtherWinPilotProcesses();

        bool removedStartup = false;
        try
        {
            startupManager.SetEnabled(false);
            removedStartup = true;
        }
        catch
        {
            // Best-effort cleanup.
        }

        UnregisterUninstallEntry(regPath);
        const bool removedUninstall = true;

        var deferredFiles = new List<string>();
        var deferredDirs = new List<string>();

        if (options.DeleteUserData)
        {
            foreach (string dir in new[] { appDataDir, localAppDataDir })
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    if (Directory.Exists(dir))
                    {
                        deferredDirs.Add(dir);
                    }
                }
            }
        }

        bool preservedDev = false;
        if (options.DeleteBinaries && !string.IsNullOrWhiteSpace(options.CurrentExecutablePath))
        {
            string cleanCurrent = options.CurrentExecutablePath.Trim().Trim('"');
            string? appDir = Path.GetDirectoryName(cleanCurrent);
            if (IsDevelopmentBuildDirectory(appDir))
            {
                preservedDev = true;
            }
            else if (!string.IsNullOrWhiteSpace(appDir))
            {
                string[] candidates =
                {
                    Path.Combine(appDir, MainExecutableFileName),
                    Path.Combine(appDir, UninstallerExecutableFileName),
                    cleanCurrent
                };

                foreach (string file in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(file))
                    {
                        deferredFiles.Add(file);
                    }
                }
            }
        }

        bool scheduledPostExit = false;
        if (deferredFiles.Count > 0 || deferredDirs.Count > 0)
        {
            string scriptContent = BuildPostExitCleanupScript(deferredFiles, deferredDirs);
            string scriptPath = Path.Combine(Path.GetTempPath(), $"winpilot-uninstall-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c \"\"{scriptPath}\"\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            scheduledPostExit = true;
        }

        return new UninstallResult(
            RemovedScheduledTasks: removedTasks,
            RemovedStartupRegistry: removedStartup,
            RemovedUninstallRegistry: removedUninstall,
            ScheduledPostExitCleanup: scheduledPostExit,
            PreservedDevelopmentBinaries: preservedDev);
    }

    private static void StopOtherWinPilotProcesses()
    {
        int currentPid = Environment.ProcessId;
        bool stoppedAny = false;

        foreach (string procName in new[] { "WinPilot", "Uninstall-WinPilot" })
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(procName);
            }
            catch
            {
                continue;
            }

            foreach (var p in procs)
            {
                try
                {
                    if (p.Id == currentPid) continue;
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1500);
                    stoppedAny = true;
                }
                catch
                {
                    // Ignore inaccessible or already exited process.
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        if (stoppedAny)
        {
            Thread.Sleep(350);
        }
    }

    private static bool HasStoredLsaUnlockCredentials(string appDataDir)
    {
        try
        {
            string cfgPath = Path.Combine(appDataDir, "config.json");
            if (!File.Exists(cfgPath))
            {
                return false;
            }

            var cfg = new ConfigService(cfgPath, preserveExistingUserSecrets: true).Load();
            return cfg.RemoteUnlock.CredentialsStoredInLsa;
        }
        catch
        {
            return false;
        }
    }
}
