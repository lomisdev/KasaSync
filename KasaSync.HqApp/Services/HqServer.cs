using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.HqApp.Services;

public sealed record BranchConnection(uint BranchId, string RemoteAddress, DateTimeOffset LastHeartbeat, uint LastAckedSequence, uint LastDeliveredMemoId);
public sealed record HqTransaction(uint BranchId, uint SequenceNumber, string ProductName, int Quantity, long TotalCents, bool Duplicate, DateTimeOffset CommittedAt);
public sealed record HqSnapshot(bool Listening, int ConnectedBranches, long RevenueCents, IReadOnlyList<BranchConnection> Branches, IReadOnlyList<HqTransaction> Transactions, IReadOnlyList<StockLevel> Inventory, IReadOnlyList<BroadcastMemo> Memos, IReadOnlyList<BranchMessage> BranchMessages, IReadOnlyList<string> Telemetry, DateTimeOffset LastMmapFlushUtc);

public sealed class HqServer : IDisposable
{
    private readonly WalEngine _ledger;
    private readonly MemoWalEngine _memoWal;
    private readonly BranchMessageWalEngine _branchMessageWal;
    private readonly ProductCatalogWalEngine _catalogWal;
    private readonly InventoryEngine _inventory;
    private readonly SemaphoreSlim _commitGate = new(1, 1);
    private readonly SemaphoreSlim _memoGate = new(1, 1);
    private readonly SemaphoreSlim _branchMessageGate = new(1, 1);
    private readonly ConcurrentDictionary<Socket, BranchConnection> _connections = new();
    private readonly ConcurrentDictionary<Socket, byte> _clients = new();
    private readonly ConcurrentDictionary<Socket, SemaphoreSlim> _sendGates = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private readonly ConcurrentQueue<string> _telemetry = new();
    private readonly ConcurrentQueue<HqTransaction> _transactions = new();
    private readonly HashSet<(uint BranchId, uint SequenceNumber)> _committed = [];
    private readonly ConcurrentDictionary<uint, BroadcastMemo> _memos = new();
    private readonly ConcurrentDictionary<(uint BranchId, uint MessageId), BranchMessage> _branchMessages = new();
    private readonly CancellationTokenSource _stop = new();
    private Socket? _listener;
    private Task? _acceptTask;
    private long _nextHandlerId;
    private long _revenueCents;
    private uint _highestMemoId;
    private bool _disposed;

    public HqServer(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _ledger = new WalEngine(Path.Combine(dataDirectory, "hq_ledger.wal"));
        _memoWal = new MemoWalEngine(Path.Combine(dataDirectory, "hq_memos.wal"));
        _branchMessageWal = new BranchMessageWalEngine(Path.Combine(dataDirectory, "hq_branch_messages.wal"));
        _catalogWal = new ProductCatalogWalEngine(Path.Combine(dataDirectory, "hq_catalog.wal"));
        _catalogWal.Telemetry += Log;
        var catalogRecovery = _catalogWal.RecoverAsync().GetAwaiter().GetResult();
        _inventory = new InventoryEngine(Path.Combine(dataDirectory, "inventory.dat"), catalogRecovery.Products);
        _ledger.Telemetry += Log;
        _memoWal.Telemetry += Log;
        _branchMessageWal.Telemetry += Log;
        _inventory.Telemetry += Log;
        var memoRecovery = _memoWal.RecoverAsync().GetAwaiter().GetResult();
        foreach (var memo in memoRecovery.Memos)
            _memos.TryAdd(memo.MemoId, memo);
        _highestMemoId = memoRecovery.Memos.Count == 0 ? 0 : memoRecovery.Memos.Max(memo => memo.MemoId);
        var branchMessageRecovery = _branchMessageWal.RecoverAsync().GetAwaiter().GetResult();
        foreach (var message in branchMessageRecovery.Messages)
        {
            if (!_branchMessages.TryAdd((message.Message.BranchId, message.Message.MessageId), message.Message))
                throw new InvalidDataException($"HQ message WAL contains duplicate branch message {message.Message.BranchId}:{message.Message.MessageId}.");
        }
    }

