using System.ComponentModel;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;

namespace VortexDQStudio.Services;

public sealed class WindowsCredentialStore : VortexDQStudio.Accounts.ISecretStore
{
    private const uint GenericCredential = 1;
    private const uint EnterprisePersistence = 3;
    private const int NotFound = 1168;

    public string? Get(string service, string account)
    {
        var primary = Read(service);
        if (primary is not null && string.Equals(primary.Value.UserName, account, StringComparison.Ordinal))
        {
            return primary.Value.Secret;
        }

        var compound = Read(CompoundName(account, service));
        return compound is not null && string.Equals(compound.Value.UserName, account, StringComparison.Ordinal)
            ? compound.Value.Secret
            : null;
    }

    public void Set(string service, string account, string secret)
    {
        var existing = Read(service);
        if (existing is not null)
        {
            Write(CompoundName(existing.Value.UserName, service), existing.Value.UserName, existing.Value.Secret);
        }

        Write(service, account, secret);
    }

    public void Delete(string service, string account)
    {
        DeleteIfOwned(service, account);
        DeleteIfOwned(CompoundName(account, service), account);
    }

    private static string CompoundName(string account, string service) => $"{account}@{service}";

    private static (string UserName, string Secret)? Read(string target)
    {
        if (!CredRead(target, GenericCredential, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == NotFound)
            {
                return null;
            }

            throw new Win32Exception(error, "Unable to read Windows Credential Manager.");
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            var bytes = new byte[checked((int)credential.CredentialBlobSize)];
            if (bytes.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            }

            try
            {
                var secret = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
                return (credential.UserName ?? "", secret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(pointer);
        }
    }

    private static void Write(string target, string account, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = bytes.Length == 0 ? 0 : Marshal.AllocHGlobal(bytes.Length);
        try
        {
            if (bytes.Length > 0)
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
            }

            var credential = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = target,
                UserName = account,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = EnterprisePersistence,
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to write Windows Credential Manager.");
            }
        }
        finally
        {
            if (blob != 0)
            {
                Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
                Marshal.FreeHGlobal(blob);
            }

            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void DeleteIfOwned(string target, string account)
    {
        var existing = Read(target);
        if (existing is null || !string.Equals(existing.Value.UserName, account, StringComparison.Ordinal))
        {
            return;
        }

        if (!CredDelete(target, GenericCredential, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != NotFound)
            {
                throw new Win32Exception(error, "Unable to delete a Windows Credential Manager entry.");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(nint credential);
}
