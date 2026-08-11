using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Net.Sockets;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// 白端注入器：等待白端（网易官方端）真正进入「布吉岛」服务器，再由用户手动点击按钮注入 Native DLL。
///
/// 设计对齐参考注入器 injector.exe 的三段式判定：
///   1) 目标 Java 进程出现「可见窗口」且窗口标题包含「布吉岛」关键字 —— 说明已进入布吉岛大厅/服务器；
///   2) 该 PID 已建立到布吉岛服务端（或本地代理 127.0.0.1:25565）的 TCP 连接 —— 说明网络层真的进服了；
///   3) 二者都满足才允许注入，避免在资源加载 / 登录界面阶段注入导致游戏崩溃。
///
/// 与 <see cref="ProcessInjector.InjectIntoWhiteClient"/> 的区别：
///   - 那个是「启动即自动注入」，受 matrix_inject_white_client 开关控制，默认关闭；
///   - 本类是「等进服后手动点按钮注入」，由前端弹窗驱动，风险可控、时机正确。
/// </summary>
public static class WhiteClientInjector {
    #region Win32 窗口枚举

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    // --- Win32 MessageBox（桌面原生弹窗，不是网页） ---
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_YESNOCANCEL = 0x00000003;
    private const uint MB_ICONINFORMATION = 0x00000040;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const int IDYES = 6;
    private const int IDNO = 7;
    private const int IDCANCEL = 2;
    private const int IDOK = 1;

    /// <summary>枚举指定 PID 的全部可见窗口标题。</summary>
    public static List<string> GetVisibleWindowTitles(int pid) {
        var titles = new List<string>();
        if (pid <= 0) {
            return titles;
        }

        try {
            EnumWindows((hWnd, _) => {
                try {
                    GetWindowThreadProcessId(hWnd, out var wndPid);
                    if (wndPid != pid) {
                        return true;
                    }
                    if (!IsWindowVisible(hWnd)) {
                        return true;
                    }

                    var len = GetWindowTextLengthW(hWnd);
                    if (len <= 0) {
                        return true;
                    }

                    var sb = new StringBuilder(len + 2);
                    GetWindowTextW(hWnd, sb, sb.Capacity);
                    var title = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(title)) {
                        titles.Add(title);
                    }
                } catch {
                    // 单个窗口读取失败不影响整体枚举
                }
                return true;
            }, IntPtr.Zero);
        } catch (Exception ex) {
            Log.Warning("[白端注入] 枚举窗口失败（PID={0}）：{1}", pid, ex.Message);
        }

