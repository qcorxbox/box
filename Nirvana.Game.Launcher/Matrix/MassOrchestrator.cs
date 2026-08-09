using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Nirvana.Common;
using Nirvana.Common.Entities.Login;
using Nirvana.WPFLauncher.Entities.Pc4399;
using Serilog;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// MASS 后端编排器（"完全调用 MASS 功能"方案 A：子进程编排 + 复制粘贴发行）。
///
/// 背景：MASS 是 DNGuard HVM 企业版保护的自包含 .NET8 WinUI3 应用，其影子端 / 本地代理 /
/// 原生协议 / SAuth 握手全部藏在加密 HVM 伪码里，只有在 MASS 自身进程（已加载
/// <c>Mass.Runtime64.dll</c> HVM 引擎且通过授权/完整性校验）内才会执行。进程内反射调用
/// (<c>StartNetJavaGameAsync</c> 等) 会命中 <c>throw "DNGuard Runtime library not loaded!"</c> 桩，
/// 因此无法在 Q盒 进程内直接调用；唯一稳健路径是把 MASS 作为子进程整体驱动。
///
/// 本编排器职责：
///   1) 定位 MASS 发行版（优先 Q盒 自带 <c>resources/mass</c>，其次配置 <c>mass_install_path</c>，
///      最后回退 <c>%USERPROFILE%\Downloads\Mass.WinUI</c>）；
///   2) 用 Q盒 当前登录账号 + SAuth 预写 MASS 的 <c>data/settings.json</c>（<c>auto_login</c>），
///      使 MASS 起来后自动登录、复用 Q盒 的账号状态（"完全复制粘贴"账号）；
///   3) 隐藏/最小化启动 <c>Mass.WinUI.exe</c> 子进程（受配置控制）；
///   4) 等待 MASS 拉起本地代理端口（默认 127.0.0.1:25565）就绪；
///   5) 交回 Q盒 现有流程：检测经代理进服的客户端并注入 QBoxHook（叠加聊天等自有功能）。
///
/// 说明：MASS 为 GUI 应用，无公开 CLI，"启动具体服务器"这一步在完全无人值守下可能仍需
/// 一次界面点击（见 <c>WindowMode</c>）。本编排器把可自动化的部分（定位/账号写入/进程管理/
/// 代理探测/注入）全部自动化，并预留后续 UI 自动化或 MASS 启动参数的接线点。
/// </summary>
public static class MassOrchestrator {
    // ---- 配置键 ----
    private const string CfgUseMassBackend = "use_mass_backend";       // 是否启用 MASS 后端编排
    private const string CfgMassInstallPath = "mass_install_path";     // 覆盖 MASS 目录（可选）
    private const string CfgMassWindowMode = "mass_window_mode";       // hidden | minimized | normal
    private const string CfgMassProxyHost = "mass_proxy_host";         // 代理主机（默认 127.0.0.1）
    private const string CfgMassProxyPort = "mass_proxy_port";         // 代理端口（默认 25565）
    private const string CfgMassAutoLogin = "mass_auto_login";         // 是否强制 settings.auto_login=true
    private const string CfgMassProxyWaitSec = "mass_proxy_wait_sec";  // 等待代理端口就绪秒数
    private const string CfgMassClientWaitSec = "mass_client_wait_sec"; // 代理就绪后，轮询等待客户端连入秒数

    private const string MassExeName = "Mass.WinUI.exe";
    private const string MassProcName = "Mass.WinUI"; // 进程名（无 .exe）

    private static readonly object _lock = new();
    private static Process? _massProcess;

    #region 公共 API

    /// <summary>是否启用 MASS 后端（默认关闭，需在系统设置里打开）。</summary>
    public static bool Enabled => NirvanaConfig.GetValue(CfgUseMassBackend, () => false);

    /// <summary>MASS 编排结果。</summary>
    public sealed class MassLaunchResult {
        public bool Ok { get; init; }
        public int MassPid { get; init; }
        public bool ProxyReady { get; init; }
        public string ProxyHost { get; init; } = "127.0.0.1";
        public int ProxyPort { get; init; }
        public string? MassDir { get; init; }
        public string? Reason { get; init; }
    }

