using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.Services;

public sealed record BranchSnapshot(string State, bool ConnectionEnabled, uint BranchId, uint HighestSequence, uint HighestAckedSequence, int WalRecords, int PendingReplay, int PendingBranchMessages, long RevenueCents, IReadOnlyList<BranchSaleRecord> Sales, IReadOnlyList<BranchMessageStatus> BranchMessages, IReadOnlyList<StockLevel> Inventory, IReadOnlyList<string> Telemetry);

public sealed class BranchAgent : IAsyncDisposable
{
    private const string MpesaAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ0123456789";
    private static readonly TimeSpan SaleAckRetryTimeout = TimeSpan.FromSeconds(5);
    private readonly uint _branchId;
    private readonly string _host;
    private readonly int _port;
    private readonly WalEngine _wal;
    private readonly MemoWalEngine _memoWal;
    private readonly BranchMessageWalEngine _branchMessageWal;
    private readonly ProductCatalogWalEngine _catalogWal;
    private readonly InventoryEngine _inventory;
    private readonly SemaphoreSlim _localGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _replaySignal = new(0, 1);
    private readonly object _replaySignalGate = new();
    private readonly ConcurrentQueue<string> _telemetry = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stateGate = new();
    private readonly Dictionary<uint, BranchSaleRecord> _sales = [];
    private readonly Dictionary<uint, BroadcastMemo> _memos = [];
    private readonly Dictionary<uint, BranchMessageStatus> _branchMessages = [];
    private readonly HashSet<uint> _acked = [];
    private readonly string _ipcPath;
    private Socket? _socket;
    private TaskCompletionSource<bool>? _syncBarrier;
    private Task? _connectionTask;
    private BranchIpcServer? _ipc;
    private string _state = "INITIALIZING";
    private bool _connectionEnabled = true;
    private uint _highestSequence;
    private uint _highestAcked;
    private uint _highestMemoId;
    private uint _highestBranchMessageId;
    private int _walRecordCount;
    private bool _disposed;

    public BranchAgent(uint branchId, string host, int port, string dataDirectory, string ipcPath = "/tmp/kasasync_branch.sock")
    {
        if (branchId is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.");
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        _branchId = branchId;
        _host = host;
        _port = port;
        _ipcPath = ipcPath;
        Directory.CreateDirectory(dataDirectory);
        _wal = new WalEngine(Path.Combine(dataDirectory, $"branch-{branchId}.wal"));
        _memoWal = new MemoWalEngine(Path.Combine(dataDirectory, $"branch-{branchId}-memos.wal"));
        _branchMessageWal = new BranchMessageWalEngine(Path.Combine(dataDirectory, $"branch-{branchId}-messages.wal"));
        _catalogWal = new ProductCatalogWalEngine(Path.Combine(dataDirectory, $"branch-{branchId}-catalog.wal"));
        _catalogWal.Telemetry += Log;
        var catalogRecovery = _catalogWal.RecoverAsync().GetAwaiter().GetResult();
        _inventory = new InventoryEngine(
            Path.Combine(dataDirectory, $"branch-{branchId}-inventory.dat"), catalogRecovery.Products);
        _wal.Telemetry += Log;
        _memoWal.Telemetry += Log;
        _branchMessageWal.Telemetry += Log;
        _inventory.Telemetry += Log;
    }

    public event Action<BranchSaleRecord>? SaleChanged;
    public event Action<BroadcastMemo>? MemoReceived;
    public event Action<BranchMessageStatus>? BranchMessageChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var memoRecovery = await _memoWal.RecoverAsync(cancellationToken).ConfigureAwait(false);
        lock (_stateGate)
        {
            foreach (var memo in memoRecovery.Memos)
                _memos.Add(memo.MemoId, memo);
            _highestMemoId = memoRecovery.Memos.Count == 0 ? 0 : memoRecovery.Memos.Max(memo => memo.MemoId);
        }
        var messageRecovery = await _branchMessageWal.RecoverAsync(cancellationToken).ConfigureAwait(false);
        lock (_stateGate)
        {
            foreach (var message in messageRecovery.Messages)
            {
                if (message.Message.BranchId != _branchId)
                    throw new InvalidDataException($"Branch message WAL contains a message for branch {message.Message.BranchId}.");
                _branchMessages.Add(message.Message.MessageId, message);
                _highestBranchMessageId = Math.Max(_highestBranchMessageId, message.Message.MessageId);
            }
        }
        var recovery = await _wal.RecoverAsync(cancellationToken).ConfigureAwait(false);
        RebuildFromWal(recovery);
        _ipc = new BranchIpcServer(_ipcPath, _branchId, GetSnapshot, ConfirmPendingAsync, Log);
        await _ipc.StartAsync(cancellationToken).ConfigureAwait(false);
        SetState("CONNECTING");
        _connectionTask = ConnectionLoopAsync(_stop.Token);
        Log($"Branch {_branchId} initialized; recovered {_walRecordCount} WAL events and {_sales.Count} transactions.");
    }

