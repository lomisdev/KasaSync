using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;
using KasaSync.Core.Protocol;

namespace KasaSync.Core.Storage;

public sealed class WalEngine : IDisposable
{
    public const int EncodedRecordLength = 54;
    private const int RecordLength = EncodedRecordLength;
    private const int CrcOffset = 50;
    private readonly SafeFileHandle _handle;
    private readonly FileStream? _windowsLockStream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public WalEngine(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null)
            Directory.CreateDirectory(directory);
        _handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
        if (OperatingSystem.IsWindows())
            _windowsLockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.WriteThrough);
    }

    public event Action<string>? Telemetry;

    public async Task<WalRecovery> RecoverAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = AcquireFileLock();
            var fileLength = RandomAccess.GetLength(_handle);
            var validLength = 0L;
            var ackedOffset = 0L;
            var highestSequence = 0U;
            var highestAckedSequence = 0U;
            var records = new List<WalRecord>();
            var bytes = new byte[RecordLength];
            while (validLength + RecordLength <= fileLength)
            {
                if (!ReadRecord(bytes, validLength) || !TryDecode(bytes, out var record))
                    break;

                records.Add(record);
                highestSequence = Math.Max(highestSequence, record.SequenceNumber);
                if (record.Event == WalEvent.Acknowledge)
                {
                    highestAckedSequence = Math.Max(highestAckedSequence, record.SequenceNumber);
                    ackedOffset = validLength + RecordLength;
                }
                validLength += RecordLength;
            }

            if (validLength != fileLength)
            {
                RandomAccess.SetLength(_handle, validLength);
                FlushFile();
                Telemetry?.Invoke($"WAL recovery truncated {fileLength - validLength} trailing bytes; {FlushDescription()} completed.");
            }

            return new WalRecovery(records, highestSequence, highestAckedSequence, ackedOffset, validLength);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> AppendAsync(WalRecord record, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bytes = Encode(record);
            var descriptor = GetFileDescriptor();
            var startedAt = Stopwatch.GetTimestamp();
            long endOffset;
            using (AcquireFileLock())
            {
                var offset = RandomAccess.GetLength(_handle);
                RandomAccess.Write(_handle, bytes, offset);
                FlushFile(record.Event == WalEvent.RestockReserve);
                endOffset = offset + RecordLength;
            }
            var lockDescription = OperatingSystem.IsWindows() ? "Windows file lock" : $"flock(fd={descriptor}, LOCK_EX)";
            Telemetry?.Invoke($"{lockDescription} -> write({bytes.Length}B) -> {FlushDescription(record.Event == WalEvent.RestockReserve)} {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms -> unlock.");
            return endOffset;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Flush()
    {
        ThrowIfDisposed();
        _gate.Wait();
        try
        {
            using (AcquireFileLock())
                FlushFile();
            Telemetry?.Invoke($"WAL {FlushDescription()} flush completed.");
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
        _windowsLockStream?.Dispose();
        _handle.Dispose();
        _gate.Dispose();
    }

    private static byte[] Encode(WalRecord record)
    {
        ValidateRecord(record);
        var bytes = new byte[RecordLength];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), RecordLength);
        bytes[4] = (byte)record.Event;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(5, 4), record.BranchId);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(9, 4), record.SequenceNumber);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(13, 8), record.TimestampUnixMilliseconds);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(21, 4), record.SkuId);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(25, 4), record.Quantity);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(29, 8), record.UnitPriceCents);
        bytes[37] = (byte)record.PaymentMode;
        bytes[38] = (byte)record.Status;
        var reference = System.Text.Encoding.ASCII.GetBytes(record.PaymentReference ?? string.Empty);
        if (reference.Length > 10)
            throw new ArgumentOutOfRangeException(nameof(record), "Payment reference must be at most 10 ASCII bytes.");
        bytes[39] = (byte)reference.Length;
        reference.CopyTo(bytes, 40);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(CrcOffset, 4), Crc32.Compute(bytes.AsSpan(0, CrcOffset)));
        return bytes;
    }

    private static bool TryDecode(ReadOnlySpan<byte> bytes, out WalRecord record)
    {
        record = default!;
        if (bytes.Length != RecordLength ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]) != RecordLength ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(CrcOffset, 4)) != Crc32.Compute(bytes[..CrcOffset]) ||
            !Enum.IsDefined((WalEvent)bytes[4]))
            return false;

        var referenceLength = bytes[39];
        if (referenceLength > 10)
            return false;
        record = new WalRecord(
            (WalEvent)bytes[4],
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(5, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(9, 4)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(13, 8)),
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(21, 4)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(25, 4)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(29, 8)),
            (PaymentMode)bytes[37],
            (TransactionStatus)bytes[38],
            System.Text.Encoding.ASCII.GetString(bytes.Slice(40, referenceLength)));
        try
        {
            ValidateRecord(record);
            return true;
        }
        catch (ArgumentException)
        {
            record = default!;
            return false;
        }
    }

    private static void ValidateRecord(WalRecord record)
    {
        var branchIdValid = record.BranchId is >= 1 and <= 3 ||
                            record.Event == WalEvent.RestockReserve && record.BranchId == 0;
        if (record.PaymentReference is null ||
            !branchIdValid ||
            !Enum.IsDefined(record.Event) ||
            !Enum.IsDefined(record.PaymentMode) ||
            !Enum.IsDefined(record.Status) ||
            record.PaymentReference.Length > 10)
            throw new ArgumentException("Invalid WAL record fields.", nameof(record));

        if (record.Event is WalEvent.Sale or WalEvent.Confirm or WalEvent.Replenish or
            WalEvent.ReservedSale or WalEvent.RestockReserve)
        {
            if (record.Quantity <= 0 || record.SkuId == 0)
                throw new ArgumentException("WAL transaction records require a valid SKU and positive quantity.", nameof(record));
        }
        else if (record.Event == WalEvent.StockSnapshot)
        {
            if (record.SequenceNumber != 0 || record.SkuId == 0 || record.Quantity < 0)
                throw new ArgumentException("WAL stock snapshots require a SKU and non-negative absolute quantity.", nameof(record));
        }
        else if (record.SequenceNumber == 0 || record.Quantity != 0)
        {
            throw new ArgumentException("WAL acknowledgement records require a sequence and no quantity.", nameof(record));
        }
        if ((record.Event is WalEvent.Sale or WalEvent.Confirm or WalEvent.ReservedSale) && record.SequenceNumber == 0)
            throw new ArgumentException("WAL sale records require a non-zero sequence number.", nameof(record));
        if (record.Event == WalEvent.ReservedSale &&
            (record.PaymentMode != PaymentMode.MpesaSimulated || record.Status != TransactionStatus.PendingPayment))
            throw new ArgumentException("Reserved sale records must represent pending M-Pesa payments.", nameof(record));
    }

    private FileLock AcquireFileLock()
    {
        if (OperatingSystem.IsWindows())
        {
            var lockStream = _windowsLockStream ?? throw new InvalidOperationException("Windows WAL lock stream was not initialized.");
            lockStream.Lock(0, 1);
            return new FileLock(-1, lockStream);
        }

        var descriptor = GetFileDescriptor();
        while (PosixNative.flock(descriptor, PosixNative.LockExclusive) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 4)
                continue;
            throw new IOException($"flock(fd={descriptor}, LOCK_EX) failed with errno {error}.");
        }
        return new FileLock(descriptor, null);
    }

    private int GetFileDescriptor() =>
        OperatingSystem.IsWindows() ? -1 : checked((int)_handle.DangerousGetHandle());

    private void FlushFile(bool fullSync = false)
    {
        if (OperatingSystem.IsWindows())
        {
            var lockStream = _windowsLockStream ?? throw new InvalidOperationException("Windows WAL lock stream was not initialized.");
            lockStream.Flush(true);
            return;
        }

        var descriptor = checked((int)_handle.DangerousGetHandle());
        var result = fullSync ? PosixNative.fsync(descriptor) : PosixNative.fdatasync(descriptor);
        if (result != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"{(fullSync ? "fsync" : "fdatasync")}(fd={descriptor}) failed with errno {error}.");
        }
    }

    private static string FlushDescription(bool fullSync = false) =>
        OperatingSystem.IsWindows() ? "Flush(true)" : fullSync ? "fsync()" : "fdatasync()";

    private bool ReadRecord(Span<byte> destination, long offset)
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

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class FileLock(int descriptor, FileStream? lockStream) : IDisposable
    {
        private int _descriptor = descriptor;
        private FileStream? _lockStream = lockStream;

        public void Dispose()
        {
            if (_lockStream is not null)
            {
                if (OperatingSystem.IsWindows())
                    _lockStream.Unlock(0, 1);
                else
                    throw new PlatformNotSupportedException("Windows file locks can only be released on Windows.");
                _lockStream = null;
                return;
            }
            if (_descriptor < 0)
                return;
            var descriptorToUnlock = _descriptor;
            _descriptor = -1;
            if (PosixNative.flock(descriptorToUnlock, PosixNative.LockUnlock) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException($"flock(fd={descriptorToUnlock}, LOCK_UN) failed with errno {error}.");
            }
        }
    }
}
