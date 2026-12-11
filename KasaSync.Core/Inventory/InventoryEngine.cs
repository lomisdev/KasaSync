using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Inventory;

public sealed class InventoryEngine : IDisposable
{
    private const uint FileMagic = 0x4B53494E;
    private const uint FileVersion = 3;
    private const uint PreviousDynamicFileVersion = 2;
    private const int HeaderSize = 12;
    private const int NameCapacity = 128;
    private const int CategoryCapacity = 64;
    private const int NameOffset = 48;
    private const int CategoryOffset = NameOffset + NameCapacity;
    private const int RecordSize = CategoryOffset + CategoryCapacity;
    private const int PreviousDynamicRecordSize = 232;
    private const int LegacyHeaderSize = 8;
    private const int LegacyRecordSize = 16;
    private const int LegacyBranchThreeRecordSize = 4;
    public const int MaximumProductCount = 512;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly int LegacyInventoryLength =
        LegacyHeaderSize + ProductCatalog.Products.Count * LegacyRecordSize +
        ProductCatalog.Products.Count * LegacyBranchThreeRecordSize;

    private readonly string _path;
    private readonly object _gate = new();
    private MemoryMappedFile _mapping;
    private MemoryMappedViewAccessor _view;
    private SafeFileHandle _flushHandle;
    private readonly List<ProductDefinition> _products;
    private readonly Dictionary<uint, int> _productIndexes;
    private bool _legacyLayout;
    private bool _disposed;