    public async Task<BranchSaleRecord> CreateSaleAsync(uint skuId, int quantity, PaymentMode paymentMode, bool simulateConfirmed, CancellationToken cancellationToken = default)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        var product = _inventory.GetProduct(skuId);
        await AcquireLocalGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (paymentMode == PaymentMode.Cash && !simulateConfirmed)
                throw new ArgumentException("Cash payments are immediately confirmed.", nameof(simulateConfirmed));
            var status = paymentMode == PaymentMode.Cash || simulateConfirmed
                ? TransactionStatus.Confirmed
                : TransactionStatus.PendingPayment;
            if (_inventory.GetBranchStock(skuId, _branchId) < quantity)
                throw new InvalidOperationException("Insufficient stock in this branch's allocation.");

            uint sequence;
            lock (_stateGate)
                sequence = checked(_highestSequence + 1);
            var timestamp = DateTimeOffset.UtcNow;
            var reference = paymentMode == PaymentMode.MpesaSimulated ? CreateMpesaReference() : string.Empty;
            var sale = new BranchSaleRecord(
                sequence,
                timestamp,
                skuId,
                product.Name,
                quantity,
                checked(product.PriceCents * quantity),
                paymentMode,
                status,
                reference,
                BranchSaleSyncStatus.PendingSync);
            var record = new WalRecord(
                status == TransactionStatus.PendingPayment ? WalEvent.ReservedSale : WalEvent.Sale,
                _branchId, sequence, timestamp.ToUnixTimeMilliseconds(),
                skuId, quantity, product.PriceCents, paymentMode, status, reference);
            var walAppended = false;
            try
            {
                await _wal.AppendAsync(record, cancellationToken).ConfigureAwait(false);
                walAppended = true;
                if (!_inventory.TryAdjustBranchStock(skuId, _branchId, -quantity))
                    throw new InvalidOperationException("Branch stock changed while committing the sale.");
            }
            finally
            {
                if (walAppended)
                {
                    lock (_stateGate)
                    {
                        _highestSequence = sequence;
                        _walRecordCount++;
                        _sales.Add(sequence, sale);
                    }
                    SignalReplay();
                    Log($"Local sale seq={sequence} recorded with status {status}.");
                    SaleChanged?.Invoke(sale);
                }
            }
            return sale;
        }
        finally
        {
            _localGate.Release();
        }
    }

    public async Task<BranchSaleRecord> ConfirmPendingAsync(uint sequenceNumber, CancellationToken cancellationToken = default)
    {
        await AcquireLocalGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BranchSaleRecord existing;
            lock (_stateGate)
            {
                if (!_sales.TryGetValue(sequenceNumber, out existing!) || existing.Status != TransactionStatus.PendingPayment)
                    throw new InvalidOperationException($"Transaction {sequenceNumber} is not awaiting payment confirmation.");
            }
            var recovery = await _wal.RecoverAsync(cancellationToken).ConfigureAwait(false);
            var original = recovery.Records.Last(record =>
                (record.Event is WalEvent.Sale or WalEvent.ReservedSale) &&
                record.SequenceNumber == sequenceNumber);
            var needsStockDeduction = original.Event == WalEvent.Sale;
            if (needsStockDeduction && _inventory.GetBranchStock(original.SkuId, _branchId) < original.Quantity)
                throw new InvalidOperationException("Insufficient branch stock to confirm this sale.");
            var confirmed = existing with { Status = TransactionStatus.Confirmed };
            var walAppended = false;
            try
            {
                await _wal.AppendAsync(original with
                {
                    Event = WalEvent.Confirm,
                    TimestampUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Status = TransactionStatus.Confirmed
                }, cancellationToken).ConfigureAwait(false);
                walAppended = true;
                if (needsStockDeduction && !_inventory.TryAdjustBranchStock(original.SkuId, _branchId, -original.Quantity))
                    throw new InvalidOperationException("Branch stock changed while confirming the sale.");
            }
            finally
            {
                if (walAppended)
                {
                    lock (_stateGate)
                    {
                        _walRecordCount++;
                        _sales[sequenceNumber] = confirmed;
                    }
                    SignalReplay();
                    SaleChanged?.Invoke(confirmed);
                }
            }

            Log($"M-Pesa {existing.PaymentReference} confirmed; local allocation queued for replay.");
            return confirmed;
        }
        finally
        {
            _localGate.Release();
        }
    }

    public IReadOnlyList<BranchSaleRecord> GetSalesHistory()
    {
        lock (_stateGate)
            return _sales.Values.OrderByDescending(sale => sale.SequenceNumber).ToArray();
    }

    public IReadOnlyList<BroadcastMemo> GetMemoHistory()
    {
        lock (_stateGate)
            return _memos.Values.OrderByDescending(memo => memo.MemoId).ToArray();
    }

    public IReadOnlyList<BranchMessageStatus> GetBranchMessages()
    {
        lock (_stateGate)
            return _branchMessages.Values.OrderByDescending(message => message.Message.MessageId).ToArray();
    }

    public async Task<BranchMessageStatus> SendBranchMessageAsync(
        BranchMessageCategory category,
        string body,
        CancellationToken cancellationToken = default)
    {
        var cleanBody = body?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanBody) || !Enum.IsDefined(category))
            throw new ArgumentException("Choose a message category and enter a message.", nameof(body));
        ObjectDisposedException.ThrowIf(_disposed, this);
        await AcquireLocalGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            uint messageId;
            lock (_stateGate)
                messageId = checked(_highestBranchMessageId + 1);
            var message = new BranchMessage(messageId, _branchId, DateTimeOffset.UtcNow, category, cleanBody);
            var status = new BranchMessageStatus(message, false);
            await _branchMessageWal.AppendMessageAsync(message, cancellationToken).ConfigureAwait(false);
            lock (_stateGate)
            {
                _highestBranchMessageId = messageId;
                _branchMessages.Add(messageId, status);
            }
            BranchMessageChanged?.Invoke(status);
            SignalReplay();
            Log($"Branch message #{messageId} committed locally and queued for HQ delivery.");
            return status;
        }
        finally
        {
            _localGate.Release();
        }
    }

    public uint GetLastDeliveredMemoId()
    {
        lock (_stateGate)
            return _highestMemoId;
    }

    public void SetConnectionEnabled(bool enabled)
    {
        Socket? socket = null;
        TaskCompletionSource<bool>? barrier = null;
        lock (_stateGate)
        {
            _connectionEnabled = enabled;
            if (!enabled)
            {
                socket = _socket;
                _socket = null;
                barrier = _syncBarrier;
                _syncBarrier = null;
            }
        }
        if (!enabled)
        {
            socket?.Dispose();
            barrier?.TrySetResult(true);
            SetState("OFFLINE");
            Log("Connection disabled by operator.");
        }
        else
        {
            SetState("CONNECTING");
            Log($"Reconnecting to HQ at {_host}:{_port}.");
        }
    }

    public BranchSnapshot GetSnapshot()
    {
        BranchSaleRecord[] sales;
        int pendingReplay;
        uint highestSequence;
        uint highestAcked;
        int walRecordCount;
        BranchMessageStatus[] branchMessages;
        int pendingBranchMessages;
        bool connectionEnabled;
        string state;
        lock (_stateGate)
        {
            sales = _sales.Values.OrderByDescending(sale => sale.SequenceNumber).ToArray();
            pendingReplay = sales.Count(sale => !_acked.Contains(sale.SequenceNumber));
            highestSequence = _highestSequence;
            highestAcked = _highestAcked;
            walRecordCount = _walRecordCount;
            branchMessages = _branchMessages.Values.OrderByDescending(message => message.Message.MessageId).ToArray();
            pendingBranchMessages = branchMessages.Count(message => !message.Delivered);
            connectionEnabled = _connectionEnabled;
            state = _state;
        }
        var revenue = sales.Sum(sale => sale.TotalCents);
        return new BranchSnapshot(
            state,
            connectionEnabled,
            _branchId,
            highestSequence,
            highestAcked,
            walRecordCount,
            pendingReplay,
            pendingBranchMessages,
            revenue,
            sales,
            branchMessages,
            _inventory.ReadAll(),
            _telemetry.ToArray());
    }

    public void Flush()
    {
        _inventory.Flush();
        _wal.Flush();
        _branchMessageWal.Flush();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_replaySignalGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _stop.Cancel();
        DetachSocket();
        if (_connectionTask is not null)
        {
            try
            {
                await _connectionTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        if (_ipc is not null)
            await _ipc.DisposeAsync().ConfigureAwait(false);
        Flush();
        _inventory.Dispose();
        _wal.Dispose();
        _memoWal.Dispose();
        _branchMessageWal.Dispose();
        _catalogWal.Dispose();
        _sendGate.Dispose();
        lock (_replaySignalGate)
            _replaySignal.Dispose();
        _localGate.Dispose();
        _stop.Dispose();
        Log("Shutdown complete; WAL and mmap flushed, active sockets closed.");
    }

    private void RebuildFromWal(WalRecovery recovery)
    {
        _inventory.ResetToSeed();
        _sales.Clear();
        _acked.Clear();
        _highestSequence = 0;
        _highestAcked = 0;
        _walRecordCount = recovery.Records.Count;
        var recordBySequence = new Dictionary<uint, WalRecord>();
        foreach (var record in recovery.Records)
        {
            if (record.BranchId != _branchId)
                continue;
            switch (record.Event)
            {
                case WalEvent.Sale:
                case WalEvent.ReservedSale:
                    _highestSequence = Math.Max(_highestSequence, record.SequenceNumber);
                    recordBySequence[record.SequenceNumber] = record;
                    _sales[record.SequenceNumber] = ToSale(record);
                    if ((record.Event == WalEvent.ReservedSale || record.Status == TransactionStatus.Confirmed) &&
                        !_inventory.TryAdjustBranchStock(record.SkuId, _branchId, -record.Quantity))
                        throw new InvalidDataException($"Branch WAL contains an oversold allocation at sequence {record.SequenceNumber}.");
                    break;
                case WalEvent.Confirm:
                    if (!recordBySequence.TryGetValue(record.SequenceNumber, out var original))
                        throw new InvalidDataException($"WAL confirmation has no sale record for sequence {record.SequenceNumber}.");
                    if (original.Event == WalEvent.Sale && original.Status == TransactionStatus.PendingPayment &&
                        !_inventory.TryAdjustBranchStock(original.SkuId, _branchId, -original.Quantity))
                        throw new InvalidDataException($"Branch WAL contains an oversold allocation at sequence {record.SequenceNumber}.");
                    recordBySequence[record.SequenceNumber] = original with { Status = TransactionStatus.Confirmed };
                    _sales[record.SequenceNumber] = _sales[record.SequenceNumber] with { Status = TransactionStatus.Confirmed };
                    break;
                case WalEvent.Replenish:
                    _inventory.Replenish(record.SkuId, _branchId, record.Quantity);
                    break;
                case WalEvent.StockSnapshot:
                    _inventory.SetBranchStock(record.SkuId, _branchId, record.Quantity);
                    break;
                case WalEvent.Acknowledge:
                    _acked.Add(record.SequenceNumber);
                    _highestAcked = Math.Max(_highestAcked, record.SequenceNumber);
                    if (_sales.TryGetValue(record.SequenceNumber, out var acknowledgedSale))
                        _sales[record.SequenceNumber] = acknowledgedSale with { SyncStatus = BranchSaleSyncStatus.Synced };
                    break;
            }
        }
    }

    private async Task ConnectionLoopAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!IsConnectionEnabled())
            {
                SetState("OFFLINE");
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
                continue;
            }
            SetState("CONNECTING");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(await ResolveHostAsync(_host, cancellationToken).ConfigureAwait(false), _port), cancellationToken)
                    .ConfigureAwait(false);
                if (!AttachSocket(socket))
                {
                    socket.Dispose();
                    continue;
                }
                Log($"TCP connected to {_host}:{_port}; epoll-backed async socket loop active.");
                delay = TimeSpan.FromSeconds(1);
                var lastDeliveredMemoId = GetLastDeliveredMemoId();
                await SendFrameAsync(socket, new ProtocolFrame(MessageType.Hello, _branchId, lastDeliveredMemoId, []),
                    cancellationToken).ConfigureAwait(false);
                Log($"HELLO sent; last durable HQ memo ID is {lastDeliveredMemoId}.");
                await RunConnectedAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                break;
            }
            catch (Exception exception) when (exception is SocketException or IOException or InvalidDataException)
            {
                socket.Dispose();
                DetachSocket(socket);
                Log($"HQ connection unavailable: {exception.Message}");
                SetState("OFFLINE");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
        SetState("OFFLINE");
    }

    private async Task RunConnectedAsync(Socket socket, CancellationToken cancellationToken)
    {
        using var connected = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sentSales = new Dictionary<uint, DateTimeOffset>();
        var sentBranchMessages = new Dictionary<uint, DateTimeOffset>();
        var receiver = ReceiveLoopAsync(socket, sentSales, connected.Token);
        var heartbeat = HeartbeatLoopAsync(socket, connected.Token);
        var replay = ReplayLoopAsync(socket, sentSales, sentBranchMessages, connected.Token);
        var completed = await Task.WhenAny(receiver, heartbeat, replay).ConfigureAwait(false);
        connected.Cancel();
        socket.Dispose();
        try
        {
            await Task.WhenAll(receiver, heartbeat, replay).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connected.IsCancellationRequested)
        {
        }
        finally
        {
            DetachSocket(socket);
        }
        if (!cancellationToken.IsCancellationRequested)
        {
            if (completed.IsFaulted)
                await completed.ConfigureAwait(false);
            throw new IOException("HQ connection closed.");
        }
    }

    private async Task ReceiveLoopAsync(
        Socket socket,
        Dictionary<uint, DateTimeOffset> sentSales,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await ProtocolFrame.ReadAsync(socket, cancellationToken).ConfigureAwait(false);
            if (frame is null)
                return;
            if (frame.BranchId != _branchId)
                throw new InvalidDataException("HQ response branch ID does not match this branch.");
            if (frame.Type == MessageType.Ack)
            {
                await _wal.AppendAsync(new WalRecord(WalEvent.Acknowledge, _branchId, frame.SequenceNumber,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0, 0, 0, PaymentMode.Cash,
                    TransactionStatus.Confirmed, string.Empty), cancellationToken).ConfigureAwait(false);
                BranchSaleRecord? acknowledgedSale = null;
                lock (_stateGate)
                {
                    _walRecordCount++;
                    _acked.Add(frame.SequenceNumber);
                    _highestAcked = Math.Max(_highestAcked, frame.SequenceNumber);
                    sentSales.Remove(frame.SequenceNumber);
                    if (_sales.TryGetValue(frame.SequenceNumber, out var sale))
                    {
                        sale = sale with { SyncStatus = BranchSaleSyncStatus.Synced };
                        _sales[frame.SequenceNumber] = sale;
                        acknowledgedSale = sale;
                    }
                }
                SignalReplay();
                if (acknowledgedSale is not null)
                    SaleChanged?.Invoke(acknowledgedSale);
                Log($"ACK seq={frame.SequenceNumber} persisted to local WAL.");
            }
            else if (frame.Type == MessageType.StockNack)
            {
                Log($"HQ rejected sequence {frame.SequenceNumber}: allocation mismatch; operator action required.");
            }
            else if (frame.Type == MessageType.StockSnapshot)
            {
                await ApplyStockSnapshotAsync(socket, frame.Payload, cancellationToken).ConfigureAwait(false);
            }
            else if (frame.Type == MessageType.BroadcastMemo)
            {
                await ReceiveMemoAsync(socket, frame, cancellationToken).ConfigureAwait(false);
            }
            else if (frame.Type == MessageType.BranchMessageAck)
            {
                if (frame.Payload.Length != 0 || frame.SequenceNumber == 0)
                    throw new InvalidDataException("BRANCH_MESSAGE_ACK requires a message sequence and empty payload.");
                lock (_stateGate)
                {
                    if (!_branchMessages.ContainsKey(frame.SequenceNumber))
                        throw new InvalidDataException($"HQ acknowledged unknown branch message {frame.SequenceNumber}.");
                }
                await _branchMessageWal.AppendAcknowledgementAsync(_branchId, frame.SequenceNumber, cancellationToken)
                    .ConfigureAwait(false);
                BranchMessageStatus? delivered = null;
                lock (_stateGate)
                {
                    if (!_branchMessages.TryGetValue(frame.SequenceNumber, out var current))
                        throw new InvalidDataException($"HQ acknowledged unknown branch message {frame.SequenceNumber}.");
                    if (!current.Delivered)
                    {
                        delivered = current with { Delivered = true };
                        _branchMessages[frame.SequenceNumber] = delivered;
                    }
                }
                if (delivered is not null)
                    BranchMessageChanged?.Invoke(delivered);
                SignalReplay();
                Log($"BRANCH_MESSAGE_ACK #{frame.SequenceNumber} persisted to local WAL.");
            }
            else if (frame.Type != MessageType.Heartbeat)
            {
                throw new InvalidDataException($"Unexpected HQ message {frame.Type}.");
            }
        }
    }

    private async Task ReceiveMemoAsync(Socket socket, ProtocolFrame frame, CancellationToken cancellationToken)
    {
        var memo = BroadcastMemoPayload.Decode(frame.Payload);
        if (memo.MemoId != frame.SequenceNumber)
            throw new InvalidDataException("Broadcast memo ID does not match its frame sequence.");

        bool alreadyReceived;
        lock (_stateGate)
        {
            alreadyReceived = _memos.TryGetValue(memo.MemoId, out var existing);
            if (alreadyReceived && existing != memo)
                throw new InvalidDataException($"HQ reused memo ID {memo.MemoId} with different content.");
        }

        if (!alreadyReceived)
        {
            await _memoWal.AppendAsync(memo, cancellationToken).ConfigureAwait(false);
            lock (_stateGate)
            {
                if (!_memos.TryAdd(memo.MemoId, memo))
                    throw new InvalidOperationException($"Memo {memo.MemoId} was concurrently recorded.");
                _highestMemoId = Math.Max(_highestMemoId, memo.MemoId);
            }
            MemoReceived?.Invoke(memo);
            Log($"HQ BroadcastMemo #{memo.MemoId} ({memo.PriorityText}) received and fsync persisted.");
        }
        else
        {
            Log($"Duplicate HQ BroadcastMemo #{memo.MemoId} received; local WAL already contains it.");
        }

        await SendFrameAsync(socket, new ProtocolFrame(MessageType.MemoAck, _branchId, memo.MemoId, []),
            cancellationToken).ConfigureAwait(false);
        Log($"MEMO_ACK sent for memo #{memo.MemoId}.");
    }

    private async Task HeartbeatLoopAsync(Socket socket, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await SendFrameAsync(socket, new ProtocolFrame(MessageType.Heartbeat, _branchId, 0, []), cancellationToken)
                .ConfigureAwait(false);
            Log("Heartbeat ping sent.");
        }
    }

    private async Task ReplayLoopAsync(
        Socket socket,
        Dictionary<uint, DateTimeOffset> sentSales,
        Dictionary<uint, DateTimeOffset> sentBranchMessages,
        CancellationToken cancellationToken)
    {
        var snapshotRequested = false;
        var nextSnapshotAt = DateTimeOffset.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            await _replaySignal.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (snapshotRequested && !IsSyncInProgress())
            {
                snapshotRequested = false;
                nextSnapshotAt = DateTimeOffset.UtcNow.AddSeconds(5);
            }
            var pending = GetUnackedSales();
            var pendingMessages = GetPendingBranchMessages();
            SetState(pending.Length == 0 && pendingMessages.Length == 0 && !IsSyncInProgress()
                ? "ONLINE"
                : "SYNCING");
            foreach (var sale in pending)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                if (!TryMarkSaleSent(sale.SequenceNumber, sentSales, out var isRetry))
                    continue;
                var record = ReadSaleRecord(sale.SequenceNumber);
                await SendFrameAsync(socket, new ProtocolFrame(MessageType.Sale, _branchId,
                    sale.SequenceNumber, new SalePayload(record.SkuId, record.Quantity, record.UnitPriceCents,
                        record.PaymentMode, record.PaymentReference).Encode()), cancellationToken).ConfigureAwait(false);
                Log(isRetry
                    ? $"SALE_TX retry seq={sale.SequenceNumber} after ACK timeout; durable replay record preserved."
                    : $"SALE_TX sent seq={sale.SequenceNumber}; durable replay record preserved.");
            }
            foreach (var branchMessage in pendingMessages)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                if (!TryMarkBranchMessageSent(branchMessage.Message.MessageId, sentBranchMessages, out var isRetry))
                    continue;
                var message = branchMessage.Message;
                await SendFrameAsync(socket, new ProtocolFrame(
                    MessageType.BranchMessage,
                    _branchId,
                    message.MessageId,
                    BranchMessagePayload.Encode(message)), cancellationToken).ConfigureAwait(false);
                Log(isRetry
                    ? $"BRANCH_MESSAGE_TX retry id={message.MessageId} after ACK timeout; durable WAL record preserved."
                    : $"BRANCH_MESSAGE_TX sent id={message.MessageId}; durable WAL record preserved.");
            }
            if (pending.Length == 0 && GetPendingLocalSalesCount() == 0 && !snapshotRequested &&
                (IsSyncInProgress() || DateTimeOffset.UtcNow >= nextSnapshotAt))
            {
                await _localGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var requestSnapshot = false;
                try
                {
                    if (GetUnackedSales().Length == 0 && GetPendingLocalSalesCount() == 0)
                    {
                        requestSnapshot = BeginSyncBarrier(socket);
                    }
                }
                finally
                {
                    _localGate.Release();
                }
                if (requestSnapshot)
                {
                    await SendFrameAsync(socket, new ProtocolFrame(MessageType.StockSnapshot, _branchId, 0, []), cancellationToken)
                        .ConfigureAwait(false);
                    snapshotRequested = true;
                    Log("STOCK_SNAPSHOT requested after replay queue drained.");
                }
            }
        }
    }

    private async Task ApplyStockSnapshotAsync(Socket socket, byte[] payload, CancellationToken cancellationToken)
    {
        if (!IsCurrentSocket(socket))
            return;
        var snapshot = StockSnapshotPayload.Decode(payload);
        await _localGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCurrentSocket(socket))
                return;
            var pendingLocalSales = GetPendingLocalSalesCount();
            if (pendingLocalSales > 0)
            {
                Log($"Ignored stale STOCK_SNAPSHOT while {pendingLocalSales} local WAL sale(s) remain unacknowledged.");
                CompleteSyncBarrier(socket);
                return;
            }
            foreach (var entry in snapshot)
            {
                if (!_inventory.ContainsProduct(entry.Product.SkuId))
                {
                    await _catalogWal.AppendAsync(entry.Product, cancellationToken).ConfigureAwait(false);
                    _inventory.AddProduct(entry.Product);
                    Log($"New SKU {entry.Product.SkuId} ({entry.Product.Name}) persisted to branch catalog WAL and mmap.");
                }
                else if (_inventory.GetProduct(entry.Product.SkuId) != entry.Product)
                {
                    throw new InvalidDataException($"HQ catalog metadata changed unexpectedly for SKU {entry.Product.SkuId}.");
                }

                var stock = entry.GetBranchStock(_branchId);
                var current = _inventory.GetBranchStock(entry.Product.SkuId, _branchId);
                if (stock == current)
                    continue;
                await _wal.AppendAsync(new WalRecord(WalEvent.StockSnapshot, _branchId, 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entry.Product.SkuId, stock, 0,
                    PaymentMode.Cash, TransactionStatus.Confirmed, string.Empty), cancellationToken).ConfigureAwait(false);
                _inventory.SetBranchStock(entry.Product.SkuId, _branchId, stock);
                lock (_stateGate)
                    _walRecordCount++;
                Log($"HQ catalog/stock snapshot applied: SKU {entry.Product.SkuId}, branch stock {current} -> {stock}; msync(MS_SYNC) completed.");
            }
        }
        finally
        {
            _localGate.Release();
        }
        CompleteSyncBarrier(socket);
    }

    private async Task SendFrameAsync(Socket socket, ProtocolFrame frame, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await frame.WriteAsync(socket, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private BranchSaleRecord[] GetUnackedSales()
    {
        lock (_stateGate)
            return _sales.Values.Where(sale => sale.Status == TransactionStatus.Confirmed && !_acked.Contains(sale.SequenceNumber))
                .OrderBy(sale => sale.SequenceNumber).ToArray();
    }

    private BranchMessageStatus[] GetPendingBranchMessages()
    {
        lock (_stateGate)
            return _branchMessages.Values.Where(message => !message.Delivered)
                .OrderBy(message => message.Message.MessageId).ToArray();
    }

    private bool TryMarkSaleSent(
        uint sequenceNumber,
        Dictionary<uint, DateTimeOffset> sentSales,
        out bool isRetry)
    {
        lock (_stateGate)
        {
            isRetry = false;
            if (_acked.Contains(sequenceNumber))
                return false;
            var now = DateTimeOffset.UtcNow;
            if (sentSales.TryGetValue(sequenceNumber, out var lastSentAt))
            {
                if (now - lastSentAt < SaleAckRetryTimeout)
                    return false;
                isRetry = true;
            }
            sentSales[sequenceNumber] = now;
            return true;
        }
    }

    private bool TryMarkBranchMessageSent(
        uint messageId,
        Dictionary<uint, DateTimeOffset> sentMessages,
        out bool isRetry)
    {
        lock (_stateGate)
        {
            isRetry = false;
            if (!_branchMessages.TryGetValue(messageId, out var message) || message.Delivered)
                return false;
            var now = DateTimeOffset.UtcNow;
            if (sentMessages.TryGetValue(messageId, out var lastSentAt))
            {
                if (now - lastSentAt < SaleAckRetryTimeout)
                    return false;
                isRetry = true;
            }
            sentMessages[messageId] = now;
            return true;
        }
    }

    private int GetPendingLocalSalesCount()
    {
        lock (_stateGate)
            return _sales.Values.Count(sale => !_acked.Contains(sale.SequenceNumber));
    }

    private Task AcquireLocalGateAsync(CancellationToken cancellationToken) =>
        _localGate.WaitAsync(cancellationToken);

    private bool AttachSocket(Socket socket)
    {
        TaskCompletionSource<bool>? previousBarrier;
        lock (_stateGate)
        {
            if (!_connectionEnabled)
                return false;
            previousBarrier = _syncBarrier;
            _socket = socket;
            _syncBarrier = null;
        }
        previousBarrier?.TrySetResult(true);
        SignalReplay();
        return true;
    }

    private void DetachSocket(Socket? expectedSocket = null)
    {
        Socket? socket;
        TaskCompletionSource<bool>? barrier;
        lock (_stateGate)
        {
            if (expectedSocket is not null && !ReferenceEquals(_socket, expectedSocket))
                return;
            socket = _socket;
            _socket = null;
            barrier = _syncBarrier;
            _syncBarrier = null;
        }
        socket?.Dispose();
        barrier?.TrySetResult(true);
    }

    private bool IsSyncInProgress()
    {
        lock (_stateGate)
            return _syncBarrier is not null;
    }

    private bool IsConnectionEnabled()
    {
        lock (_stateGate)
            return _connectionEnabled;
    }

    private bool BeginSyncBarrier(Socket socket)
    {
        lock (_stateGate)
        {
            if (!_connectionEnabled || !ReferenceEquals(_socket, socket))
                return false;
            _syncBarrier ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    private bool IsCurrentSocket(Socket socket)
    {
        lock (_stateGate)
            return ReferenceEquals(_socket, socket);
    }

    private void CompleteSyncBarrier(Socket socket)
    {
        TaskCompletionSource<bool>? barrier;
        lock (_stateGate)
        {
            if (!ReferenceEquals(_socket, socket))
                return;
            barrier = _syncBarrier;
            _syncBarrier = null;
        }
        barrier?.TrySetResult(true);
        SetState("ONLINE");
    }

    private WalRecord ReadSaleRecord(uint sequence)
    {
        var records = _wal.RecoverAsync().GetAwaiter().GetResult().Records;
        return records.Last(record =>
            (record.Event is WalEvent.Sale or WalEvent.ReservedSale) && record.SequenceNumber == sequence);
    }

    private void SignalReplay()
    {
        lock (_replaySignalGate)
        {
            if (!_disposed && _replaySignal.CurrentCount == 0)
                _replaySignal.Release();
        }
    }

    private BranchSaleRecord ToSale(WalRecord record) => new(
        record.SequenceNumber,
        DateTimeOffset.FromUnixTimeMilliseconds(record.TimestampUnixMilliseconds),
        record.SkuId,
        _inventory.GetProduct(record.SkuId).Name,
        record.Quantity,
        checked(record.UnitPriceCents * record.Quantity),
        record.PaymentMode,
        record.Status,
        record.PaymentReference,
        BranchSaleSyncStatus.PendingSync);

    private static async Task<IPAddress> ResolveHostAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var address))
            return address;
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    private static string CreateMpesaReference()
    {
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        Span<char> reference = stackalloc char[10];
        for (var index = 0; index < reference.Length; index++)
            reference[index] = MpesaAlphabet[random[index] % MpesaAlphabet.Length];
        return new string(reference);
    }

    private void SetState(string state)
    {
        lock (_stateGate)
            _state = state;
    }

    private void Log(string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}";
        _telemetry.Enqueue(line);
        while (_telemetry.Count > 200)
            _telemetry.TryDequeue(out _);
    }
}
