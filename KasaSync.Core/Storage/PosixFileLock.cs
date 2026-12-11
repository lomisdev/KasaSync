using System.Runtime.InteropServices;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Storage;

internal sealed class PosixFileLock : IDisposable
{
    private int _descriptor;

    private PosixFileLock(int descriptor) => _descriptor = descriptor;

    public static PosixFileLock Acquire(int descriptor)
    {
        while (PosixNative.flock(descriptor, PosixNative.LockExclusive) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 4)
                continue;
            throw new IOException($"flock(fd={descriptor}, LOCK_EX) failed with errno {error}.");
        }
        return new PosixFileLock(descriptor);
    }

    public void Dispose()
    {
        if (_descriptor < 0)
            return;
        var descriptor = _descriptor;
        _descriptor = -1;
        if (PosixNative.flock(descriptor, PosixNative.LockUnlock) != 0)
            throw new IOException($"flock(fd={descriptor}, LOCK_UN) failed with errno {Marshal.GetLastPInvokeError()}.");
    }
}
