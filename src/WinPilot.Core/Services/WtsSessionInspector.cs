using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinPilot.Core.Security;

namespace WinPilot.Core.Services;

public enum WtsConnectState
{
    Active = 0,
    Connected = 1,
    ConnectQuery = 2,
    Shadow = 3,
    Disconnected = 4,
    Idle = 5,
    Listen = 6,
    Reset = 7,
    Down = 8,
    Init = 9
}

public enum SessionLockState
{
    Unknown = 0,
    Locked = 1,
    Unlocked = 2
}

public sealed record WtsSessionSnapshot(
    uint SessionId,
    string WinStationName,
    string UserName,
    string DomainName,
    WtsConnectState State,
    SessionLockState LockState);

public sealed record RdpSystemStatus(bool Enabled, int Port, bool TsconExists);

/// <summary>
/// Inspects Windows Terminal Services sessions, console lock state, and local RDP configuration.
/// </summary>
public static class WtsSessionInspector
{
    public const string TsconExecutablePath = @"C:\Windows\System32\tscon.exe";

    private const int WtsUserNameInfoClass = 5;
    private const int WtsDomainNameInfoClass = 7;
    private const int WtsSessionInfoExClass = 25;

    private const int WtsSessionStateLock = 0;
    private const int WtsSessionStateUnlock = 1;

    public static IReadOnlyList<WtsSessionSnapshot> EnumerateSessions()
    {
        var results = new List<WtsSessionSnapshot>();
        IntPtr sessionInfoPtr = IntPtr.Zero;
        int count = 0;

        try
        {
            if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out sessionInfoPtr, out count) ||
                sessionInfoPtr == IntPtr.Zero ||
                count <= 0)
            {
                return results;
            }

            int structSize = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                IntPtr current = IntPtr.Add(sessionInfoPtr, i * structSize);
                var raw = Marshal.PtrToStructure<WTS_SESSION_INFO>(current);

                string winStation = raw.pWinStationName != IntPtr.Zero
                    ? Marshal.PtrToStringUni(raw.pWinStationName) ?? string.Empty
                    : string.Empty;
                string userName = QuerySessionString(raw.SessionID, WtsUserNameInfoClass);
                string domainName = QuerySessionString(raw.SessionID, WtsDomainNameInfoClass);
                SessionLockState lockState = QuerySessionLockState(raw.SessionID);

                results.Add(new WtsSessionSnapshot(
                    raw.SessionID,
                    winStation,
                    userName,
                    domainName,
                    raw.State,
                    lockState));
            }
        }
        catch
        {
            // Best-effort enumeration.
        }
        finally
        {
            if (sessionInfoPtr != IntPtr.Zero)
            {
                WTSFreeMemory(sessionInfoPtr);
            }
        }

        return results;
    }

    public static uint GetActiveConsoleSessionId()
    {
        try
        {
            return WTSGetActiveConsoleSessionId();
        }
        catch
        {
            return 0xFFFFFFFF;
        }
    }

    public static bool MatchesUser(
        WtsSessionSnapshot session,
        string configuredUsername,
        string configuredDomain,
        string? fallbackLocalUserName = null)
    {
        if (string.IsNullOrWhiteSpace(session.UserName))
        {
            return false;
        }

        var (parsedUser, parsedDomain) = LsaSecretStore.ParseUsernameAndDomain(configuredUsername, configuredDomain);
        if (string.IsNullOrWhiteSpace(parsedUser))
        {
            return false;
        }

        bool userMatches = string.Equals(session.UserName.Trim(), parsedUser, StringComparison.OrdinalIgnoreCase);

        if (!userMatches && !string.IsNullOrWhiteSpace(fallbackLocalUserName))
        {
            bool looksLikeMsa = parsedUser.Contains('@') ||
                                string.Equals(parsedDomain, "MicrosoftAccount", StringComparison.OrdinalIgnoreCase);
            if (looksLikeMsa)
            {
                userMatches = string.Equals(
                    session.UserName.Trim(),
                    fallbackLocalUserName.Trim(),
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!userMatches)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsedDomain) ||
            string.Equals(parsedDomain, "MicrosoftAccount", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parsedDomain, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrWhiteSpace(session.DomainName) ||
               string.Equals(session.DomainName.Trim(), parsedDomain, StringComparison.OrdinalIgnoreCase);
    }

    public static WtsSessionSnapshot? FindActiveRdpSession(
        IReadOnlyList<WtsSessionSnapshot> sessions,
        string configuredUsername,
        string configuredDomain,
        string? fallbackLocalUserName = null)
    {
        foreach (var s in sessions)
        {
            if (s.State == WtsConnectState.Active &&
                s.WinStationName.StartsWith("RDP-Tcp", StringComparison.OrdinalIgnoreCase) &&
                MatchesUser(s, configuredUsername, configuredDomain, fallbackLocalUserName))
            {
                return s;
            }
        }

        return null;
    }

    public static bool IsConsoleUnlockedForUser(
        IReadOnlyList<WtsSessionSnapshot> sessions,
        string configuredUsername,
        string configuredDomain,
        string? fallbackLocalUserName = null)
    {
        foreach (var s in sessions)
        {
            if (s.State == WtsConnectState.Active &&
                string.Equals(s.WinStationName, "Console", StringComparison.OrdinalIgnoreCase) &&
                s.LockState == SessionLockState.Unlocked &&
                MatchesUser(s, configuredUsername, configuredDomain, fallbackLocalUserName))
            {
                return true;
            }
        }

        return false;
    }

    public static RdpSystemStatus QueryRdpStatus()
    {
        bool enabled = false;
        int port = 3389;

        try
        {
            using var tsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
            if (tsKey?.GetValue("fDenyTSConnections") is int denyVal)
            {
                enabled = denyVal == 0;
            }
        }
        catch
        {
            // Ignore registry probe failures.
        }

        try
        {
            using var tcpKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            if (tcpKey?.GetValue("PortNumber") is int portVal && portVal is > 0 and <= 65535)
            {
                port = portVal;
            }
        }
        catch
        {
            // Fallback to 3389.
        }

        bool tsconExists = File.Exists(TsconExecutablePath);
        return new RdpSystemStatus(enabled, port, tsconExists);
    }

    private static string QuerySessionString(uint sessionId, int infoClass)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out buffer, out uint bytesReturned) ||
                buffer == IntPtr.Zero ||
                bytesReturned < 2)
            {
                return string.Empty;
            }

            return Marshal.PtrToStringUni(buffer)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }
    }

    private static SessionLockState QuerySessionLockState(uint sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WtsSessionInfoExClass, out buffer, out uint bytesReturned) ||
                buffer == IntPtr.Zero ||
                bytesReturned < 20)
            {
                return SessionLockState.Unknown;
            }

            int level = Marshal.ReadInt32(buffer, 0);
            if (level != 1)
            {
                return SessionLockState.Unknown;
            }

            int sessionFlags = Marshal.ReadInt32(buffer, 16);
            return sessionFlags switch
            {
                WtsSessionStateUnlock => SessionLockState.Unlocked,
                WtsSessionStateLock => SessionLockState.Locked,
                _ => SessionLockState.Unknown
            };
        }
        catch
        {
            return SessionLockState.Unknown;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionID;
        public IntPtr pWinStationName;
        public WtsConnectState State;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr hServer,
        uint reserved,
        uint version,
        out IntPtr ppSessionInfo,
        out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer,
        uint sessionId,
        int wtsInfoClass,
        out IntPtr ppBuffer,
        out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
}
