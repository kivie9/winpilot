using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinPilot.Core.Services;

public sealed record DriveMetric(string Name, double FreeGb, double TotalGb);

public sealed record SystemMetrics(
    int CpuUsagePercent,
    long UsedRamMb,
    long TotalRamMb,
    int RamUsagePercent,
    int ProcessCount,
    IReadOnlyList<DriveMetric> Drives);

public interface IRemoteSystemController
{
    SystemMetrics GetSystemMetrics();
    (bool Success, string Detail) LockWorkstation();
    (bool Success, string Detail) Sleep();
    (bool Success, string Detail) SchedulePowerAction(bool restart, int delaySeconds);
    (bool Success, string Detail) CancelScheduledPowerAction();
    byte[]? CaptureScreenPng();
    Task<(bool Success, string Detail)> UnlockWorkstationAsync(string passcode, CancellationToken ct = default) =>
        Task.FromResult((false, "⚠️ Tính năng mở khóa từ xa chưa được kích hoạt."));
}

/// <summary>
/// Windows implementation of system metrics, power/session actions, and screenshot capture.
/// </summary>
public sealed class WindowsRemoteSystemController : IRemoteSystemController
{
    private readonly Func<byte[]?>? _screenCapturer;
    private readonly Func<string, CancellationToken, Task<(bool Success, string Detail)>>? _unlockHandler;

    public WindowsRemoteSystemController(
        Func<byte[]?>? screenCapturer = null,
        Func<string, CancellationToken, Task<(bool Success, string Detail)>>? unlockHandler = null)
    {
        _screenCapturer = screenCapturer;
        _unlockHandler = unlockHandler;
    }

    public SystemMetrics GetSystemMetrics()
    {
        int cpu = SampleCpuUsagePercent();
        var (usedRamMb, totalRamMb, ramPercent) = QueryMemory();

        var drives = new List<DriveMetric>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                double totalGb = Math.Round(d.TotalSize / 1073741824.0, 1);
                double freeGb = Math.Round(d.AvailableFreeSpace / 1073741824.0, 1);
                drives.Add(new DriveMetric(d.Name.TrimEnd('\\'), freeGb, totalGb));
            }
        }
        catch
        {
            // Ignore drive enumeration failures.
        }

        int processCount = 0;
        Process[]? procs = null;
        try
        {
            procs = Process.GetProcesses();
            processCount = procs.Length;
        }
        catch
        {
            // Ignore process count errors.
        }
        finally
        {
            if (procs is not null)
            {
                foreach (var p in procs) p.Dispose();
            }
        }

        return new SystemMetrics(cpu, usedRamMb, totalRamMb, ramPercent, processCount, drives);
    }

    public (bool Success, string Detail) LockWorkstation()
    {
        bool ok = LockWorkStation();
        return ok
            ? (true, "🔒 Đã khóa màn hình Windows.")
            : (false, "⚠️ Không thể khóa màn hình Windows.");
    }

    public (bool Success, string Detail) Sleep()
    {
        TryEnableShutdownPrivilege();
        bool ok = SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
        return ok
            ? (true, "✅ Đã gửi yêu cầu chuyển sang chế độ Ngủ (Sleep).")
            : (false, "⚠️ Không thể chuyển sang chế độ Ngủ (Sleep).");
    }

    private static void TryEnableShutdownPrivilege()
    {
        IntPtr tokenHandle = IntPtr.Zero;
        try
        {
            const uint TokenAdjustPrivileges = 0x0020;
            const uint TokenQuery = 0x0008;
            const uint SePrivilegeEnabled = 0x00000002;

            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out tokenHandle))
            {
                return;
            }

            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out LUID luid))
            {
                return;
            }

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Best-effort privilege acquisition.
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero)
            {
                CloseHandle(tokenHandle);
            }
        }
    }

    public (bool Success, string Detail) SchedulePowerAction(bool restart, int delaySeconds)
    {
        int clamped = Math.Clamp(delaySeconds, 5, 86400);
        string flag = restart ? "/r" : "/s";
        string label = restart ? "khởi động lại" : "tắt máy";

        var (exitCode, output) = RunShutdownExe($"{flag} /t {clamped}");
        if (exitCode == 0)
        {
            return (true, $"⏳ Đã hẹn giờ {label} sau {clamped} giây. Nhắn /cancel để hủy.");
        }

        return (false, $"❌ Không thể hẹn giờ {label} (mã {exitCode}): {output}");
    }

    public (bool Success, string Detail) CancelScheduledPowerAction()
    {
        var (exitCode, output) = RunShutdownExe("/a");
        if (exitCode == 0)
        {
            return (true, "✅ Đã hủy lịch tắt máy / khởi động lại.");
        }

        if (exitCode == 1116)
        {
            return (false, "Hiện không có lịch tắt máy hoặc khởi động lại nào đang chạy.");
        }

        return (false, $"❌ Không thể hủy lịch tắt máy (mã {exitCode}): {output}");
    }

    public byte[]? CaptureScreenPng() => _screenCapturer?.Invoke();

    public Task<(bool Success, string Detail)> UnlockWorkstationAsync(string passcode, CancellationToken ct = default) =>
        _unlockHandler is not null
            ? _unlockHandler(passcode, ct)
            : Task.FromResult((false, "⚠️ Tính năng mở khóa từ xa chưa được kích hoạt."));

    private static (int ExitCode, string Output) RunShutdownExe(string args)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "shutdown.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            string msg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            return (proc.ExitCode, msg);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static int SampleCpuUsagePercent()
    {
        try
        {
            if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return 0;
            Thread.Sleep(250);
            if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return 0;

            ulong idleDiff = FileTimeToUInt64(idle2) - FileTimeToUInt64(idle1);
            ulong kernelDiff = FileTimeToUInt64(kernel2) - FileTimeToUInt64(kernel1);
            ulong userDiff = FileTimeToUInt64(user2) - FileTimeToUInt64(user1);

            ulong total = kernelDiff + userDiff;
            if (total == 0) return 0;

            double busy = total >= idleDiff ? total - idleDiff : 0;
            return (int)Math.Clamp(Math.Round(busy * 100.0 / total), 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    private static (long UsedMb, long TotalMb, int Percent) QueryMemory()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
            {
                return (0, 0, 0);
            }

            long totalMb = (long)(mem.ullTotalPhys / (1024 * 1024));
            long availMb = (long)(mem.ullAvailPhys / (1024 * 1024));
            long usedMb = Math.Max(0, totalMb - availMb);
            int percent = totalMb > 0 ? (int)Math.Clamp(Math.Round(usedMb * 100.0 / totalMb), 0, 100) : 0;
            return (usedMb, totalMb, percent);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private static ulong FileTimeToUInt64(FILETIME ft) =>
        ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr TokenHandle,
        bool DisableAllPrivileges,
        ref TOKEN_PRIVILEGES NewState,
        uint BufferLength,
        IntPtr PreviousState,
        IntPtr ReturnLength);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
}
