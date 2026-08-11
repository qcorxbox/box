using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Public;

/// <summary>
/// 中继模式「防崩桥」：监听 matrix_relay_bridge_port（默认 25567），每个玩家连接上游连 DLL 中继的 25565。
/// 在把 1.20.6 客户端包喂给 26.2 玩家端前，按 matrix_relay_drop_packets 丢弃会崩的包（默认 set_entity_data=89、transfer=129）。
/// DLL 仍在链路中（白端侧真正中继），本桥只做一层「防崩补丁」。玩家端请连 127.0.0.1:25567 而非 25565。
/// </summary>
public static class RelaySanitizeBridge {
    private static CancellationTokenSource? _cts;
    private static Task? _loop;

    public static void StartIfRelay() {
        if (!NirvanaConfig.GetValue("matrix_relay_mode", () => true)) return;

        // 【无影子端模式】不启动防崩桥：桥的上游固定是「白端内 DLL 的 25565」，
        // 没有影子端时那个上游根本不存在，桥启动后每个玩家连接都会连不上上游而立刻断开，
        // 表现就是用户实测的「25567 上不去」。无影子端模式下玩家端直连被注入客户端的 25565。
        if (NirvanaConfig.GetValue("matrix_no_shadow", () => true)) {
            Log.Warning("[中继桥] 无影子端模式已开启，跳过启动 25567 防崩桥（玩家端请直连被注入客户端的 127.0.0.1:25565）");
            return;
        }

        if (_loop != null && !_loop.IsCompleted) {
            Log.Warning("[中继桥] 已在运行，跳过重复启动");
            return;
        }
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
        var bridgePort = NirvanaConfig.GetValue("matrix_relay_bridge_port", () => 25567);
        Log.Warning("[中继桥] 防崩桥已启动。中继模式下，玩家端请连 127.0.0.1:{0}（桥上游连 DLL 25565，丢弃会崩包）", bridgePort);
    }

    public static void Stop() {
        try { _cts?.Cancel(); _loop?.Wait(2000); } catch { }
        _cts = null; _loop = null;
    }

