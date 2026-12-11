using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.HqApp.Services;

public sealed record BranchConnection(uint BranchId, string RemoteAddress, DateTimeOffset LastHeartbeat, uint LastAckedSequence);
public sealed record HqTransaction(uint BranchId, uint SequenceNumber, string ProductName, int Quantity, long TotalCents, bool Duplicate, DateTimeOffset CommittedAt);
public sealed record HqSnapshot(bool Listening, int ConnectedBranches, long RevenueCents, IReadOnlyList<BranchConnection> Branches, IReadOnlyList<HqTransaction> Transactions, IReadOnlyList<StockLevel> Inventory, IReadOnlyList<string> Telemetry, DateTimeOffset LastMmapFlushUtc);

public sealed class HqServer : IDisposable
{
    private readonly WalEngine _ledger;
    private readonly InventoryEngine _inventory;
    private readonly SemaphoreSlim _commitGate = new(1, 1);
    private readonly ConcurrentDictionary<Socket, BranchConnection> _connections = new();
    private readonly ConcurrentDictionary<Socket, byte> _clients = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly ConcurrentQueue<string> _telemetry = new();
    private readonly ConcurrentQueue<HqTransaction> _transactions = new();
    private readonly HashSet<(uint BranchId, uint SequenceNumber)> _committed = [];
    private readonly CancellationTokenSource _stop = new();
    private Socket? _listener;
    private Task? _acceptTask;
    private long _nextHandlerId;
    private long _revenueCents;
    private bool _disposed;

    public HqServer(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _ledger = new WalEngine(Path.Combine(dataDirectory, "hq_ledger.wal"));
        _inventory = new InventoryEngine(Path.Combine(dataDirectory, "inventory.dat"));
        _ledger.Telemetry += Log;
        _inventory.Telemetry += Log;
    }

    public event Action<string>? Telemetry;

    public async Task StartAsync(IPAddress address, int port, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listener is not null)
            throw new InvalidOperationException("The HQ listener is already running.");