    /// <summary>
    /// 一键：把 Q盒 当前账号写入 MASS 配置 → 启动 MASS 子进程 → 等待本地代理就绪。
    /// 之后调用方（LaunchMessage）用 <see cref="ProcessInjector.FindClientPidConnectedToProxy"/>
    /// + QBoxHook 注入完成叠加。返回代理就绪状态。
    /// </summary>
    /// <param name="account">Q盒 当前游戏账号（用于写入 MASS settings.json）。可为 null（则沿用 MASS 已缓存登录）。</param>
    /// <param name="sauthJson">4399/4399com 登录得到的 SAuth JSON（可为 null）。</param>
    public static MassLaunchResult StartMassBackend(EntityAccount? account, string? sauthJson) {
        var dir = ResolveMassDir();
        if (dir == null) {
            const string r = "未找到 MASS 发行版目录：请确认 Q盒 已自带 resources/mass，或在系统设置 mass_install_path 指定 Mass.WinUI 目录";
            Log.Error("[MASS] {0}", r);
            return new MassLaunchResult { Ok = false, Reason = r };
        }

        var exe = Path.Combine(dir, MassExeName);
        if (!File.Exists(exe)) {
            var r = $"MASS 主程序不存在：{exe}";
            Log.Error("[MASS] {0}", r);
            return new MassLaunchResult { Ok = false, Reason = r, MassDir = dir };
        }

        Log.Information("--------------");
        Log.Information("[MASS] 使用 MASS 后端编排（目录：{0}）", dir);

        // 1) 写账号（best-effort，失败不阻塞——MASS 仍可用自身缓存登录）
        try {
            if (account != null) {
                WriteMassSettings(dir, account, sauthJson);
            }
        } catch (Exception ex) {
            Log.Warning("[MASS] 写入 settings.json 失败（已忽略，将沿用 MASS 缓存登录）：{0}", ex.Message);
        }

        // 2) 启动 MASS 子进程（若已在跑则复用）
        int pid;
        try {
            pid = EnsureMassRunning(exe, dir);
        } catch (Exception ex) {
            var r = $"启动 Mass.WinUI.exe 失败：{ex.Message}";
            Log.Error("[MASS] {0}", r);
            return new MassLaunchResult { Ok = false, Reason = r, MassDir = dir };
        }

        // 3) 等待本地代理端口就绪
        var host = NirvanaConfig.GetValue(CfgMassProxyHost, () => "127.0.0.1");
        var port = NirvanaConfig.GetValue(CfgMassProxyPort, () => 25565);
        var waitSec = NirvanaConfig.GetValue(CfgMassProxyWaitSec, () => 60);
        var proxyReady = WaitForProxyPort(host, port, waitSec * 1000);

        if (proxyReady) {
            Log.Information("[MASS] 本地代理已就绪（{0}:{1}）——可用启动器连该地址进服，Q盒 将检测并注入", host, port);
        } else {
            Log.Warning("[MASS] 等待本地代理 {0}:{1} 就绪超时（{2}s）。若 MASS 需在界面里手动点『启动』，请在 MASS 窗口完成后重试注入", host, port, waitSec);
        }

        return new MassLaunchResult {
            Ok = true,
            MassPid = pid,
            ProxyReady = proxyReady,
            ProxyHost = host,
            ProxyPort = port,
            MassDir = dir
        };
    }

    /// <summary>关闭由本编排器启动的 MASS 子进程（若存在）。</summary>
    public static void StopMassBackend() {
        lock (_lock) {
            try {
                if (_massProcess is { HasExited: false }) {
                    Log.Information("[MASS] 关闭 MASS 子进程 PID={0}", _massProcess.Id);
                    _massProcess.Kill(entireProcessTree: true);
                }
            } catch (Exception ex) {
                Log.Warning("[MASS] 关闭 MASS 子进程失败（已忽略）：{0}", ex.Message);
            } finally {
                _massProcess = null;
            }
        }
    }

    /// <summary>返回 MASS 本地代理的"主机:端口"端点（供 <see cref="ProcessInjector.FindClientPidConnectedToProxy"/> 复用）。</summary>
    public static (string Host, int Port) GetProxyEndpoint() {
        var host = NirvanaConfig.GetValue(CfgMassProxyHost, () => "127.0.0.1");
        var port = NirvanaConfig.GetValue(CfgMassProxyPort, () => 25565);
        return (host, port);
    }

    /// <summary>代理就绪后，轮询等待客户端连入的秒数（默认 60）。</summary>
    public static int ClientWaitSec => NirvanaConfig.GetValue(CfgMassClientWaitSec, () => 60);

    #endregion

    #region 定位 MASS

    /// <summary>
    /// 定位 MASS 目录：① 配置 mass_install_path；② Q盒 自带 resources/mass；
    /// ③ 回退 %USERPROFILE%\Downloads\Mass.WinUI。取第一个含 Mass.WinUI.exe 的目录。
    /// </summary>
    public static string? ResolveMassDir() {
        foreach (var cand in EnumerateMassDirCandidates()) {
            try {
                if (!string.IsNullOrWhiteSpace(cand) && File.Exists(Path.Combine(cand, MassExeName))) {
                    return Path.GetFullPath(cand);
                }
            } catch {
                // 忽略无效路径
            }
        }
        return null;
    }

