using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PriceTicker.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace PriceTicker;

public partial class MainWindow : Window
{
    // 可选币种（U 本位合约）
    private static readonly (string Symbol, string Display)[] Symbols =
    {
        ("BTCUSDT", "BTC"), ("ETHUSDT", "ETH"), ("BNBUSDT", "BNB"),
        ("SOLUSDT", "SOL"), ("XRPUSDT", "XRP"), ("ADAUSDT", "ADA"),
        ("DOGEUSDT", "DOGE"), ("AVAXUSDT", "AVAX"), ("LINKUSDT", "LINK"),
        ("TRXUSDT", "TRX"), ("DOTUSDT", "DOT"), ("LTCUSDT", "LTC"),
        ("ATOMUSDT", "ATOM"), ("NEARUSDT", "NEAR"), ("MATICUSDT", "MATIC"),
    };

    private PriceService _service;
    private readonly DispatcherTimer _refreshTimer;
    private readonly object _dataLock = new();
    private bool _realExit;
    private string _currentSymbol = "ETHUSDT";
    private PriceSource _currentSource = PriceSource.Gate;

    // 全局退出快捷键 Ctrl+Shift+Q
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint WM_HOTKEY = 0x0312;
    private const int HotKeyId = 9000;
    private IntPtr _hwnd = IntPtr.Zero;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // Win32 托盘图标（替代 WinForms.NotifyIcon，以支持裁剪并减小体积）
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 1;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private NOTIFYICONDATA _nid;
    private IntPtr _trayIconHandle = IntPtr.Zero;
    private ContextMenu? _trayMenu;

    // 后台线程写入、UI 线程读取（用 _dataLock 保护）
    private decimal _latestPrice;
    private DateTime _latestTime;
    private string _latestStatus = "连接中...";

    // 仅 UI 线程访问
    private decimal _openPrice;
    private decimal _displayedPrice = -1m;