        var recovery = await _ledger.RecoverAsync(cancellationToken).ConfigureAwait(false);
        RebuildFromLedger(recovery.Records);
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Bind(new IPEndPoint(address, port));
        listener.Listen(128);
        _listener = listener;
        _acceptTask = AcceptLoopAsync(listener, _stop.Token);
        Log($"Listening on {address}:{port}; recovered {recovery.Records.Count} WAL events.");
    }

    public async Task StopAsync()
    {
        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener is null)
            return;
        _stop.Cancel();
        listener.Dispose();
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException exception) when (_stop.IsCancellationRequested)
            {
                Log($"Accept loop closed during shutdown: {exception.SocketErrorCode}.");
            }
        }
        foreach (var client in _clients.Keys)
            client.Dispose();
        await Task.WhenAll(_handlers.Values).ConfigureAwait(false);
        _connections.Clear();
        Log("Listener stopped; WAL and mmap flushed.");
        _inventory.Flush();
        _ledger.Flush();
    }

    public async Task ReplenishAsync(uint skuId, uint branchId, int quantity, CancellationToken cancellationToken = default)
    {
        await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stock = _inventory.ReadAll().Single(level => level.Product.SkuId == skuId);
            if (stock.HqReserve < quantity)
                throw new InvalidOperationException("HQ reserve is insufficient for this replenishment.");
            var record = new WalRecord(WalEvent.Replenish, branchId, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                skuId, quantity, 0, PaymentMode.Cash, TransactionStatus.Confirmed, string.Empty);
            await _ledger.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            _inventory.Replenish(skuId, branchId, quantity);
            Log($"mmap replenishment: SKU {skuId}, Branch {branchId}, +{quantity}; msync() completed.");
        }
        finally
        {
            _commitGate.Release();
        }
    }

    public HqSnapshot GetSnapshot()
    {
        return new HqSnapshot(
            _listener is not null,
            _connections.Count,
            Interlocked.Read(ref _revenueCents),
            _connections.Values.OrderBy(connection => connection.BranchId).ToArray(),
            _transactions.ToArray(),
            _inventory.ReadAll(),
            _telemetry.ToArray(),
            _inventory.LastFlushUtc);
    }

    public void Flush()
    {
        _inventory.Flush();
        _ledger.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        _inventory.Dispose();
        _ledger.Dispose();
        _commitGate.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            _clients.TryAdd(client, 0);
            var id = Interlocked.Increment(ref _nextHandlerId);
            var handler = HandleClientAsync(client, cancellationToken);
            _handlers[id] = handler;
            _ = RemoveHandlerWhenCompleteAsync(id, handler);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken cancellationToken)
    {
        var remote = client.RemoteEndPoint?.ToString() ?? "unknown";
        uint branchId = 0;
        try
        {
            Log($"Accepted TCP connection from {remote}.");
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ProtocolFrame.ReadAsync(client, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                    break;
                Log($"RX {frame.Type} branch={frame.BranchId} seq={frame.SequenceNumber} payload={frame.Payload.Length}B CRC32=OK.");
                if (frame.BranchId is < 1 or > 2)
                    throw new InvalidDataException($"Unsupported branch ID {frame.BranchId}.");
                branchId = frame.BranchId;
                var prior = _connections.GetValueOrDefault(client);
                _connections[client] = new BranchConnection(branchId, remote, DateTimeOffset.UtcNow, prior?.LastAckedSequence ?? 0);

                switch (frame.Type)
                {
                    case MessageType.Heartbeat:
                        await new ProtocolFrame(MessageType.Heartbeat, branchId, 0, []).WriteAsync(client, cancellationToken).ConfigureAwait(false);
                        break;
                    case MessageType.Sale:
                        await ProcessSaleAsync(client, frame, cancellationToken).ConfigureAwait(false);
                        break;
                    case MessageType.StockSnapshot when frame.Payload.Length == 0:
                        var snapshot = StockSnapshotPayload.Encode(_inventory.ReadAll(), branchId);
                        await new ProtocolFrame(MessageType.StockSnapshot, branchId, 0, snapshot)
                            .WriteAsync(client, cancellationToken).ConfigureAwait(false);
                        Log($"STOCK_SNAPSHOT sent to branch={branchId}; {snapshot.Length}B, mmap read complete.");
                        break;
                    default:
                        throw new InvalidDataException($"Unexpected message type {frame.Type} from branch.");
                }

            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException exception) when (cancellationToken.IsCancellationRequested || exception.SocketErrorCode == SocketError.OperationAborted)
        {
        }
        catch (IOException exception) when (cancellationToken.IsCancellationRequested)
        {
            Log($"Connection {remote} closed during shutdown: {exception.Message}");
        }
        catch (Exception exception)
        {
            Log($"Connection {remote} failed: {exception.Message}");
        }
        finally
        {
            _connections.TryRemove(client, out _);
            _clients.TryRemove(client, out _);
            client.Dispose();
            if (branchId != 0)
                Log($"Branch {branchId} disconnected ({remote}).");
        }
    }

    private async Task RemoveHandlerWhenCompleteAsync(long id, Task handler)
    {
        try
        {
            await handler.ConfigureAwait(false);
        }
        finally
        {
            _handlers.TryRemove(id, out _);
        }
    }

    private async Task ProcessSaleAsync(Socket client, ProtocolFrame frame, CancellationToken cancellationToken)
    {
        var sale = SalePayload.Decode(frame.Payload);
        var product = ProductCatalog.Get(sale.SkuId);
        if (sale.UnitPriceCents != product.PriceCents)
            throw new InvalidDataException($"Price mismatch for SKU {sale.SkuId}.");

        var key = (frame.BranchId, frame.SequenceNumber);
        var duplicate = false;
        var insufficientStock = false;
        await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_committed.Contains(key))
            {
                duplicate = true;
            }
            else if (_inventory.GetBranchStock(sale.SkuId, frame.BranchId) < sale.Quantity)
            {
                Log($"NACK insufficient allocation: branch={frame.BranchId} seq={frame.SequenceNumber} sku={sale.SkuId}.");
                insufficientStock = true;
            }
            else
            {
                var record = new WalRecord(WalEvent.Sale, frame.BranchId, frame.SequenceNumber,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sale.SkuId, sale.Quantity,
                    sale.UnitPriceCents, sale.PaymentMode, TransactionStatus.Confirmed, sale.PaymentReference);
                await _ledger.AppendAsync(record, cancellationToken).ConfigureAwait(false);
                if (!_inventory.TryAdjustBranchStock(sale.SkuId, frame.BranchId, -sale.Quantity))
                    throw new InvalidOperationException("Inventory changed during serialized HQ commit.");
                _committed.Add(key);
                Interlocked.Add(ref _revenueCents, checked(sale.UnitPriceCents * sale.Quantity));
                EnqueueTransaction(new HqTransaction(frame.BranchId, frame.SequenceNumber, product.Name, sale.Quantity,
                    checked(sale.UnitPriceCents * sale.Quantity), false, DateTimeOffset.UtcNow));
            }
        }
        finally
        {
            _commitGate.Release();
        }

        if (insufficientStock)
        {
            await new ProtocolFrame(MessageType.StockNack, frame.BranchId, frame.SequenceNumber, [])
                .WriteAsync(client, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (duplicate)
        {
            Log($"IDEMPOTENCY HIT: branch={frame.BranchId} seq={frame.SequenceNumber}; no second stock deduction.");
            EnqueueTransaction(new HqTransaction(frame.BranchId, frame.SequenceNumber, product.Name, sale.Quantity,
                checked(sale.UnitPriceCents * sale.Quantity), true, DateTimeOffset.UtcNow));
        }
        var ack = new ProtocolFrame(MessageType.Ack, frame.BranchId, frame.SequenceNumber, []);
        await ack.WriteAsync(client, cancellationToken).ConfigureAwait(false);
        if (_connections.TryGetValue(client, out var connection))
            _connections[client] = connection with { LastAckedSequence = Math.Max(connection.LastAckedSequence, frame.SequenceNumber) };
        Log($"ACK branch={frame.BranchId} seq={frame.SequenceNumber}{(duplicate ? " (duplicate)" : string.Empty)}.");
    }

    private void RebuildFromLedger(IReadOnlyList<WalRecord> records)
    {
        _inventory.ResetToSeed();
        _committed.Clear();
        _transactions.Clear();
        Interlocked.Exchange(ref _revenueCents, 0);
        foreach (var record in records)
        {
            if (record.Event == WalEvent.Replenish)
                _inventory.Replenish(record.SkuId, record.BranchId, record.Quantity);
            else if (record.Event == WalEvent.Sale)
            {
                if (!_committed.Add((record.BranchId, record.SequenceNumber)))
                    continue;
                if (!_inventory.TryAdjustBranchStock(record.SkuId, record.BranchId, -record.Quantity))
                    throw new InvalidDataException($"HQ ledger contains an oversold allocation for branch {record.BranchId}, sequence {record.SequenceNumber}.");
                var total = checked(record.UnitPriceCents * record.Quantity);
                Interlocked.Add(ref _revenueCents, total);
                EnqueueTransaction(new HqTransaction(record.BranchId, record.SequenceNumber,
                    ProductCatalog.Get(record.SkuId).Name, record.Quantity, total, false,
                    DateTimeOffset.FromUnixTimeMilliseconds(record.TimestampUnixMilliseconds)));
            }
        }
    }

    private void EnqueueTransaction(HqTransaction transaction)
    {
        _transactions.Enqueue(transaction);
        while (_transactions.Count > 100)
            _transactions.TryDequeue(out _);
    }

    private void Log(string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}";
        _telemetry.Enqueue(line);
        while (_telemetry.Count > 200)
            _telemetry.TryDequeue(out _);
        Telemetry?.Invoke(line);
    }
}
