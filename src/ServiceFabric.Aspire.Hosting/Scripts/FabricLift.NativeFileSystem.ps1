Set-StrictMode -Version 2.0

function Initialize-FabricLiftDirectoryIdentity {
    if ('FabricLiftDirectoryIdentity' -as [type]) { return }
    # Framework 4.x has no file identity API. Inspect the exact entry through
    # a handle that does not follow a final reparse point.
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class FabricLiftDirectoryIdentity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh,
            WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint information,
        [Out] byte[] descriptor, uint length, out uint required);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint control, IntPtr input, uint inputSize,
        [Out] byte[] output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle handle, IntPtr status, [Out] byte[] result,
        uint length, int infoClass);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string server, string group, int level,
        out IntPtr buffer, int maxLength, out int read, out int total, ref IntPtr resume);

    [DllImport("netapi32.dll")]
    private static extern int NetUserModalsGet(string server, int level, out IntPtr buffer);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    public static string ReadLocalGroup(string name, bool administrators, out string[] members)
    {
        members = new string[0];
        IntPtr buffer, resume = IntPtr.Zero;
        int count, total;
        // Level 0 gives raw SIDs, including orphaned and nested members.
        int status = NetLocalGroupGetMembers(null, name, 0, out buffer, -1, out count, out total, ref resume);
        try
        {
            if (status == 2220) return null; // NERR_GroupNotFound
            if (status != 0) throw new Win32Exception(status);
            if (count != total || resume != IntPtr.Zero)
                throw new InvalidOperationException("Could not enumerate the complete local group.");
            if (administrators)
            {
                members = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string member = new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)).Value;
                    if (member != "S-1-5-18" && member != "S-1-5-19" && member != "S-1-5-20")
                        throw new InvalidOperationException("Service Fabric administrators contain an untrusted member.");
                    members[i] = member;
                }
            }
        }
        finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }

        var account = new NTAccount(Environment.MachineName, name);
        var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        status = NetUserModalsGet(null, 2, out buffer);
        try
        {
            if (status != 0) throw new Win32Exception(status);
            var machine = new SecurityIdentifier(Marshal.ReadIntPtr(buffer, IntPtr.Size));
            if (!machine.Equals(sid.AccountDomainSid) ||
                !String.Equals(sid.Translate(typeof(NTAccount)).Value, account.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Service Fabric group SID is not machine-local.");
            return sid.Value;
        }
        finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
    }

    private static SafeFileHandle Open(string path, uint access, uint share)
    {
        const uint BackupSemanticsAndOpenReparsePoint = 0x02200000;
        var handle = CreateFile(@"\\?\" + path, access, share, IntPtr.Zero, 3, BackupSemanticsAndOpenReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    private static string Identity(SafeFileHandle handle, string path, bool directory, bool link = false)
    {
        FileInfo info;
        if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var final = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(handle, final, (uint)final.Capacity, 0);
        if (length == 0 || length >= final.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!String.Equals(final.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
            ((info.Attributes & 0x400) != 0) != link || ((info.Attributes & 0x10) != 0) != directory ||
            (!directory && info.Links != 1))
            throw new InvalidOperationException("Dedicated path is not an exact, local filesystem entry.");
        return String.Format("{0:X8}:{1:X8}{2:X8}:{3:X8}{4:X8}", info.Volume,
            info.IndexHigh, info.IndexLow, info.CreatedHigh, info.CreatedLow);
    }

    public static string Read(string path, bool directory)
    {
        using (var handle = Open(path, 0x80, 7)) return Identity(handle, path, directory);
    }

    private static byte[] ReadSecurity(SafeFileHandle handle)
    {
        uint size;
        GetKernelObjectSecurity(handle, 5, null, 0, out size);
        if (size == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var bytes = new byte[size];
        if (!GetKernelObjectSecurity(handle, 5, bytes, size, out size))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return bytes;
    }

    public static byte[] ReadEntrySecurity(string path)
    {
        using (var handle = Open(path, 0x20000, 7)) return ReadSecurity(handle);
    }

    public static string ReadLinkTarget(string path)
    {
        using (var handle = Open(path, 0x80, 7))
        {
            Identity(handle, path, true, true);
            var bytes = new byte[16384];
            uint size;
            if (!DeviceIoControl(handle, 0x900A8, IntPtr.Zero, 0, bytes, (uint)bytes.Length, out size, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            uint tag = BitConverter.ToUInt32(bytes, 0);
            int start = tag == 0xA0000003 ? 16 : tag == 0xA000000C ? 20 : 0;
            if (start == 0 || size < start) return null;
            int offset = BitConverter.ToUInt16(bytes, 8);
            int length = BitConverter.ToUInt16(bytes, 10);
            if (length == 0 || ((offset | length) & 1) != 0 || start + offset + length > size) return null;
            string target = Encoding.Unicode.GetString(bytes, start + offset, length);
            uint flags = start == 20 ? BitConverter.ToUInt32(bytes, 16) : 0;
            if (flags == 0 && target.StartsWith(@"\??\", StringComparison.Ordinal))
                return target.Length >= 7 && Char.IsLetter(target[4]) && target[5] == ':' && target[6] == '\\'
                    ? target.Substring(4) : null;
            return flags == 1 && !Path.IsPathRooted(target) && target.IndexOf(':') < 0 ? target : null;
        }
    }

    private static bool SameProtection(byte[] left, byte[] right)
    {
        var a = new RawSecurityDescriptor(left, 0);
        var b = new RawSecurityDescriptor(right, 0);
        // NTFS can normalize auto-inheritance bookkeeping (e.g. PAI vs P).
        // Keep protection and ordered ACE bytes exact, including inheritance on each ACE.
        const ControlFlags Protected = ControlFlags.DiscretionaryAclProtected;
        if (!Equals(a.Owner, b.Owner) || (a.ControlFlags & Protected) != (b.ControlFlags & Protected) ||
            a.DiscretionaryAcl == null || b.DiscretionaryAcl == null ||
            a.DiscretionaryAcl.Count != b.DiscretionaryAcl.Count) return false;
        for (int i = 0; i < a.DiscretionaryAcl.Count; i++)
            if (!a.DiscretionaryAcl[i].Equals(b.DiscretionaryAcl[i])) return false;
        return true;
    }

    private static uint[] ReadUsers(SafeFileHandle handle)
    {
        var status = Marshal.AllocHGlobal(2 * IntPtr.Size);
        try
        {
            // FileProcessIdsUsingFileInformation excludes the query handle.
            var result = new byte[512];
            if (NtQueryInformationFile(handle, status, result, (uint)result.Length, 47) != 0)
                throw new InvalidOperationException("Could not establish native filesystem users.");
            uint count = BitConverter.ToUInt32(result, 0);
            if (count > result.Length / IntPtr.Size - 1)
                throw new InvalidOperationException("Could not establish native filesystem users.");
            if (count == 0) return Array.Empty<uint>();
            var users = new uint[count];
            for (int i = 0; i < users.Length; i++)
            {
                int offset = (i + 1) * IntPtr.Size;
                ulong pid = IntPtr.Size == 8 ? BitConverter.ToUInt64(result, offset) : BitConverter.ToUInt32(result, offset);
                if (pid == 0 || pid > UInt32.MaxValue)
                    throw new InvalidOperationException("Invalid native filesystem user.");
                users[i] = (uint)pid;
            }
            return users;
        }
        finally { Marshal.FreeHGlobal(status); }
    }

    public static uint[] ReadUsers(string path, bool directory, bool link, string expectedId)
    {
        using (var handle = Open(path, 0x80, 7))
        {
            string id = Identity(handle, path, directory, link);
            if (!String.IsNullOrEmpty(expectedId) && id != expectedId)
                throw new InvalidOperationException("Dedicated directory identity changed.");
            return ReadUsers(handle);
        }
    }

    public static void Protect(string path, bool directory, bool link, string expectedId, byte[] before, byte[] after)
    {
        const uint ReadMetadata = 0x00020080, WriteDacl = 0x00040000, WriteOwner = 0x00080000;
        bool ownerChanged = after != null && !Equals(new RawSecurityDescriptor(before, 0).Owner, new RawSecurityDescriptor(after, 0).Owner);
        // SF's own local configuration query keeps a read directory watcher in
        // this process. Deny shared writes and still reject every other PID.
        bool pinnedRoot = directory && !link && !String.IsNullOrEmpty(expectedId);
        using (var handle = Open(path, ReadMetadata | (after == null ? 0 : WriteDacl) | (ownerChanged ? WriteOwner : 0), directory ? (pinnedRoot ? 1u : 0u) : 5u))
        {
            string id = Identity(handle, path, directory, link);
            if (!String.IsNullOrEmpty(expectedId) && id != expectedId)
                throw new InvalidOperationException("Dedicated directory identity changed.");
            var original = ReadSecurity(handle);
            if (after != null)
            {
                if (!SameProtection(original, before))
                    throw new InvalidOperationException("Dedicated filesystem protection changed.");
                // Setting an unchanged SYSTEM owner from an administrator token can fail with ERROR_INVALID_OWNER.
                if (!SetKernelObjectSecurity(handle, 0x80000004u | (ownerChanged ? 1u : 0u), after))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var users = ReadUsers(handle);
            if (Identity(handle, path, directory, link) != id || !SameProtection(ReadSecurity(handle), after ?? original))
                throw new InvalidOperationException("Dedicated filesystem entry could not be sealed against other writers.");
            if (Array.Exists(users, pid => !pinnedRoot || pid != GetCurrentProcessId()))
                throw new Win32Exception(32); // ERROR_SHARING_VIOLATION
        }

    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();
}
'@ -ErrorAction Stop
}

function Get-FabricLiftDirectoryId {
    param([string] $Path, [bool] $Directory = $true)
    Initialize-FabricLiftDirectoryIdentity
    return [FabricLiftDirectoryIdentity]::Read($Path, $Directory)
}