    private static HashSet<int> ParseDropIds() {
        var s = NirvanaConfig.GetValue("matrix_relay_drop_packets", () => "89,129");
        var set = new HashSet<int>();
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            if (int.TryParse(part.Trim(), out var id) && id >= 0) set.Add(id);
        }
        if (set.Count == 0) { set.Add(89); set.Add(129); }
        return set;
    }

    private static async Task RunLoopAsync(CancellationToken ct) {
        int bridgePort = NirvanaConfig.GetValue("matrix_relay_bridge_port", () => 25567);
        const string upstreamHost = "127.0.0.1";
        const int upstreamPort = 25565; // 第三方中继 DLL 的 B 侧中继端口
        var dropIds = ParseDropIds();
        TcpListener? listener = null;
        try {
            listener = new TcpListener(IPAddress.Any, bridgePort);
            listener.Start();
        } catch (Exception ex) {
            Log.Error("[中继桥] 监听 0.0.0.0:{0} 失败：{1}", bridgePort, ex.Message);
            return;
        }
        Log.Warning("[中继桥] 监听 0.0.0.0:{0} 成功，上游={1}:{2}，丢弃客户端包 id={3}", bridgePort, upstreamHost, upstreamPort, string.Join(",", dropIds));
        try {
            while (!ct.IsCancellationRequested) {
                TcpClient player;
                try {
                    player = await listener.AcceptTcpClientAsync(ct);
                } catch (OperationCanceledException) {
                    break;
                } catch (Exception ex) {
                    Log.Warning("[中继桥] Accept 异常：{0}", ex.Message);
                    break;
                }
                _ = Task.Run(() => HandlePlayerAsync(player, upstreamHost, upstreamPort, dropIds, ct), ct);
            }
        } finally {
            try { listener.Stop(); } catch { }
        }
    }

    private static async Task HandlePlayerAsync(TcpClient player, string upstreamHost, int upstreamPort, HashSet<int> dropIds, CancellationToken ct) {
        player.NoDelay = true;
        TcpClient? upstream = null;
        // 上游（DLL 25565）可能尚未就绪，重试连接
        for (int i = 0; i < 120 && !ct.IsCancellationRequested; i++) {
            try {
                upstream = new TcpClient();
                await upstream.ConnectAsync(upstreamHost, upstreamPort, ct);
                break;
            } catch {
                try { upstream?.Close(); } catch { }
                upstream = null;
                await Task.Delay(500, ct);
            }
        }
        if (upstream == null) {
            Log.Warning("[中继桥] 上游(DLL 25565)连接失败，关闭玩家连接");
            try { player.Close(); } catch { }
            return;
        }
        upstream.NoDelay = true;
        try {
            using (player)
            using (upstream) {
                var ps = player.GetStream();
                var us = upstream.GetStream();
                var t1 = PumpSanitizeAsync(us, ps, dropIds);
                var t2 = PumpRawAsync(ps, us, ct);
                await Task.WhenAny(t1, t2);
            }
        } catch (Exception ex) {
            Log.Warning("[中继桥] 玩家会话结束：{0}", ex.Message);
        }
    }

    // 上游→玩家：解析帧，丢弃 dropIds 中的包（防崩），其余原样转发
    private static async Task PumpSanitizeAsync(NetworkStream from, NetworkStream to, HashSet<int> dropIds) {
        try {
            while (true) {
                int len = await ReadVarIntAsync(from, CancellationToken.None);
                if (len < 0) return;
                if (len > 32 << 20) return; // 非法/超界，断开
                var payload = new byte[len];
                int got = 0;
                while (got < len) {
                    int r = await from.ReadAsync(payload, got, len - got, CancellationToken.None);
                    if (r == 0) return;
                    got += r;
                }
                int id = ReadVarIntFromBuffer(payload, out _);
                if (dropIds.Contains(id)) {
                    continue; // 丢弃会崩的包，不转发
                }
                WriteVarInt(to, len);
                await to.WriteAsync(payload, 0, len, CancellationToken.None);
            }
        } catch {
            // 连接关闭
        }
    }

    // 玩家→上游：原样透传（玩家经 VFP 发出的已是 1.20.6 协议字节，无需处理）
    private static async Task PumpRawAsync(NetworkStream from, NetworkStream to, CancellationToken ct) {
        var buf = new byte[1 << 16];
        try {
            while (true) {
                int r = await from.ReadAsync(buf, 0, buf.Length, ct);
                if (r == 0) return;
                await to.WriteAsync(buf, 0, r, ct);
            }
        } catch {
            // 连接关闭
        }
    }

    private static async ValueTask<int> ReadVarIntAsync(NetworkStream s, CancellationToken ct) {
        int num = 0, read = 0;
        var one = new byte[1];
        while (read < 5) {
            int r = await s.ReadAsync(one, 0, 1, ct);
            if (r == 0) return -1;
            int b = one[0];
            num |= (b & 0x7F) << (7 * read);
            read++;
            if ((b & 0x80) == 0) break;
        }
        return num;
    }

    private static void WriteVarInt(NetworkStream s, int value) {
        while (true) {
            int b = value & 0x7F;
            value >>= 7;
            if (value != 0) {
                s.WriteByte((byte)(b | 0x80));
            } else {
                s.WriteByte((byte)b);
                break;
            }
        }
    }

    private static int ReadVarIntFromBuffer(byte[] buf, out int bytesRead) {
        int num = 0, read = 0;
        while (read < buf.Length && read < 5) {
            int b = buf[read];
            num |= (b & 0x7F) << (7 * read);
            read++;
            if ((b & 0x80) == 0) break;
        }
        bytesRead = read;
        return num;
    }
}
