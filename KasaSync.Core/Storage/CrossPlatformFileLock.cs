using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Storage;

internal static class CrossPlatformFileLock
{
    public static IDisposable Acquire(string path, SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.WriteThrough);
            try
            {
                stream.Lock(0, 1);
                return new WindowsFileLock(stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        var descriptor = checked((int)handle.DangerousGetHandle());
        return PosixFileLock.Acquire(descriptor);
    }

    private sealed class WindowsFileLock(FileStream stream) : IDisposable
    {
        private FileStream? _stream = stream;

        public void Dispose()
        {
            if (_stream is null)
                return;
            if (OperatingSystem.IsWindows())
                _stream.Unlock(0, 1);
            else
                throw new PlatformNotSupportedException("Windows file locks can only be released on Windows.");
            _stream.Dispose();
            _stream = null;
        }
    }
}
