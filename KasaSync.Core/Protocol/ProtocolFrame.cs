using System.Buffers.Binary;
using System.Net.Sockets;

namespace KasaSync.Core.Protocol;

public enum MessageType : byte
{
    Sale = 0x01,
    Ack = 0x02,
    StockNack = 0x03,
    Heartbeat = 0x04,
    StockSnapshot = 0x05,
    BranchMessage = 0x06,
    Hello = 0x07,
    MemoAck = 0x08,
    BranchMessageAck = 0x09,
    BroadcastMemo = 0x0A
}

public sealed record ProtocolFrame(MessageType Type, uint BranchId, uint SequenceNumber, byte[] Payload)
{
    public const ushort Magic = 0x4B53;
    public const byte CurrentVersion = 0x01;
    public const int HeaderLength = 16;
    public const int TrailerLength = 4;
    public const int MaximumPayloadLength = 1024 * 1024;

    public async Task WriteAsync(Socket socket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(Payload);
        if (Payload.Length > MaximumPayloadLength)
            throw new InvalidDataException($"Frame payload exceeds {MaximumPayloadLength} bytes.");

        var frame = new byte[HeaderLength + Payload.Length + TrailerLength];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), Magic);
        frame[2] = CurrentVersion;
        frame[3] = (byte)Type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), checked((uint)Payload.Length));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), BranchId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12, 4), SequenceNumber);
        Payload.CopyTo(frame, HeaderLength);
        BinaryPrimitives.WriteUInt32BigEndian(
            frame.AsSpan(HeaderLength + Payload.Length, TrailerLength),
            Crc32.Compute(frame.AsSpan(0, HeaderLength + Payload.Length)));
        await WriteAllAsync(socket, frame, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ProtocolFrame?> ReadAsync(Socket socket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        var header = new byte[HeaderLength];
        var headerRead = await ReadExactAsync(socket, header, allowCleanEof: true, cancellationToken).ConfigureAwait(false);
        if (!headerRead)
            return null;

        var magic = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
        var version = header[2];
        var type = (MessageType)header[3];
        var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
        if (magic != Magic || version != CurrentVersion || !Enum.IsDefined(type))
            throw new InvalidDataException("Invalid KasaSync frame header.");
        if (payloadLength > MaximumPayloadLength)
            throw new InvalidDataException($"Frame payload exceeds {MaximumPayloadLength} bytes.");

        var payload = new byte[checked((int)payloadLength)];
        await ReadExactAsync(socket, payload, allowCleanEof: false, cancellationToken).ConfigureAwait(false);
        var trailer = new byte[TrailerLength];
        await ReadExactAsync(socket, trailer, allowCleanEof: false, cancellationToken).ConfigureAwait(false);

        var checksumInput = new byte[HeaderLength + payload.Length];
        header.CopyTo(checksumInput, 0);
        payload.CopyTo(checksumInput, HeaderLength);
        var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(trailer);
        if (expectedCrc != Crc32.Compute(checksumInput))
            throw new InvalidDataException("Frame CRC32 verification failed.");

        return new ProtocolFrame(
            type,
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12, 4)),
            payload);
    }

    public static async Task<bool> ReadExactAsync(
        Socket socket,
        Memory<byte> buffer,
        bool allowCleanEof = false,
        CancellationToken cancellationToken = default)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var received = await socket.ReceiveAsync(buffer[offset..], SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (received == 0)
            {
                if (offset == 0 && allowCleanEof)
                    return false;
                throw new EndOfStreamException("The peer closed the connection during a frame.");
            }
            offset += received;
        }
        return true;
    }

    public static async Task WriteAllAsync(Socket socket, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var sent = await socket.SendAsync(buffer[offset..], SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (sent == 0)
                throw new IOException("The socket closed before the frame was fully sent.");
            offset += sent;
        }
    }
}

internal static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
            crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320U ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }
}
