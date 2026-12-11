using System.Buffers.Binary;
using System.Text;

namespace KasaSync.Core.Protocol;

public static class BranchMessagePayload
{
    private const int FixedLength = 21;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encode(BranchMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateMessage(message);
        var body = StrictUtf8.GetBytes(message.Body);
        if (body.Length > ProtocolFrame.MaximumPayloadLength - FixedLength)
            throw new ArgumentOutOfRangeException(nameof(message), "Branch message body exceeds the protocol payload limit.");

        var payload = new byte[FixedLength + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), message.MessageId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), message.BranchId);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(8, 8), message.TimestampUtc.ToUnixTimeMilliseconds());
        payload[16] = (byte)message.Category;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(17, 4), checked((uint)body.Length));
        body.CopyTo(payload, FixedLength);
        return payload;
    }

    public static BranchMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < FixedLength)
            throw new InvalidDataException("Branch message payload is truncated.");
        var bodyLength = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(17, 4));
        if ((long)FixedLength + bodyLength != payload.Length)
            throw new InvalidDataException("Branch message body length is invalid.");

        try
        {
            var message = new BranchMessage(
                BinaryPrimitives.ReadUInt32BigEndian(payload[..4]),
                BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4)),
                DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(payload.Slice(8, 8))),
                (BranchMessageCategory)payload[16],
                StrictUtf8.GetString(payload.Slice(FixedLength, checked((int)bodyLength))));
            ValidateMessage(message);
            return message;
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Branch message body is not valid UTF-8.", exception);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("Branch message fields are out of range.", exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Branch message fields are invalid.", exception);
        }
    }

    private static void ValidateMessage(BranchMessage message)
    {
        if (message.MessageId == 0 || message.BranchId is < 1 or > 2 ||
            !Enum.IsDefined(message.Category) || string.IsNullOrWhiteSpace(message.Body))
            throw new ArgumentException("Branch message ID, branch, category, and body must be valid.", nameof(message));
    }
}
