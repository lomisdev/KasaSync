using System.Net.Sockets;
using System.Text;
using System.Collections.Concurrent;
using KasaSync.Core.Properties;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.Services;

internal sealed class BranchIpcServer : IAsyncDisposable
{
    private readonly string _path;
    private readonly Func<BranchSnapshot> _getSnapshot;
    private readonly Func<uint, CancellationToken, Task<BranchSaleRecord>> _confirm;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private Socket? _listener;
    private Task? _acceptTask;
    private long _nextHandlerId;

    public BranchIpcServer(string path, Func<BranchSnapshot> getSnapshot,
        Func<uint, CancellationToken, Task<BranchSaleRecord>> confirm, Action<string> log)
    {
        _path = path;
        _getSnapshot = getSnapshot;
        _confirm = confirm;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_path))
            File.Delete(_path);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_path));
        try
        {
            LinuxSyscalls.SetPrivateSocketPermissions(_path);
        }
        catch
        {
            listener.Dispose();
            File.Delete(_path);
            throw;
        }
        listener.Listen(8);
        _listener = listener;
        _acceptTask = AcceptLoopAsync(_stop.Token);
        _log($"Unix Domain Socket IPC listening at {_path} (mode 0600).");
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Dispose();
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        }
        await Task.WhenAll(_handlers.Values).ConfigureAwait(false);
        if (File.Exists(_path))
            File.Delete(_path);
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener ?? throw new InvalidOperationException("IPC listener was not initialized.");
        while (!cancellationToken.IsCancellationRequested)
        {
            var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            var id = Interlocked.Increment(ref _nextHandlerId);
            var handler = HandleClientAsync(client, cancellationToken);
            _handlers[id] = handler;
            _ = RemoveHandlerWhenCompleteAsync(id, handler);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                var buffer = new byte[256];
                var command = new List<byte>();
                while (command.Count < 1024)
                {
                    var received = await client.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                    if (received == 0)
                        return;
                    var newline = Array.IndexOf(buffer, (byte)'\n', 0, received);
                    command.AddRange(buffer.AsSpan(0, newline < 0 ? received : newline).ToArray());
                    if (newline >= 0)
                        break;
                }
                var text = Encoding.UTF8.GetString(command.ToArray()).Trim();
                string response;
                if (string.Equals(text, "status", StringComparison.OrdinalIgnoreCase))
                {
                    var snapshot = _getSnapshot();
                    response = $"state={snapshot.State} branch={snapshot.BranchId} seq={snapshot.HighestSequence} " +
                               $"acked={snapshot.HighestAckedSequence} pending={snapshot.PendingReplay}\n";
                }
                else if (text.StartsWith("confirm ", StringComparison.OrdinalIgnoreCase) &&
                         uint.TryParse(text.AsSpan(8), out var sequence))
                {
                    var sale = await _confirm(sequence, cancellationToken).ConfigureAwait(false);
                    response = $"confirmed seq={sale.SequenceNumber} ref={sale.PaymentReference}\n";
                }
                else
                {
                    response = "commands: status | confirm <sequence>\n";
                }
                await client.SendAsync(Encoding.UTF8.GetBytes(response), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or IOException or OperationCanceledException)
            {
                _log($"IPC client ended: {exception.Message}");
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                var response = Encoding.UTF8.GetBytes($"error: {exception.Message}\n");
                _log($"IPC command rejected: {exception.Message}");
                await client.SendAsync(response, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }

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
}
