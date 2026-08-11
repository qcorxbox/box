using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Public.Connection;

/// <summary>
/// 布吉岛影子端「按 MASS 逻辑」的本地会话中继（Q盒 自己实现的桥，不依赖 MASS 子进程、不注入白端）。
///
/// 架构（对齐 MASS 的本地代理模型）：
///   1) Q盒 在本机监听 <see cref="ListenHost"/>:<see cref="ListenPort"/>（默认 127.0.0.1:25565）；
///   2) 白端（影子端）被 Q盒 以「服务器地址=127.0.0.1:25565」拉起，于是它的所有流量都先到本中继；
///   3) 本中继把白端连到真实服 <see cref="UpstreamHost"/>:<see cref="UpstreamPort"/>（pc.bjdmc.net:25565），
///      透明中转，白端完成登录 → 占住账号（单号限制下这一步是关键）；
///   4) 玩家的真实客户端（自己的 PCL/官方启动器）也连 127.0.0.1:25565；
///      在「上游就绪 + 最小握手窗口 <see cref="HandoffSeconds"/>」后，本中继把本地侧从白端切到玩家端，
///      玩家端即复用白端那份已认证会话进服——玩家无需再登录、不占第二个号。
///
/// 关键点：上游（到真实服的）TCP 连接始终由 Q盒 持有并认证；白端只是「登录壳」，握手完成后本地侧
/// 换成玩家端即可，服务器看到的仍是同一个已登录会话。整个过程 Q盒 只在 TCP 层做字节中转，
/// 不触碰白端进程内存（规避注入类封号风险），也不调用 MASS。
///
/// 与旧 <see cref="RelaySanitizeBridge"/>（25567 防崩桥）的区别：本中继是 25565 处的【会话接管】桥，
/// 用于「单号占号 + 玩家复用」场景；25567 桥是给 1.20.6 白端画面喂给 26.2 玩家端时丢掉会崩的包。
/// </summary>
public sealed class MatrixShadowProxy : IDisposable {
    private readonly string _listenHost;
    private readonly int _listenPort;
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly int _handoffSeconds;
    private readonly int _bufferSize;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    // 上游（到真实服）连接，由白端握手阶段建立并一直持有
    private TcpClient? _upstream;
    private DateTime _upstreamReadyUtc = DateTime.MaxValue;

    // 当前「本地侧」：先白端、握手后换成玩家端
    private TcpClient? _activeLocal;
    private readonly object _localLock = new();

    private bool _playerHandedOff;

    private readonly TaskCompletionSource _readyTcs = new();

    /// <summary>本地监听地址（默认 127.0.0.1）。</summary>
    public string ListenHost => _listenHost;
    /// <summary>本地监听端口（默认 25565）。</summary>
    public int ListenPort => _listenPort;
    /// <summary>上游真实服地址（如 pc.bjdmc.net）。</summary>
    public string UpstreamHost => _upstreamHost;
    /// <summary>上游真实服端口（默认 25565）。</summary>
    public int UpstreamPort => _upstreamPort;

    /// <summary>
    /// 构造一个布吉岛影子端本地中继。
    /// </summary>
    /// <param name="listenHost">本地监听主机（默认 127.0.0.1）。</param>
    /// <param name="listenPort">本地监听端口（默认 25565）。</param>
    /// <param name="upstreamHost">真实服主机（如 pc.bjdmc.net）。</param>
    /// <param name="upstreamPort">真实服端口（默认 25565）。</param>
    /// <param name="handoffSeconds">白端登录后、允许玩家端接管的最小等待秒数（默认 12）。</param>
    /// <param name="bufferSize">中转缓冲（默认 16KB）。</param>
    public MatrixShadowProxy(
        string listenHost,
        int listenPort,
        string upstreamHost,
        int upstreamPort,
        int handoffSeconds = 12,
        int bufferSize = 16384) {
        _listenHost = listenHost ?? "127.0.0.1";
        _listenPort = listenPort;
        _upstreamHost = upstreamHost ?? throw new ArgumentNullException(nameof(upstreamHost));
        _upstreamPort = upstreamPort;
        _handoffSeconds = Math.Max(0, handoffSeconds);
        _bufferSize = Math.Max(1024, bufferSize);
    }

    /// <summary>异步等待本地监听就绪（开始 Accept 循环）。</summary>
    public Task Ready => _readyTcs.Task;