    private static System.Collections.Generic.IEnumerable<string> EnumerateMassDirCandidates() {
        // ① 显式配置
        var cfg = NirvanaConfig.GetValue(CfgMassInstallPath, () => string.Empty);
        if (!string.IsNullOrWhiteSpace(cfg)) {
            yield return cfg;
        }

        // ② Q盒 自带 resources/mass（相对 Q盒 主程序目录）
        string? baseDir = null;
        try {
            baseDir = AppContext.BaseDirectory;
        } catch {
            // ignore
        }
        if (!string.IsNullOrWhiteSpace(baseDir)) {
            yield return Path.Combine(baseDir, "resources", "mass");
        }

        // ③ 当前工作目录下 resources/mass（Web 方式启动时 cwd=发行目录）
        yield return Path.Combine(Directory.GetCurrentDirectory(), "resources", "mass");

        // ④ 回退到用户 Downloads\Mass.WinUI
        string? profile = null;
        try {
            profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        } catch {
            // ignore
        }
        if (!string.IsNullOrWhiteSpace(profile)) {
            yield return Path.Combine(profile, "Downloads", "Mass.WinUI");
        }
    }

    #endregion

    #region 写 MASS settings.json（账号复制粘贴）

    /// <summary>
    /// 把 Q盒 当前账号 + SAuth 写入 MASS 的 <c>data/settings.json</c>，使 MASS 复用同一账号。
    /// 采用"读取原 settings → 合并 users[] → 写回"的最小改动策略，避免破坏 MASS 自身账号
    /// (<c>mass_username/mass_password</c> DPAPI 密文) 及其它偏好设置。
    ///
    /// 映射（参照 MASS 现有 settings 结构）：
    ///   - 4399 / 4399com（有 SAuth）→ users[] 项：platform=0, type=0,
    ///     cookie = {"sauth_json":"&lt;转义后的 SAuth JSON&gt;"}；
    ///   - 其它（网易/手机等，暂无 SAuth 直通）→ 仅设置 auto_login/缓存，沿用 MASS 已存账号。
    /// </summary>
    public static void WriteMassSettings(string massDir, EntityAccount account, string? sauthJson) {
        var settingsPath = Path.Combine(massDir, "data", "settings.json");
        JsonObject root;

        if (File.Exists(settingsPath)) {
            var text = File.ReadAllText(settingsPath, Encoding.UTF8);
            root = JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
        } else {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            root = new JsonObject();
        }

        // 备份一次（仅当尚无备份时），便于回退
        try {
            var bak = settingsPath + ".qbox.bak";
            if (File.Exists(settingsPath) && !File.Exists(bak)) {
                File.Copy(settingsPath, bak);
            }
        } catch {
            // 备份失败不阻塞
        }

        // 强制自动登录 / 缓存登录（尽量后台静默）
        if (NirvanaConfig.GetValue(CfgMassAutoLogin, () => true)) {
            root["auto_login"] = true;
            root["cache_login"] = true;
        }

        // 只有拿到 SAuth 才注入游戏账号（否则沿用 MASS 缓存账号，避免写入无效项）
        if (!string.IsNullOrWhiteSpace(sauthJson)) {
            var uid = TryExtractSauthUserId(sauthJson) ?? (account.GetUserId() ?? string.Empty);

            // MASS cookie 字段格式：{"sauth_json":"<escaped sauth json>"}
            var cookieObj = new JsonObject { ["sauth_json"] = sauthJson };
            var cookieStr = cookieObj.ToJsonString();

            var users = root["users"]?.AsArray() ?? new JsonArray();

            // 移除同 id 的旧项，避免重复
            for (var i = users.Count - 1; i >= 0; i--) {
                var it = users[i]?.AsObject();
                if (it != null && it["id"]?.ToString() == uid && !string.IsNullOrEmpty(uid)) {
                    users.RemoveAt(i);
                }
            }

            var now = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz");
            var entry = new JsonObject {
                ["platform"] = 0,   // 0 = 4399 系
                ["type"] = 0,       // 0 = SAuth cookie 直登
                ["id"] = uid,
                ["account"] = string.Empty,
                ["pwd"] = string.Empty,
                ["cookie"] = cookieStr,
                ["note"] = "Q盒注入",
                ["create_at"] = now,
                ["login_at"] = now
            };
            // 置顶为默认登录账号
            users.Insert(0, entry);
            root["users"] = users;

            Log.Information("[MASS] 已把 Q盒 账号(uid={0}) 写入 MASS settings.json 的 users[]（SAuth 直登）", uid);
        } else {
            Log.Information("[MASS] 未提供 SAuth，沿用 MASS 已缓存登录（仅设置 auto_login）");
        }

        var opts = new JsonSerializerOptions { WriteIndented = false };
        File.WriteAllText(settingsPath, root.ToJsonString(opts), new UTF8Encoding(false));
    }

