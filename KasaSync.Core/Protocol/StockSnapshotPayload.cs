using System.Buffers.Binary;
using System.Text;
using KasaSync.Core.Inventory;

namespace KasaSync.Core.Protocol;

public sealed record StockSnapshotEntry(
    ProductDefinition Product,
    int BranchOne,
    int BranchTwo,
    int BranchThree,
    int HqReserve,
    uint TargetBranchId)
{
    public int BranchStock => GetBranchStock(TargetBranchId);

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
    private const int PreviousHeaderLength = 3;
    private const int HeaderLength = 4;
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
        payload[1] = checked((byte)branchId);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), checked((ushort)inventory.Count));
        var offset = HeaderLength;
        for (var index = 0; index < inventory.Count; index++)
        {
            var level = inventory[index];
            var (name, category) = productTexts[index];
            ValidateProduct(level.Product, name.Length, category.Length);
            ValidateStock(level.BranchOne, level.BranchTwo, level.BranchThree, level.HqReserve);

            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset, 4), level.Product.SkuId);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(offset + 4, 8), level.Product.PriceCents);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 12, 4), level.Product.BranchOneAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 16, 4), level.Product.BranchTwoAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 20, 4), level.Product.BranchThreeAllocation);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 24, 4), level.Product.HqReserve);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset + 28, 2), checked((ushort)name.Length));
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset + 30, 2), checked((ushort)category.Length));
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 32, 4), level.BranchOne);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 36, 4), level.BranchTwo);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 40, 4), level.BranchThree);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 44, 4), level.HqReserve);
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
        if (payload.Length < PreviousHeaderLength)
            throw new InvalidDataException("Stock snapshot header is invalid.");
        var version = payload[0];
        var isPreviousVersion = version == PreviousVersion;
        if (!isPreviousVersion && version != CurrentVersion)
            throw new InvalidDataException("Stock snapshot version is invalid.");

        var targetBranchId = isPreviousVersion ? 1U : payload[1];
        if (targetBranchId is < 1 or > 3)
            throw new InvalidDataException("Stock snapshot target branch is invalid.");
        var headerLength = isPreviousVersion ? PreviousHeaderLength : HeaderLength;
        if (payload.Length < headerLength)
            throw new InvalidDataException("Stock snapshot header is truncated.");
        var count = BinaryPrimitives.ReadUInt16BigEndian(
            payload.Slice(isPreviousVersion ? 1 : 2, 2));
        if (count is < 1 or > InventoryEngine.MaximumProductCount)
            throw new InvalidDataException("Stock snapshot product count is invalid.");

        var entries = new StockSnapshotEntry[count];
        var seenSkus = new HashSet<uint>();
        var offset = headerLength;
        for (var index = 0; index < entries.Length; index++)
        {
            var fixedLength = isPreviousVersion ? PreviousFixedEntryLength : FixedEntryLength;
            if (payload.Length - offset < fixedLength)
                throw new InvalidDataException("Stock snapshot entry is truncated.");

            var skuId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            var price = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(offset + 4, 8));
            int initialBranchOne;
            int initialBranchTwo;
            int initialBranchThree;
            int initialReserve;
            ushort nameLength;
            ushort categoryLength;
            int branchOne;
            int branchTwo;
            int branchThree;
            int reserve;
            if (isPreviousVersion)
            {
                initialBranchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 12, 4));
                initialBranchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 16, 4));
                initialBranchThree = 0;
                initialReserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 20, 4));
                nameLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 24, 2));
                categoryLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 26, 2));
                branchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 28, 4));
                branchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 32, 4));
                branchThree = 0;
                reserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 36, 4));
            }
            else
            {
                initialBranchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 12, 4));
                initialBranchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 16, 4));
                initialBranchThree = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 20, 4));
                initialReserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 24, 4));
                nameLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 28, 2));
                categoryLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 30, 2));
                branchOne = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 32, 4));
                branchTwo = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 36, 4));
                branchThree = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 40, 4));
                reserve = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 44, 4));
            }
            offset += fixedLength;
            if (payload.Length - offset < nameLength + categoryLength)
                throw new InvalidDataException("Stock snapshot product text is truncated.");

            try
            {
                var name = StrictUtf8.GetString(payload.Slice(offset, nameLength));
                offset += nameLength;
                var category = StrictUtf8.GetString(payload.Slice(offset, categoryLength));
                offset += categoryLength;
                var product = new ProductDefinition(
                    skuId, name, price, initialBranchOne, initialBranchTwo,
                    initialBranchThree, initialReserve, category);
                ValidateProduct(product, nameLength, categoryLength);
                if (!seenSkus.Add(skuId))
                    throw new InvalidDataException($"Stock snapshot contains duplicate SKU {skuId}.");
                ValidateStock(branchOne, branchTwo, branchThree, reserve);
                entries[index] = new StockSnapshotEntry(
                    product, branchOne, branchTwo, branchThree, reserve, targetBranchId);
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

    private static void ValidateStock(int branchOne, int branchTwo, int branchThree, int reserve)
    {
        if (branchOne < 0 || branchTwo < 0 || branchThree < 0 || reserve < 0)
            throw new InvalidDataException("Stock snapshot levels cannot be negative.");
    }
}
