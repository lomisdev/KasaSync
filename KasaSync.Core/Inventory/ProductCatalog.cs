namespace KasaSync.Core.Inventory;

public sealed record ProductDefinition(
    uint SkuId,
    string Name,
    long PriceCents,
    int BranchOneAllocation,
    int BranchTwoAllocation,
    int BranchThreeAllocation,
    int HqReserve,
    string Category = "GROCERY");

public sealed record StockLevel(
    ProductDefinition Product,
    int BranchOne,
    int BranchTwo,
    int BranchThree,
    int HqReserve);

public static class ProductCatalog
{
    public static IReadOnlyList<ProductDefinition> Products { get; } =
    [
        new(1, "Pembe Maize Meal 2kg", 16_500, 30, 25, 0, 100, "GRAINS & CEREALS"),
        new(2, "Menengai Cooking Oil 1L", 28_000, 18, 14, 0, 80, "COOKING OIL"),
        new(3, "KCC Gold Crown Milk 500ml", 7_000, 40, 32, 0, 150, "DAIRY"),
        new(4, "Ketepa Tea Leaves 250g", 22_000, 16, 14, 0, 60, "TEA"),
        new(5, "Mumias Sugar 1kg", 16_000, 22, 18, 0, 90, "SUGAR"),
        new(6, "Omo Washing Powder 500g", 25_000, 12, 10, 0, 50, "HOUSEHOLD")
    ];

    public static ProductDefinition Get(uint skuId) =>
        Products.FirstOrDefault(product => product.SkuId == skuId)
        ?? throw new KeyNotFoundException($"Unknown SKU {skuId}.");
}
