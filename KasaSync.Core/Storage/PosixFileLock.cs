using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Storage;

internal sealed class PosixFileLock : IDisposable
{
    private int _descriptor;
    private FileStream? _lockStream;

    private PosixFileLock(int descriptor, FileStream? lockStream)
    {
        _descriptor = descriptor;
        _lockStream = lockStream;
    }

    public static PosixFileLock Acquire(SafeFileHandle handle, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite, 1, FileOptions.WriteThrough);
            try
            {
                lockStream.Lock(0, 1);
                return new PosixFileLock(-1, lockStream);
            }
            catch
            {
                lockStream.Dispose();
                throw;
            }
        }

        var descriptor = checked((int)handle.DangerousGetHandle());
        while (PosixNative.flock(descriptor, PosixNative.LockExclusive) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 4)
                continue;
            throw new IOException($"flock(fd={descriptor}, LOCK_EX) failed with errno {error}.");
        }
        return new PosixFileLock(descriptor, null);
    }

    public void Dispose()
    {
        if (_lockStream is not null)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows file locks can only be released on Windows.");
            var lockStream = _lockStream;
            _lockStream = null;
            try
            {
                lockStream.Unlock(0, 1);
            }
            finally
            {
                lockStream.Dispose();
            }
            return;
        }
        if (_descriptor < 0)
            return;
        var descriptor = _descriptor;
        _descriptor = -1;
        if (PosixNative.flock(descriptor, PosixNative.LockUnlock) != 0)
            throw new IOException($"flock(fd={descriptor}, LOCK_UN) failed with errno {Marshal.GetLastPInvokeError()}.");
    }
}
