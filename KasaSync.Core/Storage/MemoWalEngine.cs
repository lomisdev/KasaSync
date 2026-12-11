using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Protocol;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Storage;

public sealed record MemoWalRecovery(IReadOnlyList<BroadcastMemo> Memos, long ValidLength);

public sealed class MemoWalEngine : IDisposable
{
    private const int HeaderLength = 4;
    private const int TrailerLength = 4;
    private readonly string _path;
    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public MemoWalEngine(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(_path);
        if (directory is not null)
            Directory.CreateDirectory(directory);
        _handle = File.OpenHandle(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
    }

    public event Action<string>? Telemetry;

    public async Task<MemoWalRecovery> RecoverAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = PosixFileLock.Acquire(_handle, _path);
            var fileLength = RandomAccess.GetLength(_handle);
            var validLength = 0L;
            uint previousMemoId = 0;
            var memos = new List<BroadcastMemo>();
            var header = new byte[HeaderLength];

            while (validLength + HeaderLength + TrailerLength <= fileLength)
            {
                if (!ReadExact(header, validLength))
                    break;
                var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (payloadLength is 0 or > ProtocolFrame.MaximumPayloadLength ||
                    validLength + HeaderLength + payloadLength + TrailerLength > fileLength)
                    break;

                var payload = new byte[checked((int)payloadLength)];
                if (!ReadExact(payload, validLength + HeaderLength))
                    break;
                var trailer = new byte[TrailerLength];
                if (!ReadExact(trailer, validLength + HeaderLength + payloadLength))
                    break;

                var crcInput = new byte[HeaderLength + payload.Length];
                header.CopyTo(crcInput, 0);
                payload.CopyTo(crcInput, HeaderLength);
                if (BinaryPrimitives.ReadUInt32BigEndian(trailer) != Crc32.Compute(crcInput))
                    break;

                BroadcastMemo memo;
                try
                {
                    memo = BroadcastMemoPayload.Decode(payload);
                }
                catch (InvalidDataException)
                {
                    break;
                }
                if (memo.MemoId <= previousMemoId)
                    break;

                memos.Add(memo);
                previousMemoId = memo.MemoId;
                validLength += HeaderLength + payloadLength + TrailerLength;
            }

            if (validLength != fileLength)
            {
                RandomAccess.SetLength(_handle, validLength);
                FlushFile();
                Telemetry?.Invoke($"Memo WAL recovery truncated {fileLength - validLength} trailing bytes; {FlushDescription()} completed.");
            }
            return new MemoWalRecovery(memos, validLength);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> AppendAsync(BroadcastMemo memo, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var payload = BroadcastMemoPayload.Encode(memo);
        var bytes = new byte[HeaderLength + payload.Length + TrailerLength];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, HeaderLength), checked((uint)payload.Length));
        payload.CopyTo(bytes, HeaderLength);
        BinaryPrimitives.WriteUInt32BigEndian(
            bytes.AsSpan(HeaderLength + payload.Length, TrailerLength),
            Crc32.Compute(bytes.AsSpan(0, HeaderLength + payload.Length)));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var descriptor = OperatingSystem.IsWindows() ? 0 : GetFileDescriptor();
            var startedAt = Stopwatch.GetTimestamp();
            long endOffset;
            using (PosixFileLock.Acquire(_handle, _path))
            {
                var offset = RandomAccess.GetLength(_handle);
                RandomAccess.Write(_handle, bytes, offset);
                FlushFile();
                endOffset = offset + bytes.Length;
            }
            var lockDescription = OperatingSystem.IsWindows()
                ? "Windows file lock"
                : $"flock(fd={descriptor}, LOCK_EX)";
            var unlockDescription = OperatingSystem.IsWindows()
                ? "unlock"
                : $"flock(fd={descriptor}, LOCK_UN)";
            Telemetry?.Invoke($"{lockDescription} -> memo append({bytes.Length}B) -> {FlushDescription()} {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms -> {unlockDescription}.");
            return endOffset;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _handle.Dispose();
        _gate.Dispose();
    }

    private int GetFileDescriptor() => checked((int)_handle.DangerousGetHandle());

    private bool ReadExact(Span<byte> destination, long offset)
    {
        var bytesRead = 0;
        while (bytesRead < destination.Length)
        {
            var read = RandomAccess.Read(_handle, destination[bytesRead..], offset + bytesRead);
            if (read == 0)
                return false;
            bytesRead += read;
        }
        return true;
    }

    private void FlushFile()
    {
        if (OperatingSystem.IsWindows())
        {
            RandomAccess.FlushToDisk(_handle);
            return;
        }
        var descriptor = GetFileDescriptor();
        if (PosixNative.fsync(descriptor) != 0)
            throw new IOException($"fsync(fd={descriptor}) failed with errno {Marshal.GetLastPInvokeError()}.");
    }

    private static string FlushDescription() => OperatingSystem.IsWindows() ? "FlushToDisk()" : "fsync()";

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