    // 柔和配色
    private static readonly Brush UpBrush = new SolidColorBrush(Color.FromRgb(0x6F, 0xAE, 0x7A));
    private static readonly Brush DownBrush = new SolidColorBrush(Color.FromRgb(0xC2, 0x86, 0x6E));
    private static readonly Brush FlatBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xA8));
    private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xA8, 0x6A));

    public MainWindow()
    {
        InitializeComponent();
        PositionToBottomRight();

        _currentSource = LoadSource();
        _service = PriceService.Create(_currentSource, _currentSymbol);
        _service.PriceUpdated += OnPriceUpdated;
        _service.StatusChanged += OnStatusChanged;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();

        InitSymbolMenu();
        _ = _service.StartAsync();
    }

    private void PositionToBottomRight()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Right - Width - 20;
        Top = work.Bottom - Height - 20;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var src = System.Windows.Interop.HwndSource.FromHwnd(_hwnd);
        src?.AddHook(WndProc);
        // 注册全局快捷键 Ctrl+Shift+Q（窗口隐藏到托盘时也能触发）
        RegisterHotKey(_hwnd, HotKeyId, MOD_CONTROL | MOD_SHIFT, 0x51);
        // 托盘需窗口句柄，故在此初始化（失败不阻止主功能）
        try { InitTray(); } catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotKeyId)
        {
            ExitApp();
            handled = true;
        }
        else if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                Dispatcher.Invoke(ShowWindow);
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                Dispatcher.Invoke(() =>
                {
                    if (_trayMenu != null)
                    {
                        // 激活窗口前台，使 WPF ContextMenu 的失焦自动关闭机制生效
                        SetForegroundWindow(_hwnd);
                        _trayMenu.Placement = PlacementMode.MousePoint;
                        _trayMenu.IsOpen = true;
                    }
                });
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void InitSymbolMenu()
    {
        var menu = new ContextMenu();
        foreach (var (sym, disp) in Symbols)
        {
            var item = new MenuItem
            {
                Header = $"{disp}/USDT",
                Tag = sym,
                IsCheckable = true,
                IsChecked = sym == _currentSymbol,
            };
            item.Click += (_, _) => SwitchSymbol(sym);
            menu.Items.Add(item);
        }
        SymbolPanel.ContextMenu = menu;
    }

    private void SwitchSymbol(string symbol)
    {
        if (symbol == _currentSymbol) return;

        _service.PriceUpdated -= OnPriceUpdated;
        _service.StatusChanged -= OnStatusChanged;
        _service.Dispose();

        _currentSymbol = symbol;
        _openPrice = 0m;
        _displayedPrice = -1m;
        lock (_dataLock)
        {
            _latestPrice = 0m;
            _latestTime = DateTime.MinValue;
        }

        var display = GetDisplay(symbol);
        SymbolText.Text = display;
        UpdateTrayTip($"{display}/USDT · {SourceName(_currentSource)}");

        PriceText.Text = "--";
        ChangeText.Text = "";
        PriceText.Foreground = FlatBrush;
        StatusText.Text = "--:--:--";
        UpdateMenuChecks(symbol);

        _service = PriceService.Create(_currentSource, symbol);
        _service.PriceUpdated += OnPriceUpdated;
        _service.StatusChanged += OnStatusChanged;
        _ = _service.StartAsync();
    }

    private static string GetDisplay(string symbol)
    {
        foreach (var (s, d) in Symbols)
            if (s == symbol) return d;
        return symbol;
    }

    private void UpdateMenuChecks(string symbol)
    {
        if (SymbolPanel.ContextMenu is not ContextMenu menu) return;
        foreach (var item in menu.Items)
            if (item is MenuItem mi && mi.Tag is string tag)
                mi.IsChecked = tag == symbol;
    }

    private void SwitchSource(PriceSource source)
    {
        if (source == _currentSource) return;

        _service.PriceUpdated -= OnPriceUpdated;
        _service.StatusChanged -= OnStatusChanged;
        _service.Dispose();

        _currentSource = source;
        SaveSource(source);
        _openPrice = 0m;
        _displayedPrice = -1m;
        lock (_dataLock)
        {
            _latestPrice = 0m;
            _latestTime = DateTime.MinValue;
        }

        var display = GetDisplay(_currentSymbol);
        UpdateTrayTip($"{display}/USDT · {SourceName(source)}");
        UpdateSourceMenuChecks(source);

        PriceText.Text = "--";
        ChangeText.Text = "";
        PriceText.Foreground = FlatBrush;
        StatusText.Text = "--:--:--";

        _service = PriceService.Create(source, _currentSymbol);
        _service.PriceUpdated += OnPriceUpdated;
        _service.StatusChanged += OnStatusChanged;
        _ = _service.StartAsync();
    }

    private static string SourceName(PriceSource s) => s switch
    {
        PriceSource.Okx => "欧易",
        PriceSource.Gate => "Gate",
        _ => "币安",
    };

    private void UpdateSourceMenuChecks(PriceSource source)
    {
        if (_trayMenu == null) return;
        foreach (var item in _trayMenu.Items)
        {
            if (item is MenuItem mi && mi.Header is string h && h == "数据源")
            {
                foreach (var sub in mi.Items)
                    if (sub is MenuItem sm && sm.Tag is PriceSource ps)
                        sm.IsChecked = ps == source;
            }
        }
    }

    private void OnPriceUpdated(object? sender, (decimal Price, DateTime Time) e)
    {
        lock (_dataLock)
        {
            _latestPrice = e.Price;
            _latestTime = e.Time;
        }
    }

    private void OnStatusChanged(object? sender, string status)
    {
        lock (_dataLock) _latestStatus = status;
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        decimal price; DateTime time; string status;
        lock (_dataLock)
        {
            price = _latestPrice;
            time = _latestTime;
            status = _latestStatus;
        }

        if (price > 0m)
        {
            if (_openPrice == 0m) _openPrice = price;

            if (_displayedPrice < 0m)
            {
                _displayedPrice = price;
                RenderPrice(price, null);
            }
            else if (price != _displayedPrice)
            {
                int dir = price > _displayedPrice ? 1 : (price < _displayedPrice ? -1 : 0);
                _displayedPrice = price;
                RenderPrice(price, dir);
            }

            StatusText.Text = time.ToString("HH:mm:ss");
        }
        UpdateStatusDot(status);
    }

    private void RenderPrice(decimal price, int? direction)
    {
        PriceText.Text = FormatPrice(price);

        if (direction.HasValue)
            PriceText.Foreground = direction > 0 ? UpBrush : (direction < 0 ? DownBrush : FlatBrush);

        if (_openPrice > 0m)
        {
            var change = price - _openPrice;
            var pct = _openPrice != 0m ? change / _openPrice * 100m : 0m;
            var sign = change >= 0m ? "+" : "";
            ChangeText.Text = $"{sign}{FormatPrice(change)}  ({sign}{pct:N2}%)";
            ChangeText.Foreground = change > 0m ? UpBrush : (change < 0m ? DownBrush : FlatBrush);
        }
    }

    private static string FormatPrice(decimal p)
    {
        if (p >= 100m) return p.ToString("N2", CultureInfo.InvariantCulture);
        if (p >= 1m) return p.ToString("N3", CultureInfo.InvariantCulture);
        return p.ToString("N4", CultureInfo.InvariantCulture);
    }

    private void UpdateStatusDot(string status)
    {
        Brush dot;
        if (status.Contains("WebSocket") || status.Contains("实时"))
            dot = UpBrush;
        else if (status.Contains("REST") || status.Contains("兜底"))
            dot = WarnBrush;
        else
            dot = DownBrush; // 连接中 / 失败 / 断开
        StatusDot.Fill = dot;
    }

    private void RootBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { }
    }

    private void MinBtn_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void InitTray()
    {
        // 从 exe 自身提取图标作为托盘图标（app.ico 已编译进 exe 资源）
        var exePath = Environment.ProcessPath ?? "";
        _trayIconHandle = ExtractIcon(IntPtr.Zero, exePath, 0);

        _nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _trayIconHandle,
            szTip = "ETH/USDT · 币安"
        };
        Shell_NotifyIconW(NIM_ADD, ref _nid);

        // 托盘右键菜单
        _trayMenu = new ContextMenu();
        var showItem = new MenuItem { Header = "显示窗口" };
        showItem.Click += (_, _) => ShowWindow();
        var autoItem = new MenuItem { Header = "开机自启", IsCheckable = true };
        autoItem.IsChecked = IsAutoStartEnabled();
        autoItem.Click += (_, _) => SetAutoStart(autoItem.IsChecked);
        var exitItem = new MenuItem { Header = "退出 (Ctrl+Shift+Q)" };
        exitItem.Click += (_, _) => ExitApp();
        _trayMenu.Items.Add(showItem);
        _trayMenu.Items.Add(autoItem);

        // 数据源切换子菜单
        var srcMenu = new MenuItem { Header = "数据源" };
        var binanceItem = new MenuItem { Header = "币安 (需代理)", Tag = PriceSource.Binance, IsCheckable = true, IsChecked = _currentSource == PriceSource.Binance };
        binanceItem.Click += (_, _) => SwitchSource(PriceSource.Binance);
        var okxItem = new MenuItem { Header = "欧易 (需代理)", Tag = PriceSource.Okx, IsCheckable = true, IsChecked = _currentSource == PriceSource.Okx };
        okxItem.Click += (_, _) => SwitchSource(PriceSource.Okx);
        var gateItem = new MenuItem { Header = "Gate (直连)", Tag = PriceSource.Gate, IsCheckable = true, IsChecked = _currentSource == PriceSource.Gate };
        gateItem.Click += (_, _) => SwitchSource(PriceSource.Gate);
        srcMenu.Items.Add(binanceItem);
        srcMenu.Items.Add(okxItem);
        srcMenu.Items.Add(gateItem);
        _trayMenu.Items.Add(srcMenu);

        _trayMenu.Items.Add(new Separator());
        _trayMenu.Items.Add(exitItem);
    }

    private void UpdateTrayTip(string tip)
    {
        if (_trayIconHandle == IntPtr.Zero) return;
        _nid.szTip = tip;
        _nid.uFlags = NIF_TIP;
        Shell_NotifyIconW(NIM_MODIFY, ref _nid);
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    }

    public void HideToTray()
    {
        Hide();
    }

    private void ShowWindow()
    {
        Show();
        Activate();
        Topmost = true;
    }

    private void ExitApp()
    {
        _realExit = true;
        Close();
    }

    // 开机自启：读写注册表 HKCU\...\Run
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegName = "PriceTicker";

    // 数据源偏好持久化：HKCU\Software\PriceTicker
    private const string AppRegKey = @"Software\PriceTicker";

    private static PriceSource LoadSource()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AppRegKey);
        var v = key?.GetValue("Source") as string;
        return Enum.TryParse<PriceSource>(v, out var s) ? s : PriceSource.Gate;
    }

    private static void SaveSource(PriceSource s)
    {
        using var key = Registry.CurrentUser.CreateSubKey(AppRegKey);
        key?.SetValue("Source", s.ToString());
    }

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(AppRegName) != null;
    }

    private static void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key == null) return;
        if (enable)
        {
            var exe = Environment.ProcessPath ?? "";
            key.SetValue(AppRegName, $"\"{exe}\" --minimized");
        }
        else
        {
            key.DeleteValue(AppRegName, false);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_realExit)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnClosing(e);
        UnregisterHotKey(_hwnd, HotKeyId);
        _refreshTimer.Stop();
        _service.PriceUpdated -= OnPriceUpdated;
        _service.StatusChanged -= OnStatusChanged;
        _service.Dispose();
        if (_trayIconHandle != IntPtr.Zero)
        {
            Shell_NotifyIconW(NIM_DELETE, ref _nid);
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }
}
