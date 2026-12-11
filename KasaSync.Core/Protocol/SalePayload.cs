using System.Buffers.Binary;
using System.Text;
using KasaSync.Core.Storage;

namespace KasaSync.Core.Protocol;

public sealed record SalePayload(uint SkuId, int Quantity, long UnitPriceCents, PaymentMode PaymentMode, string PaymentReference)
{
    public const int MaximumReferenceLength = 10;
    public const int FixedLength = 18;

    public byte[] Encode()
    {
        var reference = Encoding.ASCII.GetBytes(PaymentReference);
        if (Quantity <= 0 || reference.Length > MaximumReferenceLength)
            throw new InvalidDataException("Invalid sale quantity or payment reference.");
        var payload = new byte[FixedLength + reference.Length];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), SkuId);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4, 4), Quantity);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(8, 8), UnitPriceCents);
        payload[16] = (byte)PaymentMode;
        payload[17] = (byte)reference.Length;
        reference.CopyTo(payload, FixedLength);
        return payload;
    }

    public static SalePayload Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < FixedLength || payload[17] > MaximumReferenceLength ||
            payload.Length != FixedLength + payload[17])
            throw new InvalidDataException("Invalid SALE_TX payload length.");
        var quantity = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        if (quantity <= 0 || !Enum.IsDefined((PaymentMode)payload[16]))
            throw new InvalidDataException("Invalid SALE_TX fields.");
        return new SalePayload(
            BinaryPrimitives.ReadUInt32BigEndian(payload[..4]),
            quantity,
            BinaryPrimitives.ReadInt64BigEndian(payload.Slice(8, 8)),
            (PaymentMode)payload[16],
            Encoding.ASCII.GetString(payload[FixedLength..]));
    }
}
