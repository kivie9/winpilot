using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

/// <summary>
/// Registers and manages Windows Task Scheduler tasks for pre-logon boot notifications
/// and scheduled wake timers from Hibernate/Sleep.
/// </summary>
public sealed class WindowsScheduledTaskService
{
    public const string BootNotifyTaskName = "WinPilot_BootNotify";
    public const string PreLogonRemoteTaskName = "WinPilot_PreLogonRemote";
    public const string WakeScheduleTaskName = "WinPilot_WakeSchedule";
    public const string WakePingArgument = "--wake-ping";
    public const string RemoteAgentArgument = "--remote-agent";
    public const string ConfigArgument = "--config";

    public static string? ResolveUserScopedDotnetRoot()
    {
        string machineFxr = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "host", "fxr");
        if (HasHostFxr(machineFxr))
        {
            return null;
        }

        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT", EnvironmentVariableTarget.User)
        };

        try
        {
            string runtimeDir = RuntimeEnvironment.GetRuntimeDirectory()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // <root>\shared\Microsoft.NETCore.App\<version> -> 3 parents up = <root>
            DirectoryInfo? rootDir = Directory.GetParent(runtimeDir)?.Parent?.Parent;
            if (rootDir is not null)
            {
                candidates.Add(rootDir.FullName);
            }
        }
        catch
        {
            // Ignore probe errors.
        }

        foreach (string? candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string clean = candidate.Trim().Trim('"');
            if (HasHostFxr(Path.Combine(clean, "host", "fxr")))
            {
                return clean;
            }
        }

        return null;
    }

    private static bool HasHostFxr(string fxrPath)
    {
        try
        {
            return Directory.Exists(fxrPath) && Directory.EnumerateDirectories(fxrPath).Any();
        }
        catch
        {
            return false;
        }
    }

    private static (string Command, string Arguments) BuildExecAction(
        string executablePath,
        string rawArgs,
        string? dotnetRoot)
    {
        string cleanExe = executablePath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            return (SecurityElement.Escape(cleanExe) ?? string.Empty,
                SecurityElement.Escape(rawArgs) ?? string.Empty);
        }

        string cleanDotnet = dotnetRoot.Trim().Trim('"');
        string cmdArgs = $"/d /c set \"DOTNET_ROOT={cleanDotnet}\" && \"{cleanExe}\" {rawArgs}";
        return ("cmd.exe", SecurityElement.Escape(cmdArgs) ?? string.Empty);
    }

    public static string BuildBootNotifyTaskXml(string executablePath, string configPath, string? dotnetRoot = null)
    {
        return BuildSystemBootTaskXml(
            executablePath,
            configPath,
            WindowsStartupManager.BootNotifyArgument,
            dotnetRoot,
            executionTimeLimit: "PT10M",
            restartOnFailure: false);
    }

    public static string BuildPreLogonRemoteTaskXml(string executablePath, string configPath, string? dotnetRoot = null)
    {
        return BuildSystemBootTaskXml(
            executablePath,
            configPath,
            RemoteAgentArgument,
            dotnetRoot,
            executionTimeLimit: "PT0S",
            restartOnFailure: true);
    }

    private static string BuildSystemBootTaskXml(
        string executablePath,
        string configPath,
        string modeArgument,
        string? dotnetRoot,
        string executionTimeLimit,
        bool restartOnFailure)
    {
        string cleanConfig = configPath.Trim().Trim('"');
        string rawArgs = $"{modeArgument} {ConfigArgument} \"{cleanConfig}\"";
        var (command, args) = BuildExecAction(executablePath, rawArgs, dotnetRoot);
        string restartBlock = restartOnFailure
            ? """

                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
            """
            : string.Empty;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                  <Delay>PT5S</Delay>
                </BootTrigger>
                <EventTrigger>
                  <Enabled>true</Enabled>
                  <Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27] and EventData[Data[@Name='BootType']='1']]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>
                  <Delay>PT5S</Delay>
                </EventTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>{executionTimeLimit}</ExecutionTimeLimit>
                <Priority>7</Priority>{restartBlock}
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{args}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public static string BuildWakeScheduleTaskXml(string executablePath, WakeScheduleSettings schedule, string? dotnetRoot = null)
    {
        var (command, args) = BuildExecAction(executablePath, WakePingArgument, dotnetRoot);
        if (!TimeSpan.TryParseExact(
                (schedule.WakeTime ?? string.Empty).Trim(),
                new[] { @"hh\:mm", @"h\:mm" },
                CultureInfo.InvariantCulture,
                out var tod))
        {
            tod = new TimeSpan(7, 30, 0);
        }

        string startBoundary = $"2026-01-01T{tod.Hours:D2}:{tod.Minutes:D2}:00";
        var distinctDays = (schedule.DaysOfWeek ?? new List<int>())
            .Where(d => d is >= 0 and <= 6)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        string scheduleElement;
        if (distinctDays.Count == 0 || distinctDays.Count == 7)
        {
            scheduleElement = """
                  <ScheduleByDay>
                    <DaysInterval>1</DaysInterval>
                  </ScheduleByDay>
            """;
        }
        else
        {
            var dayTags = new StringBuilder();
            foreach (int day in distinctDays)
            {
                string tag = day switch
                {
                    0 => "<Sunday />",
                    1 => "<Monday />",
                    2 => "<Tuesday />",
                    3 => "<Wednesday />",
                    4 => "<Thursday />",
                    5 => "<Friday />",
                    6 => "<Saturday />",
                    _ => string.Empty
                };
                if (!string.IsNullOrEmpty(tag))
                {
                    dayTags.Append("        ").AppendLine(tag);
                }
            }

            scheduleElement = $"""
                  <ScheduleByWeek>
                    <WeeksInterval>1</WeeksInterval>
                    <DaysOfWeek>
            {dayTags.ToString().TrimEnd()}
                    </DaysOfWeek>
                  </ScheduleByWeek>
            """;
        }

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{startBoundary}</StartBoundary>
                  <Enabled>true</Enabled>
            {scheduleElement}
                </CalendarTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>true</WakeToRun>
                <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{args}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public bool? QueryTaskRegistered(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{taskName}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(3000);

            if (proc.ExitCode == 0) return true;

            string combined = $"{stdout}\n{stderr}";
            if (combined.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("truy cập bị từ chối", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return false;
        }
        catch
        {
            return null;
        }
    }

    public void RegisterBootNotifyTask(string executablePath, string configPath)
    {
        string xml = BuildBootNotifyTaskXml(executablePath, configPath, ResolveUserScopedDotnetRoot());
        RunElevatedTaskCreation(BootNotifyTaskName, xml, extraCommands: null);
    }

    public void UnregisterBootNotifyTask()
    {
        RunElevatedTaskDeletion(BootNotifyTaskName);
    }

    public void RunBootNotifyTaskNow()
    {
        RunElevatedScript(new[]
        {
            $"schtasks /Run /TN \"{BootNotifyTaskName}\""
        });
    }

    public void SyncAndRunBootNotifyTaskNow(string executablePath, string configPath)
    {
        string xml = BuildBootNotifyTaskXml(executablePath, configPath, ResolveUserScopedDotnetRoot());
        RunElevatedTaskCreation(
            BootNotifyTaskName,
            xml,
            extraCommands: new[] { $"schtasks /Run /TN \"{BootNotifyTaskName}\"" });
    }

    private static string[] BuildStopPreLogonRemoteCommands() => new[]
    {
        $"(schtasks /End /TN \"{PreLogonRemoteTaskName}\" >nul 2>&1) || (ver >nul)",
        "(taskkill /F /IM WinPilot.exe /FI \"SESSION eq 0\" >nul 2>&1) || (ver >nul)"
    };

    public void RegisterPreLogonRemoteTask(string executablePath, string configPath, bool startImmediately = true)
    {
        string xml = BuildPreLogonRemoteTaskXml(executablePath, configPath, ResolveUserScopedDotnetRoot());
        string[]? extra = startImmediately
            ? new[]
            {
                "ping 127.0.0.1 -n 2 >nul",
                $"schtasks /Run /TN \"{PreLogonRemoteTaskName}\""
            }
            : null;
        RunElevatedTaskCreation(
            PreLogonRemoteTaskName,
            xml,
            preCommands: startImmediately ? BuildStopPreLogonRemoteCommands() : null,
            extraCommands: extra);
    }

    public void SyncAndRestartPreLogonRemoteTask(string executablePath, string configPath)
    {
        string xml = BuildPreLogonRemoteTaskXml(executablePath, configPath, ResolveUserScopedDotnetRoot());
        RunElevatedTaskCreation(
            PreLogonRemoteTaskName,
            xml,
            preCommands: BuildStopPreLogonRemoteCommands(),
            extraCommands: new[]
            {
                "ping 127.0.0.1 -n 2 >nul",
                $"schtasks /Run /TN \"{PreLogonRemoteTaskName}\""
            });
    }

    public void UnregisterPreLogonRemoteTask()
    {
        var cmds = new List<string>(BuildStopPreLogonRemoteCommands())
        {
            $"schtasks /Query /TN \"{PreLogonRemoteTaskName}\" >nul 2>&1 || exit /b 0",
            $"schtasks /Delete /TN \"{PreLogonRemoteTaskName}\" /F"
        };
        RunElevatedScript(cmds);
    }

    public void RegisterWakeScheduleTask(string executablePath, WakeScheduleSettings schedule)
    {
        string xml = BuildWakeScheduleTaskXml(executablePath, schedule, ResolveUserScopedDotnetRoot());
        var extra = schedule.AutoEnableWakeTimers
            ? new[]
            {
                "powercfg /SETACVALUEINDEX SCHEME_CURRENT SUB_SLEEP RTCWAKE 1",
                "powercfg /SETDCVALUEINDEX SCHEME_CURRENT SUB_SLEEP RTCWAKE 1",
                "powercfg /SETACTIVE SCHEME_CURRENT"
            }
            : null;

        RunElevatedTaskCreation(WakeScheduleTaskName, xml, extra);
    }

    public void UnregisterWakeScheduleTask()
    {
        RunElevatedTaskDeletion(WakeScheduleTaskName);
    }

    public void RemoveAllScheduledTasks(int? excludeProcessId = null, IEnumerable<string>? extraElevatedCommands = null)
    {
        string killWinPilotCmd = excludeProcessId.HasValue
            ? $"(taskkill /F /IM WinPilot.exe /FI \"PID ne {excludeProcessId.Value}\" >nul 2>&1) || (ver >nul)"
            : "(taskkill /F /IM WinPilot.exe >nul 2>&1) || (ver >nul)";

        var cmds = new List<string>
        {
            $"(schtasks /End /TN \"{PreLogonRemoteTaskName}\" >nul 2>&1) || (ver >nul)",
            $"(schtasks /End /TN \"{BootNotifyTaskName}\" >nul 2>&1) || (ver >nul)",
            $"(schtasks /Query /TN \"{BootNotifyTaskName}\" >nul 2>&1 && schtasks /Delete /TN \"{BootNotifyTaskName}\" /F) || (ver >nul)",
            $"(schtasks /Query /TN \"{PreLogonRemoteTaskName}\" >nul 2>&1 && schtasks /Delete /TN \"{PreLogonRemoteTaskName}\" /F) || (ver >nul)",
            $"(schtasks /Query /TN \"{WakeScheduleTaskName}\" >nul 2>&1 && schtasks /Delete /TN \"{WakeScheduleTaskName}\" /F) || (ver >nul)",
            killWinPilotCmd
        };

        if (extraElevatedCommands is not null)
        {
            cmds.AddRange(extraElevatedCommands);
        }

        RunElevatedScript(cmds);
    }

    private static void RunElevatedTaskCreation(
        string taskName,
        string xmlContent,
        IEnumerable<string>? extraCommands,
        IEnumerable<string>? preCommands = null)
    {
        string tempXml = Path.Combine(Path.GetTempPath(), $"winpilot-{taskName}-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xmlContent, Encoding.Unicode);
            var cmds = new List<string>();
            if (preCommands is not null)
            {
                cmds.AddRange(preCommands);
            }
            cmds.Add($"schtasks /Create /TN \"{taskName}\" /XML \"{tempXml}\" /F");
            if (extraCommands is not null)
            {
                cmds.AddRange(extraCommands);
            }

            RunElevatedScript(cmds);
        }
        finally
        {
            TryDeleteFile(tempXml);
        }
    }

    private static void RunElevatedTaskDeletion(string taskName)
    {
        string cmd =
            $"schtasks /Query /TN \"{taskName}\" >nul 2>&1 || exit /b 0\r\n" +
            $"schtasks /Delete /TN \"{taskName}\" /F";
        RunElevatedScript(new[] { cmd });
    }

    private static void RunElevatedScript(IEnumerable<string> commands)
    {
        string id = Guid.NewGuid().ToString("N");
        string scriptPath = Path.Combine(Path.GetTempPath(), $"winpilot-elev-{id}.cmd");
        string logPath = Path.Combine(Path.GetTempPath(), $"winpilot-elev-{id}.log");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        foreach (string cmd in commands)
        {
            sb.AppendLine($"({cmd}) >> \"{logPath}\" 2>&1");
            sb.AppendLine("if errorlevel 1 exit /b %errorlevel%");
        }

        try
        {
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{scriptPath}\"\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Không thể khởi chạy tiến trình quản trị.");
            proc.WaitForExit(30000);

            if (proc.ExitCode != 0)
            {
                string logDetail = File.Exists(logPath) ? File.ReadAllText(logPath).Trim() : string.Empty;
                string detail = string.IsNullOrWhiteSpace(logDetail)
                    ? $"Mã lỗi {proc.ExitCode}"
                    : logDetail;
                throw new InvalidOperationException($"Thao tác Task Scheduler thất bại: {detail}");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Bạn đã hủy hộp thoại cấp quyền quản trị (UAC).");
        }
        finally
        {
            TryDeleteFile(scriptPath);
            TryDeleteFile(logPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
