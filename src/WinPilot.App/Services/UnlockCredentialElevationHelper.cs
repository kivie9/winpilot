using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using WinPilot.Core.Security;

namespace WinPilot.App.Services;

/// <summary>
/// Handles UAC-elevated storage and deletion of Windows unlock credentials in LSA Secrets
/// using an entropy-bound DPAPI temporary payload that is always wiped immediately.
/// </summary>
public static class UnlockCredentialElevationHelper
{
    public const string SaveCredArgument = "--save-unlock-cred";
    public const string ClearCredArgument = "--clear-unlock-cred";

    public static void SaveCredentialsElevated(string exePath, UnlockCredential cred)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
        }

        byte[] entropy = RandomNumberGenerator.GetBytes(32);
        string entropyBase64 = Convert.ToBase64String(entropy);
        string tempPayloadPath = Path.Combine(Path.GetTempPath(), $"winpilot-cred-{Guid.NewGuid():N}.dat");
        string tempStatusPath = Path.Combine(Path.GetTempPath(), $"winpilot-cred-status-{Guid.NewGuid():N}.txt");

        try
        {
            string json = JsonSerializer.Serialize(cred);
            string protectedPayload = LsaSecretStore.ProtectWithEntropy(json, entropy);
            File.WriteAllText(tempPayloadPath, protectedPayload);

            RunElevatedHelper(
                exePath,
                $"{SaveCredArgument} \"{tempPayloadPath}\" \"{entropyBase64}\" \"{tempStatusPath}\"",
                tempStatusPath);
        }
        finally
        {
            Array.Clear(entropy);
            TryDeleteFile(tempPayloadPath);
            TryDeleteFile(tempStatusPath);
        }
    }

    public static void ClearCredentialsElevated(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
        }

        string tempStatusPath = Path.Combine(Path.GetTempPath(), $"winpilot-cred-status-{Guid.NewGuid():N}.txt");
        try
        {
            RunElevatedHelper(
                exePath,
                $"{ClearCredArgument} \"{tempStatusPath}\"",
                tempStatusPath);
        }
        finally
        {
            TryDeleteFile(tempStatusPath);
        }
    }

    public static int HandleElevatedSaveArgs(string[] args)
    {
        int idx = Array.FindIndex(args, a => string.Equals(a, SaveCredArgument, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 3 >= args.Length)
        {
            return 1;
        }

        string payloadPath = args[idx + 1];
        string entropyBase64 = args[idx + 2];
        string statusPath = args[idx + 3];

        try
        {
            byte[] entropy = Convert.FromBase64String(entropyBase64);
            try
            {
                string protectedPayload = File.ReadAllText(payloadPath);
                string json = LsaSecretStore.UnprotectWithEntropy(protectedPayload, entropy);
                var cred = JsonSerializer.Deserialize<UnlockCredential>(json)
                    ?? throw new InvalidDataException("Dữ liệu thông tin đăng nhập không hợp lệ.");

                LsaSecretStore.StoreUnlockCredential(cred);
                WriteStatus(statusPath, "OK");
                return 0;
            }
            finally
            {
                Array.Clear(entropy);
            }
        }
        catch (Exception ex)
        {
            WriteStatus(statusPath, $"ERR:{ex.Message}");
            return 1;
        }
        finally
        {
            TryDeleteFile(payloadPath);
        }
    }

    public static int HandleElevatedClearArgs(string[] args)
    {
        int idx = Array.FindIndex(args, a => string.Equals(a, ClearCredArgument, StringComparison.OrdinalIgnoreCase));
        string? statusPath = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;

        try
        {
            LsaSecretStore.DeleteUnlockCredential();
            if (!string.IsNullOrWhiteSpace(statusPath))
            {
                WriteStatus(statusPath, "OK");
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(statusPath))
            {
                WriteStatus(statusPath, $"ERR:{ex.Message}");
            }
            return 1;
        }
    }

    private static void RunElevatedHelper(string exePath, string arguments, string statusPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Không thể khởi chạy tiến trình quản trị.");
            proc.WaitForExit(30000);

            string status = File.Exists(statusPath) ? File.ReadAllText(statusPath).Trim() : string.Empty;
            if (proc.ExitCode == 0 && string.Equals(status, "OK", StringComparison.Ordinal))
            {
                return;
            }

            if (status.StartsWith("ERR:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(status[4..]);
            }

            throw new InvalidOperationException($"Lưu thông tin LSA Secret thất bại (mã {proc.ExitCode}).");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Bạn đã hủy hộp thoại cấp quyền quản trị (UAC).");
        }
    }

    private static void WriteStatus(string statusPath, string text)
    {
        try
        {
            File.WriteAllText(statusPath, text);
        }
        catch
        {
            // Ignore status write failure.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
