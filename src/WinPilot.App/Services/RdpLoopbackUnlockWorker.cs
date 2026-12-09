using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json;
using Microsoft.Win32;
using WinPilot.Core.Models;
using WinPilot.Core.Security;
using WinPilot.Core.Services;
using WinForms = System.Windows.Forms;

namespace WinPilot.App.Services;

/// <summary>
/// Executes a short-lived Session 0 RDP loopback connection (127.0.0.2 via mstscax.dll)
/// and transfers the unlocked session back to the physical Console via tscon.exe.
/// Running in a dedicated child process prevents mstscax.dll COM memory leaks across unlocks.
/// </summary>
public static class RdpLoopbackUnlockWorker
{
    public const string WorkerArgument = "--rdp-unlock-worker";
    public const string ResultArgument = "--result";

    private static readonly string[] CandidateRdpClsids =
    {
        "A0C63C30-F08D-4AB4-907C-34905D770C7D", // MsTscAx.MsTscAx.11
        "8B918B82-7985-4C24-89DF-C33AD2BBFBCD", // MsTscAx.MsTscAx.10
        "A3BC03A0-041D-42E3-AD22-882B7865C9C5"  // MsTscAx.MsTscAx.9
    };

    private static readonly Guid IidIMsTscAxEvents = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");

    private sealed record WorkerResultPayload(bool Success, string Detail);

    public static async Task<(bool Success, string Detail)> SpawnWorkerAsync(
        string executablePath,
        string configPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return (false, "⚠️ Không tìm thấy file thực thi WinPilot để chạy tiến trình mở khóa.");
        }

        string resultPath = Path.Combine(
            Path.GetTempPath(),
            $"winpilot-unlock-res-{Guid.NewGuid():N}.json");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = $"{WorkerArgument} {WindowsScheduledTaskService.ConfigArgument} \"{configPath}\" {ResultArgument} \"{resultPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            string? dotnetRoot = WindowsScheduledTaskService.ResolveUserScopedDotnetRoot();
            if (!string.IsNullOrWhiteSpace(dotnetRoot))
            {
                psi.Environment["DOTNET_ROOT"] = dotnetRoot;
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, "⚠️ Không thể khởi chạy tiến trình mở khóa RDP loopback.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return (false, "⚠️ Quá thời gian chờ (30s) khi kết nối RDP loopback để mở khóa.");
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                throw;
            }

            if (File.Exists(resultPath))
            {
                string json = await File.ReadAllTextAsync(resultPath, ct).ConfigureAwait(false);
                var payload = JsonSerializer.Deserialize<WorkerResultPayload>(json);
                if (payload is not null)
                {
                    return (payload.Success, payload.Detail);
                }
            }

