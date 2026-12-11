using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.Services;

public sealed record BranchSale(uint SequenceNumber, string ProductName, int Quantity, long TotalCents, PaymentMode PaymentMode, TransactionStatus Status, string PaymentReference);
public sealed record BranchSnapshot(string State, bool ConnectionEnabled, uint BranchId, uint HighestSequence, uint HighestAckedSequence, int WalRecords, int PendingReplay, long RevenueCents, IReadOnlyList<BranchSale> Sales, IReadOnlyList<StockLevel> Inventory, IReadOnlyList<string> Telemetry);

public sealed class BranchAgent : IAsyncDisposable
{
    private const string MpesaAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ0123456789";
    private readonly uint _branchId;
    private readonly string _host;
    private readonly int _port;
    private readonly WalEngine _wal;
    private readonly InventoryEngine _inventory;
    private readonly SemaphoreSlim _localGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _replaySignal = new(0, 1);
    private readonly object _replaySignalGate = new();
    private readonly ConcurrentQueue<string> _telemetry = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stateGate = new();
    private readonly Dictionary<uint, BranchSale> _sales = [];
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
        _inventory = new InventoryEngine(Path.Combine(dataDirectory, $"branch-{branchId}-inventory.dat"));
        _wal.Telemetry += Log;
        _inventory.Telemetry += Log;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var recovery = await _wal.RecoverAsync(cancellationToken).ConfigureAwait(false);
        RebuildFromWal(recovery);
        _ipc = new BranchIpcServer(_ipcPath, _branchId, GetSnapshot, ConfirmPendingAsync, Log);
        await _ipc.StartAsync(cancellationToken).ConfigureAwait(false);
        SetState("CONNECTING");
        _connectionTask = ConnectionLoopAsync(_stop.Token);
        Log($"Branch {_branchId} initialized; recovered {_walRecordCount} WAL events and {_sales.Count} transactions.");
    }

    public async Task<BranchSale> CreateSaleAsync(uint skuId, int quantity, PaymentMode paymentMode, bool simulateConfirmed, CancellationToken cancellationToken = default)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        var product = ProductCatalog.Get(skuId);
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
            var reference = paymentMode == PaymentMode.MpesaSimulated ? CreateMpesaReference() : string.Empty;
            var sale = new BranchSale(sequence, product.Name, quantity, checked(product.PriceCents * quantity), paymentMode, status, reference);
            var record = new WalRecord(
                status == TransactionStatus.PendingPayment ? WalEvent.ReservedSale : WalEvent.Sale,
                _branchId, sequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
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
                }
            }
            return sale;
        }
        finally
        {
            _localGate.Release();
        }
    }

    public async Task<BranchSale> ConfirmPendingAsync(uint sequenceNumber, CancellationToken cancellationToken = default)
    {
        await AcquireLocalGateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BranchSale existing;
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
        BranchSale[] sales;
        int pendingReplay;
        uint highestSequence;
        uint highestAcked;
        int walRecordCount;
        bool connectionEnabled;
        string state;
        lock (_stateGate)
        {
            sales = _sales.Values.OrderByDescending(sale => sale.SequenceNumber).ToArray();
            pendingReplay = sales.Count(sale => !_acked.Contains(sale.SequenceNumber));
            highestSequence = _highestSequence;
            highestAcked = _highestAcked;
            walRecordCount = _walRecordCount;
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
            revenue,
            sales,
            _inventory.ReadAll(),
            _telemetry.ToArray());
    }

    public void Flush()
    {
        _inventory.Flush();
        _wal.Flush();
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
                    _sales[record.SequenceNumber] = ToSale(record) with { Status = TransactionStatus.Confirmed };
                    break;
                case WalEvent.Replenish:
                    _inventory.Replenish(record.SkuId, _branchId, record.Quantity);
                    break;
                case WalEvent.Acknowledge:
                    _acked.Add(record.SequenceNumber);
                    _highestAcked = Math.Max(_highestAcked, record.SequenceNumber);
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
        var receiver = ReceiveLoopAsync(socket, connected.Token);
        var heartbeat = HeartbeatLoopAsync(socket, connected.Token);
        var replay = ReplayLoopAsync(socket, connected.Token);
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

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken cancellationToken)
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
                lock (_stateGate)
                {
                    _walRecordCount++;
                    _acked.Add(frame.SequenceNumber);
                    _highestAcked = Math.Max(_highestAcked, frame.SequenceNumber);
                }
                SignalReplay();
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
            else if (frame.Type != MessageType.Heartbeat)
            {
                throw new InvalidDataException($"Unexpected HQ message {frame.Type}.");
            }
        }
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

    private async Task ReplayLoopAsync(Socket socket, CancellationToken cancellationToken)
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
            SetState(pending.Length == 0 && !IsSyncInProgress() ? "ONLINE" : "SYNCING");
            foreach (var sale in pending)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                var record = ReadSaleRecord(sale.SequenceNumber);
                await SendFrameAsync(socket, new ProtocolFrame(MessageType.Sale, _branchId,
                    sale.SequenceNumber, new SalePayload(record.SkuId, record.Quantity, record.UnitPriceCents,
                        record.PaymentMode, record.PaymentReference).Encode()), cancellationToken).ConfigureAwait(false);
                Log($"SALE_TX sent seq={sale.SequenceNumber}; durable replay record preserved.");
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
                var current = _inventory.GetBranchStock(entry.SkuId, _branchId);
                if (entry.BranchStock < current)
                    throw new InvalidDataException($"HQ stock snapshot for SKU {entry.SkuId} is below branch-local stock ({entry.BranchStock} < {current}).");
                var replenishment = entry.BranchStock - current;
                if (replenishment == 0)
                    continue;
                var level = _inventory.ReadAll().Single(stock => stock.Product.SkuId == entry.SkuId);
                if (level.HqReserve < replenishment)
                    throw new InvalidDataException($"Local reserve cannot apply the HQ allocation increase for SKU {entry.SkuId}.");
                await _wal.AppendAsync(new WalRecord(WalEvent.Replenish, _branchId, 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entry.SkuId, replenishment, 0,
                    PaymentMode.Cash, TransactionStatus.Confirmed, string.Empty), cancellationToken).ConfigureAwait(false);
                _inventory.Replenish(entry.SkuId, _branchId, replenishment);
                lock (_stateGate)
                    _walRecordCount++;
                Log($"HQ allocation snapshot applied: SKU {entry.SkuId}, +{replenishment} units; msync() completed.");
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

    private BranchSale[] GetUnackedSales()
    {
        lock (_stateGate)
            return _sales.Values.Where(sale => sale.Status == TransactionStatus.Confirmed && !_acked.Contains(sale.SequenceNumber))
                .OrderBy(sale => sale.SequenceNumber).ToArray();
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

    private static BranchSale ToSale(WalRecord record) => new(
        record.SequenceNumber,
        ProductCatalog.Get(record.SkuId).Name,
        record.Quantity,
        checked(record.UnitPriceCents * record.Quantity),
        record.PaymentMode,
        record.Status,
        record.PaymentReference);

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
