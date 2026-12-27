using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class WindowsKeyStore
{
    private const uint Generic = 1;
    private const uint PersistOnThisComputer = 2;
    private const int NotFound = 1168;
    private const int EncodedKeySize = 128;
    private readonly string target;

    internal WindowsKeyStore(string target)
    {
        this.target = target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadCredential(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteCredential(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void FreeCredential(IntPtr credential);

    internal string Read()
    {
        bool missing;
        return Read(out missing);
    }

    private string Read(out bool missing)
    {
        IntPtr handle;
        if (!ReadCredential(target, Generic, 0, out handle))
        {
            missing = Marshal.GetLastWin32Error() == NotFound;
            return null;
        }

        missing = false;
        try
        {
            var credential = (Credential)Marshal.PtrToStructure(handle, typeof(Credential));
            if (credential.Persist != PersistOnThisComputer || credential.CredentialBlobSize != EncodedKeySize ||
                credential.CredentialBlob == IntPtr.Zero)
                return null;
            var key = Marshal.PtrToStringUni(credential.CredentialBlob, EncodedKeySize / 2);
            return Regex.IsMatch(key, @"\A[a-f0-9]{64}\z") ? key : null;
        }
        finally
        {
            FreeCredential(handle);
        }
    }

    internal string SaveIfMissing(string apiKey)
    {
        bool missing;
        var existing = Read(out missing);
        if (!missing) return existing;

        var bytes = Encoding.Unicode.GetBytes(apiKey);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var credential = new Credential {
                Type = Generic,
                TargetName = target,
                Comment = "DuMate Proxy Desktop local API key",
                UserName = "DuMate Proxy Desktop",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = pinned.AddrOfPinnedObject(),
                Persist = PersistOnThisComputer,
            };
            if (!WriteCredential(ref credential, 0)) return null;
            return Read();
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            pinned.Free();
        }
    }
}
