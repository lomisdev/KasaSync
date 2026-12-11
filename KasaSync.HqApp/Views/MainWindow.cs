using System.Net;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KasaSync.Core.Inventory;
using KasaSync.HqApp.Services;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace KasaSync.HqApp.Views;

public sealed partial class MainWindow : Window
{
    private static readonly IBrush InputBrush = Brush("#0F172A");
    private static readonly IBrush TileBrush = Brush("#1E293B");
    private static readonly IBrush GreenBrush = Brush("#10B981");
    private static readonly IBrush AmberBrush = Brush("#F59E0B");
    public static readonly StyledProperty<bool> IsTelemetryVisibleProperty =
        AvaloniaProperty.Register<MainWindow, bool>(nameof(IsTelemetryVisible), false);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private HqServer? _server;
    private string _lastTelemetry = string.Empty;

    public bool IsTelemetryVisible
    {
        get => GetValue(IsTelemetryVisibleProperty);
        set => SetValue(IsTelemetryVisibleProperty, value);
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _skuSelector.ItemsSource = ProductCatalog.Products;
        _skuSelector.SelectedIndex = 0;
        _transactions.Children.Add(Label("No committed transactions yet."));
        _telemetry.Children.Add(new TextBlock
        {
            Text = "Start the listener to stream epoll, CRC32, WAL, and mmap events.",
            FontFamily = new FontFamily("JetBrains Mono, monospace"),
            FontSize = 10,
            Foreground = Brush("#64748B")
        });
        _listenerButton.Click += async (_, _) => await ToggleListenerAsync();
        _replenishButton.Click += async (_, _) => await ReplenishStockAsync();
        _timer.Tick += (_, _) => RefreshSnapshot();
        _timer.Start();
        Closing += (_, _) =>
        {
            _timer.Stop();
            _server?.Dispose();
        };
        RegisterSignals();
    }