    /// <summary>从 SAuth JSON 中尽力提取 userid（失败返回 null）。</summary>
    private static string? TryExtractSauthUserId(string sauthJson) {
        try {
            var obj = JsonNode.Parse(sauthJson)?.AsObject();
            if (obj == null) {
                return null;
            }
            var uid = obj["userid"]?.ToString();
            if (!string.IsNullOrEmpty(uid)) {
                return uid;
            }
            return obj["sdkuid"]?.ToString();
        } catch {
            return null;
        }
    }

    #endregion

    #region 启动 / 进程管理

    /// <summary>确保 MASS 在运行：已在跑则复用其 PID，否则按窗口模式启动。返回 PID。</summary>
    private static int EnsureMassRunning(string exe, string workingDir) {
        lock (_lock) {
            // 复用本编排器已启动的实例
            if (_massProcess is { HasExited: false }) {
                return _massProcess.Id;
            }

            // 复用系统里已存在的 MASS 实例（用户可能手动开着）
            var existing = FindExistingMass();
            if (existing != null) {
                Log.Information("[MASS] 检测到已运行的 MASS 实例 PID={0}，复用之", existing.Id);
                _massProcess = existing;
                return existing.Id;
            }

            var windowMode = NirvanaConfig.GetValue(CfgMassWindowMode, () => "minimized")
                                          .Trim().ToLowerInvariant();

            var psi = new ProcessStartInfo {
                FileName = exe,
                WorkingDirectory = workingDir,
                UseShellExecute = true // WinUI3 应用建议 ShellExecute 启动
            };

            switch (windowMode) {
                case "hidden":
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    psi.UseShellExecute = true;
                    break;
                case "normal":
                    psi.WindowStyle = ProcessWindowStyle.Normal;
                    break;
                default: // minimized
                    psi.WindowStyle = ProcessWindowStyle.Minimized;
                    break;
            }

            Log.Information("[MASS] 启动 Mass.WinUI.exe（窗口模式={0}）：{1}", windowMode, exe);
            var proc = Process.Start(psi)
                       ?? throw new InvalidOperationException("Process.Start 返回 null");
            _massProcess = proc;

            // WinUI3 可能是 launcher→真实进程 的二段启动，Start 拿到的 PID 可能很快退出；
            // 稍等后按进程名回捞真实 MASS 进程。
            Thread.Sleep(1500);
            if (proc.HasExited) {
                var real = FindExistingMass();
                if (real != null) {
                    _massProcess = real;
                    return real.Id;
                }
            }
            return _massProcess.Id;
        }
    }

    /// <summary>查找系统中已运行的 Mass.WinUI 进程（取最早启动的一个）。</summary>
    private static Process? FindExistingMass() {
        try {
            return Process.GetProcessesByName(MassProcName)
                          .OrderBy(p => {
                              try { return p.StartTime; } catch { return DateTime.MaxValue; }
                          })
                          .FirstOrDefault();
        } catch {
            return null;
        }
    }

    #endregion

    #region 代理端口探测

    /// <summary>轮询等待本地 TCP 端口可连接（MASS 本地代理就绪的标志）。</summary>
    private static bool WaitForProxyPort(string host, int port, int timeoutMs) {
        if (string.IsNullOrWhiteSpace(host) || port <= 0) {
            return false;
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) {
            host = "127.0.0.1";
        }
        if (!IPAddress.TryParse(host, out var ip)) {
            ip = IPAddress.Loopback;
        }

        var sw = Stopwatch.StartNew();
        var lastReport = 0L;
        while (sw.ElapsedMilliseconds < timeoutMs) {
            if (IsPortOpen(ip, port)) {
                return true;
            }
            if (sw.ElapsedMilliseconds - lastReport >= 10000) {
                lastReport = sw.ElapsedMilliseconds;
                Log.Information("[MASS] 仍在等待本地代理 {0}:{1} 就绪…已等待 {2}s", host, port, sw.ElapsedMilliseconds / 1000);
            }
            Thread.Sleep(500);
        }
        return false;
    }

    private static bool IsPortOpen(IPAddress ip, int port) {
        try {
            using var client = new TcpClient();
            var ar = client.BeginConnect(ip, port, null, null);
            var ok = ar.AsyncWaitHandle.WaitOne(300);
            if (ok && client.Connected) {
                client.EndConnect(ar);
                return true;
            }
            return false;
        } catch {
            return false;
        }
    }

    #endregion
}
