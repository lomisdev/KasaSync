using System.Buffers.Binary;
using KasaSync.Core.Inventory;

namespace KasaSync.Core.Protocol;

public sealed record StockSnapshotEntry(uint SkuId, int BranchStock);

public static class StockSnapshotPayload
{
    private const int EntrySize = 8;

    public static byte[] Encode(IReadOnlyList<StockLevel> inventory, uint branchId)
    {
        if (branchId is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(branchId));
        var payload = new byte[checked(inventory.Count * EntrySize)];
        for (var index = 0; index < inventory.Count; index++)
        {
            var entry = inventory[index];
            var offset = index * EntrySize;
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset, 4), entry.Product.SkuId);
            var branchStock = branchId switch
            {
                1 => entry.BranchOne,
                2 => entry.BranchTwo,
                3 => entry.BranchThree,
                _ => throw new ArgumentOutOfRangeException(nameof(branchId))
            };
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 4, 4), branchStock);
        }
        return payload;
    }

    public static IReadOnlyList<StockSnapshotEntry> Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != ProductCatalog.Products.Count * EntrySize)
            throw new InvalidDataException("Invalid STOCK_SNAPSHOT payload size.");
        var entries = new StockSnapshotEntry[ProductCatalog.Products.Count];
        var seenSkus = new HashSet<uint>();
        for (var index = 0; index < entries.Length; index++)
        {
            var offset = index * EntrySize;
            var skuId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            var stock = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset + 4, 4));
            ProductCatalog.Get(skuId);
            if (stock < 0 || !seenSkus.Add(skuId))
                throw new InvalidDataException("Invalid or duplicate stock entry in STOCK_SNAPSHOT.");
            entries[index] = new StockSnapshotEntry(skuId, stock);
        }
        return entries;
    }
}
