using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinPilot.Core.Models;

namespace WinPilot.Core.Services;

public sealed record SystemAgentRequest(string Action, string? Passcode = null);

public sealed record SystemAgentResponse(bool Success, string Detail);

/// <summary>
/// Local Named Pipe client used by the Tray UI/Telegram listener to ping or request
/// privileged actions from the WinPilot SYSTEM agent.
/// </summary>
public static class SystemAgentPipeClient
{
    public const string PipeName = "WinPilot_SystemAgent_Pipe_v1";

    public static async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(600, ct).ConfigureAwait(false);
            var resp = await SendRequestAsync(client, new SystemAgentRequest("ping"), ct).ConfigureAwait(false);
            return resp?.Success == true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Success, string Detail)> RequestUnlockAsync(string passcode, CancellationToken ct = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await client.ConnectAsync(2000, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return (false, "⚠️ Dịch vụ nền WinPilot (SYSTEM) chưa chạy. Hãy mở WinPilot → Mở khóa màn hình từ xa → Khởi chạy lại SYSTEM Agent (Admin).");
            }
            catch (IOException)
            {
                return (false, "⚠️ Không kết nối được tới dịch vụ nền WinPilot (SYSTEM). Hãy mở WinPilot → Mở khóa màn hình từ xa → Khởi chạy lại SYSTEM Agent (Admin).");
            }

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(35));

            var resp = await SendRequestAsync(client, new SystemAgentRequest("unlock", passcode), readCts.Token)
                .ConfigureAwait(false);
            return resp is null
                ? (false, "⚠️ Dịch vụ nền WinPilot (SYSTEM) không trả về phản hồi hợp lệ.")
                : (resp.Success, resp.Detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "⚠️ Hết thời gian chờ phản hồi mở khóa từ dịch vụ nền WinPilot (SYSTEM).");
        }
        catch (Exception ex)
        {
            return (false, $"⚠️ Lỗi giao tiếp dịch vụ nền WinPilot (SYSTEM): {ex.Message}");
        }
    }

    private static async Task<SystemAgentResponse?> SendRequestAsync(
        NamedPipeClientStream client,
        SystemAgentRequest request,
        CancellationToken ct)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var writer = new StreamWriter(client, encoding, bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

        string json = JsonSerializer.Serialize(request);
        await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);

        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        return JsonSerializer.Deserialize<SystemAgentResponse>(line);
    }
}

/// <summary>
/// Cross-session Named Pipe server hosted inside the WinPilot SYSTEM agent.
/// </summary>
public sealed class SystemAgentPipeServer
{
    private readonly Func<string> _ownerUserProvider;
    private readonly Func<string, CancellationToken, Task<(bool Success, string Detail)>> _unlockHandler;
    private readonly ActivityLogger _logger;

    public SystemAgentPipeServer(
        Func<string> ownerUserProvider,
        Func<string, CancellationToken, Task<(bool Success, string Detail)>> unlockHandler,
        ActivityLogger logger)
    {
        _ownerUserProvider = ownerUserProvider;
        _unlockHandler = unlockHandler;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                PipeSecurity security = BuildPipeSecurity(_ownerUserProvider());
                server = NamedPipeServerStreamAcl.Create(
                    SystemAgentPipeClient.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 4096,
                    outBufferSize: 4096,
                    security);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // Handle connection sequentially to avoid overlapping RDP loopback attempts,
                // then immediately re-open the pipe for the next request.
                await HandleClientAsync(server, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Warning(LogCategory.System, $"Lỗi Named Pipe SYSTEM agent: {ex.Message}");
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(server, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        using var writer = new StreamWriter(server, encoding, bufferSize: 1024, leaveOpen: true) { AutoFlush = true };

        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        SystemAgentRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<SystemAgentRequest>(line);
        }
        catch
        {
            await WriteResponseAsync(writer, new SystemAgentResponse(false, "Yêu cầu IPC không hợp lệ."), ct).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await WriteResponseAsync(writer, new SystemAgentResponse(false, "Yêu cầu IPC trống."), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(req.Action, "ping", StringComparison.OrdinalIgnoreCase))
        {
            await WriteResponseAsync(writer, new SystemAgentResponse(true, "pong"), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(req.Action, "unlock", StringComparison.OrdinalIgnoreCase))
        {
            var (ok, detail) = await _unlockHandler(req.Passcode ?? string.Empty, ct).ConfigureAwait(false);
            await WriteResponseAsync(writer, new SystemAgentResponse(ok, detail), ct).ConfigureAwait(false);
            return;
        }

        await WriteResponseAsync(writer, new SystemAgentResponse(false, $"Hành động IPC không hỗ trợ: {req.Action}"), ct)
            .ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(StreamWriter writer, SystemAgentResponse response, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(response);
        await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
    }

    private static PipeSecurity BuildPipeSecurity(string? ownerUserName)
    {
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        SecurityIdentifier? userSid = TryResolveUserSid(ownerUserName);
        if (userSid is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                userSid,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }
        else
        {
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }

        return security;
    }

    private static SecurityIdentifier? TryResolveUserSid(string? ownerUserName)
    {
        if (string.IsNullOrWhiteSpace(ownerUserName))
        {
            return null;
        }

        try
        {
            var account = new NTAccount(ownerUserName.Trim());
            return account.Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch
        {
            return null;
        }
    }
}
