using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KasaSync.Core.Inventory;
using KasaSync.Core.Properties;
using KasaSync.Core.Protocol;

namespace KasaSync.Core.Storage;

public sealed record ProductCatalogRecovery(IReadOnlyList<ProductDefinition> Products, long ValidLength);

public sealed class ProductCatalogWalEngine : IDisposable
{
    private const int HeaderLength = 4;
    private const int FixedPayloadLength = 28;
    private const int TrailerLength = 4;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private uint _lastSkuId;
    private bool _disposed;

    public ProductCatalogWalEngine(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null)
            Directory.CreateDirectory(directory);
        _handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.WriteThrough);
    }

    public event Action<string>? Telemetry;

    public async Task<ProductCatalogRecovery> RecoverAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = PosixFileLock.Acquire(GetFileDescriptor());
            var fileLength = RandomAccess.GetLength(_handle);
            var validLength = 0L;
            var products = new List<ProductDefinition>();
            var previousSkuId = 0U;
            var header = new byte[HeaderLength];

            while (validLength + HeaderLength + TrailerLength <= fileLength)
            {
                if (!ReadExact(header, validLength))
                    break;
                var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (payloadLength is < FixedPayloadLength or > ProtocolFrame.MaximumPayloadLength ||
                    validLength + HeaderLength + payloadLength + TrailerLength > fileLength)
                    break;

                var payload = new byte[checked((int)payloadLength)];
                if (!ReadExact(payload, validLength + HeaderLength))
                    break;
                var trailer = new byte[TrailerLength];
                if (!ReadExact(trailer, validLength + HeaderLength + payloadLength))
                    break;

                var crcInput = new byte[HeaderLength + payload.Length];
                header.CopyTo(crcInput, 0);
                payload.CopyTo(crcInput, HeaderLength);
                if (BinaryPrimitives.ReadUInt32BigEndian(trailer) != Crc32.Compute(crcInput))
                    break;

                ProductDefinition product;
                try
                {
                    product = Decode(payload);
                }
                catch (InvalidDataException)
                {
                    break;
                }
                if (product.SkuId <= previousSkuId)
                    break;

                products.Add(product);
                previousSkuId = product.SkuId;
                validLength += HeaderLength + payloadLength + TrailerLength;
            }

            if (validLength != fileLength)
            {
                RandomAccess.SetLength(_handle, validLength);
                FlushFile();
                Telemetry?.Invoke($"Catalog WAL recovery truncated {fileLength - validLength} trailing bytes; fsync() completed.");
            }
            _lastSkuId = previousSkuId;
            return new ProductCatalogRecovery(products, validLength);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendAsync(ProductDefinition product, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var payload = Encode(product);
        var bytes = new byte[HeaderLength + payload.Length + TrailerLength];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, HeaderLength), checked((uint)payload.Length));
        payload.CopyTo(bytes, HeaderLength);
        BinaryPrimitives.WriteUInt32BigEndian(
            bytes.AsSpan(HeaderLength + payload.Length, TrailerLength),
            Crc32.Compute(bytes.AsSpan(0, HeaderLength + payload.Length)));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (product.SkuId <= _lastSkuId)
                throw new InvalidOperationException($"SKU {product.SkuId} is not newer than the catalog WAL.");
            var descriptor = GetFileDescriptor();
            var startedAt = Stopwatch.GetTimestamp();
            using (PosixFileLock.Acquire(descriptor))
            {
                var offset = RandomAccess.GetLength(_handle);
                RandomAccess.Write(_handle, bytes, offset);
                FlushFile();
            }
            _lastSkuId = product.SkuId;
            Telemetry?.Invoke($"flock(fd={descriptor}, LOCK_EX) -> catalog append({bytes.Length}B) -> fsync() {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}ms -> flock(fd={descriptor}, LOCK_UN).");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _handle.Dispose();
        _gate.Dispose();
    }

    private static byte[] Encode(ProductDefinition product)
    {
        ArgumentNullException.ThrowIfNull(product);
        if (product.SkuId == 0 || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.Category) || product.PriceCents <= 0 ||
            product.BranchOneAllocation < 0 || product.BranchTwoAllocation < 0 || product.HqReserve < 0)
            throw new ArgumentException("Product fields must be valid and stock allocations cannot be negative.", nameof(product));

        var name = StrictUtf8.GetBytes(product.Name);
        var category = StrictUtf8.GetBytes(product.Category);
        if (name.Length > ushort.MaxValue || category.Length > ushort.MaxValue ||
            FixedPayloadLength + name.Length + category.Length > ProtocolFrame.MaximumPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(product), "Product text exceeds the catalog WAL limit.");

        var payload = new byte[FixedPayloadLength + name.Length + category.Length];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), product.SkuId);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(4, 8), product.PriceCents);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(12, 4), product.BranchOneAllocation);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(16, 4), product.BranchTwoAllocation);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(20, 4), product.HqReserve);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(24, 2), checked((ushort)name.Length));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(26, 2), checked((ushort)category.Length));
        name.CopyTo(payload, FixedPayloadLength);
        category.CopyTo(payload, FixedPayloadLength + name.Length);
        return payload;
    }

    private static ProductDefinition Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < FixedPayloadLength)
            throw new InvalidDataException("Catalog WAL product record is truncated.");
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(24, 2));
        var categoryLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(26, 2));
        if (FixedPayloadLength + nameLength + categoryLength != payload.Length)
            throw new InvalidDataException("Catalog WAL product text lengths are invalid.");

        try
        {
            var name = StrictUtf8.GetString(payload.Slice(FixedPayloadLength, nameLength));
            var category = StrictUtf8.GetString(payload.Slice(FixedPayloadLength + nameLength, categoryLength));
            var product = new ProductDefinition(
                BinaryPrimitives.ReadUInt32BigEndian(payload[..4]),
                name,
                BinaryPrimitives.ReadInt64BigEndian(payload.Slice(4, 8)),
                BinaryPrimitives.ReadInt32BigEndian(payload.Slice(12, 4)),
                BinaryPrimitives.ReadInt32BigEndian(payload.Slice(16, 4)),
                BinaryPrimitives.ReadInt32BigEndian(payload.Slice(20, 4)),
                category);
            if (product.SkuId == 0 || string.IsNullOrWhiteSpace(product.Name) ||
                string.IsNullOrWhiteSpace(product.Category) || product.PriceCents <= 0 ||
                product.BranchOneAllocation < 0 || product.BranchTwoAllocation < 0 || product.HqReserve < 0)
                throw new InvalidDataException("Catalog WAL product fields are invalid.");
            return product;
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Catalog WAL product text is not valid UTF-8.", exception);
        }
    }

    private int GetFileDescriptor() => checked((int)_handle.DangerousGetHandle());

    private bool ReadExact(Span<byte> destination, long offset)
    {
        var bytesRead = 0;
        while (bytesRead < destination.Length)
        {
            var read = RandomAccess.Read(_handle, destination[bytesRead..], offset + bytesRead);
            if (read == 0)
                return false;
            bytesRead += read;
        }
        return true;
    }

    private void FlushFile()
    {
        if (PosixNative.fsync(GetFileDescriptor()) != 0)
            throw new IOException($"fsync(fd={GetFileDescriptor()}) failed with errno {Marshal.GetLastPInvokeError()}.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
