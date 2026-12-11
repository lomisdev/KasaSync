# KasaSync

KasaSync is a .NET 10 Linux systems-programming demonstration: an offline-first branch POS sends confirmed retail sales to an HQ clearing server over a custom TCP binary protocol. The solution contains exactly three projects:

- **KasaSync.Core** — big-endian wire framing, POSIX syscall wrappers, a CRC-protected append-only WAL, and a fixed-record memory-mapped inventory file.
- **KasaSync.HqApp** — Avalonia HQ listener, durable idempotency ledger, inventory reconciliation, and live dashboard.
- **KasaSync.BranchApp** — Avalonia cashier POS, local durable sales, automatic replay/reconnect, and a Unix Domain Socket status/confirmation interface.

No HTTP, gRPC, ASP.NET, ORM, or SQL database is used. Linux `flock`, `fdatasync`, `msync`, TCP sockets, and Unix Domain Sockets are exercised directly.

## Requirements

- .NET 10 SDK
- Linux desktop session for the Avalonia applications
- TCP port `9050` reachable between the two laptops

Restore and build on either laptop:

```bash
dotnet restore KasaSync.sln
dotnet build KasaSync.sln
```

## Run on two laptops over a hotspot or LAN

### Laptop 1 — HQ

1. Connect the HQ laptop to the same hotspot/LAN as the branch laptop.
2. Find its LAN IPv4 address:

   ```bash
   ip -brief -4 address
   ```

3. If its firewall is enabled, allow inbound TCP port 9050:

   ```bash
   # Fedora
   sudo firewall-cmd --permanent --add-port=9050/tcp
   sudo firewall-cmd --reload

   # Ubuntu
   sudo ufw allow 9050/tcp
   ```

4. Start the dashboard:

   ```bash
   dotnet run --project KasaSync.HqApp
   ```

5. Leave the bind address at `0.0.0.0` and port at `9050`, then click **Start Listener**.

### Laptop 2 — Branch POS

1. Connect to the same network.
2. Start the POS:

   ```bash
   dotnet run --project KasaSync.BranchApp
   ```

3. In the header, select Branch 1 or 2, replace the HQ host with Laptop 1's LAN IPv4 address, keep port `9050`, and click **Connect to HQ**.
4. Add products to the cart and check out with Cash or simulated M-Pesa. Each checkout is committed to the local WAL and decrements branch stock before any HQ response is needed. Toggle M-Pesa between **Simulate Confirmed** and **Simulate Pending**; pending payments reserve local stock immediately and are replayed to HQ after local confirmation.
5. Toggle the connection off, disconnect Wi-Fi, or stop HQ to demonstrate local sales and queue replay after reconnect.

The two applications keep their data under `~/.local/share/KasaSync/`. Branch IPC listens at `/tmp/kasasync_branch.sock` with owner-only permissions:

```bash
python3 -c 'import socket; s=socket.socket(socket.AF_UNIX); s.connect("/tmp/kasasync_branch.sock"); s.sendall(b"status\n"); print(s.recv(512).decode(), end="")'
```

Pending simulated payments can be confirmed locally over IPC with `confirm <sequence>`:

```bash
python3 -c 'import socket; s=socket.socket(socket.AF_UNIX); s.connect("/tmp/kasasync_branch.sock"); s.sendall(b"confirm 1\n"); print(s.recv(512).decode(), end="")'
```

## Durability and protocol notes

- Each 54-byte WAL record is explicitly encoded in big-endian order and ends with CRC32. WAL appends and recovery hold an advisory `flock`; each complete append is persisted with `fdatasync`.
- Recovery scans from offset zero and truncates an invalid or partial trailing record, preserving earlier valid records. ACK events are themselves durable WAL entries.
- Inventory is a fixed-record `inventory.dat` memory map. Stock changes flush the accessor and call `msync(MS_SYNC)`. On startup, HQ and each branch rebuild the map from the seed allocations and committed WAL events so a crash between ledger append and mmap flush is reconciled.
- The TCP frame header is 16 bytes (`KS`, version, type, payload length, branch ID, sequence number), followed by payload and CRC32. The socket helpers loop until the exact frame bytes have been sent or received.
- HQ durably records `(BranchId, SeqNum)` sales before acknowledging them. Replays of a committed key receive an ACK without a second stock deduction.
- Branch checkouts update the local WAL and memory-mapped stock immediately. A bounded replay signal wakes the TCP worker to send confirmed, unacknowledged sales in sequence order; socket writes and ACKs never gate a local checkout.
- Pending simulated M-Pesa checkouts use a distinct WAL event to reserve stock at checkout while remaining ineligible for HQ replay until confirmed. Recovery preserves this behavior and supports older WALs where pending sales were not reserved.
- Branch revenue reports locally committed gross sales, including pending M-Pesa orders; HQ revenue is recorded after payment confirmation and the sale is replayed.
- After replay drains, branches request an HQ stock snapshot. Allocation increases are recorded in the branch WAL before local mmap changes; the branch also refreshes snapshots periodically while online.
- A stock snapshot is ignored while any local sale remains unacknowledged, preventing older HQ stock from restoring units already sold offline.
- Payment is simulated only. No external M-Pesa or other payment API is contacted.
- The branch **Simulate Crash** action exits immediately with status 1; restart the app to watch WAL recovery. For a real forced-termination exercise, use `kill -9 <branch-app-pid>` from another terminal.

## Projects

```text
KasaSync.sln
├── KasaSync.Core
├── KasaSync.HqApp
└── KasaSync.BranchApp
```