        return titles;
    }

    /// <summary>
    /// 判定指定 PID 是否拥有任一「可见且带标题」的窗口（用于检测游戏主窗口已出现）。
    /// 比起 <c>Process.MainWindowHandle</c>，本方法用 <c>EnumWindows</c> 按 PID 枚举，
    /// 不会在「非本对象 Start 的进程（Process.GetProcessById 附加的）」上抛出
    /// "Process was not started by this object" 异常，更适合影子端白端这种 attach 场景。
    /// </summary>
    public static bool HasVisibleWindowForPid(int pid) {
        if (pid <= 0) {
            return false;
        }

        var found = false;
        try {
            EnumWindows((hWnd, _) => {
                try {
                    GetWindowThreadProcessId(hWnd, out var wndPid);
                    if (wndPid != pid) {
                        return true;
                    }
                    if (!IsWindowVisible(hWnd)) {
                        return true;
                    }
                    var len = GetWindowTextLengthW(hWnd);
                    if (len <= 0) {
                        return true;
                    }
                    found = true;
                    return false; // 找到一个即停止枚举
                } catch {
                    return true;
                }
            }, IntPtr.Zero);
        } catch (Exception ex) {
            Log.Warning("[白端注入] 枚举窗口失败（PID={0}）：{1}", pid, ex.Message);
        }

        return found;
    }

    #endregion

    #region 布吉岛判定

    /// <summary>
    /// 判定「已进入布吉岛」用的窗口标题关键字。可用配置 matrix_bujidao_window_keywords 覆盖（逗号分隔）。
    /// 网易端进服后窗口标题通常会带服务器名；若你的端标题不同，把实际标题里的特征词填进配置即可。
    /// </summary>
    public static string[] BujidaoKeywords {
        get {
            var raw = "布吉岛,Bujidao,HeyPixel,Heypixel";
            try {
                raw = NirvanaConfig.GetValue("matrix_bujidao_window_keywords", () => raw);
            } catch {
                // 配置项缺失时用内置默认关键字
            }
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    /// <summary>白端窗口标题是否命中布吉岛关键字。</summary>
    public static bool IsWindowInBujidao(int pid, out string matchedTitle) {
        matchedTitle = string.Empty;
        var titles = GetVisibleWindowTitles(pid);
        if (titles.Count == 0) {
            return false;
        }

        var keys = BujidaoKeywords;
        foreach (var t in titles) {
            foreach (var k in keys) {
                if (t.Contains(k, StringComparison.OrdinalIgnoreCase)) {
                    matchedTitle = t;
                    return true;
                }
            }
        }

        // 未命中关键字时，返回第一个标题便于前端展示当前状态
        matchedTitle = titles[0];
        return false;
    }

    /// <summary>
    /// 白端进程是否已建立「游戏服务器」TCP 连接（排除本地回环的 Q盒 自身端口）。
    /// 复用 <see cref="ProcessInjector"/> 已有的 TCP 表能力语义：这里只做粗判——存在任一 ESTABLISHED 的
    /// 远端连接（端口 25565 或非本地地址）即认为已进服。
    /// </summary>
    public static bool HasGameConnection(int pid) {
        if (pid <= 0) {
            return false;
        }
        try {
            return ProcessInjector.PidHasEstablishedGameConnection(pid);
        } catch (Exception ex) {
            Log.Warning("[白端注入] 检测白端网络连接失败（PID={0}）：{1}", pid, ex.Message);
            return false;
        }
    }

    #endregion

    #region 状态跟踪（供前端轮询弹窗）

    /// <summary>白端注入状态快照。</summary>
    public sealed class WhiteStatus {
        public int Pid { get; init; }
        public bool ProcessAlive { get; init; }
        public bool WindowReady { get; init; }
        public bool InBujidao { get; init; }
        public bool HasConnection { get; init; }
        public bool Injected { get; init; }
        public bool CanInject { get; init; }
        public string? WindowTitle { get; init; }
        public string? Message { get; init; }
        public string? DllPath { get; init; }
    }

    private static int _trackedPid = -1;
    private static bool _injected;
    private static readonly object Gate = new();

    /// <summary>登记当前白端 PID（在启动白端成功后调用）。</summary>
    public static void Track(int pid) {
        lock (Gate) {
            _trackedPid = pid;
            _injected = false;
        }
        Log.Information("[白端注入] 已登记白端进程 PID={0}，等待其进入布吉岛后由用户手动点击注入", pid);
    }

    /// <summary>当前登记的白端 PID（-1 表示未登记）。</summary>
    public static int TrackedPid {
        get {
            lock (Gate) {
                return _trackedPid;
            }
        }
    }

    /// <summary>读取白端当前状态（前端弹窗每秒轮询一次）。</summary>
    public static WhiteStatus GetStatus(int pid = -1) {
        if (pid <= 0) {
            pid = TrackedPid;
        }

        if (pid <= 0) {
            return new WhiteStatus {
                Pid = -1,
                Message = "尚未启动白端影子端，请先点击「启动白端」"
            };
        }

        var alive = false;
        try {
            var p = Process.GetProcessById(pid);
            alive = !p.HasExited;
        } catch {
            alive = false;
        }

        if (!alive) {
            return new WhiteStatus {
                Pid = pid,
                ProcessAlive = false,
                Message = $"白端进程 PID={pid} 已退出，请重新启动白端"
            };
        }

        var titles = GetVisibleWindowTitles(pid);
        var windowReady = titles.Count > 0;
        var inBujidao = IsWindowInBujidao(pid, out var title);
        var hasConn = HasGameConnection(pid);
        var dll = ResolveWhiteHookDll(out var dllReason);

        bool injected;
        lock (Gate) {
            injected = _injected;
        }

        // 允许注入的条件：进程活着 + 窗口出来了 + （标题命中布吉岛 或 已建立游戏连接）+ DLL 可用 + 未注入过
        var ready = windowReady && (inBujidao || hasConn);
        var canInject = alive && ready && !injected && !string.IsNullOrEmpty(dll);

        string msg;
        if (injected) {
            msg = "白端已完成注入";
        } else if (string.IsNullOrEmpty(dll)) {
            msg = $"注入 DLL 不可用：{dllReason}";
        } else if (!windowReady) {
            msg = "白端窗口尚未出现（仍在加载资源）…";
        } else if (!ready) {
            msg = $"白端已开窗但尚未进入布吉岛（当前标题：{title}）——请在白端里进入布吉岛服务器";
        } else {
            msg = "白端已进入布吉岛，可以点击「注入」";
        }

        return new WhiteStatus {
            Pid = pid,
            ProcessAlive = true,
            WindowReady = windowReady,
            InBujidao = inBujidao,
            HasConnection = hasConn,
            Injected = injected,
            CanInject = canInject,
            WindowTitle = title,
            Message = msg,
            DllPath = dll
        };
    }

    #endregion

    #region DLL 解析与注入

    /// <summary>
    /// 解析白端注入用的 Native DLL 路径。优先级：
    ///   1) 配置 matrix_white_hook_dll_path（用户显式指定）
    ///   2) resources/MinecraftProxy.dll —— 【默认且推荐】进程内 JNI/JVMTI 代理：
    ///      注入后它在白端 JVM 内用 MC 自己的 netty 起 BServer 绑 0.0.0.0:25565，
    ///      阻塞白端 Render 线程直到玩家端进入 PLAY，随后把白端的实时下行流直接转发给玩家端。
    ///      这条路不需要录制、不需要影子端、不需要 25567 中继桥。
    ///   3) 配置 matrix_hook_dll_path（与自定义客户端共用的 Hook DLL）
    ///   4) resources/matrix/x64-windows.dll（Matrix Native，反作弊用途，非直通）
    ///   5) resources/matrix/QBoxHook.dll（Q盒 自有 Hook）
    /// </summary>
    public static string ResolveWhiteHookDll(out string reason) {
        reason = string.Empty;

        string Try(string? path) {
            if (string.IsNullOrWhiteSpace(path)) {
                return string.Empty;
            }
            var full = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
            return File.Exists(full) ? full : string.Empty;
        }

        var configured = string.Empty;
        try {
            configured = NirvanaConfig.GetValue("matrix_white_hook_dll_path", () => string.Empty);
        } catch {
            // 配置项不存在时按空处理
        }

        var hit = Try(configured);
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }
        if (!string.IsNullOrWhiteSpace(configured)) {
            reason = $"matrix_white_hook_dll_path 指向的文件不存在：{configured}";
        }

        // 【默认路径】第三方中继 DLL：配置显式指定优先，其次 resources/MinecraftProxy.dll
        var relayCfg = string.Empty;
        try {
            relayCfg = NirvanaConfig.GetValue("matrix_relay_dll_path", () => string.Empty);
        } catch {
            // 配置项缺失按空处理
        }
        hit = Try(relayCfg);
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }

        hit = Try(Path.Combine("resources", "MinecraftProxy.dll"));
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }

        var shared = string.Empty;
        try {
            shared = NirvanaConfig.GetValue("matrix_hook_dll_path", () => string.Empty);
        } catch {
            // 忽略
        }
        hit = Try(shared);
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }

        hit = Try(Path.Combine("resources", "matrix", "x64-windows.dll"));
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }

        hit = Try(Path.Combine("resources", "matrix", "QBoxHook.dll"));
        if (!string.IsNullOrEmpty(hit)) {
            return hit;
        }

        if (string.IsNullOrEmpty(reason)) {
            reason = "未找到可用的注入 DLL（请在设置中填写 matrix_white_hook_dll_path，或把 x64-windows.dll 放到 resources/matrix/）";
        }
        return string.Empty;
    }

    /// <summary>目标进程是否为 64 位（与 64 位 DLL 匹配校验）。</summary>
    private static bool IsProcess64Bit(int pid, out string detail) {
        detail = string.Empty;
        if (!Environment.Is64BitOperatingSystem) {
            detail = "当前系统为 32 位";
            return false;
        }

        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) {
            detail = $"OpenProcess 查询位数失败（Win32={Marshal.GetLastWin32Error()}）";
            return true; // 查询失败时不阻断注入，交由注入阶段报错
        }

        try {
            if (!IsWow64Process(h, out var isWow64)) {
                detail = "IsWow64Process 调用失败";
                return true;
            }
            // 64 位系统上：isWow64=true 表示这是 32 位进程
            if (isWow64) {
                detail = "目标是 32 位进程，与 64 位 DLL 不匹配";
                return false;
            }
            return true;
        } finally {
            CloseHandle(h);
        }
    }

    /// <summary>目标进程是否已加载同名模块（避免重复注入）。</summary>
    private static bool AlreadyLoaded(int pid, string dllPath) {
        try {
            var name = Path.GetFileName(dllPath);
            var p = Process.GetProcessById(pid);
            foreach (ProcessModule m in p.Modules) {
                try {
                    if (string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase)) {
                        return true;
                    }
                } catch {
                    // 单模块读取失败忽略
                }
            }
        } catch {
            // 权限不足时无法枚举模块，按未加载处理
        }
        return false;
    }

    /// <summary>
    /// 执行白端注入：校验时机与位数后，用 LoadLibraryW 远线程注入把 Native DLL 注入白端。
    /// </summary>
    /// <param name="pid">白端 PID，&lt;=0 时使用已登记的 PID。</param>
    /// <param name="force">true 时跳过「必须已进入布吉岛」的时机校验。</param>
    public static (bool Ok, string Reason, string Dll) InjectWhite(int pid = -1, bool force = false) {
        if (pid <= 0) {
            pid = TrackedPid;
        }
        if (pid <= 0) {
            return (false, "未登记白端进程，请先启动白端", string.Empty);
        }

        try {
            var p = Process.GetProcessById(pid);
            if (p.HasExited) {
                return (false, $"白端进程 PID={pid} 已退出", string.Empty);
            }
        } catch {
            return (false, $"白端进程 PID={pid} 不存在", string.Empty);
        }

        var dll = ResolveWhiteHookDll(out var dllReason);
        if (string.IsNullOrEmpty(dll)) {
            return (false, dllReason, string.Empty);
        }

        if (!force) {
            var status = GetStatus(pid);
            if (!status.WindowReady) {
                return (false, "白端窗口尚未出现，请等待游戏加载完成", dll);
            }
            if (!status.InBujidao && !status.HasConnection) {
                return (false, $"白端尚未进入布吉岛（当前窗口标题：{status.WindowTitle}）。请先在白端里进入布吉岛，再点击注入", dll);
            }
        }

        if (!IsProcess64Bit(pid, out var bitDetail) && !string.IsNullOrEmpty(bitDetail)) {
            Log.Warning("[白端注入] 位数校验提示：{0}", bitDetail);
            return (false, $"位数不匹配：{bitDetail}", dll);
        }

        if (AlreadyLoaded(pid, dll)) {
            lock (Gate) {
                _injected = true;
            }
            return (true, $"白端已加载该模块（{Path.GetFileName(dll)}），无需重复注入", dll);
        }

        Log.Information("[白端注入] 开始注入白端：PID={0}，DLL={1}，force={2}", pid, dll, force);
        bool ok;
        try {
            ok = ProcessInjector.InjectDll(pid, dll);
        } catch (Exception ex) {
            Log.Error("[白端注入] 注入异常：{0}", ex.Message);
            return (false, $"注入过程异常：{ex.Message}", dll);
        }

        if (!ok) {
            return (false, "远线程注入失败：常见原因是 Q盒 权限不足（请以管理员身份运行）、被反作弊/杀软拦截，具体 Win32 错误码见日志", dll);
        }

        lock (Gate) {
            _injected = true;
        }
        // 置位跨模块状态：Nirvana.Development 的直通守卫据此决定「掐掉录制回放」是否安全。
        // 未置位前直通不生效，玩家端仍走旧回放链路，避免两头落空。
        MatrixRuntimeState.MarkWhiteInjected(pid);
        Log.Information("[白端注入] 白端注入成功：PID={0}，已启用直通模式（录制回放链路自动关闭）", pid);

        // 第三方 DLL(MinecraftProxy.dll) 不实现 Q盒 的 QBoxMatrix 命名管道协议，
        // 因此「聊天栏是否显示提示」不能用来判断注入成败——改为直接探测 25565 端口是否已被 DLL 接管。
        var portUp = false;
        for (var i = 0; i < 20 && !portUp; i++) {
            portUp = IsDllPortListening(25565);
            if (!portUp) {
                Thread.Sleep(300);
            }
        }
        if (portUp) {
            Log.Information("[白端注入] 已确认 127.0.0.1:25565 被注入的 DLL 接管（玩家端可连 25565 / 25567）");
        } else {
            Log.Warning("[白端注入] 注入请求已发出，但 6 秒内 25565 未就绪——可能 DLL 未正确挂载或白端尚未真正进服；玩家端连接可能失败");
        }

        try {
            ProcessInjector.NotifyInjectionSuccess(pid, NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
        } catch {
            // 聊天提示失败不影响注入结果（第三方 DLL 多半不实现该管道）
        }

        var okMsg = portUp
            ? "白端注入成功，25565 端口已就绪（玩家端请连 127.0.0.1:25565 或 25567）"
            : "白端注入请求已发出，但 25565 端口未就绪，请确认白端已真正进入布吉岛";
        return (true, okMsg, dll);
    }

    #endregion

    #region 桌面弹窗监视器（原生 MessageBox，非网页）

    private static Thread? _popupThread;
    private static bool _popupRunning;
    private static bool _popupShown; // 已弹过一次，避免反复弹

    /// <summary>
    /// 启动桌面弹窗监视器：后台线程每 3 秒检查白端窗口标题，
    /// 一旦命中「布吉岛」关键字就弹出一个 Windows 原生 MessageBox（置顶），
    /// 用户点「是」立即注入，点「否」关闭不注入。
    /// 弹窗只弹一次（除非注入失败后再弹）。
    /// </summary>
    public static void StartPopupWatcher() {
        if (_popupRunning) {
            return;
        }
        _popupRunning = true;
        _popupShown = false;

        _popupThread = new Thread(PopupWatcherLoop) {
            IsBackground = true,
            Name = "WhiteClientPopupWatcher"
        };
        _popupThread.Start();
        Log.Information("[白端注入] 桌面弹窗监视器已启动，等待白端进入布吉岛…");
    }

    /// <summary>停止弹窗监视器。</summary>
    public static void StopPopupWatcher() {
        _popupRunning = false;
    }

    private static void PopupWatcherLoop() {
        while (_popupRunning) {
            try {
                Thread.Sleep(3000);

                var pid = TrackedPid;
                if (pid <= 0) {
                    continue;
                }

                // 进程已退出则停止
                bool alive;
                try {
                    var p = Process.GetProcessById(pid);
                    alive = !p.HasExited;
                } catch {
                    alive = false;
                }
                if (!alive) {
                    _popupRunning = false;
                    break;
                }

                // 已注入则不再弹
                bool injected;
                lock (Gate) {
                    injected = _injected;
                }
                if (injected) {
                    _popupRunning = false;
                    break;
                }

                // 已弹过且未注入（用户点了「否」或关了弹窗），不重复弹
                if (_popupShown) {
                    continue;
                }

                // 已被自动注入线程抢先注入则跳过确认框，直接退出
                if (MatrixRuntimeState.WhiteClientInjected) {
                    _popupRunning = false;
                    break;
                }

                // 检测是否进入布吉岛
                var inBujidao = IsWindowInBujidao(pid, out var title);
                if (!inBujidao) {
                    continue;
                }

                // 命中！弹窗
                _popupShown = true;
                Log.Information("[白端注入] 检测到白端已进入布吉岛（窗口标题：{0}），弹出注入确认弹窗", title);

                var text = $"已检测到白端进入布吉岛！\n\n" +
                           $"窗口标题：{title}\n" +
                           $"白端 PID：{pid}\n\n" +
                           $"点击「是」立即注入 MinecraftProxy.dll（注入后白端将在 25565 端口直通玩家端）。\n" +
                           $"点击「否」暂不注入。";
                var caption = "Q盒 — 白端注入确认";

                var result = MessageBoxW(IntPtr.Zero, text, caption,
                    MB_YESNO | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);

                if (result == IDYES) {
                    // 用户点了「是」→ 执行注入
                    Log.Information("[白端注入] 用户点击「是」，开始注入…");
                    var (ok, reason, dll) = InjectWhite(pid, force: false);

                    // 玩家端该连哪个端口：中继桥优先（桥会过滤掉崩 26.2/VFP 的包），
                    // 桥的上游就是注入白端后 DLL 起在 25565 的 B 侧中继。
                    var bridgePort = 25567;
                    try {
                        bridgePort = NirvanaConfig.GetValue("matrix_relay_bridge_port", () => 25567);
                    } catch {
                        // 用默认值
                    }

                    // 弹结果
                    var resultText = ok
                        ? $"注入成功！\n\n" +
                          $"DLL：{Path.GetFileName(dll)}\n\n" +
                          $"现在用玩家端（ViaFabricPlus）连接：\n" +
                          $"        127.0.0.1:{bridgePort}\n\n" +
                          $"该端口为防崩桥，上游即白端内 DLL 的直通口（25565）。\n" +
                          $"已启用直通模式：不录制、不回放，玩家端看到的是白端实时数据。"
                        : $"注入失败：\n\n{reason}";
                    var resultCaption = ok ? "Q盒 — 注入成功" : "Q盒 — 注入失败";
                    var resultIcon = ok ? MB_ICONINFORMATION : MB_ICONERROR;

                    MessageBoxW(IntPtr.Zero, resultText, resultCaption,
                        MB_OK | (uint)resultIcon | MB_TOPMOST | MB_SETFOREGROUND);

                    if (ok) {
                        _popupRunning = false;
                        break;
                    }
                    // 注入失败，允许再弹（用户可再次尝试）
                    _popupShown = false;
                } else {
                    Log.Information("[白端注入] 用户点击「否」，暂不注入；如需注入可在 Q盒 设置页手动触发");
                }
            } catch (Exception ex) {
                Log.Warning("[白端注入] 弹窗监视器异常：{0}", ex.Message);
            }
        }
        Log.Information("[白端注入] 桌面弹窗监视器已停止");
    }

    #endregion

    #region 自定义客户端注入弹窗（原生 MessageBox）

    /// <summary>
    /// 对「自定义客户端」（用户自己的 Minecraft，如 PCL 启动的 26.2+VFP）弹出确认框并注入 Hook DLL。
    /// 与白端注入共用同一份 DLL 解析逻辑（默认 resources/MinecraftProxy.dll）。
    /// 点「是」→ 立即注入；点「否」→ 跳过不注入。注入结果再弹一次提示框。
    /// </summary>
    /// <param name="pid">已检测到的自定义客户端进程 PID。</param>
    /// <param name="procName">进程名，仅用于弹窗展示。</param>
    /// <returns>(是否已注入, 原因说明, 使用的 DLL 路径)</returns>
    public static (bool Ok, string Reason, string Dll) ConfirmAndInjectCustomClient(int pid, string procName) {
        if (pid <= 0) {
            return (false, "无效的客户端进程 PID", string.Empty);
        }

        try {
            var p = Process.GetProcessById(pid);
            if (p.HasExited) {
                return (false, $"客户端进程 PID={pid} 已退出", string.Empty);
            }
        } catch {
            return (false, $"客户端进程 PID={pid} 不存在", string.Empty);
        }

        var dll = ResolveWhiteHookDll(out var dllReason);
        if (string.IsNullOrEmpty(dll)) {
            Log.Warning("[客户端注入] DLL 未就绪：{0}", dllReason);
            MessageBoxW(IntPtr.Zero,
                $"无法注入自定义客户端：\n\n{dllReason}",
                "Q盒 — 注入失败",
                MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            return (false, dllReason, string.Empty);
        }

        // 已加载过就不重复注入
        if (AlreadyLoaded(pid, dll)) {
            Log.Information("[客户端注入] 客户端已加载该模块，跳过重复注入：PID={0}", pid);
            return (true, $"客户端已加载该模块（{Path.GetFileName(dll)}），无需重复注入", dll);
        }

        var titles = GetVisibleWindowTitles(pid);
        var title = titles.Count > 0 ? titles[0] : "（无可见窗口）";

        var text =
            "已检测到自定义客户端已进服！\n\n" +
            $"进程名：{procName}\n" +
            $"客户端 PID：{pid}\n" +
            $"窗口标题：{title}\n" +
            $"注入 DLL：{Path.GetFileName(dll)}\n\n" +
            "是否立即对该客户端执行注入？\n\n" +
            "点击「是」→ 立即注入\n" +
            "点击「否」→ 跳过本次注入";

        Log.Information("[客户端注入] 弹出确认框：PID={0}，进程名={1}，DLL={2}", pid, procName, dll);

        var choice = MessageBoxW(IntPtr.Zero, text, "Q盒 — 自定义客户端注入确认",
            MB_YESNO | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);

        if (choice != IDYES) {
            Log.Information("[客户端注入] 用户点击「否」，跳过注入");
            return (false, "用户选择跳过本次注入", dll);
        }

        if (!IsProcess64Bit(pid, out var bitDetail) && !string.IsNullOrEmpty(bitDetail)) {
            Log.Warning("[客户端注入] 位数校验提示：{0}", bitDetail);
            MessageBoxW(IntPtr.Zero, $"注入失败：\n\n位数不匹配：{bitDetail}",
                "Q盒 — 注入失败", MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            return (false, $"位数不匹配：{bitDetail}", dll);
        }

        Log.Information("[客户端注入] 开始注入自定义客户端：PID={0}，DLL={1}", pid, dll);
        bool ok;
        var reason = string.Empty;
        try {
            ok = ProcessInjector.InjectDll(pid, dll);
            if (!ok) {
                reason = "远线程注入失败：常见原因是 Q盒 权限不足（请以管理员身份运行）、被反作弊/杀软拦截，具体 Win32 错误码见日志";
            }
        } catch (Exception ex) {
            ok = false;
            reason = $"注入过程异常：{ex.Message}";
            Log.Error("[客户端注入] 注入异常：{0}", ex.Message);
        }

        if (ok) {
            reason = "自定义客户端注入成功";
            MatrixRuntimeState.CustomClientInjected = true;
            Log.Information("[客户端注入] 自定义客户端注入成功：PID={0}", pid);
            try {
                ProcessInjector.NotifyInjectionSuccess(pid,
                    NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
            } catch {
                // 聊天提示失败不影响注入结果
            }
        }

        var resultText = ok
            ? $"自定义客户端注入成功！\n\n" +
              $"DLL：{Path.GetFileName(dll)}\n" +
              $"客户端 PID：{pid}"
            : $"注入失败：\n\n{reason}";

        MessageBoxW(IntPtr.Zero, resultText,
            ok ? "Q盒 — 注入成功" : "Q盒 — 注入失败",
            MB_OK | (ok ? MB_ICONINFORMATION : MB_ICONERROR) | MB_TOPMOST | MB_SETFOREGROUND);

        return (ok, reason, dll);
    }

    /// <summary>
    /// 【兜底】自动检测不到「经代理进服的客户端」时，枚举本机所有候选 MC 客户端进程，
    /// 逐个弹窗让用户挑选要注入的那个。
    ///
    /// 为什么需要它：自动检测依赖「客户端 → 代理端口」的 ESTABLISHED TCP 连接。
    /// 但下列情况都会让检测落空，而进程本身其实好好活着：
    ///   · 玩家端连的是防崩桥 25567 / DLL 25565，而不是 Q盒 代理端口；
    ///   · 玩家已从游戏世界退回到服务器列表页（连接断了，进程还在）；
    ///   · 客户端走 IPv6 回环 (::1) 而检测只扫 IPv4。
    /// 此时旧实现直接抛 NotFound → 前端只能看到一坨异常堆栈，连弹窗都见不到。
    /// 现在改为：把候选进程列出来让用户自己确认，永远有弹窗、永远不抛异常。
    /// </summary>
    /// <param name="excludePids">要排除的 PID（Q盒 自身、白端影子端等）。</param>
    /// <returns>(是否已注入, 原因说明, 使用的 DLL 路径, 实际注入的 PID)</returns>
    public static (bool Ok, string Reason, string Dll, int Pid) PickAndInjectCustomClient(IEnumerable<int>? excludePids = null) {
        var dll = ResolveWhiteHookDll(out var dllReason);
        if (string.IsNullOrEmpty(dll)) {
            Log.Warning("[客户端注入] DLL 未就绪：{0}", dllReason);
            MessageBoxW(IntPtr.Zero, $"无法注入自定义客户端：\n\n{dllReason}",
                "Q盒 — 注入失败", MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            return (false, dllReason, string.Empty, -1);
        }

        var exclude = new HashSet<int>(excludePids ?? Array.Empty<int>());
        try {
            exclude.Add(Process.GetCurrentProcess().Id);
        } catch {
            // 忽略
        }
        // 白端影子端不是注入目标（白端注入走 InjectWhite 那条路）
        if (TrackedPid > 0) {
            exclude.Add(TrackedPid);
        }

        var candidates = EnumerateClientCandidates(exclude);
        if (candidates.Count == 0) {
            const string none =
                "没有找到任何可注入的 Minecraft 客户端进程。\n\n" +
                "请先用你的启动器(PCL / HMCL 等)把游戏真正启动起来，\n" +
                "进入游戏后再回到 Q盒 点「注入自定义客户端」。";
            Log.Warning("[客户端注入] 未枚举到任何候选客户端进程");
            MessageBoxW(IntPtr.Zero, none, "Q盒 — 未找到客户端",
                MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND);
            return (false, "未找到任何可注入的 Minecraft 客户端进程", dll, -1);
        }

        Log.Information("[客户端注入] 自动检测失败，转入手动挑选：共 {0} 个候选进程", candidates.Count);

        for (var i = 0; i < candidates.Count; i++) {
            var (pid, procName, title, memMb) = candidates[i];

            if (AlreadyLoaded(pid, dll)) {
                Log.Information("[客户端注入] PID={0} 已加载该模块，跳过", pid);
                continue;
            }

            var text =
                "没有自动检测到「经 Q盒 代理进服」的客户端，\n" +
                "已为你列出本机正在运行的 Minecraft 客户端，请确认要注入哪一个：\n\n" +
                $"────── 候选 {i + 1} / {candidates.Count} ──────\n" +
                $"进程名：{procName}\n" +
                $"PID：{pid}\n" +
                $"内存占用：{memMb} MB\n" +
                $"窗口标题：{title}\n" +
                $"注入 DLL：{Path.GetFileName(dll)}\n\n" +
                "点击「是」→ 注入这个进程\n" +
                "点击「否」→ 看下一个候选\n" +
                "点击「取消」→ 放弃本次注入";

            var choice = MessageBoxW(IntPtr.Zero, text, "Q盒 — 手动选择注入目标",
                MB_YESNOCANCEL | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);

            if (choice == IDCANCEL) {
                Log.Information("[客户端注入] 用户取消手动挑选");
                return (false, "用户取消了本次注入", dll, -1);
            }
            if (choice != IDYES) {
                continue; // 「否」→ 下一个候选
            }

            return DoInjectWithDialogs(pid, procName, dll);
        }

        const string exhausted =
            "已看完全部候选进程，你没有选择任何一个。\n\n" +
            "如果列表里没有你的客户端，请确认：\n" +
            "  · 游戏是否真的已经启动并进入了世界；\n" +
            "  · Q盒 是否以管理员身份运行（否则看不到高权限进程）。";
        MessageBoxW(IntPtr.Zero, exhausted, "Q盒 — 未选择注入目标",
            MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND);
        return (false, "用户未从候选列表中选择任何进程", dll, -1);
    }

    /// <summary>
    /// 枚举本机可能是 Minecraft 客户端的进程。
    /// 判定：进程名命中 java/javaw/minecraft/启动器关键字，且工作集 &gt; 200MB（滤掉启动器自身的小进程）。
    /// 按内存倒序 —— 真正在跑游戏的那个通常吃内存最多，排最前面减少用户翻页次数。
    /// </summary>
    private static List<(int Pid, string ProcName, string Title, long MemMb)> EnumerateClientCandidates(HashSet<int> exclude) {
        var nameHints = new[] { "javaw", "java", "minecraft", "hmcl", "pcl", "bakaxl", "launcher" };
        var list = new List<(int, string, string, long)>();

        Process[] all;
        try {
            all = Process.GetProcesses();
        } catch (Exception ex) {
            Log.Warning("[客户端注入] 枚举进程失败：{0}", ex.Message);
            return list;
        }

        foreach (var p in all) {
            int pid;
            string pname;
            long mem;
            try {
                pid = p.Id;
                pname = p.ProcessName;
                mem = p.WorkingSet64 / 1048576;
            } catch {
                continue;
            }

            if (exclude.Contains(pid)) {
                continue;
            }
            var lower = pname.ToLowerInvariant();
            if (!nameHints.Any(h => lower.Contains(h))) {
                continue;
            }
            // 游戏本体至少也得几百 MB；低于阈值的多半是启动器进程或编译服务
            if (mem < 200) {
                continue;
            }

            var titles = GetVisibleWindowTitles(pid);
            var title = titles.Count > 0 ? titles[0] : "（无可见窗口）";
            list.Add((pid, pname, title, mem));
        }

        return list.OrderByDescending(x => x.Item4).ToList();
    }

    /// <summary>执行注入并弹出结果框（供自动检测与手动挑选两条路复用）。</summary>
    private static (bool Ok, string Reason, string Dll, int Pid) DoInjectWithDialogs(int pid, string procName, string dll) {
        if (!IsProcess64Bit(pid, out var bitDetail) && !string.IsNullOrEmpty(bitDetail)) {
            Log.Warning("[客户端注入] 位数校验提示：{0}", bitDetail);
            MessageBoxW(IntPtr.Zero, $"注入失败：\n\n位数不匹配：{bitDetail}",
                "Q盒 — 注入失败", MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            return (false, $"位数不匹配：{bitDetail}", dll, pid);
        }

        Log.Information("[客户端注入] 开始注入：PID={0}（{1}），DLL={2}", pid, procName, dll);
        bool ok;
        var reason = string.Empty;
        try {
            ok = ProcessInjector.InjectDll(pid, dll);
            if (!ok) {
                reason = "远线程注入失败：常见原因是 Q盒 权限不足（请以管理员身份运行）、被反作弊/杀软拦截，具体 Win32 错误码见日志";
            }
        } catch (Exception ex) {
            ok = false;
            reason = $"注入过程异常：{ex.Message}";
            Log.Error("[客户端注入] 注入异常：{0}", ex.Message);
        }

        if (ok) {
            reason = "自定义客户端注入成功";
            MatrixRuntimeState.CustomClientInjected = true;
            Log.Information("[客户端注入] 注入成功：PID={0}", pid);
            try {
                ProcessInjector.NotifyInjectionSuccess(pid,
                    NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
            } catch {
                // 聊天提示失败不影响注入结果
            }
        }

        var resultText = ok
            ? $"自定义客户端注入成功！\n\n进程名：{procName}\nPID：{pid}\nDLL：{Path.GetFileName(dll)}"
            : $"注入失败：\n\n{reason}";

        MessageBoxW(IntPtr.Zero, resultText,
            ok ? "Q盒 — 注入成功" : "Q盒 — 注入失败",
            MB_OK | (ok ? MB_ICONINFORMATION : MB_ICONERROR) | MB_TOPMOST | MB_SETFOREGROUND);

        return (ok, reason, dll, pid);
    }

    #endregion

    #region 自动注入（进布吉岛后无需点击，后台自动注入）

    private static Thread? _autoThread;
    private static volatile bool _autoRunning;

    /// <summary>
    /// 启动「自动注入」后台线程：白端进入布吉岛后无需用户点弹窗，自动注入 MinecraftProxy.dll。
    /// 这是对「桌面弹窗手动点」的兜底——避免用户没看到弹窗 / 没点「是」导致白端始终没注入、
    /// 进而 25565/25567 全死、玩家端进不去。手动弹窗仍保留：谁先注入成功，另一个检测到已注入后自动退出。
    /// </summary>
    public static void StartAutoInjectWhenInBujidao(int pid) {
        if (pid <= 0) {
            return;
        }
        if (_autoRunning) {
            return;
        }
        _autoRunning = true;
        _autoThread = new Thread(() => AutoInjectLoop(pid)) {
            IsBackground = true,
            Name = "WhiteAutoInject"
        };
        _autoThread.Start();
        Log.Information("[白端注入] 自动注入监视器已启动（白端进布吉岛后将自动注入，无需手动点弹窗）");
    }

    private static void AutoInjectLoop(int pid) {
        try {
            // 最多轮询 ~10 分钟（200 * 3s）
            for (var i = 0; i < 200; i++) {
                bool injected;
                lock (Gate) {
                    injected = _injected;
                }
                if (injected || MatrixRuntimeState.WhiteClientInjected) {
                    Log.Information("[白端注入] 自动注入检测到已完成（手动或自动），退出自动线程");
                    return;
                }

                bool alive;
                try {
                    var p = Process.GetProcessById(pid);
                    alive = !p.HasExited;
                } catch {
                    alive = false;
                }
                if (!alive) {
                    Log.Warning("[白端注入] 白端进程已退出，自动注入中止");
                    return;
                }

                var inBj = IsWindowInBujidao(pid, out var title);
                var hasConn = HasGameConnection(pid);
                if (!inBj && !hasConn) {
                    Thread.Sleep(3000);
                    continue;
                }

                Log.Information("[白端注入] 自动注入：检测到白端已进入布吉岛（窗口标题：{0}），开始注入…", title);
                var (ok, reason, dll) = InjectWhite(pid, force: false);
                if (ok) {
                    var portUp = IsDllPortListening(25565);
                    var text = $"白端已自动注入成功！\n\n" +
                               $"DLL：{Path.GetFileName(dll)}\n" +
                               $"25565 端口就绪：{(portUp ? "是" : "未检测到（请确认白端真正进服）")}\n\n" +
                               $"现在用你的玩家端（PCL / 启动器）连接：\n" +
                               $"    127.0.0.1:25567  （推荐：防崩桥，适配 VFP / 1.20.6→26.2）\n" +
                               $"    127.0.0.1:25565  （原生 1.20.6 直连）\n\n" +
                               $"⚠ 切勿连接 25566 代理！那会经代理去真·布吉岛占同一账号，把白端顶下线。";
                    MessageBoxW(IntPtr.Zero, text, "Q盒 — 白端自动注入成功",
                        MB_OK | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);
                    return;
                }

                Log.Warning("[白端注入] 自动注入本轮失败：{0}；3 秒后重试", reason);
                Thread.Sleep(3000);
            }
            Log.Warning("[白端注入] 自动注入超时（始终未检测到进布吉岛），等待用户手动弹窗或网页按钮触发");
        } catch (Exception ex) {
            Log.Warning("[白端注入] 自动注入线程异常：{0}", ex.Message);
        } finally {
            _autoRunning = false;
        }
    }

    /// <summary>探测本地 25565 是否已被注入的 DLL 接管（DLL 注入成功后会在白端 JVM 内起 BServer 绑 0.0.0.0:25565）。</summary>
    private static bool IsDllPortListening(int port = 25565, int timeoutMs = 400) {
        try {
            using var client = new TcpClient();
            var ar = client.BeginConnect("127.0.0.1", port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) {
                return false;
            }
            client.EndConnect(ar);
            return client.Connected;
        } catch {
            return false;
        }
    }

    #endregion
}