    private async Task ToggleListenerAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync();
            _server.Dispose();
            _server = null;
            _listenerButton.Content = "Start Listener";
            StyleListenerButton(false);
            return;
        }
        if (!IPAddress.TryParse(_address.Text, out var address) ||
            !int.TryParse(_port.Text, out var port) || port is < 1 or > 65535)
        {
            AppendLog("Enter a valid IPv4 address and TCP port.");
            return;
        }
        try
        {
            var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KasaSync", "HQ");
            _server = new HqServer(dataDirectory);
            await _server.StartAsync(address, port);
            _listenerButton.Content = "Stop Listener";
            StyleListenerButton(true);
        }
        catch (Exception exception)
        {
            AppendLog($"Listener start failed: {exception.Message}");
            _server?.Dispose();
            _server = null;
        }
    }

    private async Task ReplenishStockAsync()
    {
        if (_server is null)
        {
            AppendLog("Start the listener before allocating stock.");
            return;
        }
        if (_skuSelector.SelectedItem is not ProductDefinition product ||
            _branchSelector.SelectedIndex is < 0 or > 2 ||
            !int.TryParse(_quantity.Text, out var quantity) || quantity <= 0)
        {
            AppendLog("Choose a SKU and branch, then enter a positive quantity.");
            return;
        }
        try
        {
            await _server.ReplenishAsync(product.SkuId, (uint)(_branchSelector.SelectedIndex + 1), quantity);
        }
        catch (Exception exception)
        {
            AppendLog($"Stock allocation failed: {exception.Message}");
        }
    }

    private void RefreshSnapshot()
    {
        var snapshot = _server?.GetSnapshot();
        _branchCount.Text = snapshot is null ? "0 connected" : $"{snapshot.ConnectedBranches} connected";
        _revenue.Text = snapshot is null ? "KES 0.00" : FormatKes(snapshot.RevenueCents);
        _connections.Children.Clear();
        if (snapshot is null || snapshot.Branches.Count == 0)
        {
            _connections.Children.Add(Label("No branch sockets connected"));
        }
        else
        {
            foreach (var branch in snapshot.Branches)
                _connections.Children.Add(CreateConnectionRow(branch));
        }
        _transactions.Children.Clear();
        if (snapshot is null || snapshot.Transactions.Count == 0)
        {
            _transactions.Children.Add(Label("No committed transactions yet."));
        }
        else
        {
            var transactions = snapshot.Transactions.Reverse().Take(40).ToArray();
            for (var index = 0; index < transactions.Length; index++)
                _transactions.Children.Add(CreateLedgerRow(transactions[index], index));
        }
        ReplaceInventory(snapshot?.Inventory);
        if (snapshot is not null)
        {
            _mmapStatus.Text = snapshot.LastMmapFlushUtc == DateTimeOffset.MinValue
                ? "Inventory storage · not yet flushed"
                : $"Inventory storage · last flush {snapshot.LastMmapFlushUtc:HH:mm:ss.fff} UTC";
            SetTelemetry(snapshot.Telemetry);
        }
    }

    private void ReplaceInventory(IReadOnlyList<StockLevel>? inventory)
    {
        var levels = inventory ?? ProductCatalog.Products
            .Select(product => new StockLevel(
                product,
                product.BranchOneAllocation,
                product.BranchTwoAllocation,
                product.BranchThreeAllocation,
                product.HqReserve))
            .ToArray();
        _inventory.Children.Clear();
        foreach (var level in levels)
        {
            _inventory.Children.Add(CreateInventoryRow(
                $"SKU {level.Product.SkuId}  {level.Product.Name}",
                level.BranchOne.ToString(),
                level.BranchTwo.ToString(),
                level.BranchThree.ToString(),
                level.HqReserve.ToString()));
        }
    }

    private static Control CreateInventoryRow(
        string product,
        string branchOne,
        string branchTwo,
        string branchThree,
        string reserve)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,64,64,64,80"),
            ColumnSpacing = 6
        };
        var values = new[] { product, branchOne, branchTwo, branchThree, reserve };
        for (var index = 0; index < values.Length; index++)
        {
            Control cell = index == 0
                ? new TextBlock
                {
                    Text = values[index],
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush("#F8FAFC"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                }
                : StockPill(values[index], index);
            Grid.SetColumn(cell, index);
            row.Children.Add(cell);
        }
        return new Border
        {
            Background = Brush("#111827"),
            BorderBrush = TileBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6),
            Child = row
        };
    }

    private static Control StockPill(string quantity, int column) =>
        Badge(quantity, column switch
        {
            1 => Brush("#082F49"),
            2 => Brush("#312E81"),
            _ => Brush("#78350F")
        }, column switch
        {
            1 => Brush("#7DD3FC"),
            2 => Brush("#C4B5FD"),
            _ => Brush("#FCD34D")
        });

    private static Control CreateLedgerRow(HqTransaction transaction, int index)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("112,76,70,*,112"),
            ColumnSpacing = 8
        };
        var status = transaction.Duplicate
            ? Badge("DUPLICATE ACK", Brush("#78350F"), Brush("#FCD34D"))
            : Badge("COMMITTED", Brush("#064E3B"), Brush("#6EE7B7"));
        row.Children.Add(status);
        var branch = Badge($"BRANCH {transaction.BranchId}", InputBrush, Brush("#CBD5E1"));
        Grid.SetColumn(branch, 1);
        row.Children.Add(branch);
        var sequence = Label($"#{transaction.SequenceNumber}");
        sequence.FontFamily = new FontFamily("JetBrains Mono, monospace");
        sequence.Foreground = Brush("#CBD5E1");
        Grid.SetColumn(sequence, 2);
        row.Children.Add(sequence);
        var item = Label($"{transaction.ProductName} ×{transaction.Quantity}");
        item.Foreground = Brush("#F8FAFC");
        Grid.SetColumn(item, 3);
        row.Children.Add(item);
        var amount = Label(FormatKes(transaction.TotalCents));
        amount.FontFamily = new FontFamily("JetBrains Mono, monospace");
        amount.Foreground = Brush("#F8FAFC");
        amount.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(amount, 4);
        row.Children.Add(amount);
        return new Border
        {
            Background = index % 2 == 0 ? Brush("#111827") : InputBrush,
            BorderBrush = TileBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6),
            Child = row
        };
    }

    private static Control CreateConnectionRow(BranchConnection branch)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("14,105,*,130,105"),
            ColumnSpacing = 8
        };
        row.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = GreenBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        var branchId = Badge($"BRANCH {branch.BranchId}", Brush("#064E3B"), Brush("#6EE7B7"));
        Grid.SetColumn(branchId, 1);
        row.Children.Add(branchId);
        var endpoint = Label(branch.RemoteAddress);
        endpoint.FontFamily = new FontFamily("JetBrains Mono, monospace");
        endpoint.Foreground = Brush("#CBD5E1");
        Grid.SetColumn(endpoint, 2);
        row.Children.Add(endpoint);
        var heartbeat = Label($"HB {branch.LastHeartbeat:HH:mm:ss}");
        heartbeat.FontFamily = new FontFamily("JetBrains Mono, monospace");
        Grid.SetColumn(heartbeat, 3);
        row.Children.Add(heartbeat);
        var ack = Badge($"ACK #{branch.LastAckedSequence}", InputBrush, Brush("#7DD3FC"));
        Grid.SetColumn(ack, 4);
        row.Children.Add(ack);
        return new Border
        {
            Background = InputBrush,
            BorderBrush = TileBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5),
            Child = row
        };
    }

    private void RegisterSignals()
    {
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            _server?.Flush();
            Dispatcher.UIThread.Post(Close);
        });
        PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            _server?.Flush();
            Dispatcher.UIThread.Post(Close);
        });
    }

    private void SetTelemetry(IReadOnlyList<string> lines)
    {
        var key = string.Join('\n', lines);
        if (key == _lastTelemetry)
            return;
        _lastTelemetry = key;
        _telemetry.Children.Clear();
        foreach (var line in lines)
            _telemetry.Children.Add(TelemetryLine(line));
    }

    private void AppendLog(string message) =>
        _telemetry.Children.Add(TelemetryLine($"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}"));

    private static Control TelemetryLine(string line)
    {
        var timestampEnd = line.IndexOf(']');
        var timestamp = timestampEnd >= 0 ? line[..(timestampEnd + 1)] : string.Empty;
        var message = timestampEnd >= 0 ? line[(timestampEnd + 1)..].TrimStart() : line;
        var color = message.Contains("fdatasync", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("msync", StringComparison.OrdinalIgnoreCase)
            ? GreenBrush
            : message.Contains("flock", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("CRC32", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("ACK", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("epoll", StringComparison.OrdinalIgnoreCase)
                ? Brush("#38BDF8")
                : Brush("#CBD5E1");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = timestamp,
            FontFamily = new FontFamily("JetBrains Mono, monospace"),
            FontSize = 10,
            Foreground = Brush("#64748B")
        });
        var detail = new TextBlock
        {
            Text = message,
            FontFamily = new FontFamily("JetBrains Mono, monospace"),
            FontSize = 10,
            Foreground = color,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(detail, 1);
        row.Children.Add(detail);
        return row;
    }

    private void StyleListenerButton(bool active)
    {
        _listenerButton.Background = active ? Brush("#064E3B") : InputBrush;
        _listenerButton.BorderBrush = active ? GreenBrush : Brush("#334155");
        _listenerButton.Foreground = active ? Brush("#6EE7B7") : Brush("#CBD5E1");
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeight.SemiBold,
        Foreground = Brush("#94A3B8"),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Border Badge(string text, IBrush background, IBrush foreground) =>
        new()
        {
            Background = background,
            BorderBrush = Brush("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 3),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("JetBrains Mono, monospace"),
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
    private static string FormatKes(long cents) => $"KES {cents / 100m:N2}";
}