            return (false, $"⚠️ Tiến trình mở khóa kết thúc bất thường (mã {proc.ExitCode}).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"⚠️ Lỗi chạy tiến trình mở khóa: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(resultPath))
                {
                    File.Delete(resultPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    public static int RunFromArgs(string? configPath, string? resultPath)
    {
        (bool ok, string detail) result;
        try
        {
            result = ExecuteUnlock(configPath);
        }
        catch (Exception ex)
        {
            result = (false, $"⚠️ Lỗi mở khóa RDP loopback: {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(resultPath))
        {
            try
            {
                string json = JsonSerializer.Serialize(new WorkerResultPayload(result.ok, result.detail));
                File.WriteAllText(resultPath, json);
            }
            catch
            {
                // Best-effort result write.
            }
        }

        return result.ok ? 0 : 1;
    }

    public static (bool Success, string Detail) ExecuteUnlock(string? configPath)
    {
        var configService = new ConfigService(configPath, preserveExistingUserSecrets: true);
        AppConfig config = configService.Load();
        string fallbackUser = BootNotifyCoordinator.ResolveEffectiveUserName(config, configService.ConfigFilePath);

        RdpSystemStatus rdpStatus = WtsSessionInspector.QueryRdpStatus();
        if (!rdpStatus.Enabled)
        {
            return (false, "❌ Remote Desktop (RDP) đang tắt trên Windows. Hãy bật Remote Desktop trong Settings → System → Remote Desktop.");
        }

        if (!rdpStatus.TsconExists)
        {
            return (false, "❌ Không tìm thấy C:\\Windows\\System32\\tscon.exe (phiên bản Windows không hỗ trợ).");
        }

        UnlockCredential? cred;
        try
        {
            cred = LsaSecretStore.RetrieveUnlockCredential();
        }
        catch (Exception ex)
        {
            return (false, $"❌ Không đọc được thông tin đăng nhập từ LSA Secrets: {ex.Message}");
        }

        if (cred is null)
        {
            return (false, "⚠️ Chưa lưu mật khẩu Windows trong LSA Secrets. Hãy mở WinPilot và lưu cấu hình mở khóa từ xa.");
        }

        var initialSessions = WtsSessionInspector.EnumerateSessions();
        if (WtsSessionInspector.IsConsoleUnlockedForUser(initialSessions, cred.Username, cred.Domain, fallbackUser))
        {
            return (true, "🔓 Màn hình Windows hiện đã mở khóa sẵn.");
        }

        int rdpPort = config.RemoteUnlock.RdpPort is > 0 and <= 65535
            ? config.RemoteUnlock.RdpPort
            : rdpStatus.Port;

        string? clsid = ResolveAvailableRdpClsid();
        if (clsid is null)
        {
            return (false, "❌ Không tìm thấy ActiveX RDP client (mstscax.dll) đã đăng ký trên hệ thống.");
        }

        (bool Success, string Detail) workerResult = (false, "⚠️ Không hoàn tất được phiên mở khóa RDP.");
        Exception? staException = null;

        var staThread = new Thread(() =>
        {
            try
            {
                WinForms.Application.SetHighDpiMode(WinForms.HighDpiMode.SystemAware);
                workerResult = RunStaRdpLoopback(clsid, cred, rdpPort, fallbackUser);
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = false;
        staThread.Start();
        staThread.Join();

        if (staException is not null)
        {
            return (false, $"❌ Lỗi điều khiển RDP ActiveX: {staException.Message}");
        }

        return workerResult;
    }

    private static string? ResolveAvailableRdpClsid()
    {
        foreach (string clsid in CandidateRdpClsids)
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{clsid}}}");
                if (key is not null)
                {
                    return clsid;
                }
            }
            catch
            {
                // Try next CLSID.
            }
        }

        return null;
    }

    private static (bool Success, string Detail) RunStaRdpLoopback(
        string clsid,
        UnlockCredential cred,
        int rdpPort,
        string fallbackUser)
    {
        bool success = false;
        string detail = "⚠️ Quá thời gian chờ mở khóa qua RDP loopback.";
        bool finished = false;
        bool transferStarted = false;
        bool loginComplete = false;
        DateTime? firstActiveRdpSeenUtc = null;

        using var form = new WinForms.Form
        {
            ShowInTaskbar = false,
            FormBorderStyle = WinForms.FormBorderStyle.FixedToolWindow,
            StartPosition = WinForms.FormStartPosition.Manual,
            Location = new System.Drawing.Point(-32000, -32000),
            Size = new System.Drawing.Size(160, 120),
            Opacity = 0
        };

        var rdpHost = new DynamicRdpAxHost(clsid)
        {
            Dock = WinForms.DockStyle.Fill
        };
        form.Controls.Add(rdpHost);

        IConnectionPoint? connPoint = null;
        int adviceCookie = 0;
        dynamic? rdpObj = null;

        using var pollTimer = new WinForms.Timer { Interval = 250 };
        var startedAtUtc = DateTime.UtcNow;

        void Complete(bool ok, string msg)
        {
            if (finished) return;
            finished = true;
            success = ok;
            detail = msg;
            pollTimer.Stop();
            try
            {
                if (!transferStarted && rdpObj is not null)
                {
                    rdpObj.Disconnect();
                }
            }
            catch
            {
                // Ignore disconnect failure.
            }

            if (form.IsHandleCreated && !form.IsDisposed)
            {
                form.BeginInvoke(new Action(() =>
                {
                    if (!form.IsDisposed) form.Close();
                }));
            }
        }

        var eventSink = new RdpClientEventSink(
            onLoginComplete: () => loginComplete = true,
            onDisconnected: discReason =>
            {
                if (transferStarted || finished) return;
                int extReason = 0;
                try
                {
                    if (rdpObj is not null)
                    {
                        extReason = (int)rdpObj.ExtendedDisconnectReason;
                    }
                }
                catch
                {
                    // Ignore extended reason probe failure.
                }

                Complete(false, DescribeDisconnectError(discReason, extReason, rdpPort));
            },
            onFatalError: errorCode =>
            {
                if (transferStarted || finished) return;
                Complete(false, $"❌ Lỗi nghiêm trọng RDP client (mã {errorCode}).");
            },
            onLogonError: logonError =>
            {
                if (transferStarted || finished) return;
                Complete(false, $"❌ Lỗi xác thực đăng nhập Windows qua RDP (mã 0x{logonError:X}).");
            });

        form.Load += (_, _) =>
        {
            try
            {
                object? ocx = rdpHost.GetWrappedOcx();
                if (ocx is null)
                {
                    Complete(false, "❌ Không khởi tạo được điều khiển ActiveX RDP (mstscax.dll).");
                    return;
                }

                rdpObj = ocx;
                dynamic rdp = ocx;

                rdp.Server = "127.0.0.2";
                rdp.UserName = cred.Username;
                if (!string.IsNullOrWhiteSpace(cred.Domain))
                {
                    rdp.Domain = cred.Domain;
                }

                rdp.DesktopWidth = 800;
                rdp.DesktopHeight = 600;
                rdp.ColorDepth = 16;

                ConfigureAdvancedSettings(rdp, rdpPort);

                if (ocx is IMsRdpExtendedSettings extSettings)
                {
                    try
                    {
                        object disableUdp = true;
                        extSettings.SetProperty("DisableUDP", ref disableUdp);
                    }
                    catch
                    {
                        // Non-fatal if property is unsupported.
                    }
                }

                if (ocx is IMsTscNonScriptable nonScriptable)
                {
                    nonScriptable.SetClearTextPassword(cred.Password);
                }
                else
                {
                    Complete(false, "❌ Không truy cập được giao diện IMsTscNonScriptable để truyền mật khẩu.");
                    return;
                }

                if (ocx is IConnectionPointContainer cpc)
                {
                    Guid iid = IidIMsTscAxEvents;
                    cpc.FindConnectionPoint(ref iid, out connPoint);
                    connPoint?.Advise(eventSink, out adviceCookie);
                }

                rdp.Connect();
                pollTimer.Start();
            }
            catch (Exception ex)
            {
                Complete(false, $"❌ Không thể khởi tạo kết nối RDP loopback: {ex.Message}");
            }
        };

        pollTimer.Tick += (_, _) =>
        {
            if (finished) return;

            if ((DateTime.UtcNow - startedAtUtc) > TimeSpan.FromSeconds(20))
            {
                Complete(false, "⚠️ Quá thời gian chờ (20s) thiết lập phiên RDP loopback.");
                return;
            }

            var sessions = WtsSessionInspector.EnumerateSessions();
            var activeRdp = WtsSessionInspector.FindActiveRdpSession(
                sessions,
                cred.Username,
                cred.Domain,
                fallbackUser);

            if (activeRdp is null)
            {
                return;
            }

            firstActiveRdpSeenUtc ??= DateTime.UtcNow;
            bool readyToTransfer = loginComplete ||
                                   (DateTime.UtcNow - firstActiveRdpSeenUtc.Value) >= TimeSpan.FromMilliseconds(1000);
            if (!readyToTransfer)
            {
                return;
            }

            transferStarted = true;
            pollTimer.Stop();

            var (tsOk, tsDetail) = RunTsconToConsole(activeRdp.SessionId);
            if (!tsOk)
            {
                Complete(false, tsDetail);
                return;
            }

            Thread.Sleep(600);
            var afterSessions = WtsSessionInspector.EnumerateSessions();
            bool onConsole = afterSessions.Any(s =>
                s.SessionId == activeRdp.SessionId &&
                s.State == WtsConnectState.Active &&
                string.Equals(s.WinStationName, "Console", StringComparison.OrdinalIgnoreCase));

            if (!onConsole)
            {
                Complete(false, $"⚠️ Đã chạy tscon cho Session #{activeRdp.SessionId} nhưng phiên chưa chuyển về Console.");
                return;
            }

            Complete(true, $"🔓 Đã mở khóa màn hình Windows thành công (Session #{activeRdp.SessionId} → Console).");
        };

        try
        {
            WinForms.Application.Run(form);
        }
        finally
        {
            if (connPoint is not null && adviceCookie != 0)
            {
                try { connPoint.Unadvise(adviceCookie); } catch { /* ignore */ }
            }
        }

        return (success, detail);
    }

    private static void ConfigureAdvancedSettings(dynamic rdp, int rdpPort)
    {
        dynamic? adv = null;
        try { adv = rdp.AdvancedSettings9; } catch { /* try fallback */ }
        if (adv is null)
        {
            try { adv = rdp.AdvancedSettings8; } catch { /* try fallback */ }
        }
        if (adv is null)
        {
            try { adv = rdp.AdvancedSettings7; } catch { /* try fallback */ }
        }

        if (adv is null) return;

        try { adv.RDPPort = rdpPort; } catch { /* ignore */ }
        try { adv.EnableCredSspSupport = true; } catch { /* ignore */ }
        try { adv.AuthenticationLevel = 0; } catch { /* ignore */ }
        try { adv.NegotiateSecurityLayer = true; } catch { /* ignore */ }
        try { adv.EnableAutoReconnect = false; } catch { /* ignore */ }
        try { adv.RedirectPrinters = false; } catch { /* ignore */ }
        try { adv.RedirectDrives = false; } catch { /* ignore */ }
        try { adv.RedirectClipboard = false; } catch { /* ignore */ }
        try { adv.AudioRedirectionMode = 2; } catch { /* ignore */ }
        try { adv.overallConnectionTimeout = 15; } catch { /* ignore */ }
    }

    private static (bool Success, string Detail) RunTsconToConsole(uint sessionId)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = WtsSessionInspector.TsconExecutablePath,
                Arguments = $"{sessionId} /dest:console",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, "❌ Không thể khởi chạy tscon.exe.");
            }

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return (false, "❌ Lệnh tscon.exe bị treo quá 10 giây.");
            }

