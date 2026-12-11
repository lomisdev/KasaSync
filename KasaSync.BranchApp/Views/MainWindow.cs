using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KasaSync.BranchApp.Services;
using KasaSync.BranchApp.ViewModels;
using KasaSync.Core.Inventory;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.Views;

public sealed partial class MainWindow : Window
{
    private static readonly IBrush InputBrush = Brush("#0F172A");
    private static readonly IBrush TileBrush = Brush("#1E293B");
    private static readonly IBrush SkyBrush = Brush("#38BDF8");
    private static readonly IBrush GreenBrush = Brush("#10B981");
    private static readonly IBrush AmberBrush = Brush("#F59E0B");
    private static readonly IBrush RoseBrush = Brush("#EF4444");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<uint, int> _cart = [];
    private readonly List<PosixSignalRegistration> _signals = [];
    private BranchAgent? _agent;
    private string _configuredHost = string.Empty;
    private int _configuredBranch;
    private string _lastTelemetry = string.Empty;
    private string _lastInventoryKey = string.Empty;
    private string _lastCartKey = string.Empty;
    private string _lastPendingKey = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new BranchMainViewModel();
        RebuildCart();
        RebuildPending(Array.Empty<BranchSale>());
        _connect.Click += async (_, _) => await ToggleConnectionAsync();
        _clearCart.Click += (_, _) =>
        {
            _cart.Clear();
            RebuildCart();
        };
        _payCash.Click += async (_, _) => await CheckoutAsync(PaymentMode.Cash, true);
        _payMpesa.Click += async (_, _) =>
            await CheckoutAsync(PaymentMode.MpesaSimulated, _mpesaMode.SelectedIndex == 0);
        _crash.Click += (_, _) => Environment.Exit(1);
        _branch.SelectionChanged += async (_, _) =>
        {
            RefreshBranchStock();
            if (_agent is not null)
                await ConfigureAgentAsync();
        };
        _timer.Tick += (_, _) => RefreshSnapshot();
        _timer.Start();
        Opened += async (_, _) => await ConfigureAgentAsync();
        Closing += async (_, _) =>
        {
            _timer.Stop();
            foreach (var signal in _signals)
                signal.Dispose();
            if (_agent is not null)
                await _agent.DisposeAsync();
        };
        RegisterSignals();
    }

    private async Task ConfigureAgentAsync()
    {
        var branchId = _branch.SelectedIndex + 1;
        var host = _hqHost.Text?.Trim() ?? "127.0.0.1";
        if (!int.TryParse(_hqPort.Text, out var port) || port is < 1 or > 65535)
        {
            AppendLog("Enter a valid HQ port.");
            return;
        }
        if (_agent is not null)
        {
            await _agent.DisposeAsync();
            _agent = null;
        }
        var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KasaSync", $"Branch-{branchId}");
        _agent = new BranchAgent((uint)branchId, host, port, dataDirectory);
        await _agent.StartAsync();
        _configuredHost = host;
        _configuredBranch = branchId;
        _connect.Content = "Disconnect";
        RefreshBranchStock();
    }

    private async Task ToggleConnectionAsync()
    {
        if (_agent is null)
        {
            await ConfigureAgentAsync();
            return;
        }
        if (_agent.GetSnapshot().ConnectionEnabled)
        {
            _agent.SetConnectionEnabled(false);
            _connect.Content = "Connect to HQ";
            return;
        }
        var branchId = _branch.SelectedIndex + 1;
        var host = _hqHost.Text?.Trim() ?? string.Empty;
        if (host != _configuredHost || branchId != _configuredBranch)
        {
            await ConfigureAgentAsync();
            return;
        }
        _agent.SetConnectionEnabled(true);
        _connect.Content = "Disconnect";
    }

    private async Task CheckoutAsync(PaymentMode mode, bool confirmed)
    {
        if (_agent is null)
        {
            AppendLog("Branch agent is not ready.");
            return;
        }
        if (_cart.Count == 0)
        {
            AppendLog("Cart is empty.");
            return;
        }
        try
        {
            foreach (var (skuId, quantity) in _cart.ToArray())
            {
                await _agent.CreateSaleAsync(skuId, quantity, mode, confirmed);
                _cart.Remove(skuId);
                RefreshSnapshot();
            }
        }
        catch (Exception exception)
        {
            RefreshSnapshot();
            AppendLog($"Checkout failed: {exception.Message}");
        }
    }

    private void RefreshSnapshot()
    {
        var snapshot = _agent?.GetSnapshot();
        if (snapshot is null)
            return;

        _state.Text = snapshot.State switch
        {
            "ONLINE" or "CONFIRMED" => "ONLINE",
            "OFFLINE" => "OFFLINE",
            _ => snapshot.State
        };
        _state.Foreground = snapshot.State switch
        {
            "ONLINE" or "CONFIRMED" => GreenBrush,
            "SYNCING" or "PENDING" or "CONNECTING" => AmberBrush,
            "OFFLINE" => RoseBrush,
            _ => Brush("#94A3B8")
        };
        _statePill.Background = snapshot.State switch
        {
            "ONLINE" or "CONFIRMED" => Brush("#064E3B"),
            "OFFLINE" => Brush("#450A0A"),
            "SYNCING" or "PENDING" or "CONNECTING" => Brush("#78350F"),
            _ => InputBrush
        };
        _statePill.BorderBrush = snapshot.State switch
        {
            "ONLINE" or "CONFIRMED" => GreenBrush,
            "OFFLINE" => RoseBrush,
            "SYNCING" or "PENDING" or "CONNECTING" => AmberBrush,
            _ => Brush("#334155")
        };
        _connect.Content = snapshot.ConnectionEnabled ? "Disconnect" : "Connect to HQ";
        _recordCount.Text = snapshot.WalRecords.ToString("N0");
        _synced.Text = snapshot.HighestAckedSequence.ToString("N0");
        _queue.Text = snapshot.PendingReplay.ToString("N0");
        _revenue.Text = FormatKes(snapshot.RevenueCents);
        SetTelemetry(snapshot.Telemetry);

        var inventoryKey = string.Join('|', snapshot.Inventory.Select(stock =>
            $"{stock.Product.SkuId}:{stock.BranchOne}:{stock.BranchTwo}:{stock.BranchThree}:{stock.HqReserve}"));
        if (inventoryKey != _lastInventoryKey)
        {
            _lastInventoryKey = inventoryKey;
            RebuildProducts(snapshot.Inventory);
        }
        var cartKey = string.Join('|', _cart.OrderBy(item => item.Key).Select(item => $"{item.Key}:{item.Value}"));
        if (cartKey != _lastCartKey)
        {
            _lastCartKey = cartKey;
            RebuildCart();
        }
        var pendingKey = string.Join('|', snapshot.Sales.Where(sale => sale.Status == TransactionStatus.PendingPayment)
            .Select(sale => $"{sale.SequenceNumber}:{sale.PaymentReference}:{sale.ProductName}"));
        if (pendingKey != _lastPendingKey)
        {
            _lastPendingKey = pendingKey;
            RebuildPending(snapshot.Sales);
        }
    }

    private void RefreshBranchStock()
    {
        var inventory = _agent?.GetSnapshot().Inventory ?? ProductCatalog.Products
            .Select(product => new StockLevel(
                product,
                product.BranchOneAllocation,
                product.BranchTwoAllocation,
                product.BranchThreeAllocation,
                product.HqReserve))
            .ToArray();
        RebuildProducts(inventory);
    }

    private void RebuildProducts(IReadOnlyList<StockLevel> inventory)
    {
        _productGrid.Children.Clear();
        for (var index = 0; index < inventory.Count; index++)
        {
            var stock = inventory[index];
            var available = _branch.SelectedIndex switch
            {
                0 => stock.BranchOne,
                1 => stock.BranchTwo,
                2 => stock.BranchThree,
                _ => 0
            };
            var button = new Button
            {
                Content = CreateProductCardContent(stock, available),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                MinHeight = 108,
                Background = TileBrush,
                BorderBrush = Brush("#334155"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0),
                IsEnabled = available > 0
            };
            button.Click += (_, _) => _cart[stock.Product.SkuId] = _cart.GetValueOrDefault(stock.Product.SkuId) + 1;
            button.PointerEntered += (_, _) => button.BorderBrush = SkyBrush;
            button.PointerExited += (_, _) => button.BorderBrush = Brush("#334155");
            Grid.SetColumn(button, index % 3);
            Grid.SetRow(button, index / 3);
            _productGrid.Children.Add(button);
        }
    }

    private static Control CreateProductCardContent(StockLevel stock, int available)
    {
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 4 };
        var productType = Badge(Category(stock.Product.SkuId), Brush("#0F172A"), Brush("#94A3B8"));
        content.Children.Add(productType);

        var name = new TextBlock
        {
            Text = stock.Product.Name,
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = Brush("#F8FAFC"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4)
        };
        Grid.SetRow(name, 1);
        content.Children.Add(name);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        footer.Children.Add(new TextBlock
        {
            Text = FormatKes(stock.Product.PriceCents),
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = SkyBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var stockPill = Badge($"{available} in stock", Brush("#064E3B"), Brush("#6EE7B7"));
        Grid.SetColumn(stockPill, 1);
        footer.Children.Add(stockPill);
        Grid.SetRow(footer, 2);
        content.Children.Add(footer);
        return content;
    }

    private void RebuildCart()
    {
        _cartView.Children.Clear();
        long total = 0;
        foreach (var (skuId, quantity) in _cart.OrderBy(item => item.Key))
        {
            var product = ProductCatalog.Get(skuId);
            var lineTotal = product.PriceCents * quantity;
            total += lineTotal;
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 10
            };
            var name = Label(product.Name);
            name.Foreground = Brush("#F8FAFC");
            row.Children.Add(name);
            var count = Label($"× {quantity}");
            Grid.SetColumn(count, 1);
            row.Children.Add(count);
            var amount = Label(FormatKes(lineTotal));
            amount.Foreground = Brush("#F8FAFC");
            amount.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(amount, 2);
            row.Children.Add(amount);
            _cartView.Children.Add(new Border
            {
                BorderBrush = Brush("#1F2937"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8),
                Child = row
            });
        }
        if (_cart.Count == 0)
            _cartView.Children.Add(new TextBlock
            {
                Text = "No items yet. Select products to start a ticket.",
                Foreground = Brush("#64748B"),
                FontSize = 12,
                Margin = new Thickness(0, 4)
            });
        _cartTotal.Text = FormatKes(total);
    }

    private void RebuildPending(IReadOnlyList<BranchSale> sales)
    {
        _pending.Children.Clear();
        var pendingSales = sales.Where(sale => sale.Status == TransactionStatus.PendingPayment).ToArray();
        _pendingPanel.IsVisible = pendingSales.Length > 0;
        foreach (var sale in pendingSales)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
            row.Children.Add(Label($"#{sale.SequenceNumber}  {sale.PaymentReference}"));
            var item = Label(sale.ProductName);
            Grid.SetColumn(item, 1);
            row.Children.Add(item);
            var button = new Button { Content = "Confirm", Padding = new Thickness(8, 4) };
            button.Click += async (_, _) =>
            {
                if (_agent is null)
                    return;
                try
                {
                    await _agent.ConfirmPendingAsync(sale.SequenceNumber);
                    RefreshSnapshot();
                }
                catch (Exception exception)
                {
                    AppendLog($"Confirmation failed: {exception.Message}");
                }
            };
            Grid.SetColumn(button, 2);
            row.Children.Add(button);
            _pending.Children.Add(row);
        }
    }

    private void RegisterSignals()
    {
        if (OperatingSystem.IsWindows())
            return;
        _signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            _agent?.Flush();
            Dispatcher.UIThread.Post(Close);
        }));
        _signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            _agent?.Flush();
            Dispatcher.UIThread.Post(Close);
        }));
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
        message = message.Replace("Unix Domain Socket", "AF_UNIX", StringComparison.OrdinalIgnoreCase);
        var color = message.Contains("fdatasync", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("msync", StringComparison.OrdinalIgnoreCase)
            ? GreenBrush
            : message.Contains("flock", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("CRC32", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("SALE_TX", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("AF_UNIX", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("Unix Domain Socket", StringComparison.OrdinalIgnoreCase)
                ? SkyBrush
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

    private static string Category(uint skuId) => skuId switch
    {
        1 => "GRAINS & CEREALS",
        2 => "COOKING OIL",
        3 => "DAIRY",
        4 => "TEA",
        5 => "SUGAR",
        6 => "HOUSEHOLD",
        _ => "GROCERY"
    };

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
                FontSize = 9,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
    private static string FormatKes(long cents) => $"KES {cents / 100m:N2}";
}
