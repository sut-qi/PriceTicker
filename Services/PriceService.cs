using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace PriceTicker.Services;

/// <summary>价格数据源。</summary>
public enum PriceSource { Binance, Okx, Gate }

/// <summary>
/// 价格获取服务基类：以 WebSocket 实时推送为主，REST 接口用于初始价格与断线兜底。
/// </summary>
public abstract class PriceService : IDisposable
{
    protected readonly string Symbol;
    protected HttpClient Http { get; }
    private ClientWebSocket? _ws;
    private CancellationTokenSource _cts = new();
    private Task? _receiveTask;
    private Task? _fallbackTask;
    private readonly object _fallbackLock = new();
    private bool _wsConnected;
    private bool _disposed;
    private readonly bool _useSystemProxy;

    public decimal LastPrice { get; protected set; }
    public DateTime LastUpdateTime { get; protected set; }

    public event EventHandler<(decimal Price, DateTime Time)>? PriceUpdated;
    public event EventHandler<string>? StatusChanged;

    protected PriceService(string symbol, bool useSystemProxy = true)
    {
        Symbol = symbol.ToUpperInvariant();
        _useSystemProxy = useSystemProxy;
        // 显式构造 handler：直连源(useSystemProxy=false)完全绕过系统代理，
        // 避免 .NET 进程级缓存 HttpClient.DefaultProxy 把"启动时的代理状态"锁定，导致之后开关代理/切换源后仍走旧代理
        var handler = new SocketsHttpHandler { UseProxy = useSystemProxy };
        Http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    protected abstract string WsUrl { get; }
    protected abstract string RestUrl { get; }
    /// <summary>WebSocket 连接建立后回调（OKX 用于发送订阅消息，币安无需操作）。</summary>
    protected abstract Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct);
    protected abstract decimal? ParseRestPrice(string json);
    protected abstract decimal? ParseWsPrice(ReadOnlySpan<byte> data);

    /// <summary>应用层心跳回复（服务端发 ping 时回 pong，无心跳机制返回 null）。</summary>
    protected virtual byte[]? GetPongMessage() => null;

    /// <summary>接收数据超时（秒）：WS 已连接但持续此时长未收到任何帧（含心跳）则视为假死，主动断开重连。
    /// 币安无服务端 ping 且合约交易频繁，可用较短阈值；OKX/Gate 有服务端 ping，需大于 ping 间隔。</summary>
    protected virtual int ReceiveTimeoutSeconds => 30;

    protected void RaisePrice(decimal price)
    {
        LastPrice = price;
        LastUpdateTime = DateTime.Now;
        PriceUpdated?.Invoke(this, (price, LastUpdateTime));
    }

    protected void RaiseStatus(string s) => StatusChanged?.Invoke(this, s);

    /// <summary>按数据源创建对应服务实例。</summary>
    public static PriceService Create(PriceSource source, string symbol) => source switch
    {
        PriceSource.Okx => new OkxPriceService(symbol),
        PriceSource.Gate => new GatePriceService(symbol),
        _ => new BinancePriceService(symbol),
    };

    public async Task StartAsync()
    {
        // 并行启动 WebSocket 与初始 REST 拉取：WS 立即开始握手，避免 REST 阻塞导致切换后首屏数据迟迟不到
        _receiveTask = Task.Run(WebSocketLoopAsync);
        await FetchRestAsync().ConfigureAwait(false);
    }

    private async Task FetchRestAsync()
    {
        try
        {
            using var resp = await Http.GetAsync(RestUrl, _cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
            var price = ParseRestPrice(json);
            if (price.HasValue) RaisePrice(price.Value);
            RaiseStatus("已获取价格 (REST)");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            RaiseStatus($"REST 请求失败: {ex.Message}");
        }
    }

    private async Task WebSocketLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _ws = new ClientWebSocket();
                // 直连源绕过系统代理（与 HttpClient 保持一致）
                if (!_useSystemProxy) _ws.Options.Proxy = new WebProxy();
                // 连接 watchdog：10s 内必须完成握手，否则视为连接失败，触发兜底
                // （避免代理完成 TCP/HTTP 升级但 WS 握手悬挂导致整个循环卡死）
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await _ws.ConnectAsync(new Uri(WsUrl), connectCts.Token).ConfigureAwait(false);
                }
                _wsConnected = true;
                RaiseStatus("WebSocket 已连接 (实时推送)");
                await OnConnectedAsync(_ws, _cts.Token).ConfigureAwait(false);
                await ReceiveLoopAsync(_ws).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (OperationCanceledException)
            {
                // 来自 connectCts 的超时取消（10s 未完成握手）
                RaiseStatus("WebSocket 连接超时 (10s)，启用 HTTP 兜底");
            }
            catch (Exception ex)
            {
                RaiseStatus($"WebSocket 断开: {ex.Message}，启用 HTTP 兜底");
            }
            finally
            {
                _wsConnected = false;
                _ws?.Dispose();
                _ws = null;
            }

