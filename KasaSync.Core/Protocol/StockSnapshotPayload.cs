using System.Buffers.Binary;
using System.Text;
using KasaSync.Core.Inventory;

namespace KasaSync.Core.Protocol;

public sealed record StockSnapshotEntry(
    ProductDefinition Product,
    int BranchOne,
    int BranchTwo,
    int BranchThree,
    int HqReserve)
{
    public int GetBranchStock(uint branchId) => branchId switch
    {
        1 => BranchOne,
        2 => BranchTwo,
        3 => BranchThree,
        _ => throw new ArgumentOutOfRangeException(nameof(branchId))
    };
}

public static class StockSnapshotPayload
{
    private const byte PreviousVersion = 1;
    private const byte CurrentVersion = 2;
    private const int HeaderLength = 3;
    private const int PreviousFixedEntryLength = 40;
    private const int FixedEntryLength = 48;
    private const int MaximumNameLength = 128;
    private const int MaximumCategoryLength = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encode(IReadOnlyList<StockLevel> inventory, uint branchId)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        if (branchId is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(branchId));
        if (inventory.Count is < 1 or > InventoryEngine.MaximumProductCount)
            throw new ArgumentOutOfRangeException(nameof(inventory), "Stock snapshot product count is invalid.");

        var productTexts = inventory.Select(level =>
            (Name: StrictUtf8.GetBytes(level.Product.Name), Category: StrictUtf8.GetBytes(level.Product.Category))).ToArray();
        var payloadLength = HeaderLength + inventory.Count * FixedEntryLength +
                            productTexts.Sum(text => text.Name.Length + text.Category.Length);
        if (payloadLength > ProtocolFrame.MaximumPayloadLength)
            throw new InvalidDataException("Stock snapshot exceeds the protocol payload limit.");

        var payload = new byte[payloadLength];
        payload[0] = CurrentVersion;
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(1, 2), checked((ushort)inventory.Count));
        var offset = HeaderLength;
        for (var index = 0; index < inventory.Count; index++)
        {
            var level = inventory[index];
            var (name, category) = productTexts[index];
            ValidateProduct(level.Product, name.Length, category.Length);
            if (level.BranchOne < 0 || level.BranchTwo < 0 || level.BranchThree < 0 || level.HqReserve < 0)
                throw new InvalidDataException("Stock snapshot levels cannot be negative.");

            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset, 4), level.Product.SkuId);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(offset + 4, 8), level.Product.PriceCents);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 12, 4), level.Product.BranchOneAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 16, 4), level.Product.BranchTwoAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 20, 4), level.Product.HqReserve);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset + 24, 2), checked((ushort)name.Length));
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset + 26, 2), checked((ushort)category.Length));
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 28, 4), level.BranchOne);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 32, 4), level.BranchTwo);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 36, 4), level.HqReserve);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 40, 4), level.Product.BranchThreeAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 44, 4), level.BranchThree);
            offset += FixedEntryLength;
            name.CopyTo(payload, offset);
            offset += name.Length;
            category.CopyTo(payload, offset);
            offset += category.Length;
        }
        return payload;
    }

    public static IReadOnlyList<StockSnapshotEntry> Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderLength || payload[0] is not (PreviousVersion or CurrentVersion))
            throw new InvalidDataException("Stock snapshot header is invalid.");
        var version = payload[0];
        var fixedEntryLength = version == PreviousVersion ? PreviousFixedEntryLength : FixedEntryLength;
        var count = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(1, 2));
        if (count is < 1 or > InventoryEngine.MaximumProductCount)
            throw new InvalidDataException("Stock snapshot product count is invalid.");

        var entries = new StockSnapshotEntry[count];
        var seenSkus = new HashSet<uint>();
        var offset = HeaderLength;
        for (var index = 0; index < entries.Length; index++)
        {
            if (payload.Length - offset < fixedEntryLength)
                throw new InvalidDataException("Stock snapshot entry is truncated.");
            var skuId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            var price = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(offset + 4, 8));
            var initialBranchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 12, 4));
            var initialBranchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 16, 4));
            var initialReserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 20, 4));
            var nameLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 24, 2));
            var categoryLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 26, 2));
            var branchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 28, 4));
            var branchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 32, 4));
            var reserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 36, 4));
            var branchThreeAllocation = version == CurrentVersion
                ? BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 40, 4))
                : 0;
            var branchThree = version == CurrentVersion
                ? BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 44, 4))
                : 0;
            offset += fixedEntryLength;
            if (payload.Length - offset < nameLength + categoryLength)
                throw new InvalidDataException("Stock snapshot product text is truncated.");

            try
            {
                var name = StrictUtf8.GetString(payload.Slice(offset, nameLength));
                offset += nameLength;
                var category = StrictUtf8.GetString(payload.Slice(offset, categoryLength));
                offset += categoryLength;
                var product = new ProductDefinition(
                    skuId, name, price, initialBranchOne, initialBranchTwo, branchThreeAllocation,
                    initialReserve, category);
                ValidateProduct(product, nameLength, categoryLength);
                if (!seenSkus.Add(skuId))
                    throw new InvalidDataException($"Stock snapshot contains duplicate SKU {skuId}.");
                if (branchOne < 0 || branchTwo < 0 || branchThree < 0 || reserve < 0)
                    throw new InvalidDataException("Stock snapshot levels cannot be negative.");
                entries[index] = new StockSnapshotEntry(product, branchOne, branchTwo, branchThree, reserve);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("Stock snapshot text is not valid UTF-8.", exception);
            }
        }
        if (offset != payload.Length)
            throw new InvalidDataException("Stock snapshot contains trailing bytes.");
        return entries;
    }

    private static void ValidateProduct(ProductDefinition product, int nameLength, int categoryLength)
    {
        if (product.SkuId == 0 || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.Category) || product.PriceCents <= 0 ||
            product.BranchOneAllocation < 0 || product.BranchTwoAllocation < 0 ||
            product.BranchThreeAllocation < 0 || product.HqReserve < 0 ||
            nameLength is 0 or > MaximumNameLength ||
            categoryLength is 0 or > MaximumCategoryLength)
            throw new InvalidDataException("Stock snapshot product fields are invalid.");
    }
}
