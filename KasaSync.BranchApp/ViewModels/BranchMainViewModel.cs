using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using KasaSync.Core.Inventory;
using KasaSync.Core.Protocol;
using KasaSync.Core.Storage;

namespace KasaSync.BranchApp.ViewModels;

public sealed class CartItem : INotifyPropertyChanged
{
    private int _quantity;
    private int _availableStock;

    public CartItem(ProductDefinition product, int quantity, int availableStock)
    {
        Product = product;
        _quantity = quantity;
        _availableStock = Math.Max(0, availableStock);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ProductDefinition Product { get; }
    public int Quantity => _quantity;
    public int AvailableStock => _availableStock;
    public long LineTotal => Product.PriceCents * Quantity;
    public long LineTotalCents => LineTotal;
    public string LineTotalText => $"KES {LineTotal / 100m:N2}";

    public void SetAvailableStock(int availableStock)
    {
        availableStock = Math.Max(0, availableStock);
        if (_availableStock == availableStock)
            return;
        _availableStock = availableStock;
        OnPropertyChanged(nameof(AvailableStock));
    }

    public void Increment()
    {
        _quantity++;
        NotifyQuantityChanged();
    }

    public int Decrement()
    {
        _quantity--;
        NotifyQuantityChanged();
        return _quantity;
    }

    private void NotifyQuantityChanged()
    {
        OnPropertyChanged(nameof(Quantity));
        OnPropertyChanged(nameof(LineTotal));
        OnPropertyChanged(nameof(LineTotalCents));
        OnPropertyChanged(nameof(LineTotalText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class RelayCommand<T>(Action<T> execute, Predicate<T>? canExecute = null) : ICommand
    where T : class
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        parameter is T item && (canExecute?.Invoke(item) ?? true);

    public void Execute(object? parameter)
    {
        if (parameter is T item && CanExecute(item))
            execute(item);
    }

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class BranchMainViewModel : INotifyPropertyChanged
{
    private bool _isInspectorVisible;
    private int _unreadMemoCount;
    private Func<uint, int>? _liveStockLookup;

    public BranchMainViewModel()
    {
        IncrementCartItemCommand = new RelayCommand<CartItem>(
            IncrementCartItem,
            item => CartItems.Contains(item) && GetLiveStock(item) > item.Quantity);
        DecrementCartItemCommand = new RelayCommand<CartItem>(
            DecrementCartItem,
            item => CartItems.Contains(item));
        RemoveCartItemCommand = new RelayCommand<CartItem>(
            RemoveCartItem,
            item => CartItems.Contains(item));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ProductDefinition> Products { get; } = [];
    public ObservableCollection<BranchSaleRecord> SalesHistory { get; } = [];
    public ObservableCollection<BroadcastMemo> Memos { get; } = [];
    public ObservableCollection<BranchMessageStatus> BranchMessages { get; } = [];
    public ObservableCollection<CartItem> CartItems { get; } = [];
    public RelayCommand<CartItem> IncrementCartItemCommand { get; }
    public RelayCommand<CartItem> DecrementCartItemCommand { get; }
    public RelayCommand<CartItem> RemoveCartItemCommand { get; }
    public Func<uint, int>? LiveStockLookup
    {
        get => _liveStockLookup;
        set
        {
            _liveStockLookup = value;
            IncrementCartItemCommand.NotifyCanExecuteChanged();
        }
    }
    public long CartTotalCents => CartItems.Sum(item => item.LineTotalCents);
    public string CartTotalText => $"KES {CartTotalCents / 100m:N2}";
    public bool HasEmptyCart => CartItems.Count == 0;
    public bool HasSalesHistory => SalesHistory.Count > 0;
    public bool HasNoSalesHistory => SalesHistory.Count == 0;
    public bool HasMemos => Memos.Count > 0;
    public bool HasNoMemos => Memos.Count == 0;
    public bool HasBranchMessages => BranchMessages.Count > 0;
    public bool HasNoBranchMessages => BranchMessages.Count == 0;
    public bool HasUnreadMemos => _unreadMemoCount > 0;
    public int UnreadMemoCount => _unreadMemoCount;
    public string MemosTabHeader => _unreadMemoCount == 0
        ? "HQ Memos & Messages"
        : $"HQ Memos & Messages ({_unreadMemoCount})";
    public string MemoBannerText => _unreadMemoCount == 1
        ? $"HQ memo received · {Memos.FirstOrDefault()?.Title}"
        : $"{_unreadMemoCount} unread HQ memos · View inbox";

    public bool IsInspectorVisible
    {
        get => _isInspectorVisible;
        set
        {
            if (_isInspectorVisible == value)
                return;
            _isInspectorVisible = value;
            OnPropertyChanged();
        }
    }

    public void AddCartItem(ProductDefinition product, int availableStock)
    {
        var item = CartItems.FirstOrDefault(cartItem => cartItem.Product.SkuId == product.SkuId);
        if (item is null)
        {
            if (availableStock <= 0)
                return;
            CartItems.Add(new CartItem(product, 1, availableStock));
        }
        else
        {
            item.SetAvailableStock(availableStock);
            IncrementCartItem(item);
            return;
        }
        NotifyCartChanged();
    }

    private void IncrementCartItem(CartItem item)
    {
        if (!CartItems.Contains(item))
            return;
        var availableStock = GetLiveStock(item);
        item.SetAvailableStock(availableStock);
        if (item.Quantity >= availableStock)
        {
            IncrementCartItemCommand.NotifyCanExecuteChanged();
            return;
        }
        item.Increment();
        NotifyCartChanged();
    }

    private void DecrementCartItem(CartItem item)
    {
        if (!CartItems.Contains(item))
            return;
        if (item.Quantity <= 1)
        {
            CartItems.Remove(item);
        }
        else
        {
            item.Decrement();
        }
        NotifyCartChanged();
    }

    private void RemoveCartItem(CartItem item)
    {
        if (CartItems.Remove(item))
            NotifyCartChanged();
    }

    public void ClearCart()
    {
        if (CartItems.Count == 0)
            return;
        CartItems.Clear();
        NotifyCartChanged();
    }

    public bool UpdateCartAvailability(IReadOnlyList<StockLevel> inventory, uint branchId)
    {
        var changed = false;
        foreach (var item in CartItems)
        {
            var stock = inventory.FirstOrDefault(level => level.Product.SkuId == item.Product.SkuId);
            if (stock is null)
                continue;
            var availableStock = branchId switch
            {
                1 => stock.BranchOne,
                2 => stock.BranchTwo,
                3 => stock.BranchThree,
                _ => throw new ArgumentOutOfRangeException(nameof(branchId), "Branch ID must be between 1 and 3.")
            };
            var oldStock = item.AvailableStock;
            item.SetAvailableStock(availableStock);
            changed |= item.AvailableStock != oldStock;
        }
        IncrementCartItemCommand.NotifyCanExecuteChanged();
        return changed;
    }

    public void UpdateProducts(IEnumerable<ProductDefinition> products)
    {
        var updated = products.OrderBy(product => product.SkuId).ToArray();
        if (Products.SequenceEqual(updated))
            return;
        Products.Clear();
        foreach (var product in updated)
            Products.Add(product);
    }

    public void LoadBranchMessages(IEnumerable<BranchMessageStatus> messages)
    {
        BranchMessages.Clear();
        foreach (var message in messages)
            BranchMessages.Add(message);
        NotifyBranchMessageProperties();
    }

    public void UpsertBranchMessage(BranchMessageStatus message)
    {
        for (var index = 0; index < BranchMessages.Count; index++)
        {
            if (BranchMessages[index].MessageId != message.MessageId)
                continue;
            BranchMessages[index] = message;
            return;
        }
        BranchMessages.Insert(0, message);
        NotifyBranchMessageProperties();
    }

    private int GetLiveStock(CartItem item) =>
        Math.Max(0, _liveStockLookup?.Invoke(item.Product.SkuId) ?? item.AvailableStock);

    public void LoadSalesHistory(IEnumerable<BranchSaleRecord> sales)
    {
        SalesHistory.Clear();
        foreach (var sale in sales)
            SalesHistory.Add(sale);
        OnPropertyChanged(nameof(HasSalesHistory));
        OnPropertyChanged(nameof(HasNoSalesHistory));
    }

    public void UpsertSale(BranchSaleRecord sale)
    {
        for (var index = 0; index < SalesHistory.Count; index++)
        {
            if (SalesHistory[index].SequenceNumber != sale.SequenceNumber)
                continue;
            SalesHistory[index] = sale;
            return;
        }
        SalesHistory.Insert(0, sale);
        OnPropertyChanged(nameof(HasSalesHistory));
        OnPropertyChanged(nameof(HasNoSalesHistory));
    }

    public void LoadMemos(IEnumerable<BroadcastMemo> memos)
    {
        Memos.Clear();
        foreach (var memo in memos)
            Memos.Add(memo);
        _unreadMemoCount = Memos.Count;
        OnPropertyChanged(nameof(HasMemos));
        OnPropertyChanged(nameof(HasNoMemos));
        NotifyMemoProperties();
    }

    public void AddMemo(BroadcastMemo memo)
    {
        if (Memos.Any(existing => existing.MemoId == memo.MemoId))
            return;
        Memos.Insert(0, memo);
        _unreadMemoCount++;
        OnPropertyChanged(nameof(HasMemos));
        OnPropertyChanged(nameof(HasNoMemos));
        NotifyMemoProperties();
    }

    public void MarkMemosRead()
    {
        if (_unreadMemoCount == 0)
            return;
        _unreadMemoCount = 0;
        NotifyMemoProperties();
    }

    private void NotifyMemoProperties()
    {
        OnPropertyChanged(nameof(HasUnreadMemos));
        OnPropertyChanged(nameof(UnreadMemoCount));
        OnPropertyChanged(nameof(MemosTabHeader));
        OnPropertyChanged(nameof(MemoBannerText));
    }

    private void NotifyBranchMessageProperties()
    {
        OnPropertyChanged(nameof(HasBranchMessages));
        OnPropertyChanged(nameof(HasNoBranchMessages));
    }

    private void NotifyCartChanged()
    {
        OnPropertyChanged(nameof(CartTotalCents));
        OnPropertyChanged(nameof(CartTotalText));
        OnPropertyChanged(nameof(HasEmptyCart));
        IncrementCartItemCommand.NotifyCanExecuteChanged();
        DecrementCartItemCommand.NotifyCanExecuteChanged();
        RemoveCartItemCommand.NotifyCanExecuteChanged();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