    public InventoryEngine(string path, IEnumerable<ProductDefinition>? catalogProducts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        var existingRecords = ReadMappedProducts(_path);
        var legacyStocks = existingRecords is null ? ReadLegacyStocks(_path) : null;
        var productsBySku = ProductCatalog.Products.ToDictionary(product => product.SkuId);
        if (catalogProducts is not null)
        {
            foreach (var product in catalogProducts)
                AddCatalogProduct(productsBySku, product);
        }
        if (existingRecords is not null)
        {
            foreach (var record in existingRecords)
                AddCatalogProduct(productsBySku, record.Product);
        }
        if (productsBySku.Count > MaximumProductCount)
            throw new InvalidDataException($"The inventory catalog exceeds its {MaximumProductCount} SKU capacity.");

        _products = productsBySku.Values.OrderBy(product => product.SkuId).ToList();
        _productIndexes = _products.Select((product, index) => (product.SkuId, index))
            .ToDictionary(item => item.SkuId, item => item.index);

        _legacyLayout = existingRecords is null &&
                        _products.Count == ProductCatalog.Products.Count &&
                        _products.SequenceEqual(ProductCatalog.Products);
        var capacity = _legacyLayout
            ? LegacyInventoryLength
            : HeaderSize + (long)MaximumProductCount * RecordSize;
        using (var file = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            if (file.Length != capacity)
                file.SetLength(capacity);
        }

        _mapping = MemoryMappedFile.CreateFromFile(
            _path, FileMode.Open, null, capacity, MemoryMappedFileAccess.ReadWrite);
        _view = _mapping.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
        _flushHandle = File.OpenHandle(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var currentBySku = existingRecords?.ToDictionary(record => record.Product.SkuId)
                           ?? new Dictionary<uint, InventoryRecord>();
        for (var index = 0; index < _products.Count; index++)
        {
            var product = _products[index];
            var current = currentBySku.TryGetValue(product.SkuId, out var existing)
                ? existing
                : legacyStocks?.GetValueOrDefault(product.SkuId) is { } legacy
                    ? new InventoryRecord(product, legacy.BranchOne, legacy.BranchTwo, legacy.BranchThree, legacy.HqReserve)
                    : new InventoryRecord(
                        product,
                        product.BranchOneAllocation,
                        product.BranchTwoAllocation,
                        product.BranchThreeAllocation,
                        product.HqReserve);
            WriteProduct(
                index,
                product,
                current.BranchOne,
                current.BranchTwo,
                current.BranchThree,
                current.HqReserve);
        }
        WriteHeader();
        FlushMapping();
    }

    public DateTimeOffset LastFlushUtc { get; private set; }
    public event Action<string>? Telemetry;

    public IReadOnlyList<StockLevel> ReadAll()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            return _products.Select((product, index) =>
            {
                return new StockLevel(
                    product,
                    ReadInt32(BranchStockOffset(index, 1)),
                    ReadInt32(BranchStockOffset(index, 2)),
                    ReadInt32(BranchStockOffset(index, 3)),
                    ReadInt32(ReserveStockOffset(index)));
            }).ToArray();
        }
    }

    public ProductDefinition GetProduct(uint skuId)
    {
        ThrowIfDisposed();
        lock (_gate)
            return _productIndexes.TryGetValue(skuId, out var index)
                ? _products[index]
                : throw new KeyNotFoundException($"Unknown SKU {skuId}.");
    }

    public bool ContainsProduct(uint skuId)
    {
        ThrowIfDisposed();
        lock (_gate)
            return _productIndexes.ContainsKey(skuId);
    }

    public uint NextSkuId()
    {
        ThrowIfDisposed();
        lock (_gate)
            return _products.Count == 0 ? 1 : checked(_products.Max(product => product.SkuId) + 1);
    }

    public void AddProduct(ProductDefinition product)
    {
        ValidateProduct(product);
        ThrowIfDisposed();
        lock (_gate)
        {
            if (_productIndexes.ContainsKey(product.SkuId))
                throw new InvalidOperationException($"SKU {product.SkuId} already exists in the inventory catalog.");
            if (_products.Count >= MaximumProductCount)
                throw new InvalidOperationException($"The inventory catalog is limited to {MaximumProductCount} SKUs.");

            var currentStocks = _products.Select((existingProduct, existingIndex) =>
                new StockLevel(
                    existingProduct,
                    ReadInt32(BranchStockOffset(existingIndex, 1)),
                    ReadInt32(BranchStockOffset(existingIndex, 2)),
                    ReadInt32(BranchStockOffset(existingIndex, 3)),
                    ReadInt32(ReserveStockOffset(existingIndex)))).ToList();
            var index = _products.Count;
            _products.Add(product);
            _productIndexes.Add(product.SkuId, index);
            if (_legacyLayout)
            {
                currentStocks.Add(new StockLevel(
                    product,
                    product.BranchOneAllocation,
                    product.BranchTwoAllocation,
                    product.BranchThreeAllocation,
                    product.HqReserve));
                PromoteToDynamicLayout(currentStocks);
            }
            else
            {
                WriteProduct(
                    index, product,
                    product.BranchOneAllocation,
                    product.BranchTwoAllocation,
                    product.BranchThreeAllocation,
                    product.HqReserve);
                WriteHeader();
                FlushMapping();
            }
            Log($"SKU {product.SkuId} catalog and initial stock written to mmap; durable map flush completed.");
        }
    }

    public int GetBranchStock(uint skuId, uint branchId)
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            var index = IndexForSku(skuId);
            return ReadInt32(BranchStockOffset(index, branchId));
        }
    }

    public bool TryAdjustBranchStock(uint skuId, uint branchId, int delta)
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            var stockOffset = BranchStockOffset(IndexForSku(skuId), branchId);
            var updated = checked(ReadInt32(stockOffset) + delta);
            if (updated < 0)
                return false;
            WriteInt32(stockOffset, updated);
            FlushMapping();
            return true;
        }
    }

    public void SetBranchStock(uint skuId, uint branchId, int quantity)
    {
        if (quantity < 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Stock cannot be negative.");
        ThrowIfDisposed();
        lock (_gate)
        {
            WriteInt32(BranchStockOffset(IndexForSku(skuId), branchId), quantity);
            FlushMapping();
        }
    }

    public void RestockReserve(uint skuId, int quantity)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Reserve restock quantity must be positive.");
        ThrowIfDisposed();
        lock (_gate)
        {
            var index = IndexForSku(skuId);
            var offset = ReserveStockOffset(index);
            WriteInt32(offset, checked(ReadInt32(offset) + quantity));
            FlushMapping();
        }
    }

    public void Replenish(uint skuId, uint branchId, int quantity)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Replenishment quantity must be positive.");
        ThrowIfDisposed();
        lock (_gate)
        {
            var index = IndexForSku(skuId);
            var branchOffset = BranchStockOffset(index, branchId);
            var reserveOffset = ReserveStockOffset(index);
            var reserve = ReadInt32(reserveOffset);
            if (reserve < quantity)
                throw new InvalidOperationException("HQ reserve is insufficient for this replenishment.");
            WriteInt32(reserveOffset, reserve - quantity);
            WriteInt32(branchOffset, checked(ReadInt32(branchOffset) + quantity));
            FlushMapping();
        }
    }

    public void ResetToSeed()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            for (var index = 0; index < _products.Count; index++)
            {
                var product = _products[index];
                WriteProduct(
                    index,
                    product,
                    product.BranchOneAllocation,
                    product.BranchTwoAllocation,
                    product.BranchThreeAllocation,
                    product.HqReserve);
            }
            WriteHeader();
            FlushMapping();
        }
    }

    public void Flush()
    {
        ThrowIfDisposed();
        lock (_gate)
            FlushMapping();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        try
        {
            Flush();
        }
        finally
        {
            _disposed = true;
            _flushHandle.Dispose();
            _view.Dispose();
            _mapping.Dispose();
        }
    }

    private void WriteProduct(
        int index,
        ProductDefinition product,
        int branchOne,
        int branchTwo,
        int branchThree,
        int reserve)
    {
        if (_legacyLayout)
        {
            WriteLegacyProduct(index, product, branchOne, branchTwo, branchThree, reserve);
            return;
        }

        var offset = Offset(index);
        var name = StrictUtf8.GetBytes(product.Name);
        var category = StrictUtf8.GetBytes(product.Category);
        if (name.Length > NameCapacity || category.Length > CategoryCapacity)
            throw new ArgumentOutOfRangeException(nameof(product), "Product name or category exceeds the mmap record capacity.");

        WriteUInt32(offset, product.SkuId);
        WriteInt64(offset + 4, product.PriceCents);
        WriteInt32(offset + 12, product.BranchOneAllocation);
        WriteInt32(offset + 16, product.BranchTwoAllocation);
        WriteInt32(offset + 20, product.BranchThreeAllocation);
        WriteInt32(offset + 24, product.HqReserve);
        WriteInt32(offset + 28, branchOne);
        WriteInt32(offset + 32, branchTwo);
        WriteInt32(offset + 36, branchThree);
        WriteInt32(offset + 40, reserve);
        WriteUInt16(offset + 44, checked((ushort)name.Length));
        WriteUInt16(offset + 46, checked((ushort)category.Length));
        _view.WriteArray(offset + NameOffset, name, 0, name.Length);
        _view.WriteArray(offset + CategoryOffset, category, 0, category.Length);
    }

    private void WriteLegacyProduct(
        int index,
        ProductDefinition product,
        int branchOne,
        int branchTwo,
        int branchThree,
        int reserve)
    {
        var offset = LegacyHeaderSize + (long)index * LegacyRecordSize;
        WriteUInt32(offset, product.SkuId);
        WriteInt32(offset + 4, branchOne);
        WriteInt32(offset + 8, branchTwo);
        WriteInt32(offset + 12, reserve);
        WriteInt32(LegacyBranchThreeOffset(index), branchThree);
    }

    private void PromoteToDynamicLayout(IReadOnlyList<StockLevel> currentStocks)
    {
        _view.Flush();
        _view.Dispose();
        _mapping.Dispose();
        _flushHandle.Dispose();
        var capacity = HeaderSize + (long)MaximumProductCount * RecordSize;
        using (var file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            file.SetLength(capacity);

        _mapping = MemoryMappedFile.CreateFromFile(
            _path, FileMode.Open, null, capacity, MemoryMappedFileAccess.ReadWrite);
        _view = _mapping.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
        _flushHandle = File.OpenHandle(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        _legacyLayout = false;
        for (var index = 0; index < _products.Count; index++)
        {
            var stock = currentStocks[index];
            WriteProduct(
                index,
                _products[index],
                stock.BranchOne,
                stock.BranchTwo,
                stock.BranchThree,
                stock.HqReserve);
        }
        WriteHeader();
        FlushMapping();
    }

    private static void AddCatalogProduct(IDictionary<uint, ProductDefinition> products, ProductDefinition product)
    {
        ValidateProduct(product);
        if (products.TryGetValue(product.SkuId, out var existing))
        {
            if (existing != product)
                throw new InvalidDataException($"Catalog records disagree for SKU {product.SkuId}.");
            return;
        }
        products.Add(product.SkuId, product);
    }

    private static void ValidateProduct(ProductDefinition product)
    {
        ArgumentNullException.ThrowIfNull(product);
        if (product.SkuId == 0 || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.Category) || product.PriceCents <= 0 ||
            product.BranchOneAllocation < 0 || product.BranchTwoAllocation < 0 ||
            product.BranchThreeAllocation < 0 || product.HqReserve < 0)
            throw new ArgumentException("Product fields must be valid and allocations cannot be negative.", nameof(product));
        if (StrictUtf8.GetByteCount(product.Name) > NameCapacity ||
            StrictUtf8.GetByteCount(product.Category) > CategoryCapacity)
            throw new ArgumentOutOfRangeException(nameof(product), "Product name or category exceeds the mmap record capacity.");
    }

    private static List<InventoryRecord>? ReadMappedProducts(string path)
    {
        if (!File.Exists(path))
            return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (file.Length < HeaderSize)
            return null;
        Span<byte> header = stackalloc byte[HeaderSize];
        if (!ReadExact(file, header) || BinaryPrimitives.ReadUInt32BigEndian(header[..4]) != FileMagic)
            return null;

        var version = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
        var recordSize = version switch
        {
            PreviousDynamicFileVersion => PreviousDynamicRecordSize,
            FileVersion => RecordSize,
            _ => 0
        };
        if (recordSize == 0)
            return null;

        var count = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        if (count > MaximumProductCount || file.Length < HeaderSize + (long)count * recordSize)
            throw new InvalidDataException("Memory-mapped inventory catalog header is invalid.");

        var records = new List<InventoryRecord>(checked((int)count));
        var bytes = new byte[recordSize];
        for (var index = 0; index < count; index++)
        {
            if (!ReadExact(file, bytes))
                throw new InvalidDataException("Memory-mapped inventory product record is truncated.");
            try
            {
                records.Add(version == PreviousDynamicFileVersion
                    ? ReadPreviousDynamicRecord(bytes)
                    : ReadCurrentRecord(bytes));
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("Memory-mapped product text is not valid UTF-8.", exception);
            }
        }
        return records;
    }

    private static InventoryRecord ReadCurrentRecord(ReadOnlySpan<byte> bytes)
    {
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(44, 2));
        var categoryLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(46, 2));
        if (nameLength > NameCapacity || categoryLength > CategoryCapacity)
            throw new InvalidDataException("Memory-mapped product name or category length is invalid.");
        var product = new ProductDefinition(
            BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]),
            StrictUtf8.GetString(bytes.Slice(NameOffset, nameLength)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(4, 8)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(12, 4)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(24, 4)),
            StrictUtf8.GetString(bytes.Slice(CategoryOffset, categoryLength)));
        ValidateProduct(product);
        var branchOne = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(28, 4));
        var branchTwo = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(32, 4));
        var branchThree = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(36, 4));
        var reserve = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(40, 4));
        ValidateStock(branchOne, branchTwo, branchThree, reserve);
        return new InventoryRecord(product, branchOne, branchTwo, branchThree, reserve);
    }

    private static InventoryRecord ReadPreviousDynamicRecord(ReadOnlySpan<byte> bytes)
    {
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(36, 2));
        var categoryLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(38, 2));
        if (nameLength > NameCapacity || categoryLength > CategoryCapacity)
            throw new InvalidDataException("Memory-mapped product name or category length is invalid.");
        var product = new ProductDefinition(
            BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]),
            StrictUtf8.GetString(bytes.Slice(40, nameLength)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(4, 8)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(12, 4)),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4)),
            0,
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4)),
            StrictUtf8.GetString(bytes.Slice(168, categoryLength)));
        ValidateProduct(product);
        var branchOne = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(24, 4));
        var branchTwo = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(28, 4));
        var reserve = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(32, 4));
        ValidateStock(branchOne, branchTwo, 0, reserve);
        return new InventoryRecord(product, branchOne, branchTwo, 0, reserve);
    }

    private static Dictionary<uint, StockLevel>? ReadLegacyStocks(string path)
    {
        if (!File.Exists(path))
            return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var recordsEnd = LegacyHeaderSize + (long)ProductCatalog.Products.Count * LegacyRecordSize;
        var legacyLength = recordsEnd;
        var branchThreeLength = recordsEnd + (long)ProductCatalog.Products.Count * LegacyBranchThreeRecordSize;
        if (file.Length != legacyLength && file.Length != branchThreeLength)
            return null;
        Span<byte> header = stackalloc byte[LegacyHeaderSize];
        if (!ReadExact(file, header) ||
            BinaryPrimitives.ReadUInt32BigEndian(header[..4]) != FileMagic ||
            BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4)) != ProductCatalog.Products.Count)
            return null;
        var hasBranchThree = file.Length == branchThreeLength;
        var stocks = new Dictionary<uint, StockLevel>();
        Span<byte> bytes = stackalloc byte[LegacyRecordSize];
        Span<byte> branchThreeBytes = stackalloc byte[LegacyBranchThreeRecordSize];
        for (var index = 0; index < ProductCatalog.Products.Count; index++)
        {
            if (!ReadExact(file, bytes))
                return null;
            var product = ProductCatalog.Products[index];
            if (BinaryPrimitives.ReadUInt32BigEndian(bytes[..4]) != product.SkuId)
                return null;
            var branchOne = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(4, 4));
            var branchTwo = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(8, 4));
            var reserve = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(12, 4));
            var branchThree = 0;
            if (branchOne < 0 || branchTwo < 0 || reserve < 0)
                return null;
            if (hasBranchThree)
            {
                // The appended branch-three array follows all base records.
                var branchThreeOffset = recordsEnd + (long)index * LegacyBranchThreeRecordSize;
                if (!ReadExactAt(file, branchThreeBytes, branchThreeOffset))
                    return null;
                branchThree = BinaryPrimitives.ReadInt32BigEndian(branchThreeBytes);
                if (branchThree < 0)
                    return null;
            }
            stocks.Add(product.SkuId, new StockLevel(product, branchOne, branchTwo, branchThree, reserve));
        }
        return stocks;
    }

    private void WriteHeader()
    {
        if (_legacyLayout)
        {
            WriteUInt32(0, FileMagic);
            WriteUInt32(4, checked((uint)_products.Count));
            return;
        }

        WriteUInt32(0, FileMagic);
        WriteUInt32(4, FileVersion);
        WriteUInt32(8, checked((uint)_products.Count));
    }

    private void FlushMapping()
    {
        var startedAt = Stopwatch.GetTimestamp();
        _view.Flush();
        if (OperatingSystem.IsWindows())
        {
            RandomAccess.FlushToDisk(_flushHandle);
        }
        else
        {
            unsafe
            {
                byte* pointer = null;
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                try
                {
                    var address = pointer + _view.PointerOffset;
                    if (PosixNative.msync(address, checked((nuint)_view.Capacity), PosixNative.Sync) != 0)
                        throw new IOException($"msync(inventory.dat) failed with errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}.");
                }
                finally
                {
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
        }
        LastFlushUtc = DateTimeOffset.UtcNow;
        var flushOperation = OperatingSystem.IsWindows() ? "FlushToDisk()" : "msync(MS_SYNC)";
        Telemetry?.Invoke($"MemoryMappedViewAccessor.Flush() + {flushOperation} {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms.");
    }

    private static void ValidateStock(int branchOne, int branchTwo, int branchThree, int reserve)
    {
        if (branchOne < 0 || branchTwo < 0 || branchThree < 0 || reserve < 0)
            throw new InvalidDataException("Memory-mapped stock levels cannot be negative.");
    }

    private static bool ReadExact(Stream stream, Span<byte> destination)
    {
        var bytesRead = 0;
        while (bytesRead < destination.Length)
        {
            var read = stream.Read(destination[bytesRead..]);
            if (read == 0)
                return false;
            bytesRead += read;
        }
        return true;
    }

    private static bool ReadExactAt(FileStream stream, Span<byte> destination, long offset)
    {
        var bytesRead = 0;
        while (bytesRead < destination.Length)
        {
            var read = RandomAccess.Read(stream.SafeFileHandle, destination[bytesRead..], offset + bytesRead);
            if (read == 0)
                return false;
            bytesRead += read;
        }
        return true;
    }

    private uint ReadUInt32(long offset)
    {
        var bytes = new byte[4];
        _view.ReadArray(offset, bytes, 0, bytes.Length);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private int ReadInt32(long offset) => unchecked((int)ReadUInt32(offset));

    private long ReadInt64(long offset)
    {
        var bytes = new byte[8];
        _view.ReadArray(offset, bytes, 0, bytes.Length);
        return BinaryPrimitives.ReadInt64BigEndian(bytes);
    }

    private void WriteUInt32(long offset, uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        _view.WriteArray(offset, bytes, 0, bytes.Length);
    }

    private void WriteUInt16(long offset, ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        _view.WriteArray(offset, bytes, 0, bytes.Length);
    }

    private void WriteInt32(long offset, int value) => WriteUInt32(offset, unchecked((uint)value));

    private void WriteInt64(long offset, long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        _view.WriteArray(offset, bytes, 0, bytes.Length);
    }

    private long Offset(int index) => HeaderSize + (long)index * RecordSize;

    private long BranchStockOffset(int index, uint branchId)
    {
        if (_legacyLayout)
        {
            var legacyRecordOffset = LegacyHeaderSize + (long)index * LegacyRecordSize;
            return branchId switch
            {
                1 => legacyRecordOffset + 4,
                2 => legacyRecordOffset + 8,
                3 => LegacyBranchThreeOffset(index),
                _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
            };
        }

        var offset = Offset(index);
        return branchId switch
        {
            1 => offset + 28,
            2 => offset + 32,
            3 => offset + 36,
            _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
        };
    }

    private long ReserveStockOffset(int index) =>
        _legacyLayout
            ? LegacyHeaderSize + (long)index * LegacyRecordSize + 12
            : Offset(index) + 40;

    private static long LegacyBranchThreeOffset(int index) =>
        LegacyHeaderSize + (long)ProductCatalog.Products.Count * LegacyRecordSize +
        (long)index * LegacyBranchThreeRecordSize;

    private int IndexForSku(uint skuId) =>
        _productIndexes.TryGetValue(skuId, out var index)
            ? index
            : throw new KeyNotFoundException($"Unknown SKU {skuId}.");

    private void Log(string message) => Telemetry?.Invoke(message);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record InventoryRecord(
        ProductDefinition Product,
        int BranchOne,
        int BranchTwo,
        int BranchThree,
        int HqReserve);
}
