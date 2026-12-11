using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using KasaSync.Core.Properties;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.Services;

internal sealed class BranchIpcServer : IAsyncDisposable
{
    private readonly string _path;
    private readonly string _pipeName;
    private readonly Func<BranchSnapshot> _getSnapshot;
    private readonly Func<uint, CancellationToken, Task<BranchSaleRecord>> _confirm;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private Socket? _listener;
    private Task? _acceptTask;
    private long _nextHandlerId;

<<<<<<< HEAD
    public BranchIpcServer(string path, uint branchId, Func<BranchSnapshot> getSnapshot,
        Func<uint, CancellationToken, Task<BranchSale>> confirm, Action<string> log)
=======
    public BranchIpcServer(string path, Func<BranchSnapshot> getSnapshot,
        Func<uint, CancellationToken, Task<BranchSaleRecord>> confirm, Action<string> log)
>>>>>>> origin/main
    {
        _path = path;
        _pipeName = $"KasaSync.Branch.{branchId}";
        _getSnapshot = getSnapshot;
        _confirm = confirm;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            _acceptTask = AcceptNamedPipeLoopAsync(_stop.Token);
            _log($"Named Pipe IPC listening as {_pipeName} (current user only).");
            return Task.CompletedTask;
        }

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
        _acceptTask = AcceptUnixSocketLoopAsync(_stop.Token);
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
            catch (ObjectDisposedException)
            {
            }
        }
        await Task.WhenAll(_handlers.Values).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows() && File.Exists(_path))
            File.Delete(_path);
        _stop.Dispose();
    }

    private async Task AcceptUnixSocketLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener ?? throw new InvalidOperationException("IPC listener was not initialized.");
        while (!cancellationToken.IsCancellationRequested)
        {
            var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            var id = Interlocked.Increment(ref _nextHandlerId);
            var handler = HandleClientAsync(new NetworkStream(client, true), cancellationToken);
            _handlers[id] = handler;
            _ = RemoveHandlerWhenCompleteAsync(id, handler);
        }
    }

    private async Task AcceptNamedPipeLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            var id = Interlocked.Increment(ref _nextHandlerId);
            var handler = HandleClientAsync(pipe, cancellationToken);
            _handlers[id] = handler;
            _ = RemoveHandlerWhenCompleteAsync(id, handler);
        }
    }

    private async Task HandleClientAsync(Stream client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                var command = await ReadCommandAsync(client, cancellationToken).ConfigureAwait(false);
                if (command is null)
                    return;
                var response = await HandleCommandAsync(command, cancellationToken).ConfigureAwait(false);
                await client.WriteAsync(Encoding.UTF8.GetBytes(response), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                _log($"IPC client ended: {exception.Message}");
            }
        }
    }

    private async Task<string?> ReadCommandAsync(Stream client, CancellationToken cancellationToken)
    {
        var buffer = new byte[256];
        var command = new List<byte>();
        while (command.Count < 1024)
        {
            var received = await client.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (received == 0)
                return null;
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, received);
            command.AddRange(buffer.AsSpan(0, newline < 0 ? received : newline).ToArray());
            if (newline >= 0)
                return Encoding.UTF8.GetString(command.ToArray()).Trim();
        }
        return "";
    }

    private async Task<string> HandleCommandAsync(string command, CancellationToken cancellationToken)
    {
        if (string.Equals(command, "status", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = _getSnapshot();
            return $"state={snapshot.State} branch={snapshot.BranchId} seq={snapshot.HighestSequence} " +
                   $"acked={snapshot.HighestAckedSequence} pending={snapshot.PendingReplay}\n";
        }
        if (command.StartsWith("confirm ", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(command.AsSpan(8), out var sequence))
        {
            try
            {
                var sale = await _confirm(sequence, cancellationToken).ConfigureAwait(false);
                return $"confirmed seq={sale.SequenceNumber} ref={sale.PaymentReference}\n";
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                _log($"IPC command rejected: {exception.Message}");
                return $"error: {exception.Message}\n";
            }
        }
        if (command.Length == 0)
            return "error: command exceeds 1024 bytes\n";
        return "commands: status | confirm <sequence>\n";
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