            if (_cts.IsCancellationRequested) break;

            EnsureFallback();

            try { await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void EnsureFallback()
    {
        lock (_fallbackLock)
        {
            if (_fallbackTask == null || _fallbackTask.IsCompleted)
                _fallbackTask = Task.Run(FallbackPollLoopAsync);
        }
    }

    /// <summary>WebSocket 断线期间，用 REST 轮询兜底，直到 WebSocket 恢复。</summary>
    private async Task FallbackPollLoopAsync()
    {
        while (!_cts.IsCancellationRequested && !_wsConnected)
        {
            await FetchRestAsync().ConfigureAwait(false);
            try { await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (!_cts.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                // 数据 watchdog：持续 ReceiveTimeoutSeconds 未收到任何帧（含心跳）则视为连接假死
                // （代理可能让握手成功但不透传数据帧，导致 ReceiveAsync 无限阻塞、兜底又不启动）
                using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                receiveCts.CancelAfter(TimeSpan.FromSeconds(ReceiveTimeoutSeconds));
                try
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), receiveCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    // 仅超时（非外部取消）：主动断开，由 WebSocketLoopAsync 的 finally/EnsureFallback 接管重连+兜底
                    RaiseStatus($"WebSocket {ReceiveTimeoutSeconds} 秒未收到数据，疑似假死，主动断开重连");
                    return;
                }
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", _cts.Token).ConfigureAwait(false); } catch { }
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var buf = ms.GetBuffer();
            int len = (int)ms.Length;

            // OKX 应用层心跳：服务端发 {"event":"ping"}，需回 {"event":"pong"}（币安无此机制，不会触发）
            if (IsPingMessage(buf, len))
            {
                var pong = GetPongMessage();
                if (pong != null)
                {
                    try { await ws.SendAsync(pong, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false); } catch { }
                }
                continue;
            }

            var price = ParseWsPrice(buf.AsSpan(0, len));
            if (price.HasValue) RaisePrice(price.Value);
        }
    }

    private static bool IsPingMessage(byte[] buf, int len) => buf.AsSpan(0, len).IndexOf("ping\""u8) >= 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        Http.Dispose();
        _cts.Dispose();
    }
}

/// <summary>币安 U 本位合约数据源。需代理访问。</summary>
public sealed class BinancePriceService : PriceService
{
    public BinancePriceService(string symbol) : base(symbol) { }

    protected override string WsUrl => $"wss://fstream.binance.com/ws/{Symbol.ToLowerInvariant()}@trade";
    protected override string RestUrl => $"https://fapi.binance.com/fapi/v1/ticker/price?symbol={Symbol}";
    protected override Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct) => Task.CompletedTask;

    // 币安 raw stream 无服务端 ping，且 top 合约交易频繁，10 秒收不到任何帧即可判定为假死
    protected override int ReceiveTimeoutSeconds => 10;

    protected override decimal? ParseRestPrice(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.String)
                return decimal.Parse(p.GetString()!, NumberStyles.Any, CultureInfo.InvariantCulture);
        }
        catch { }
        return null;
    }

    protected override decimal? ParseWsPrice(ReadOnlySpan<byte> data)
    {
        try
        {
            var reader = new Utf8JsonReader(data);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("p"u8))
                {
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        return decimal.Parse(reader.ValueSpan, NumberStyles.Any, CultureInfo.InvariantCulture);
                }
            }
        }
        catch { }
        return null;
    }
}

/// <summary>欧易（OKX）合约数据源。国内可直连，无需代理。</summary>
public sealed class OkxPriceService : PriceService
{
    private readonly string _instId; // 例如 ETH-USDT-SWAP

    public OkxPriceService(string symbol) : base(symbol)
    {
        // 币安符号 ETHUSDT → OKX 合约 instId ETH-USDT-SWAP
        var s = Symbol;
        _instId = s.EndsWith("USDT", StringComparison.OrdinalIgnoreCase)
            ? $"{s[..^4]}-USDT-SWAP"
            : s;
    }