    public event Action<string>? Telemetry;
    public event Action<BranchMessage>? BranchMessageReceived;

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

    public async Task RestockReserveAsync(uint skuId, int quantity, CancellationToken cancellationToken = default)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Reserve restock quantity must be positive.");
        await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _inventory.GetProduct(skuId);
            var record = new WalRecord(WalEvent.RestockReserve, 0, 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), skuId, quantity, 0,
                PaymentMode.Cash, TransactionStatus.Confirmed, string.Empty);
            await _ledger.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            _inventory.RestockReserve(skuId, quantity);
            Log($"HQ reserve restocked: SKU {skuId}, +{quantity}; ledger fsync() and mmap msync(MS_SYNC) completed.");
        }
        finally
        {
            _commitGate.Release();
        }
    }

    public async Task<ProductDefinition> AddProductAsync(
        string name,
        string category,
        long priceCents,
        int branchOne,
        int branchTwo,
        int branchThree,
        int reserve,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        if (priceCents <= 0 || branchOne < 0 || branchTwo < 0 || branchThree < 0 || reserve < 0)
            throw new ArgumentOutOfRangeException(nameof(priceCents), "Product price must be positive and initial stock values cannot be negative.");

        ProductDefinition product;
        await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inventory.ReadAll().Count >= InventoryEngine.MaximumProductCount)
                throw new InvalidOperationException($"The product catalog is limited to {InventoryEngine.MaximumProductCount} SKUs.");
            var skuId = _inventory.NextSkuId();
            var productName = StripSkuPrefix(name.Trim(), skuId);
            var productCategory = category.Trim();
            if (string.IsNullOrWhiteSpace(productName) || string.IsNullOrWhiteSpace(productCategory) ||
                Encoding.UTF8.GetByteCount(productName) > 128 ||
                Encoding.UTF8.GetByteCount(productCategory) > 64)
                throw new ArgumentOutOfRangeException(nameof(name), "Product name and category must fit the catalog fields.");
            product = new ProductDefinition(skuId, productName, priceCents,
                branchOne, branchTwo, branchThree, reserve, productCategory);
            await _catalogWal.AppendAsync(product, cancellationToken).ConfigureAwait(false);
            _inventory.AddProduct(product);
            Log($"New SKU {product.SkuId} ({product.Name}) committed to catalog WAL and mmap.");
        }
        finally
        {
            _commitGate.Release();
        }

        await BroadcastCatalogSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return product;
    }

    private static string StripSkuPrefix(string productName, uint skuId)
    {
        var prefix = $"SKU {skuId} ";
        return productName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? productName[prefix.Length..].TrimStart()
            : productName;
    }

    public async Task<BroadcastMemo> BroadcastMemoAsync(
        MemoPriority priority,
        string title,
        string body,
        MemoTargetBranch targetBranch,
        CancellationToken cancellationToken = default)
    {
        await _memoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var memo = new BroadcastMemo(
                checked(_highestMemoId + 1),
                DateTimeOffset.UtcNow,
                priority,
                "HQ Operations",
                title,
                body,
                targetBranch);
            await _memoWal.AppendAsync(memo, cancellationToken).ConfigureAwait(false);
            if (!_memos.TryAdd(memo.MemoId, memo))
                throw new InvalidOperationException($"Memo ID {memo.MemoId} is already present in the HQ memo WAL.");
            _highestMemoId = memo.MemoId;

            var clients = _connections
                .Where(connection => memo.Targets(connection.Value.BranchId))
                .Select(connection => connection.Key)
                .ToArray();
            var results = await Task.WhenAll(clients.Select(client =>
                SendMemoToBranchAsync(client, memo, cancellationToken))).ConfigureAwait(false);
            var delivered = results.Count(result => result);
            Log($"BroadcastMemo #{memo.MemoId} persisted and sent to {delivered}/{clients.Length} connected branch(es).");
            return memo;
        }
        finally
        {
            _memoGate.Release();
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
            _memos.Values.OrderByDescending(memo => memo.MemoId).ToArray(),
            _branchMessages.Values.OrderByDescending(message => message.TimestampUtc)
                .ThenByDescending(message => message.BranchId)
                .ThenByDescending(message => message.MessageId).ToArray(),
            _telemetry.ToArray(),
            _inventory.LastFlushUtc);
    }

    public void Flush()
    {
        _inventory.Flush();
        _ledger.Flush();
        _branchMessageWal.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        _inventory.Dispose();
        _ledger.Dispose();
        _memoWal.Dispose();
        _branchMessageWal.Dispose();
        _catalogWal.Dispose();
        _commitGate.Dispose();
        _memoGate.Dispose();
        _branchMessageGate.Dispose();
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
        var helloReceived = false;
        try
        {
            Log($"Accepted TCP connection from {remote}.");
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ProtocolFrame.ReadAsync(client, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                    break;
                Log($"RX {frame.Type} branch={frame.BranchId} seq={frame.SequenceNumber} payload={frame.Payload.Length}B CRC32=OK.");
                if (frame.BranchId is < 1 or > 3)
                    throw new InvalidDataException($"Unsupported branch ID {frame.BranchId}.");
                if (!helloReceived)
                {
                    if (frame.Type != MessageType.Hello)
                        throw new InvalidDataException("Branch must send HELLO before other frames.");
                    branchId = frame.BranchId;
                    await HandleHelloAsync(client, remote, frame, cancellationToken).ConfigureAwait(false);
                    helloReceived = true;
                    continue;
                }
                if (frame.Type == MessageType.Hello || frame.BranchId != branchId)
                    throw new InvalidDataException("Branch HELLO or branch ID changed during a TCP session.");

                if (_connections.TryGetValue(client, out var prior))
                    _connections[client] = prior with { LastHeartbeat = DateTimeOffset.UtcNow };

                switch (frame.Type)
                {
                    case MessageType.Heartbeat:
                        await SendFrameAsync(client, new ProtocolFrame(MessageType.Heartbeat, branchId, 0, []),
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case MessageType.Sale:
                        await ProcessSaleAsync(client, frame, cancellationToken).ConfigureAwait(false);
                        break;
                    case MessageType.StockSnapshot when frame.Payload.Length == 0:
                        var snapshot = StockSnapshotPayload.Encode(_inventory.ReadAll(), branchId);
                        await SendFrameAsync(client, new ProtocolFrame(MessageType.StockSnapshot, branchId, 0, snapshot),
                            cancellationToken).ConfigureAwait(false);
                        Log($"STOCK_SNAPSHOT sent to branch={branchId}; {snapshot.Length}B, mmap read complete.");
                        break;
                    case MessageType.MemoAck:
                        await HandleMemoAckAsync(client, frame, cancellationToken).ConfigureAwait(false);
                        break;
                    case MessageType.BranchMessage:
                        await ReceiveBranchMessageAsync(client, frame, cancellationToken).ConfigureAwait(false);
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
            _sendGates.TryRemove(client, out _);
            client.Dispose();
            if (branchId != 0)
                Log($"Branch {branchId} disconnected ({remote}).");
        }
    }

    private async Task HandleHelloAsync(
        Socket client,
        string remote,
        ProtocolFrame frame,
        CancellationToken cancellationToken)
    {
        if (frame.Payload.Length != 0)
            throw new InvalidDataException("HELLO frame payload must be empty.");

        await _memoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (frame.SequenceNumber > _highestMemoId)
                throw new InvalidDataException("Branch reports a memo ID newer than the HQ memo WAL.");
            _connections[client] = new BranchConnection(
                frame.BranchId,
                remote,
                DateTimeOffset.UtcNow,
                0,
                frame.SequenceNumber);
            Log($"HELLO branch={frame.BranchId} lastMemo={frame.SequenceNumber}; replaying newer HQ memos.");

            var missedMemos = _memos.Values
                .Where(memo => memo.MemoId > frame.SequenceNumber && memo.Targets(frame.BranchId))
                .OrderBy(memo => memo.MemoId)
                .ToArray();
            foreach (var memo in missedMemos)
            {
                await SendFrameAsync(client, new ProtocolFrame(
                    MessageType.BroadcastMemo,
                    frame.BranchId,
                    memo.MemoId,
                    BroadcastMemoPayload.Encode(memo)), cancellationToken).ConfigureAwait(false);
                Log($"BroadcastMemo #{memo.MemoId} replayed to branch={frame.BranchId} after HELLO.");
            }
            var snapshot = StockSnapshotPayload.Encode(_inventory.ReadAll(), frame.BranchId);
            await SendFrameAsync(client, new ProtocolFrame(
                MessageType.StockSnapshot, frame.BranchId, 0, snapshot), cancellationToken).ConfigureAwait(false);
            Log($"Catalog/stock snapshot sent to branch={frame.BranchId} after HELLO; {snapshot.Length}B.");
        }
        finally
        {
            _memoGate.Release();
        }
    }

    private async Task ReceiveBranchMessageAsync(
        Socket client,
        ProtocolFrame frame,
        CancellationToken cancellationToken)
    {
        var message = BranchMessagePayload.Decode(frame.Payload);
        if (message.BranchId != frame.BranchId || message.MessageId != frame.SequenceNumber)
            throw new InvalidDataException("BranchMessage payload IDs do not match the TCP frame.");

        var key = (message.BranchId, message.MessageId);
        var isNew = false;
        await _branchMessageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_branchMessages.TryGetValue(key, out var existing))
            {
                if (existing != message)
                    throw new InvalidDataException(
                        $"Branch {message.BranchId} reused message ID {message.MessageId} with different content.");
            }
            else
            {
                await _branchMessageWal.AppendMessageAsync(message, cancellationToken).ConfigureAwait(false);
                if (!_branchMessages.TryAdd(key, message))
                    throw new InvalidOperationException($"Branch message {message.BranchId}:{message.MessageId} was concurrently recorded.");
                isNew = true;
            }
        }
        finally
        {
            _branchMessageGate.Release();
        }

        if (isNew)
        {
            BranchMessageReceived?.Invoke(message);
            Log($"BranchMessage #{message.MessageId} from branch={message.BranchId} ({message.CategoryText}) persisted to HQ WAL.");
        }
        else
        {
            Log($"Duplicate BranchMessage #{message.MessageId} from branch={message.BranchId}; HQ WAL already contains it.");
        }

        await SendFrameAsync(client, new ProtocolFrame(
            MessageType.BranchMessageAck, message.BranchId, message.MessageId, []), cancellationToken)
            .ConfigureAwait(false);
        Log($"BRANCH_MESSAGE_ACK sent to branch={message.BranchId} id={message.MessageId}.");
    }

    private async Task HandleMemoAckAsync(Socket client, ProtocolFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Payload.Length != 0 || frame.SequenceNumber == 0)
            throw new InvalidDataException("MEMO_ACK requires a memo sequence and an empty payload.");

        await _memoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_memos.TryGetValue(frame.SequenceNumber, out var memo))
                throw new InvalidDataException($"Branch acknowledged unknown memo {frame.SequenceNumber}.");
            if (!memo.Targets(frame.BranchId))
                throw new InvalidDataException($"Branch {frame.BranchId} acknowledged memo {frame.SequenceNumber} targeted elsewhere.");
            if (_connections.TryGetValue(client, out var connection))
            {
                _connections[client] = connection with
                {
                    LastDeliveredMemoId = Math.Max(connection.LastDeliveredMemoId, frame.SequenceNumber)
                };
            }
        }
        finally
        {
            _memoGate.Release();
        }
        Log($"MEMO_ACK branch={frame.BranchId} memo={frame.SequenceNumber} persisted by branch.");
    }

    private async Task<bool> SendMemoToBranchAsync(
        Socket client,
        BroadcastMemo memo,
        CancellationToken cancellationToken)
    {
        if (!_connections.TryGetValue(client, out var connection))
            return false;
        try
        {
            await SendFrameAsync(client, new ProtocolFrame(
                MessageType.BroadcastMemo,
                connection.BranchId,
                memo.MemoId,
                BroadcastMemoPayload.Encode(memo)), cancellationToken).ConfigureAwait(false);
            Log($"BroadcastMemo #{memo.MemoId} sent to branch={connection.BranchId}.");
            return true;
        }
        catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException)
        {
            Log($"BroadcastMemo #{memo.MemoId} deferred for branch={connection.BranchId}: {exception.Message}");
            return false;
        }
    }

    private async Task BroadcastCatalogSnapshotAsync(CancellationToken cancellationToken)
    {
        var connections = _connections.ToArray();
        await Task.WhenAll(connections.Select(async pair =>
        {
            var branchId = pair.Value.BranchId;
            try
            {
                var payload = StockSnapshotPayload.Encode(_inventory.ReadAll(), branchId);
                await SendFrameAsync(pair.Key, new ProtocolFrame(
                    MessageType.StockSnapshot, branchId, 0, payload), cancellationToken).ConfigureAwait(false);
                Log($"Catalog/stock snapshot broadcast to branch={branchId}; {payload.Length}B.");
            }
            catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException)
            {
                Log($"Catalog/stock snapshot deferred for branch={branchId}: {exception.Message}");
            }
        })).ConfigureAwait(false);
    }

    private async Task SendFrameAsync(Socket client, ProtocolFrame frame, CancellationToken cancellationToken)
    {
        var sendGate = _sendGates.GetOrAdd(client, static _ => new SemaphoreSlim(1, 1));
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await frame.WriteAsync(client, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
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
        var product = _inventory.GetProduct(sale.SkuId);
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
            await SendFrameAsync(client, new ProtocolFrame(MessageType.StockNack, frame.BranchId, frame.SequenceNumber, []),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (duplicate)
        {
            Log($"IDEMPOTENCY HIT: branch={frame.BranchId} seq={frame.SequenceNumber}; no second stock deduction.");
            EnqueueTransaction(new HqTransaction(frame.BranchId, frame.SequenceNumber, product.Name, sale.Quantity,
                checked(sale.UnitPriceCents * sale.Quantity), true, DateTimeOffset.UtcNow));
        }
        var ack = new ProtocolFrame(MessageType.Ack, frame.BranchId, frame.SequenceNumber, []);
        await SendFrameAsync(client, ack, cancellationToken).ConfigureAwait(false);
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
            else if (record.Event == WalEvent.RestockReserve)
                _inventory.RestockReserve(record.SkuId, record.Quantity);
            else if (record.Event == WalEvent.Sale)
            {
                if (!_committed.Add((record.BranchId, record.SequenceNumber)))
                    continue;
                if (!_inventory.TryAdjustBranchStock(record.SkuId, record.BranchId, -record.Quantity))
                    throw new InvalidDataException($"HQ ledger contains an oversold allocation for branch {record.BranchId}, sequence {record.SequenceNumber}.");
                var total = checked(record.UnitPriceCents * record.Quantity);
                Interlocked.Add(ref _revenueCents, total);
                EnqueueTransaction(new HqTransaction(record.BranchId, record.SequenceNumber,
                    _inventory.GetProduct(record.SkuId).Name, record.Quantity, total, false,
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
