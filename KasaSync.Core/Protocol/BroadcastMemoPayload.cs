using System.Buffers.Binary;
using System.Text;

namespace KasaSync.Core.Protocol;

public static class BroadcastMemoPayload
{
    private const int FixedLength = 21;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encode(BroadcastMemo memo)
    {
        ArgumentNullException.ThrowIfNull(memo);
        if (memo.MemoId == 0 || !Enum.IsDefined(memo.Priority) || !Enum.IsDefined(memo.TargetBranch) ||
            string.IsNullOrWhiteSpace(memo.Sender) || string.IsNullOrWhiteSpace(memo.Title) ||
            string.IsNullOrWhiteSpace(memo.Body))
            throw new ArgumentException("Memo ID, priority, sender, title, and body must be valid.", nameof(memo));

        var sender = StrictUtf8.GetBytes(memo.Sender);
        var title = StrictUtf8.GetBytes(memo.Title);
        var body = StrictUtf8.GetBytes(memo.Body);
        if (sender.Length > ushort.MaxValue || title.Length > ushort.MaxValue ||
            body.Length > ProtocolFrame.MaximumPayloadLength - FixedLength - 1 - sender.Length - title.Length)
            throw new ArgumentOutOfRangeException(nameof(memo), "Memo text exceeds the protocol payload limit.");

        var payload = new byte[FixedLength + sender.Length + title.Length + body.Length + 1];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), memo.MemoId);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(4, 8), memo.TimestampUtc.ToUnixTimeMilliseconds());
        payload[12] = (byte)memo.Priority;
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(13, 2), checked((ushort)sender.Length));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(15, 2), checked((ushort)title.Length));
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(17, 4), checked((uint)body.Length));
        sender.CopyTo(payload, FixedLength);
        title.CopyTo(payload, FixedLength + sender.Length);
        body.CopyTo(payload, FixedLength + sender.Length + title.Length);
        payload[^1] = (byte)memo.TargetBranch;
        return payload;
    }

    public static BroadcastMemo Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < FixedLength)
            throw new InvalidDataException("Broadcast memo payload is truncated.");

        var memoId = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);
        var timestamp = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(4, 8));
        var priority = (MemoPriority)payload[12];
        var senderLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(13, 2));
        var titleLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(15, 2));
        var bodyLength = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(17, 4));
        var expectedLength = (long)FixedLength + senderLength + titleLength + bodyLength;
        var hasTarget = expectedLength + 1 == payload.Length;
        if (memoId == 0 || !Enum.IsDefined(priority) ||
            (expectedLength != payload.Length && !hasTarget))
            throw new InvalidDataException("Broadcast memo payload contains invalid fields or lengths.");
        var targetBranch = hasTarget ? (MemoTargetBranch)payload[^1] : MemoTargetBranch.All;
        if (!Enum.IsDefined(targetBranch))
            throw new InvalidDataException("Broadcast memo target is invalid.");

        try
        {
            var offset = FixedLength;
            var sender = StrictUtf8.GetString(payload.Slice(offset, senderLength));
            offset += senderLength;
            var title = StrictUtf8.GetString(payload.Slice(offset, titleLength));
            offset += titleLength;
            var body = StrictUtf8.GetString(payload.Slice(offset, checked((int)bodyLength)));
            if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(title) ||
                string.IsNullOrWhiteSpace(body))
                throw new InvalidDataException("Broadcast memo text fields cannot be empty.");

            return new BroadcastMemo(
                memoId,
                DateTimeOffset.FromUnixTimeMilliseconds(timestamp),
                priority,
                sender,
                title,
                body,
                targetBranch);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Broadcast memo text is not valid UTF-8.", exception);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("Broadcast memo timestamp is out of range.", exception);
        }
    }
}
