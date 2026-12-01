using System.Runtime.InteropServices;
using System.Text;

namespace WinPilot.Core.Security;

public interface ISecretProtector
{
    string Protect(string plaintext);
    string ProtectForLocalMachine(string plaintext) => Protect(plaintext);
    string Unprotect(string protectedValue);
}

/// <summary>
/// Encrypts sensitive tokens bound to the current Windows user or local machine via DPAPI (crypt32.dll).
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:";
    private const string LocalMachinePrefix = "dpapi-lm:";
    private const int CryptProtectUiForbidden = 0x1;
    private const int CryptProtectLocalMachine = 0x4;

    public string Protect(string plaintext) =>
        ProtectWithFlags(plaintext, Prefix, CryptProtectUiForbidden);

    public string ProtectForLocalMachine(string plaintext) =>
        ProtectWithFlags(plaintext, LocalMachinePrefix, CryptProtectUiForbidden | CryptProtectLocalMachine);

    private static string ProtectWithFlags(string plaintext, string prefix, int flags)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[]? cipherBytes = ProtectBytes(plainBytes, flags);
        if (cipherBytes is null)
        {
            return plaintext;
        }

        return prefix + Convert.ToBase64String(cipherBytes);
    }

    public string Unprotect(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return string.Empty;
        }

        string base64;
        if (protectedValue.StartsWith(LocalMachinePrefix, StringComparison.Ordinal))
        {
            base64 = protectedValue[LocalMachinePrefix.Length..];
        }
        else if (protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            base64 = protectedValue[Prefix.Length..];
        }
        else
        {
            return protectedValue;
        }

        try
        {
            byte[] cipherBytes = Convert.FromBase64String(base64);
            byte[]? plainBytes = UnprotectBytes(cipherBytes);
            return plainBytes is null ? string.Empty : Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[]? ProtectBytes(byte[] plainBytes, int flags = CryptProtectUiForbidden)
    {
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            if (!CryptProtectData(ref inBlob, "WinPilotSecret", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    flags, ref outBlob))
            {
                return null;
            }

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? UnprotectBytes(byte[] cipherBytes)
    {
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob.cbData = cipherBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref outBlob))
            {
                return null;
            }

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