    protected override string WsUrl => "wss://ws.okx.com:8443/ws/v5/public";
    protected override string RestUrl => $"https://www.okx.com/api/v5/market/ticker?instId={_instId}";

    protected override async Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct)
    {
        // OKX 需主动发送订阅消息
        var sub = $"{{\"op\":\"subscribe\",\"args\":[{{\"channel\":\"tickers\",\"instId\":\"{_instId}\"}}]}}";
        var bytes = Encoding.UTF8.GetBytes(sub);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    protected override byte[]? GetPongMessage() => Encoding.UTF8.GetBytes("{\"event\":\"pong\"}");

    protected override decimal? ParseRestPrice(string json)
    {
        // {"code":"0","data":[{"last":"1921.82","open24h":"...","ts":"..."}]}
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
            {
                if (data[0].TryGetProperty("last", out var last) && last.ValueKind == JsonValueKind.String)
                    return decimal.Parse(last.GetString()!, NumberStyles.Any, CultureInfo.InvariantCulture);
            }
        }
        catch { }
        return null;
    }

    protected override decimal? ParseWsPrice(ReadOnlySpan<byte> data)
    {
        // 推送: {"arg":{...},"data":[{"last":"1921.82","lastSz":"...","open24h":"...","ts":"..."}]}
        try
        {
            var reader = new Utf8JsonReader(data);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("last"u8))
                {
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        return decimal.Parse(reader.ValueSpan, NumberStyles.Any, CultureInfo.InvariantCulture);
                }
            }
        }
        catch { }
        return null;
    }
}

/// <summary>Gate.io 现货数据源。国内可直连，无需代理。</summary>
public sealed class GatePriceService : PriceService
{
    private readonly string _pair; // 例如 ETH_USDT

    public GatePriceService(string symbol) : base(symbol, useSystemProxy: false)
    {
        // ETHUSDT → ETH_USDT
        var s = Symbol;
        _pair = s.EndsWith("USDT", StringComparison.OrdinalIgnoreCase)
            ? $"{s[..^4]}_USDT"
            : s;
    }

    protected override string WsUrl => "wss://fx-ws.gateio.ws/v4/ws/usdt";
    protected override string RestUrl => $"https://api.gateio.ws/api/v4/futures/usdt/tickers?contract={_pair}";

    protected override async Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct)
    {
        // Gate.io v4：发送订阅消息
        var sub = $"{{\"time\":{DateTimeOffset.UtcNow.ToUnixTimeSeconds()},\"channel\":\"futures.trades\",\"event\":\"subscribe\",\"payload\":[\"{_pair}\"]}}";
        var bytes = Encoding.UTF8.GetBytes(sub);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        // Gate.io 要求客户端主动维持心跳：每 10 秒发 ping，否则 30 秒后服务端断开
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    if (ws.State != WebSocketState.Open) break;
                    var ping = Encoding.UTF8.GetBytes($"{{\"time\":{DateTimeOffset.UtcNow.ToUnixTimeSeconds()},\"channel\":\"futures.ping\"}}");
                    await ws.SendAsync(ping, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }, ct);
    }

    protected override byte[]? GetPongMessage() => Encoding.UTF8.GetBytes("{\"time\":0,\"channel\":\"futures.pong\"}");

    protected override decimal? ParseRestPrice(string json)
    {
        // [{"contract":"ETH_USDT","last":"1922.89","mark_price":"...","funding_rate":"...",...}]
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                if (doc.RootElement[0].TryGetProperty("last", out var last) && last.ValueKind == JsonValueKind.String)
                    return decimal.Parse(last.GetString()!, NumberStyles.Any, CultureInfo.InvariantCulture);
            }
        }
        catch { }
        return null;
    }

    protected override decimal? ParseWsPrice(ReadOnlySpan<byte> data)
    {
        // 推送: {"time":...,"channel":"futures.trades","event":"update","result":{"size":...,"id":...,"price":"1924.24","contract":"ETH_USDT"}}
        try
        {
            var reader = new Utf8JsonReader(data);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("price"u8))
                {
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        return decimal.Parse(reader.ValueSpan, NumberStyles.Any, CultureInfo.InvariantCulture);
                }
            }
        }
        catch { }
        return null;
    }
}