            if (proc.ExitCode == 0)
            {
                return (true, string.Empty);
            }

            string msg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            return (false, $"❌ tscon {sessionId} /dest:console thất bại (mã {proc.ExitCode}): {msg}");
        }
        catch (Exception ex)
        {
            return (false, $"❌ Lỗi chạy tscon.exe: {ex.Message}");
        }
    }

    private static string DescribeDisconnectError(int discReason, int extendedReason, int port)
    {
        if (discReason is 2055 or 2825 or 5)
        {
            return $"❌ Xác thực RDP thất bại (mã {discReason}/{extendedReason}): sai Username/Mật khẩu Windows, hoặc tài khoản chưa tắt chế độ chỉ cho phép Windows Hello Passwordless.";
        }

        if (discReason is 260 or 516)
        {
            return $"❌ Không thể kết nối RDP loopback tới 127.0.0.2:{port} (mã {discReason}). Hãy kiểm tra dịch vụ Remote Desktop (TermService) và cổng RDP.";
        }

        if (discReason == 3847)
        {
            return "❌ Mật khẩu tài khoản Windows đã hết hạn và cần đổi mật khẩu.";
        }

        if (discReason == 2308)
        {
            return $"❌ Kết nối socket RDP loopback bị ngắt đột ngột (mã 2308/{extendedReason}).";
        }

        return $"❌ Phiên RDP loopback bị ngắt (mã {discReason}, mở rộng {extendedReason}).";
    }

    private sealed class DynamicRdpAxHost : WinForms.AxHost
    {
        public DynamicRdpAxHost(string clsid) : base(clsid)
        {
        }

        public object? GetWrappedOcx() => GetOcx();
    }

    [ComImport]
    [Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsTscNonScriptable
    {
        void SetClearTextPassword([In, MarshalAs(UnmanagedType.BStr)] string value);
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void SetProperty(
            [In, MarshalAs(UnmanagedType.BStr)] string propertyName,
            [In] ref object pValue);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [Guid("7F2B56C1-6D93-43B1-990A-4932E08A38F2")]
    public sealed class RdpClientEventSink : IMsTscAxEvents
    {
        private readonly Action _onLoginComplete;
        private readonly Action<int> _onDisconnected;
        private readonly Action<int> _onFatalError;
        private readonly Action<int> _onLogonError;

        public RdpClientEventSink(
            Action onLoginComplete,
            Action<int> onDisconnected,
            Action<int> onFatalError,
            Action<int> onLogonError)
        {
            _onLoginComplete = onLoginComplete;
            _onDisconnected = onDisconnected;
            _onFatalError = onFatalError;
            _onLogonError = onLogonError;
        }

        public void OnConnecting() { }
        public void OnConnected() { }
        public void OnLoginComplete() => _onLoginComplete();
        public void OnDisconnected(int discReason) => _onDisconnected(discReason);
        public void OnFatalError(int errorCode) => _onFatalError(errorCode);
        public void OnLogonError(int lError) => _onLogonError(lError);
    }

    [ComImport]
    [Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IMsTscAxEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int discReason);
        [DispId(10)] void OnFatalError(int errorCode);
        [DispId(22)] void OnLogonError(int lError);
    }
}
