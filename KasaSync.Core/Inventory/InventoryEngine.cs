using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Properties;

namespace KasaSync.Core.Inventory;

public sealed class InventoryEngine : IDisposable
{
    private const uint FileMagic = 0x4B53494E;
    private const int HeaderSize = 8;
    private const int RecordSize = 16;
    private const int BranchThreeRecordSize = 4;
    private readonly string _path;
    private readonly object _gate = new();
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeFileHandle _flushHandle;
    private bool _disposed;

    public InventoryEngine(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var legacyCapacity = HeaderSize + (long)ProductCatalog.Products.Count * RecordSize;
        var capacity = legacyCapacity + (long)ProductCatalog.Products.Count * BranchThreeRecordSize;
        using (var file = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            if (file.Length != capacity)
                file.SetLength(capacity);
        }

        _mapping = MemoryMappedFile.CreateFromFile(_path, FileMode.Open, null, capacity, MemoryMappedFileAccess.ReadWrite);
        _view = _mapping.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
        _flushHandle = File.OpenHandle(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var seedIsValid = ReadUInt32(0) == FileMagic && ReadUInt32(4) == ProductCatalog.Products.Count;
        if (seedIsValid)
        {
            for (var index = 0; index < ProductCatalog.Products.Count; index++)
            {
                if (ReadUInt32(Offset(index)) != ProductCatalog.Products[index].SkuId)
                {
                    seedIsValid = false;
                    break;
                }
            }
        }
        if (!seedIsValid)
            ResetToSeed();
    }

    public DateTimeOffset LastFlushUtc { get; private set; }
    public event Action<string>? Telemetry;

    public IReadOnlyList<StockLevel> ReadAll()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            return ProductCatalog.Products.Select((product, index) =>
            {
                var offset = Offset(index);
                return new StockLevel(product, ReadInt32(offset + 4), ReadInt32(offset + 8),
                    ReadInt32(BranchThreeOffset(index)), ReadInt32(offset + 12));
            }).ToArray();
        }
    }

    public int GetBranchStock(uint skuId, uint branchId)
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            var index = IndexForSku(skuId);
            var offset = Offset(index);
            return branchId switch
            {
                1 => ReadInt32(offset + 4),
                2 => ReadInt32(offset + 8),
                3 => ReadInt32(BranchThreeOffset(index)),
                _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
            };
        }
    }

    public bool TryAdjustBranchStock(uint skuId, uint branchId, int delta)
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            var index = IndexForSku(skuId);
            var offset = Offset(index);
            var stockOffset = branchId switch
            {
                1 => offset + 4,
                2 => offset + 8,
                3 => BranchThreeOffset(index),
                _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
            };
            var updated = checked(ReadInt32(stockOffset) + delta);
            if (updated < 0)
                return false;
            WriteInt32(stockOffset, updated);
            FlushMapping();
            return true;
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
            var offset = Offset(index);
            var (branchOffset, reserveOffset) = branchId switch
            {
                1 => (offset + 4, offset + 12),
                2 => (offset + 8, offset + 12),
                3 => (BranchThreeOffset(index), offset + 12),
                _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
            };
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
            WriteUInt32(0, FileMagic);
            WriteUInt32(4, checked((uint)ProductCatalog.Products.Count));
            for (var index = 0; index < ProductCatalog.Products.Count; index++)
            {
                var product = ProductCatalog.Products[index];
                var offset = Offset(index);
                WriteUInt32(offset, product.SkuId);
                WriteInt32(offset + 4, product.BranchOneAllocation);
                WriteInt32(offset + 8, product.BranchTwoAllocation);
                WriteInt32(offset + 12, product.HqReserve);
                WriteInt32(BranchThreeOffset(index), product.BranchThreeAllocation);
            }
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

    private uint ReadUInt32(long offset)
    {
        var temporary = new byte[4];
        _view.ReadArray(offset, temporary, 0, temporary.Length);
        return BinaryPrimitives.ReadUInt32BigEndian(temporary);
    }

    private int ReadInt32(long offset) => unchecked((int)ReadUInt32(offset));

    private void WriteUInt32(long offset, uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        _view.WriteArray(offset, bytes, 0, bytes.Length);
    }

    private void WriteInt32(long offset, int value) => WriteUInt32(offset, unchecked((uint)value));

    private long Offset(int index) => HeaderSize + (long)index * RecordSize;

    private long BranchThreeOffset(int index) =>
        HeaderSize + (long)ProductCatalog.Products.Count * RecordSize + (long)index * BranchThreeRecordSize;

    private int IndexForSku(uint skuId)
    {
        var index = -1;
        for (var candidate = 0; candidate < ProductCatalog.Products.Count; candidate++)
        {
            if (ProductCatalog.Products[candidate].SkuId == skuId)
            {
                index = candidate;
                break;
            }
        }
        return index >= 0 ? index : throw new KeyNotFoundException($"Unknown SKU {skuId}.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
