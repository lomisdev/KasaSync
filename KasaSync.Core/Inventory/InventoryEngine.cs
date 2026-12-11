using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Inventory;

public sealed class InventoryEngine : IDisposable
{
    // Big-endian bytes are ASCII "KIN" followed by format version 0x02.
    private const uint FileMagicVersion = 0x4B494E02;
    private const int HeaderSize = 8;
    private const int NameCapacity = 128;
    private const int CategoryCapacity = 64;
    private const int NameOffset = 48;
    private const int CategoryOffset = NameOffset + NameCapacity;
    private const int RecordSize = CategoryOffset + CategoryCapacity;
    public const int MaximumProductCount = 512;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<string> _pendingTelemetry = [];
    private MemoryMappedFile _mapping;
    private MemoryMappedViewAccessor _view;
    private SafeFileHandle _flushHandle;
    private readonly List<ProductDefinition> _products;
    private readonly Dictionary<uint, int> _productIndexes;
    private Action<string>? _telemetry;
    private bool _disposed;

    public InventoryEngine(string path, IEnumerable<ProductDefinition>? catalogProducts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        List<InventoryRecord>? existingRecords;
        try
        {
            existingRecords = ReadMappedProducts(_path);
        }
        catch (InvalidDataException)
        {
            existingRecords = null;
            Log("Legacy/incompatible inventory file detected; reinitializing memory-mapped store");
        }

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

        var capacity = HeaderSize + (long)MaximumProductCount * RecordSize;
        using (var file = new FileStream(
                   _path,
                   existingRecords is null && File.Exists(_path) ? FileMode.Create : FileMode.OpenOrCreate,
                   FileAccess.ReadWrite,
                   FileShare.ReadWrite))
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

    public event Action<string>? Telemetry
    {
        add
        {
            if (value is null)
                return;
            string[] pending;
            lock (_gate)
            {
                _telemetry += value;
                pending = _pendingTelemetry.ToArray();
                _pendingTelemetry.Clear();
            }
            foreach (var message in pending)
                value(message);
        }
        remove
        {
            lock (_gate)
                _telemetry -= value;
        }
    }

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

            var index = _products.Count;
            _products.Add(product);
            _productIndexes.Add(product.SkuId, index);
            WriteProduct(
                index, product,
                product.BranchOneAllocation,
                product.BranchTwoAllocation,
                product.BranchThreeAllocation,
                product.HqReserve);
            WriteHeader();
            FlushMapping();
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
            throw new InvalidDataException("Memory-mapped inventory header is missing or truncated.");
        Span<byte> header = stackalloc byte[HeaderSize];
        if (!ReadExact(file, header) ||
            BinaryPrimitives.ReadUInt32BigEndian(header[..4]) != FileMagicVersion)
            throw new InvalidDataException("Memory-mapped inventory magic or format version is invalid.");

        var count = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
        var expectedLength = HeaderSize + (long)MaximumProductCount * RecordSize;
        if (count is 0 or > MaximumProductCount || file.Length != expectedLength)
            throw new InvalidDataException("Memory-mapped inventory catalog header is invalid.");

        var records = new List<InventoryRecord>(checked((int)count));
        var bytes = new byte[RecordSize];
        var seenSkus = new HashSet<uint>();
        for (var index = 0; index < count; index++)
        {
            if (!ReadExact(file, bytes))
                throw new InvalidDataException("Memory-mapped inventory product record is truncated.");
            try
            {
                var record = ReadCurrentRecord(bytes);
                if (!seenSkus.Add(record.Product.SkuId))
                    throw new InvalidDataException($"Memory-mapped inventory contains duplicate SKU {record.Product.SkuId}.");
                records.Add(record);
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
        try
        {
            ValidateProduct(product);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Memory-mapped product fields are invalid.", exception);
        }
        var branchOne = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(28, 4));
        var branchTwo = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(32, 4));
        var branchThree = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(36, 4));
        var reserve = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(40, 4));
        ValidateStock(branchOne, branchTwo, branchThree, reserve);
        return new InventoryRecord(product, branchOne, branchTwo, branchThree, reserve);
    }

    private void WriteHeader()
    {
        WriteUInt32(0, FileMagicVersion);
        WriteUInt32(4, checked((uint)_products.Count));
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
        Log($"MemoryMappedViewAccessor.Flush() + {flushOperation} {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms.");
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
        var offset = Offset(index);
        return branchId switch
        {
            1 => offset + 28,
            2 => offset + 32,
            3 => offset + 36,
            _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
        };
    }

    private long ReserveStockOffset(int index) => Offset(index) + 40;

    private int IndexForSku(uint skuId) =>
        _productIndexes.TryGetValue(skuId, out var index)
            ? index
            : throw new KeyNotFoundException($"Unknown SKU {skuId}.");

    private void Log(string message)
    {
        Action<string>? telemetry;
        lock (_gate)
        {
            telemetry = _telemetry;
            if (telemetry is null)
            {
                _pendingTelemetry.Add(message);
                return;
            }
        }
        telemetry(message);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record InventoryRecord(
        ProductDefinition Product,
        int BranchOne,
        int BranchTwo,
        int BranchThree,
        int HqReserve);
}