    /// <summary>是否已开始监听。</summary>
    public bool IsListening => _listener != null;

    /// <summary>启动监听与接受循环（非阻塞）。</summary>
    public void Start() {
        if (_listener != null) {
            return; // 已在运行
        }
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IPAddress ip = IPAddress.Loopback;
        if (!string.IsNullOrWhiteSpace(_listenHost) && !_listenHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)) {
            IPAddress.TryParse(_listenHost, out ip);
        }
        if (ip == null) {
            ip = IPAddress.Loopback;
        }

        _listener = new TcpListener(ip, _listenPort);
        _listener.Start();
        Log.Information("[影子代理] 本地中继已启动，监听 {0}:{1} → 上游 {2}:{3}",
            _listenHost, _listenPort, _upstreamHost, _upstreamPort);
        _readyTcs.TrySetResult();

        _ = AcceptLoopAsync(token);
    }

    private async Task AcceptLoopAsync(CancellationToken token) {
        try {
            while (!token.IsCancellationRequested) {
                TcpClient client;
                try {
                    client = await _listener!.AcceptTcpClientAsync(token);
                } catch (OperationCanceledException) {
                    break;
                } catch (ObjectDisposedException) {
                    break;
                } catch (Exception ex) {
                    Log.Warning("[影子代理] Accept 异常（已忽略）：{0}", ex.Message);
                    break;
                }

                var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
                if (_activeLocal == null) {
                    // 第一个连接 = 白端（影子端）：建立上游并全双工中转
                    Log.Information("[影子代理] 收到白端连接 {0}，正在建立到真实服的上游连接…", remote);
                    _ = RelayShadowAsync(client, token);
                } else if (!_playerHandedOff) {
                    // 第二个连接 = 玩家端：等待握手窗口后接管
                    Log.Information("[影子代理] 收到玩家端连接 {0}，等待会话接管窗口（{1}s）…", remote, _handoffSeconds);
                    _ = RelayPlayerAsync(client, token);
                } else {
                    // 已接管后多余的客户端：拒绝，避免抢占唯一会话
                    Log.Warning("[影子代理] 会话已被玩家端接管，拒绝额外连接 {0}", remote);
                    try { client.Close(); } catch { /* ignore */ }
                }
            }
        } finally {
            Log.Information("[影子代理] 接受循环结束");
        }
    }

    private async Task RelayShadowAsync(TcpClient shadow, CancellationToken token) {
        // 建立到真实服的上游连接
        TcpClient? upstream = null;
        try {
            upstream = new TcpClient();
            await upstream.ConnectAsync(_upstreamHost, _upstreamPort, token);
            _upstream = upstream;
            _upstreamReadyUtc = DateTime.UtcNow;
            Log.Information("[影子代理] 上游已连真实服 {0}:{1}，白端开始登录占号…", _upstreamHost, _upstreamPort);
        } catch (Exception ex) {
            Log.Error("[影子代理] 连真实服失败：{0}", ex.Message);
            try { shadow.Close(); } catch { /* ignore */ }
            return;
        }

        // 本地侧 = 白端
        lock (_localLock) {
            _activeLocal = shadow;
        }

        // 两个方向并发中转：白端→上游、上游→白端（activeLocal）
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var toUp = Task.Run(() => CopyAsync(shadow, upstream, "白端→上游", cts.Token));
        var toLocal = Task.Run(() => CopyToActiveLocalAsync(upstream, "上游→白端", cts.Token));

        // 任一侧断开即结束本会话
        var completed = await Task.WhenAny(toUp, toLocal);
        cts.Cancel();
        try { await Task.WhenAll(toUp, toLocal); } catch { /* ignore */ }

        // 白端会话结束（登录壳断开）：若尚未接管，清场；玩家接管后白端断开是正常流程
        if (!_playerHandedOff) {
            Log.Warning("[影子代理] 白端在玩家接管前断开，上游会话结束");
        } else {
            Log.Information("[影子代理] 白端登录壳已退出（玩家端已接管会话）");
        }
        try { upstream.Close(); } catch { /* ignore */ }
        _upstream = null;
    }

    private async Task RelayPlayerAsync(TcpClient player, CancellationToken token) {
        // 等待上游就绪 + 最小握手窗口（确保白端已完成登录占号）
        var waited = 0;
        while (!token.IsCancellationRequested) {
            var upstreamOk = _upstream != null && _upstream.Connected;
            var windowOk = (DateTime.UtcNow - _upstreamReadyUtc).TotalSeconds >= _handoffSeconds;
            if (upstreamOk && windowOk) {
                break;
            }
            if (!upstreamOk && _upstream == null) {
                // 上游根本没起来（白端没连上/连服失败）——放弃
                Log.Error("[影子代理] 上游会话未建立，玩家端无法接管");
                try { player.Close(); } catch { /* ignore */ }
                return;
            }
            await Task.Delay(250, token);
            waited += 250;
            if (waited > 60000) {
                Log.Error("[影子代理] 等待握手窗口超时（60s），玩家端放弃接管");
                try { player.Close(); } catch { /* ignore */ }
                return;
            }
        }

        if (token.IsCancellationRequested) {
            try { player.Close(); } catch { /* ignore */ }
            return;
        }

        // 接管：本地侧从白端切到玩家端，关闭白端（登录壳）
        TcpClient? oldLocal = null;
        lock (_localLock) {
            oldLocal = _activeLocal;
            _activeLocal = player;
            _playerHandedOff = true;
        }
        if (oldLocal != null) {
            try { oldLocal.Close(); } catch { /* ignore */ }
        }
        Log.Information("[影子代理] 玩家端已接管白端会话，开始经 127.0.0.1:{0} 进服", _listenPort);

        // 玩家端→上游 中转（上游→玩家端 已由 CopyToActiveLocalAsync 承接，因为 activeLocal 已切换）
        try {
            await CopyAsync(player, _upstream!, "玩家端→上游", token);
        } catch (Exception ex) {
            Log.Warning("[影子代理] 玩家端→上游 中转结束：{0}", ex.Message);
        } finally {
            // 玩家端断开 → 整个会话结束，关上游
            try { _upstream?.Close(); } catch { /* ignore */ }
            _upstream = null;
        }
    }

    /// <summary>从 <paramref name="src"/> 读、写到 <paramref name="dst"/>（固定两端）。</summary>
    private async Task CopyAsync(TcpClient src, TcpClient dst, string label, CancellationToken token) {
        var buf = new byte[_bufferSize];
        try {
            using var s = src.GetStream();
            using var d = dst.GetStream();
            while (!token.IsCancellationRequested) {
                var n = await s.ReadAsync(buf, token);
                if (n == 0) {
                    break; // 对端关闭
                }
                await d.WriteAsync(buf.AsMemory(0, n), token);
                await d.FlushAsync(token);
            }
        } catch (OperationCanceledException) {
            // 正常取消
        } catch (Exception ex) {
            Log.Debug("[影子代理] 中转({0})结束：{1}", label, ex.Message);
        }
    }

    /// <summary>从上游读，写向「当前 activeLocal」（握手后自动变成玩家端）。</summary>
    private async Task CopyToActiveLocalAsync(TcpClient upstream, string label, CancellationToken token) {
        var buf = new byte[_bufferSize];
        try {
            using var u = upstream.GetStream();
            while (!token.IsCancellationRequested) {
                var n = await u.ReadAsync(buf, token);
                if (n == 0) {
                    break;
                }
                TcpClient? local;
                lock (_localLock) {
                    local = _activeLocal;
                }
                if (local != null && local.Connected) {
                    try {
                        var ls = local.GetStream();
                        await ls.WriteAsync(buf.AsMemory(0, n), token);
                        await ls.FlushAsync(token);
                    } catch (Exception ex) {
                        Log.Debug("[影子代理] 写本地侧失败（{0}）：{1}", label, ex.Message);
                        break;
                    }
                }
            }
        } catch (OperationCanceledException) {
            // 正常取消
        } catch (Exception ex) {
            Log.Debug("[影子代理] 中转({0})结束：{1}", label, ex.Message);
        }
    }

    /// <summary>停止监听并关闭所有连接。</summary>
    public void Stop() {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _listener?.Stop(); } catch { /* ignore */ }
        try { _upstream?.Close(); } catch { /* ignore */ }
        try {
            lock (_localLock) {
                _activeLocal?.Close();
            }
        } catch { /* ignore */ }
        _listener = null;
        Log.Information("[影子代理] 已停止");
    }

    public void Dispose() {
        Stop();
        _cts?.Dispose();
    }
}
