using System.Runtime.InteropServices;

namespace KasaSync.Core.Properties;

internal static partial class PosixNative
{
    internal const int LockExclusive = 2;
    internal const int LockUnlock = 8;
    internal const int Sync = 4;

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int flock(int fileDescriptor, int operation);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int fsync(int fileDescriptor);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int fdatasync(int fileDescriptor);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int chmod(string path, uint mode);

    [LibraryImport("libc", SetLastError = true)]
    internal static unsafe partial int msync(byte* address, nuint length, int flags);
}

public static class LinuxSyscalls
{
    public static void SetPrivateSocketPermissions(string path)
    {
        if (PosixNative.chmod(path, 0x180) != 0)
            throw new IOException($"chmod({path}, 0600) failed with errno {Marshal.GetLastPInvokeError()}.");
    }
}
