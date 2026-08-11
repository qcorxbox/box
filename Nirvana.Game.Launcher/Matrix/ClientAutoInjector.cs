using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// 客户端即时注入器（无影子端架构）。
///
/// 设计完全对齐参考实现 SakuraTools 的 <c>injector/cli.c</c>：
///   1) 后台线程以固定间隔（默认 200ms）<c>EnumWindows</c> 扫描全部可见窗口；
///   2) 一旦发现「标题命中关键字」的 Java/MC 进程，<b>在那一瞬间直接注入</b>，
///      不弹确认框、不等待 TCP 连接、不等待"布吉岛"以外的任何条件；
///   3) 注入后探测 127.0.0.1:25565 是否被 DLL 接管，以此判定成败
///      （<b>不能</b>用聊天栏提示判定——第三方 MinecraftProxy.dll 不实现 Q盒 的 QBoxMatrix 命名管道）。
///
/// 与旧 <see cref="WhiteClientInjector"/> 的区别：
///   - 旧的是「白端影子端」专用：登记白端 PID → 等进布吉岛 → 弹窗让用户点「是」→ 才注入。
///     影子端会用同一个账号真登录占号，玩家自己的客户端再登就被顶下线（"号被影子端顶了"）。
///   - 本类不区分白端/自定义客户端，<b>谁开窗就注入谁</b>，全程无影子端、无录制回放、无 25567 中继桥。
/// </summary>
public static class ClientAutoInjector {
    #region Win32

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

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONINFORMATION = 0x00000040;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;

    #endregion

    #region 配置

    /// <summary>安全读取配置：NirvanaConfig.GetValue 在键不存在时抛 KeyNotFoundException，必须兜。</summary>
    private static T Cfg<T>(string key, T fallback) {
        try {
            return NirvanaConfig.GetValue(key, () => fallback);
        } catch {
            return fallback;
        }
    }

    /// <summary>扫描间隔毫秒（SakuraTools 用 50ms；默认 200ms 更省 CPU 且足够"瞬间"）。</summary>
    private static int ScanIntervalMs => Math.Max(50, Cfg("matrix_inject_scan_interval_ms", 200));

