# PriceTicker

一个轻量级的 Windows 桌面加密货币实时价格小部件，基于 WPF (.NET 8) 开发。以悬浮窗形式常驻屏幕右下角，支持最小化到系统托盘、开机自启、多币种与多数据源切换。

## 功能特性

- **悬浮小窗**：无边框圆角窗口，常驻置顶，可拖动；关闭/最小化即收纳到托盘
- **实时价格推送**：以 WebSocket 为主要数据通道，REST 接口用于初始化与断线兜底
- **多数据源切换**：
  - **Gate**（国内可直连，默认）
  - **欧易 OKX**（国内可直连）
  - **币安 Binance**（需代理）
- **多币种切换**：右键币种标签即可切换，内置 BTC / ETH / BNB / SOL / XRP / ADA / DOGE / AVAX / LINK / TRX / DOT / LTC / ATOM / NEAR / MATIC 等 U 本位合约
- **涨跌可视化**：价格根据上行 / 下行以柔和的绿 / 红色高亮
- **交易窗口提示**：可交易窗口（每分钟前 30 秒）与不可交易窗口以醒目方式区分，托盘「提示样式」子菜单单选切换；支持「边框色(绿/红)」与「背景色(黑/白)」两种样式，均附带 30 秒倒计时。默认关闭，选择持久化到注册表
- **状态指示**：左上角圆点实时反映连接状态（实时推送 / REST 兜底 / 断开）
- **系统托盘**：原生 Win32 托盘图标（不依赖 WinForms），右键菜单含显示窗口、开机自启、提示样式、数据源切换、退出
- **开机自启**：通过注册表 `HKCU\...\Run` 实现，支持 `--minimized` 参数静默启动到托盘
- **单实例**：通过全局 Mutex 防止多开
- **全局快捷键**：`Ctrl+Shift+Q` 退出应用（窗口隐藏到托盘时也可触发）

## 技术栈

- **平台**：.NET 8 / WPF / Windows
- **语言**：C# 12
- **实时通信**：`System.Net.WebSockets.ClientWebSocket`
- **JSON 解析**：`System.Text.Json`（含 `Utf8JsonReader` 零分配解析）
- **UI**：手写 XAML，无第三方 UI 库

## 项目结构

```
PriceTicker/
├── App.xaml / App.xaml.cs     # 应用入口、单实例与启动参数处理
├── MainWindow.xaml(.cs)       # 悬浮窗 UI 与交互、托盘、热键、自启
├── Services/
│   └── PriceService.cs        # 价格服务基类与各数据源实现
├── AssemblyInfo.cs
├── PriceTicker.csproj
└── app.ico
```

## 数据源实现说明

`PriceService` 为抽象基类，定义了 WebSocket 主链路 + REST 兜底 + 心跳处理的通用流程，各数据源只需实现：

- `WsUrl` / `RestUrl`：连接地址
- `OnConnectedAsync`：连接建立后的回调（如发送订阅消息）
- `ParseRestPrice` / `ParseWsPrice`：解析 REST / WebSocket 数据
- `GetPongMessage`：服务端心跳回复（可选）

| 数据源 | WebSocket | 需代理 |
| --- | --- | --- |
| Gate.io | `wss://fx-ws.gateio.ws/v4/ws/usdt` | 否 |
| OKX | `wss://ws.okx.com:8443/ws/v5/public` | 否 |
| Binance | `wss://fstream.binance.com/ws/{symbol}@trade` | 是 |

> Gate 为直连源，客户端显式绕过系统代理（`UseProxy=false`），无论程序启动时代理状态如何、之后是否开关代理或切换数据源，都能直连取数，无需重启程序。

## 构建与运行

### 前置要求
- .NET 8 SDK（Windows）
- 目标平台：win-x64

### 命令行
```bash
# 还原依赖并运行
dotnet run -c Release

# 发布为单文件 exe（含运行时，无需安装 .NET）
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\dist
```

发布产物位于 `dist/` 下，双击 `PriceTicker.exe` 即可运行。

## 使用说明

- **切换币种**：右键顶部币种标签 → 选择目标币种
- **切换数据源**：右键托盘图标 → 数据源 → 选择
- **交易窗口提示**：右键托盘图标 → 提示样式 → 选择「无提示 / 边框色 / 背景色」
- **最小化到托盘**：点击窗口标题栏的 `—` 或 `✕`
- **显示窗口**：双击托盘图标，或右键托盘 → 显示窗口
- **开机自启**：右键托盘 → 勾选「开机自启」
- **退出**：右键托盘 → 退出，或按 `Ctrl+Shift+Q`

## 许证

本项目仅供学习交流使用。
