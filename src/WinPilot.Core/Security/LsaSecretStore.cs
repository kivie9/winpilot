using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinPilot.Core.Security;

public sealed record UnlockCredential(string Username, string Domain, string Password);

/// <summary>
/// Stores and retrieves local-only credentials in Windows LSA Secrets (HKLM\SECURITY\Policy\Secrets)
/// accessible only to NT AUTHORITY\SYSTEM and local Administrators, plus entropy-bound DPAPI helpers
/// for elevated UAC handoff.
/// </summary>
public static class LsaSecretStore
{
    public const string UnlockCredentialKey = "L$WinPilot_RdpUnlock";

    private const uint PolicyCreateSecret = 0x00000020;
    private const uint PolicyGetPrivateInformation = 0x00000004;
    private const uint PolicyViewLocalInformation = 0x00000001;
    private const uint StandardRightsRead = 0x00020000;

    private const uint StatusSuccess = 0x00000000;
    private const uint StatusObjectNameNotFound = 0xC0000034;

    private const int CryptProtectUiForbidden = 0x1;
    private const int CryptProtectLocalMachine = 0x4;

    public static void StoreSecret(string keyName, string secretValue)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            throw new ArgumentException("LSA secret key name cannot be empty.", nameof(keyName));
        }

        IntPtr policyHandle = OpenPolicy(PolicyCreateSecret);
        var lsaKey = new LSA_UNICODE_STRING(keyName);
        var lsaSecret = new LSA_UNICODE_STRING(secretValue ?? string.Empty);
        try
        {
            uint status = LsaStorePrivateData(policyHandle, ref lsaKey, ref lsaSecret);
            if (status != StatusSuccess)
            {
                throw CreateLsaException("LsaStorePrivateData", status);
            }
        }
        finally
        {
            lsaSecret.Dispose();
            lsaKey.Dispose();
            LsaClose(policyHandle);
        }
    }

    public static string? RetrieveSecret(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return null;
        }

        IntPtr policyHandle = OpenPolicy(PolicyGetPrivateInformation | PolicyViewLocalInformation | StandardRightsRead);
        IntPtr pPrivateData = IntPtr.Zero;
        var lsaKey = new LSA_UNICODE_STRING(keyName);
        try
        {
            uint status = LsaRetrievePrivateData(policyHandle, ref lsaKey, out pPrivateData);
            if (status == StatusObjectNameNotFound)
            {
                return null;
            }

            if (status != StatusSuccess)
            {
                throw CreateLsaException("LsaRetrievePrivateData", status);
            }

            if (pPrivateData == IntPtr.Zero)
            {
                return null;
            }

            var result = Marshal.PtrToStructure<LSA_UNICODE_STRING>(pPrivateData);
            if (result.Buffer == IntPtr.Zero || result.Length == 0)
            {
                return string.Empty;
            }

            return Marshal.PtrToStringUni(result.Buffer, result.Length / sizeof(char));
        }
        finally
        {
            lsaKey.Dispose();
            if (pPrivateData != IntPtr.Zero)
            {
                LsaFreeMemory(pPrivateData);
            }
            LsaClose(policyHandle);
        }
    }

    public static void DeleteSecret(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return;
        }

        IntPtr policyHandle = OpenPolicy(PolicyCreateSecret);
        var lsaKey = new LSA_UNICODE_STRING(keyName);
        try
        {
            uint status = LsaStorePrivateData(policyHandle, ref lsaKey, IntPtr.Zero);
            if (status != StatusSuccess && status != StatusObjectNameNotFound)
            {
                throw CreateLsaException("LsaStorePrivateData(Delete)", status);
            }
        }
        finally
        {
            lsaKey.Dispose();
            LsaClose(policyHandle);
        }
    }

    public static void StoreUnlockCredential(UnlockCredential cred)
    {
        if (cred is null) throw new ArgumentNullException(nameof(cred));
        if (string.IsNullOrWhiteSpace(cred.Username))
        {
            throw new ArgumentException("Username cannot be empty.", nameof(cred));
        }
        if (string.IsNullOrEmpty(cred.Password))
        {
            throw new ArgumentException("Password cannot be empty.", nameof(cred));
        }

        string json = JsonSerializer.Serialize(cred);
        StoreSecret(UnlockCredentialKey, json);
    }

    public static UnlockCredential? RetrieveUnlockCredential()
    {
        string? json = RetrieveSecret(UnlockCredentialKey);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var cred = JsonSerializer.Deserialize<UnlockCredential>(json);
            if (cred is null || string.IsNullOrWhiteSpace(cred.Username) || string.IsNullOrEmpty(cred.Password))
            {
                return null;
            }
            return cred;
        }
        catch
        {
            return null;
        }
    }

    public static void DeleteUnlockCredential()
    {
        DeleteSecret(UnlockCredentialKey);
    }

    public static (string Username, string Domain) ParseUsernameAndDomain(string rawUsername, string? explicitDomain)
    {
        string user = (rawUsername ?? string.Empty).Trim();
        string domain = (explicitDomain ?? string.Empty).Trim();

        int slashIdx = user.IndexOf('\\');
        if (slashIdx > 0 && slashIdx < user.Length - 1)
        {
            string prefix = user[..slashIdx].Trim();
            string name = user[(slashIdx + 1)..].Trim();
            if (string.IsNullOrEmpty(domain))
            {
                domain = prefix == "." ? string.Empty : prefix;
            }
            user = name;
        }
        else if (domain == ".")
        {
            domain = string.Empty;
        }

        return (user, domain);
    }

    public static string ProtectWithEntropy(string plaintext, byte[] entropy)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            throw new ArgumentException("Plaintext cannot be empty.", nameof(plaintext));
        }

        byte[] plainBytes = System.Text.Encoding.UTF8.GetBytes(plaintext);
        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            if (entropy is { Length: > 0 })
            {
                entropyBlob.cbData = entropy.Length;
                entropyBlob.pbData = Marshal.AllocHGlobal(entropy.Length);
                Marshal.Copy(entropy, 0, entropyBlob.pbData, entropy.Length);
            }

            bool ok = CryptProtectData(
                ref inBlob,
                "WinPilotUnlockTransfer",
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden | CryptProtectLocalMachine,
                ref outBlob);

            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptProtectData failed.");
            }

            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            Array.Clear(plainBytes);
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entropyBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static string UnprotectWithEntropy(string base64Cipher, byte[] entropy)
    {
        if (string.IsNullOrWhiteSpace(base64Cipher))
        {
            throw new ArgumentException("Cipher cannot be empty.", nameof(base64Cipher));
        }

        byte[] cipherBytes = Convert.FromBase64String(base64Cipher.Trim());
        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob.cbData = cipherBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

            if (entropy is { Length: > 0 })
            {
                entropyBlob.cbData = entropy.Length;
                entropyBlob.pbData = Marshal.AllocHGlobal(entropy.Length);
                Marshal.Copy(entropy, 0, entropyBlob.pbData, entropy.Length);
            }

            bool ok = CryptUnprotectData(
                ref inBlob,
                IntPtr.Zero,
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                ref outBlob);

            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptUnprotectData failed.");
            }

            byte[] plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            try
            {
                return System.Text.Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain);
            }
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entropyBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static IntPtr OpenPolicy(uint desiredAccess)
    {
        var objAttr = new LSA_OBJECT_ATTRIBUTES
        {
            Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>()
        };

        uint status = LsaOpenPolicy(IntPtr.Zero, ref objAttr, desiredAccess, out IntPtr policyHandle);
        if (status != StatusSuccess)
        {
            throw CreateLsaException("LsaOpenPolicy", status);
        }
        return policyHandle;
    }

    private static Win32Exception CreateLsaException(string operation, uint ntStatus)
    {
        int winError = unchecked((int)LsaNtStatusToWinError(ntStatus));
        return new Win32Exception(winError, $"{operation} thất bại (NTSTATUS 0x{ntStatus:X8}, Win32 {winError}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_UNICODE_STRING : IDisposable
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;

        public LSA_UNICODE_STRING(string value)
        {
            Length = (ushort)(value.Length * sizeof(char));
            MaximumLength = (ushort)(Length + sizeof(char));
            Buffer = Marshal.StringToHGlobalUni(value);
        }

        public void Dispose()
        {
            if (Buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Buffer);
                Buffer = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_OBJECT_ATTRIBUTES
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaOpenPolicy(
        IntPtr systemName,
        ref LSA_OBJECT_ATTRIBUTES objectAttributes,
        uint desiredAccess,
        out IntPtr policyHandle);

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaStorePrivateData(
        IntPtr policyHandle,
        ref LSA_UNICODE_STRING keyName,
        ref LSA_UNICODE_STRING privateData);

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaStorePrivateData(
        IntPtr policyHandle,
        ref LSA_UNICODE_STRING keyName,
        IntPtr privateData);

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaRetrievePrivateData(
        IntPtr policyHandle,
        ref LSA_UNICODE_STRING keyName,
        out IntPtr privateData);

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaFreeMemory(IntPtr buffer);

    [DllImport("advapi32.dll", SetLastError = true, PreserveSig = true)]
    private static extern uint LsaClose(IntPtr policyHandle);

    [DllImport("advapi32.dll")]
    private static extern uint LsaNtStatusToWinError(uint status);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