    /// <summary>
    /// 命中即注入的窗口标题关键字（逗号分隔）。
    /// 默认同时覆盖「布吉岛服务器」与「通用 MC 客户端」两类标题，
    /// 避免像旧实现那样死等"布吉岛"三个字——网易端 / 第三方端标题未必带它，一等就是永远。
    /// </summary>
    private static string[] Keywords {
        get {
            var raw = Cfg("matrix_inject_window_keywords", "布吉岛,Bujidao,HeyPixel,Heypixel,Minecraft,我的世界");
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    /// <summary>是否必须命中关键字。false = 任意 Java 进程一开窗就注入（激进模式）。</summary>
    private static bool RequireKeyword => Cfg("matrix_inject_require_keyword", true);

    /// <summary>注入成功后是否弹一次提示框（让用户知道已注入，而不是"注入了个寂寞"）。</summary>
    private static bool PopupOnSuccess => Cfg("matrix_inject_popup_on_success", true);

    /// <summary>候选进程名关键字（去 .exe）。命中其一才考虑注入。</summary>
    private static string[] ProcHints {
        get {
            var raw = Cfg("matrix_inject_process_hints", "javaw,java");
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    #endregion

    #region 生命周期

    private static Thread? _thread;
    private static volatile bool _running;

    /// <summary>已处理过的 PID（无论成败都不重复尝试，避免对同一进程刷屏注入）。</summary>
    private static readonly HashSet<int> Handled = new();
    private static readonly object Gate = new();

    /// <summary>本次运行是否已有任意进程注入成功。</summary>
    public static bool AnyInjected { get; private set; }

    /// <summary>最近一次注入成功的 PID（-1 表示还没有）。</summary>
    public static int LastInjectedPid { get; private set; } = -1;

    /// <summary>
    /// 启动即时注入监视器。幂等：重复调用只会有一个线程在跑。
    /// 建议在 Q盒 后端启动时就调用——这样用户用任何启动器（PCL/HMCL/网易端）拉起游戏，
    /// 窗口一出现就会被注入，不需要用户回到 Q盒 点任何按钮。
    /// </summary>
    public static void Start() {
        if (!Cfg("matrix_client_auto_inject", true)) {
            Log.Information("[即时注入] 已关闭（matrix_client_auto_inject=false），不启动窗口监视器");
            return;
        }
        if (_running) {
            return;
        }
        _running = true;

        _thread = new Thread(Loop) {
            IsBackground = true,
            Name = "ClientAutoInjector"
        };
        _thread.Start();
        Log.Information("[即时注入] 窗口监视器已启动：每 {0}ms 扫描一次，命中「{1}」的 MC 窗口将被立即注入",
            ScanIntervalMs, string.Join("/", Keywords));
    }

    /// <summary>停止监视器。</summary>
    public static void Stop() {
        _running = false;
    }

    /// <summary>清空已处理 PID 记录（用户想对同一进程重试注入时调用）。</summary>
    public static void ResetHandled() {
        lock (Gate) {
            Handled.Clear();
        }
        Log.Information("[即时注入] 已清空「已处理进程」记录，下轮扫描将重新尝试注入");
    }

    #endregion

    #region 扫描与注入

    private static void Loop() {
        Log.Information("[即时注入] 开始扫描 MC 客户端窗口…（无影子端模式：谁开窗就注入谁）");
        var selfPid = 0;
        try {
            selfPid = Process.GetCurrentProcess().Id;
        } catch {
            // 忽略
        }

        while (_running) {
            try {
                var hit = FindInjectTarget(selfPid);
                if (hit.Pid > 0) {
                    lock (Gate) {
                        // 双检：可能在枚举期间被别的路径处理过
                        if (Handled.Contains(hit.Pid)) {
                            continue;
                        }
                        Handled.Add(hit.Pid);
                    }

                    Log.Information("[即时注入] 命中目标窗口 → 立即注入：PID={0}（进程名={1}，标题={2}）",
                        hit.Pid, hit.ProcName, hit.Title);
                    InjectNow(hit.Pid, hit.ProcName, hit.Title);
                }
            } catch (Exception ex) {
                Log.Warning("[即时注入] 扫描异常（已忽略，继续）：{0}", ex.Message);
            }

            Thread.Sleep(ScanIntervalMs);
        }

        Log.Information("[即时注入] 窗口监视器已停止");
    }

    /// <summary>扫描一轮，返回第一个应当注入的目标（没有则 Pid=-1）。</summary>
    private static (int Pid, string ProcName, string Title) FindInjectTarget(int selfPid) {
        var result = (-1, string.Empty, string.Empty);
        var keys = Keywords;
        var hints = ProcHints;
        var requireKey = RequireKeyword;

        EnumWindows((hWnd, _) => {
            try {
                if (!IsWindowVisible(hWnd)) {
                    return true;
                }

                var len = GetWindowTextLengthW(hWnd);
                if (len <= 0) {
                    return true;
                }

                GetWindowThreadProcessId(hWnd, out var pid);
                if (pid <= 0 || pid == selfPid) {
                    return true;
                }

                lock (Gate) {
                    if (Handled.Contains(pid)) {
                        return true;
                    }
                }

                // 进程名过滤：只认 Java 系进程（MC 客户端本体）
                string pname;
                try {
                    pname = Process.GetProcessById(pid).ProcessName;
                } catch {
                    return true;
                }
                var lower = pname.ToLowerInvariant();
                if (!hints.Any(h => lower.Contains(h.ToLowerInvariant()))) {
                    return true;
                }

                var sb = new StringBuilder(len + 2);
                GetWindowTextW(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (string.IsNullOrWhiteSpace(title)) {
                    return true;
                }

                if (requireKey && !keys.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase))) {
                    return true;
                }

                result = (pid, pname, title);
                return false; // 找到就停止枚举
            } catch {
                return true;
            }
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>对目标进程执行注入，并用 25565 端口探测判定成败。</summary>
    private static void InjectNow(int pid, string procName, string title) {
        var dll = WhiteClientInjector.ResolveWhiteHookDll(out var dllReason);
        if (string.IsNullOrEmpty(dll)) {
            Log.Error("[即时注入] 注入 DLL 不可用：{0}", dllReason);
            return;
        }

        // 反射式注入后 DLL 不在目标模块列表里（IsModuleLoaded 会漏判），故改用「25565 是否已被接管」兜底：
        // 若端口已经有人监听，说明先前已注入成功（或别的实例占着），直接跳过，避免对同进程二次注入把代理状态搞乱。
        if (IsPortListening(25565)) {
            Log.Information("[即时注入] 127.0.0.1:25565 已在监听，判定此前已注入成功，跳过重复注入：PID={0}", pid);
            AnyInjected = true;
            LastInjectedPid = pid;
            MatrixRuntimeState.MarkWhiteInjected(pid);
            return;
        }

        // 已经加载过同名模块 = 之前注入过，不重复注入（重复 LoadLibrary 会让 DLL 内部状态错乱）
        if (IsModuleLoaded(pid, dll)) {
            Log.Information("[即时注入] PID={0} 已加载 {1}，跳过重复注入", pid, Path.GetFileName(dll));
            AnyInjected = true;
            LastInjectedPid = pid;
            MatrixRuntimeState.MarkWhiteInjected(pid);
            return;
        }

        bool ok;
        try {
            ok = ProcessInjector.InjectDll(pid, dll);
        } catch (Exception ex) {
            Log.Error("[即时注入] 注入异常：PID={0}，{1}", pid, ex.Message);
            return;
        }

        if (!ok) {
            Log.Error("[即时注入] 注入失败：PID={0}。常见原因：Q盒 未以管理员运行（拿不到 SeDebugPrivilege）、" +
                      "目标为 32 位进程与 64 位 DLL 不匹配、被杀软/反作弊拦截。具体 Win32 错误码见上方日志", pid);
            if (PopupOnSuccess) {
                MessageBoxW(IntPtr.Zero,
                    $"注入失败！\n\n进程：{procName}（PID={pid}）\n标题：{title}\n\n" +
                    "最常见原因：Q盒 没有以【管理员身份】运行。\n" +
                    "请右键 Q盒 →「以管理员身份运行」后重开游戏再试。",
                    "Q盒 — 注入失败", MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            }
            return;
        }

        AnyInjected = true;
        LastInjectedPid = pid;
        MatrixRuntimeState.MarkWhiteInjected(pid);

        // 成败判据 = 端口，不是聊天栏。第三方 DLL 不实现 QBoxMatrix 管道，聊天栏永远不会有提示，
        // 拿它判断会得到"注入了个寂寞"的假阴性结论。对齐 SakuraTools 的 proxy_listener_ready 检查。
        var portUp = false;
        for (var i = 0; i < 40 && !portUp; i++) {
            portUp = IsPortListening(25565);
            if (!portUp) {
                Thread.Sleep(300);
            }
        }

        if (portUp) {
            Log.Information("[即时注入] ✅ 注入成功且 127.0.0.1:25565 已就绪（PID={0}，DLL={1}）",
                pid, Path.GetFileName(dll));
        } else {
            Log.Warning("[即时注入] 注入请求已发出，但 12 秒内 25565 未监听（PID={0}）——" +
                        "DLL 可能要等游戏真正进入服务器后才开端口，可继续观察", pid);
        }

        if (PopupOnSuccess) {
            var text = portUp
                ? $"注入成功！\n\n进程：{procName}（PID={pid}）\n标题：{title}\nDLL：{Path.GetFileName(dll)}\n\n" +
                  "127.0.0.1:25565 已就绪，现在可以用第二个客户端连接它。"
                : $"注入请求已发出。\n\n进程：{procName}（PID={pid}）\nDLL：{Path.GetFileName(dll)}\n\n" +
                  "但 25565 端口尚未监听——通常需要游戏真正进入服务器后才会开端口，请先进服再看。";
            MessageBoxW(IntPtr.Zero, text, "Q盒 — 客户端注入",
                MB_OK | MB_ICONINFORMATION | MB_TOPMOST | MB_SETFOREGROUND);
        }
    }

    /// <summary>目标进程是否已加载该 DLL（按模块文件名比对）。</summary>
    private static bool IsModuleLoaded(int pid, string dllPath) {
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
            // 权限不足无法枚举模块时按"未加载"处理，交由注入阶段兜底
        }
        return false;
    }

    /// <summary>探测本地端口是否有人监听。</summary>
    private static bool IsPortListening(int port, int timeoutMs = 400) {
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
