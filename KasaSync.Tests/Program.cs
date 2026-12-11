using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using KasaSync.BranchApp.Services;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            await RunAsync("Legacy inventory reinitialization and Branch 3 allocation", TestInventoryMigrationAsync);
            await RunAsync("Branch 3 WAL recovery", TestWalRecoveryAsync);
            await RunAsync("Branch 3 stock snapshot", TestStockSnapshotAsync);
            await RunAsync("Branch 3 POS configuration and local IPC", TestBranchAgentIpcAsync);
            await RunAsync("Dynamic catalog promotion and recovery", TestDynamicCatalogAsync);
            await RunAsync("Branch 3 message routing", TestBranchThreeMessagingAsync);
            await RunAsync("Malformed inventory reinitialization", TestMalformedInventoryAsync);
            Console.WriteLine("Success: 7 checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        await test();
        Console.WriteLine($"PASS {name}");
    }

    private static Task TestInventoryMigrationAsync()
    {
        var directory = CreateTestDirectory();
        try
        {
            var inventoryPath = Path.Combine(directory, "inventory.dat");
            WriteLegacyInventory(inventoryPath);
            var telemetry = new List<string>();
            using (var inventory = new InventoryEngine(inventoryPath))
            {
                inventory.Telemetry += telemetry.Add;
                var firstProduct = inventory.ReadAll().Single(level => level.Product.SkuId == 1);
                Equal(30, firstProduct.BranchOne);
                Equal(25, firstProduct.BranchTwo);
                Equal(0, firstProduct.BranchThree);
                Equal(100, firstProduct.HqReserve);
                Equal(8L + InventoryEngine.MaximumProductCount * 240L, new FileInfo(inventoryPath).Length);
                using (var file = File.OpenRead(inventoryPath))
                {
                    Span<byte> header = stackalloc byte[4];
                    Equal(4, file.Read(header));
                    Equal(0x4B494E02U, BinaryPrimitives.ReadUInt32BigEndian(header));
                }
                inventory.Replenish(1, 3, 5);
                Equal(5, inventory.GetBranchStock(1, 3));
                Equal(95, inventory.ReadAll().Single(level => level.Product.SkuId == 1).HqReserve);
                if (!inventory.TryAdjustBranchStock(1, 3, -2))
                    throw new InvalidOperationException("Branch 3 stock adjustment failed.");
                Equal(3, inventory.GetBranchStock(1, 3));
                if (!telemetry.Any(message => message.Contains(
                        "Legacy/incompatible inventory file detected; reinitializing memory-mapped store",
                        StringComparison.Ordinal)))
                    throw new InvalidOperationException("Expected telemetry to report legacy inventory reinitialization.");
                if (!telemetry.Any(message => message.Contains("msync(MS_SYNC)", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Expected inventory initialization to durably flush with msync.");
            }
            using var recoveredInventory = new InventoryEngine(inventoryPath);
            var recovered = recoveredInventory.ReadAll().Single(level => level.Product.SkuId == 1);
            Equal(30, recovered.BranchOne);
            Equal(25, recovered.BranchTwo);
            Equal(3, recovered.BranchThree);
            Equal(95, recovered.HqReserve);
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task TestWalRecoveryAsync()
    {
        var directory = CreateTestDirectory();
        try
        {
            using var wal = new WalEngine(Path.Combine(directory, "branch-3.wal"));
            var product = ProductCatalog.Get(1);
            await wal.AppendAsync(new WalRecord(WalEvent.Sale, 3, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                product.SkuId, 1, product.PriceCents, PaymentMode.Cash, TransactionStatus.Confirmed, string.Empty));
            var recovery = await wal.RecoverAsync();
            Equal(1U, recovery.HighestSequenceNumber);
            Equal(3U, recovery.Records.Single().BranchId);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static Task TestStockSnapshotAsync()
    {
        var inventory = ProductCatalog.Products
            .Select(product => new StockLevel(product, 10, 20, 30, 40))
            .ToArray();
        var payload = StockSnapshotPayload.Encode(inventory, 3);
        var snapshot = StockSnapshotPayload.Decode(payload);
        Equal(ProductCatalog.Products.Count, snapshot.Count);
        Equal(30, snapshot[0].BranchStock);
        return Task.CompletedTask;
    }

    private static async Task TestDynamicCatalogAsync()
    {
        var directory = CreateTestDirectory();
        try
        {
            var inventoryPath = Path.Combine(directory, "inventory.dat");
            var product = new ProductDefinition(
                7, "Mwea Rice 1kg", 25_000, 5, 6, 7, 8, "GRAINS & CEREALS");
            using (var inventory = new InventoryEngine(inventoryPath))
            {
                inventory.AddProduct(product);
                var added = inventory.ReadAll().Single(level => level.Product.SkuId == 7);
                Equal(product.Name, added.Product.Name);
                Equal(product.Category, added.Product.Category);
                Equal(5, added.BranchOne);
                Equal(6, added.BranchTwo);
                Equal(7, added.BranchThree);
                Equal(8, added.HqReserve);
            }

            using (var recoveredInventory = new InventoryEngine(inventoryPath))
            {
                var recovered = recoveredInventory.ReadAll().Single(level => level.Product.SkuId == 7);
                Equal(product.Name, recovered.Product.Name);
                Equal(product.Category, recovered.Product.Category);
                Equal(7, recovered.BranchThree);
            }

            var catalogWalPath = Path.Combine(directory, "catalog.wal");
            using (var catalogWal = new ProductCatalogWalEngine(catalogWalPath))
            {
                await catalogWal.AppendAsync(product);
                var recovery = await catalogWal.RecoverAsync();
                Equal(product, recovery.Products.Single());
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static Task TestBranchThreeMessagingAsync()
    {
        var memo = new BroadcastMemo(
            1, DateTimeOffset.UtcNow, MemoPriority.Info, "HQ Operations", "Update",
            "Branch 3 operations notice", MemoTargetBranch.Branch3);
        var decodedMemo = BroadcastMemoPayload.Decode(BroadcastMemoPayload.Encode(memo));
        Equal(MemoTargetBranch.Branch3, decodedMemo.TargetBranch);
        if (!decodedMemo.Targets(3) || decodedMemo.Targets(2))
            throw new InvalidOperationException("Targeted memo routing did not preserve the Branch 3 target.");

        var message = new BranchMessage(
            1, 3, DateTimeOffset.UtcNow, BranchMessageCategory.GeneralNote, "Branch 3 message");
        var decodedMessage = BranchMessagePayload.Decode(BranchMessagePayload.Encode(message));
        Equal(3U, decodedMessage.BranchId);
        Equal(message.Body, decodedMessage.Body);
        return Task.CompletedTask;
    }

    private static Task TestMalformedInventoryAsync()
    {
        var directory = CreateTestDirectory();
        try
        {
            var inventoryPath = Path.Combine(directory, "inventory.dat");
            using (new InventoryEngine(inventoryPath))
            {
            }

            using (var file = new FileStream(inventoryPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Span<byte> invalidStock = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(invalidStock, -1);
                file.Position = 8 + 28;
                file.Write(invalidStock);
                file.Flush(true);
            }

            var telemetry = new List<string>();
            using var recoveredInventory = new InventoryEngine(inventoryPath);
            recoveredInventory.Telemetry += telemetry.Add;
            Equal(30, recoveredInventory.GetBranchStock(1, 1));
            if (!telemetry.Any(message => message.Contains(
                    "Legacy/incompatible inventory file detected; reinitializing memory-mapped store",
                    StringComparison.Ordinal)))
                throw new InvalidOperationException("Expected malformed inventory recovery telemetry.");
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task TestBranchAgentIpcAsync()
    {
        var directory = CreateTestDirectory();
        try
        {
            var socketPath = Path.Combine(directory, "branch-3.sock");
            await using var agent = new BranchAgent(3, "127.0.0.1", 1, directory, socketPath);
            await agent.StartAsync();
            var response = await ReadBranchStatusAsync(socketPath);
            if (!response.Contains("branch=3", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected Branch 3 status, got {response}.");
            var rejectedBranchId = false;
            try
            {
                _ = new BranchAgent(4, "127.0.0.1", 1, directory, Path.Combine(directory, "branch-4.sock"));
            }
            catch (ArgumentOutOfRangeException)
            {
                rejectedBranchId = true;
            }
            if (!rejectedBranchId)
                throw new InvalidOperationException("Branch IDs above 3 must be rejected.");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task<string> ReadBranchStatusAsync(string socketPath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Stream client;
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", "KasaSync.Branch.3", PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            client = pipe;
        }
        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token);
            client = new NetworkStream(socket, true);
        }

        using (client)
        {
            await client.WriteAsync(Encoding.UTF8.GetBytes("status\n"), timeout.Token);
            var buffer = new byte[512];
            var received = await client.ReadAsync(buffer, timeout.Token);
            return Encoding.UTF8.GetString(buffer, 0, received);
        }
    }

    private static void WriteLegacyInventory(string path)
    {
        var bytes = new byte[8 + ProductCatalog.Products.Count * 16];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 0x4B53494E);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), checked((uint)ProductCatalog.Products.Count));
        for (var index = 0; index < ProductCatalog.Products.Count; index++)
        {
            var product = ProductCatalog.Products[index];
            var offset = 8 + index * 16;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), product.SkuId);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset + 4, 4), product.BranchOneAllocation - 2);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset + 8, 4), product.BranchTwoAllocation - 3);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset + 12, 4), product.HqReserve);
        }
        File.WriteAllBytes(path, bytes);
    }

    private static string CreateTestDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "KasaSync.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
