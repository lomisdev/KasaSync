using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;
using KasaSync.Core.Protocol;

namespace KasaSync.Core.Storage;

public sealed record BranchMessageWalRecovery(
    IReadOnlyList<BranchMessageStatus> Messages,
    long ValidLength);

public sealed class BranchMessageWalEngine : IDisposable
{
    private const byte MessageRecord = 1;
    private const byte AcknowledgementRecord = 2;
    private const int EnvelopeLength = 4;
    private const int TrailerLength = 4;
    private readonly string _path;
    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(uint BranchId, uint MessageId), BranchMessageStatus> _messages = [];
    private readonly Dictionary<uint, uint> _highestMessageIds = [];
    private bool _recovered;
    private bool _disposed;

    public BranchMessageWalEngine(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(_path);
        if (directory is not null)
            Directory.CreateDirectory(directory);
        _handle = File.OpenHandle(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
    }

    public event Action<string>? Telemetry;

    public async Task<BranchMessageWalRecovery> RecoverAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = PosixFileLock.Acquire(_handle, _path);
            _messages.Clear();
            _highestMessageIds.Clear();
            var fileLength = RandomAccess.GetLength(_handle);
            var validLength = 0L;
            var header = new byte[EnvelopeLength];

            while (validLength + EnvelopeLength + TrailerLength <= fileLength)
            {
                if (!ReadExact(header, validLength))
                    break;
                var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (payloadLength is 0 or > ProtocolFrame.MaximumPayloadLength + 1 ||
                    validLength + EnvelopeLength + payloadLength + TrailerLength > fileLength)
                    break;

                var payload = new byte[checked((int)payloadLength)];
                if (!ReadExact(payload, validLength + EnvelopeLength))
                    break;
                var trailer = new byte[TrailerLength];
                if (!ReadExact(trailer, validLength + EnvelopeLength + payloadLength))
                    break;

                var crcInput = new byte[EnvelopeLength + payload.Length];
                header.CopyTo(crcInput, 0);
                payload.CopyTo(crcInput, EnvelopeLength);
                if (BinaryPrimitives.ReadUInt32BigEndian(trailer) != Crc32.Compute(crcInput) ||
                    !TryApplyRecord(payload))
                    break;
                validLength += EnvelopeLength + payloadLength + TrailerLength;
            }

            if (validLength != fileLength)
            {
                RandomAccess.SetLength(_handle, validLength);
                FlushFile();
                Telemetry?.Invoke($"Branch message WAL recovery truncated {fileLength - validLength} trailing bytes; {FlushDescription()} completed.");
            }
            _recovered = true;
            return new BranchMessageWalRecovery(
                _messages.Values.OrderByDescending(entry => entry.Message.MessageId)
                    .ThenBy(entry => entry.Message.BranchId).ToArray(),
                validLength);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> AppendMessageAsync(BranchMessage message, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var encoded = BranchMessagePayload.Encode(message);
        var payload = new byte[1 + encoded.Length];
        payload[0] = MessageRecord;
        encoded.CopyTo(payload, 1);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRecovered();
            var key = (message.BranchId, message.MessageId);
            if (_messages.TryGetValue(key, out var existing))
            {
                if (existing.Message != message)
                    throw new InvalidDataException($"Branch message ID {message.MessageId} was reused with different content.");
                return false;
            }
            if (_highestMessageIds.TryGetValue(message.BranchId, out var highest) &&
                message.MessageId <= highest)
                throw new InvalidOperationException($"Branch message ID {message.MessageId} is not newer than the WAL.");

            AppendRecord(payload);
            _messages.Add(key, new BranchMessageStatus(message, false));
            _highestMessageIds[message.BranchId] = message.MessageId;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> AppendAcknowledgementAsync(
        uint branchId,
        uint messageId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (branchId is < 1 or > 3 || messageId == 0)
            throw new ArgumentOutOfRangeException(nameof(messageId), "Acknowledgement branch and message ID must be valid.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRecovered();
            var key = (branchId, messageId);
            if (!_messages.TryGetValue(key, out var existing))
                throw new InvalidOperationException($"Cannot acknowledge unknown branch message {branchId}:{messageId}.");
            if (existing.Delivered)
                return false;

            var payload = new byte[9];
            payload[0] = AcknowledgementRecord;
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1, 4), branchId);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(5, 4), messageId);
            AppendRecord(payload);
            _messages[key] = existing with { Delivered = true };
            return true;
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
            using (PosixFileLock.Acquire(_handle, _path))
                FlushFile();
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

    private void AppendRecord(byte[] payload)
    {
        var bytes = new byte[EnvelopeLength + payload.Length + TrailerLength];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, EnvelopeLength), checked((uint)payload.Length));
        payload.CopyTo(bytes, EnvelopeLength);
        BinaryPrimitives.WriteUInt32BigEndian(
            bytes.AsSpan(EnvelopeLength + payload.Length, TrailerLength),
            Crc32.Compute(bytes.AsSpan(0, EnvelopeLength + payload.Length)));

        var descriptor = OperatingSystem.IsWindows() ? 0 : GetFileDescriptor();
        var startedAt = Stopwatch.GetTimestamp();
        using (PosixFileLock.Acquire(_handle, _path))
        {
            var offset = RandomAccess.GetLength(_handle);
            RandomAccess.Write(_handle, bytes, offset);
            FlushFile();
        }
        var lockDescription = OperatingSystem.IsWindows()
            ? "Windows file lock"
            : $"flock(fd={descriptor}, LOCK_EX)";
        var unlockDescription = OperatingSystem.IsWindows()
            ? "unlock"
            : $"flock(fd={descriptor}, LOCK_UN)";
        Telemetry?.Invoke($"{lockDescription} -> branch message WAL append({bytes.Length}B) -> {FlushDescription()} {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms -> {unlockDescription}.");
    }

    private bool TryApplyRecord(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1)
            return false;
        if (payload[0] == MessageRecord)
        {
            BranchMessage message;
            try
            {
                message = BranchMessagePayload.Decode(payload[1..]);
            }
            catch (InvalidDataException)
            {
                return false;
            }
            var key = (message.BranchId, message.MessageId);
            if (_messages.TryGetValue(key, out var existing))
                return existing.Message == message;
            if (_highestMessageIds.TryGetValue(message.BranchId, out var highest) &&
                message.MessageId <= highest)
                return false;
            _messages.Add(key, new BranchMessageStatus(message, false));
            _highestMessageIds[message.BranchId] = message.MessageId;
            return true;
        }
        if (payload[0] == AcknowledgementRecord && payload.Length == 9)
        {
            var branchId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(1, 4));
            var messageId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(5, 4));
            var key = (branchId, messageId);
            if (!_messages.TryGetValue(key, out var existing))
                return false;
            _messages[key] = existing with { Delivered = true };
            return true;
        }
        return false;
    }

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

    private int GetFileDescriptor() => checked((int)_handle.DangerousGetHandle());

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

    private void EnsureRecovered()
    {
        if (!_recovered)
            throw new InvalidOperationException("RecoverAsync must complete before appending branch messages.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
