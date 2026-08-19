using System.Windows;
using System.Threading;

namespace PriceTicker;

public partial class App : Application
{
    private static Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 单实例：重复启动直接退出，避免托盘出现多个图标
        _mutex = new Mutex(true, @"Global\PriceTicker_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        // 支持 --minimized 参数：开机自启时静默到托盘
        bool minimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        var mw = new MainWindow();
        mw.Show();
        if (minimized) mw.HideToTray();
    }
}

