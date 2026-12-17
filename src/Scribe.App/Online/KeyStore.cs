using System.Runtime.InteropServices;
using System.Text;

namespace Scribe.App.Online;

/// <summary>
/// The user's API key for one online service, kept in Windows Credential Manager (per user,
/// encrypted by Windows), never in settings.json, the log or the repo. Visible under Control Panel >
/// Credential Manager > Windows Credentials under its target name.
/// </summary>
internal sealed class KeyStore
{
    public static readonly KeyStore Claude = new("Scribe/ClaudeApiKey", "Claude API key for Dictate");
    public static readonly KeyStore Deepgram = new("Scribe/DeepgramApiKey", "Deepgram API key for Dictate");

    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;

    private readonly string _target;
    private readonly string _comment;

    private KeyStore(string target, string comment)
    {
        _target = target;
        _comment = comment;
    }

    public string? Load()
    {
        if (!CredRead(_target, CRED_TYPE_GENERIC, 0, out IntPtr pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            string key = Encoding.Unicode.GetString(bytes);
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Save(string key)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(key);
        IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = _target,
                Comment = _comment,
                CredentialBlobSize = bytes.Length,
                CredentialBlob = blob,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = "Scribe",
            };
            if (!CredWrite(ref credential, 0))
                throw new InvalidOperationException($"Windows could not store the key (error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void Delete() => CredDelete(_target, CRED_TYPE_GENERIC, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
