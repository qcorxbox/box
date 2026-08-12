using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nirvana.Common;
using Nirvana.Common.Utils;
using Serilog;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// Matrix 进程注入器：自动检测《我的世界》盒子进程，并注入 Hook DLL 以加载 Native 协议。
/// 仿 Mass.WinUI 的 ShadowClient / Native 协议加载思路，但改为"托管盒子白端"方式。
///
/// 注入采用经典 LoadLibraryW 远线程注入（OpenProcess -> VirtualAllocEx -> WriteProcessMemory
/// -> CreateRemoteThread(LoadLibraryW)）。Hook DLL 由调用方提供（含 Native 协议加载逻辑），
/// 其导出函数约定见 <see cref="NativeProtocolHook"/>。
/// </summary>
public static class ProcessInjector {
    private const uint PROCESS_ALL_ACCESS = 0x001F0FFF;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint WAIT_TIMEOUT = 0x102;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint nSize, out int lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, uint dwStackSize, IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out int lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>待检测的盒子进程名（去 .exe 后缀匹配）。可在 NirvanaConfig 的 matrix_box_process_names 覆盖。</summary>
    public static string[] BoxProcessNames {
        get {
            var raw = NirvanaConfig.GetValue("matrix_box_process_names", () => "MinecraftBox.exe,我的世界盒子.exe,mcbox.exe");
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      .Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
                      .ToArray();
        }
    }

    /// <summary>
    /// 等待目标进程的主窗口出现（对齐 Mass/MSS 的 <c>ShadowJavaGame.WaitWindow()</c>）。
    /// 影子端(白端)必须真正起窗口，游戏才会走完整的登录/握手链路并稳定持有凭据；
    /// 仅起进程不等窗口时，JVM 可能还在加载资源就被后续步骤当成"已就绪"。
    /// </summary>
    /// <param name="pid">目标进程 PID。</param>
    /// <param name="timeoutMs">最长等待毫秒数，默认 120 秒（首次启动需解压/校验资源，耗时较长）。</param>
    /// <returns>窗口是否在超时前出现。</returns>
    public static bool WaitForGameWindow(int pid, int timeoutMs = 120000) {
        if (pid <= 0) {
            Log.Warning("[影子端] 等待窗口失败：PID 无效（{0}）", pid);
            return false;
        }

        Process process;
        try {
            process = Process.GetProcessById(pid);
        } catch (Exception ex) {
            Log.Error("[影子端] 等待窗口失败：无法获取进程 PID={0}（{1}）", pid, ex.Message);
            return false;
        }

        Log.Information("[影子端] 正在等待游戏窗口出现（PID={0}，最长 {1} 秒）…", pid, timeoutMs / 1000);
        var sw = Stopwatch.StartNew();
        var lastReport = 0L;

        while (sw.ElapsedMilliseconds < timeoutMs) {
            try {
                if (process.HasExited) {
                    Log.Error("[影子端] 游戏进程 PID={0} 在窗口出现前已退出（退出码 {1}）", pid, process.ExitCode);
                    return false;
                }

                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero) {
                    Log.Information("[影子端] 游戏窗口已出现（PID={0}，句柄=0x{1:X}，耗时 {2:F1} 秒）",
                        pid, process.MainWindowHandle.ToInt64(), sw.Elapsed.TotalSeconds);
                    return true;
                }
            } catch (Exception ex) {
                Log.Warning("[影子端] 等待窗口时读取进程状态异常：{0}", ex.Message);
                return false;
            }

            // 每 10 秒播报一次进度，避免用户以为卡死
            if (sw.ElapsedMilliseconds - lastReport >= 10000) {
                lastReport = sw.ElapsedMilliseconds;
                Log.Information("[影子端] 仍在等待游戏窗口…已等待 {0} 秒", sw.ElapsedMilliseconds / 1000);
            }

            System.Threading.Thread.Sleep(500);
        }

        Log.Warning("[影子端] 等待游戏窗口超时（PID={0}，已等待 {1} 秒）——进程仍在运行，可能仍在加载资源", pid, timeoutMs / 1000);
        return false;
    }

    /// <summary>按进程名查找第一个盒子进程。</summary>
    public static Process? FindBoxProcess() {
        var names = BoxProcessNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try {
            return Process.GetProcesses().FirstOrDefault(p => {
                try {
                    return names.Contains(p.ProcessName);
                } catch {
                    return false;
                }
            });
        } catch {
            return null;
        }
    }

    /// <summary>
    /// 注入成功后，通过命名管道 <c>\\.\pipe\QBoxMatrix</c> 通知已注入的 Hook DLL 在 MC 聊天栏显示提示文本。
    /// 约定（Hook DLL 须实现）：Host 一个 NamedPipeServerStream("QBoxMatrix")，收到 JSON
    /// <c>{"action":"chat","text":"..."}</c> 后把 text 写入游戏聊天栏（如模拟发送聊天 / tellraw）。
    /// 若 DLL 未监听该管道则静默跳过，不阻塞启动流程。
    /// </summary>
    public static void NotifyInjectionSuccess(int pid, string text) {
        if (pid <= 0 || string.IsNullOrWhiteSpace(text)) {
            return;
        }
        if (!NirvanaConfig.GetValue("matrix_inject_chat_enabled", () => true)) {
            return;
        }
        try {
            using var pipe = new NamedPipeClientStream(".", "QBoxMatrix", PipeDirection.Out, PipeOptions.None);
            pipe.Connect(500); // 短超时：DLL 不监听则放弃
            if (!pipe.IsConnected) {
                return;
            }
            var payload = JsonSerializer.Serialize(new { action = "chat", text });
            var bytes = Encoding.UTF8.GetBytes(payload);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            Log.Information("已通过管道通知 Hook DLL 在聊天栏显示：{0}", text);
        } catch (TimeoutException) {
            Log.Warning("Hook DLL 未监听命名管道 QBoxMatrix，跳过聊天提示");
        } catch (Exception ex) {
            Log.Warning("通知 Hook DLL 聊天提示失败（已忽略）：{0}", ex.Message);
        }
    }

    /// <summary>将 DLL 注入到指定 PID（LoadLibraryW 远线程注入）。成功发出注入请求返回 true。</summary>
    public static bool InjectDll(int pid, string dllPath) {
        Log.Information("[注入] 准备向进程 PID={0} 注入 Hook DLL：{1}", pid, dllPath);
        if (!File.Exists(dllPath)) {
            Log.Error("[注入] Hook DLL 不存在，无法注入：{0}", dllPath);
            throw new FileNotFoundException("Native 协议 Hook DLL 不存在", dllPath);
        }

        var hProcess = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
        if (hProcess == IntPtr.Zero) {
            var err = Marshal.GetLastWin32Error();
            Log.Error("[注入] OpenProcess 失败（PID={0}，Win32错误码={1}）——可能进程已退出或权限不足（需以管理员运行）", pid, err);
            return false;
        }

        IntPtr alloc = IntPtr.Zero;
        try {
            var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
            alloc = VirtualAllocEx(hProcess, IntPtr.Zero, (uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (alloc == IntPtr.Zero) {
                var err = Marshal.GetLastWin32Error();
                Log.Error("[注入] VirtualAllocEx 失败（PID={0}，Win32错误码={1}）", pid, err);
                return false;
            }

            if (!WriteProcessMemory(hProcess, alloc, pathBytes, (uint)pathBytes.Length, out _)) {
                var err = Marshal.GetLastWin32Error();
                Log.Error("[注入] WriteProcessMemory 失败（PID={0}，Win32错误码={1}）", pid, err);
                return false;
            }

            var hKernel = GetModuleHandle("kernel32.dll");
            var loadLib = GetProcAddress(hKernel, "LoadLibraryW");
            if (loadLib == IntPtr.Zero) {
                var err = Marshal.GetLastWin32Error();
                Log.Error("[注入] GetProcAddress(LoadLibraryW) 失败（Win32错误码={0}）", err);
                return false;
            }

            var thread = CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLib, alloc, 0, out _);
            if (thread == IntPtr.Zero) {
                var err = Marshal.GetLastWin32Error();
                Log.Error("[注入] CreateRemoteThread 失败（PID={0}，Win32错误码={1}）", pid, err);
                return false;
            }

            var wait = WaitForSingleObject(thread, 5000);
            var loadResult = 0u;
            var exitCodeRead = GetExitCodeThread(thread, out loadResult);
            CloseHandle(thread);
            if (wait == WAIT_TIMEOUT) {
                Log.Error("[注入] LoadLibraryW 远线程超时（PID={0}）", pid);
                return false;
            }

            if (!exitCodeRead || loadResult == 0) {
                var err = Marshal.GetLastWin32Error();
                Log.Error("[注入] LoadLibraryW 在目标进程中返回失败（PID={0}，线程返回=0x{1:X}，Win32错误码={2}）",
                    pid, loadResult, err);
                return false;
            }

            Log.Information("[注入] LoadLibraryW 已加载到 PID={0}（模块句柄=0x{1:X}）", pid, loadResult);
            return true;
        } finally {
            if (alloc != IntPtr.Zero) {
                VirtualFreeEx(hProcess, alloc, 0, MEM_RELEASE);
            }
            CloseHandle(hProcess);
        }
    }

    /// <summary>
    /// 一键流程：检测盒子进程并注入 Native 协议 Hook（依据 matrix_inject_enabled / matrix_hook_dll_path 配置）。
    /// 返回 true 表示已对盒子进程发起注入。
    /// </summary>
    public static bool InjectNativeProtocol() {
        if (!NirvanaConfig.GetValue("matrix_inject_enabled", () => false)) {
            return false;
        }

        var dll = NirvanaConfig.GetValue("matrix_hook_dll_path", () => string.Empty);
        if (string.IsNullOrEmpty(dll)) {
            return false;
        }

        var box = FindBoxProcess();
        if (box == null) {
            return false;
        }

        var ok = InjectDll(box.Id, dll);
        if (ok) {
            NotifyInjectionSuccess(box.Id, NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
        }
        return ok;
    }

    /// <summary>
    /// 配合"启动白端"功能：向已启动的白端游戏进程注入 Native 协议 Hook。
    /// 在 LaunchMessage 启动白端（LauncherService.LaunchGameAsync 之后）调用，传入 launcherService.GetPid()。
    /// 受 matrix_inject_white_client / matrix_inject_enabled / matrix_hook_dll_path 控制。
    ///
    /// ⚠ 默认不注入白端：影子端模式下白端只是「认证工具人」，登录拿到会话后就交给自定义客户端游玩，
    /// 它自身不需要任何 Native Hook。而布吉岛(Heypixel)反作弊会扫描游戏进程已加载的模块列表，
    /// 一旦发现 QBoxHook.dll 这类外部注入的 DLL 就直接判定为外挂。要恢复旧行为请把
    /// matrix_inject_white_client 置为 true。
    /// </summary>
    public static bool InjectIntoWhiteClient(int whiteClientPid) {
        if (!NirvanaConfig.GetValue("matrix_inject_white_client", () => false)) {
            Log.Information("[注入] 已跳过白端注入（matrix_inject_white_client=false）：影子端模式下白端只负责认证，" +
                            "注入会被布吉岛反作弊判定为外挂。Hook 只注入真正游玩的自定义客户端。");
            return false;
        }

        Log.Information("[注入] 开始向白端进程注入（PID={0}）", whiteClientPid);
        Log.Warning("[注入] 注意：白端注入已被布吉岛(Heypixel)反作弊检测过，如被判外挂请在设置中关闭 matrix_inject_white_client");
        if (whiteClientPid <= 0) {
            Log.Warning("[注入] 白端 PID 无效（{0}），跳过注入", whiteClientPid);
            return false;
        }

        if (!NirvanaConfig.GetValue("matrix_inject_enabled", () => false)) {
            Log.Warning("[注入] matrix_inject_enabled 未开启，跳过白端注入（请在设置中开启 Matrix 注入）");
            return false;
        }

        var dll = NirvanaConfig.GetValue("matrix_hook_dll_path", () => string.Empty);
        if (string.IsNullOrEmpty(dll)) {
            Log.Error("[注入] matrix_hook_dll_path 未配置，无法注入白端（请设置 Hook DLL 路径）");
            return false;
        }

        var ok = InjectDll(whiteClientPid, dll);
        if (ok) {
            Log.Information("[注入] 白端注入请求已发出，等待 Hook DLL 加载 Native 协议…");
            NotifyInjectionSuccess(whiteClientPid, NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
        } else {
            Log.Error("[注入] 向白端 PID={0} 注入失败（详见上述错误）", whiteClientPid);
        }
        return ok;
    }

    /// <summary>
    /// Resolve the JVM proxy DLL without requiring a path in the UI. The legacy
    /// matrix_hook_dll_path is still used by the old manual Hook APIs, but the
    /// automatic A/JVM path must never select an unrelated QBoxHook DLL.
    /// </summary>
    public static string? ResolveNativeProtocolDll() {
        string configured;
        try {
            configured = NirvanaConfig.GetValue("matrix_hook_dll_path", () => string.Empty);
        } catch {
            configured = string.Empty;
        }

        var baseDir = AppContext.BaseDirectory;
        var cwd = Directory.GetCurrentDirectory();
        var candidates = new List<string> {
            // The supplied SakuraTools build is the canonical JVM proxy for A.
            // Keep this path portable across Windows accounts while retaining
            // the exact Downloads\sakuratools layout used by the project.
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                         "Downloads", "sakuratools", "MinecraftProxy.dll"),
            Path.Combine(baseDir, "MinecraftProxy_msvc.dll"),
            Path.Combine(baseDir, "MinecraftProxy.dll"),
            Path.Combine(baseDir, "resources", "MinecraftProxy_msvc.dll"),
            Path.Combine(baseDir, "resources", "MinecraftProxy.dll"),
            Path.Combine(baseDir, "MatrixNative", "MinecraftProxy_msvc.dll"),
            Path.Combine(baseDir, "MatrixNative", "MinecraftProxy.dll"),
            Path.Combine(baseDir, "MatrixNative", "JvmProxyNative", "MinecraftProxy_msvc.dll"),
            Path.Combine(baseDir, "MatrixNative", "JvmProxyNative", "MinecraftProxy.dll"),
            Path.Combine(baseDir, "MatrixNative", "JvmProxyNative", "build", "Release", "MinecraftProxy_msvc.dll"),
            Path.Combine(cwd, "MatrixNative", "MinecraftProxy_msvc.dll"),
            Path.Combine(cwd, "MatrixNative", "MinecraftProxy.dll"),
            Path.Combine(cwd, "MatrixNative", "JvmProxyNative", "MinecraftProxy_msvc.dll"),
            Path.Combine(cwd, "MatrixNative", "JvmProxyNative", "MinecraftProxy.dll"),
            Path.Combine(cwd, "MatrixNative", "JvmProxyNative", "build", "Release", "MinecraftProxy_msvc.dll")
        };

        // A configured path is accepted only when its filename identifies a JVM
        // proxy. Keep it as a fallback so the supplied SakuraTools DLL above is
        // the deterministic A target whenever it is present. Existing QBoxHook
        // configuration remains valid for the old manual target APIs without
        // entering this JVM path.
        if (IsJvmProxyDllName(configured)) {
            candidates.Add(configured);
        }

        // Development runs normally start from Fantnel/bin/... while the
        // native build drops its output under the repository's MatrixNative.
        // Walk only the executable directory's parents; do not scan the disk.
        for (var dir = new DirectoryInfo(baseDir); dir != null; dir = dir.Parent) {
            candidates.Add(Path.Combine(dir.FullName, "MatrixNative", "MinecraftProxy_msvc.dll"));
            candidates.Add(Path.Combine(dir.FullName, "MatrixNative", "MinecraftProxy.dll"));
            candidates.Add(Path.Combine(dir.FullName, "MatrixNative", "JvmProxyNative", "build", "Release", "MinecraftProxy_msvc.dll"));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
            if (string.IsNullOrWhiteSpace(candidate)) {
                continue;
            }

            try {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full)) {
                    return full;
                }
            } catch {
                // Ignore malformed optional candidates and continue searching.
            }
        }

        return null;
    }

    private static bool IsJvmProxyDllName(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        return name.Contains("MinecraftProxy", StringComparison.OrdinalIgnoreCase)
               || name.Contains("GarlicProxy", StringComparison.OrdinalIgnoreCase)
               || name.Contains("JvmProxy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a JVM BServer DLL is available. The flag is intentionally
    /// separate from matrix_inject_enabled so the normal DotNetty proxy can
    /// keep using 25565 when no JVM proxy has been built.
    /// </summary>
    public static bool IsJvmBServerAvailable() {
        try {
            if (!NirvanaConfig.GetValue("matrix_jvm_bserver_enabled", () => true)) {
                return false;
            }
        } catch {
            return false;
        }

        var dll = ResolveNativeProtocolDll();
        if (dll == null) {
            return false;
        }

        // Do not move the normal DotNetty listener merely because a user has
        // configured an unrelated QBoxHook.dll. The JVM relay targets use the
        // conventional names below; a custom build can be named accordingly.
        return IsJvmProxyDllName(dll);
    }

    /// <summary>
    /// Automatic post-launch path for A. It waits for the Java runtime to load,
    /// injects the configured/bundled JVM proxy, and verifies that the module is
    /// present before reporting success. The native DLL then performs its own
    /// JVMTI/ClassLoader polling and installs the Netty relay/BServer.
    /// </summary>
    public static bool InjectJvmProxyAfterLaunch(int javaPid, int timeoutMs = 45000) {
        if (javaPid <= 0) {
            Log.Warning("[注入] A 端 PID 无效（{0}），跳过 JVM 注入", javaPid);
            return false;
        }

        if (!NirvanaConfig.GetValue("matrix_inject_enabled", () => true)) {
            Log.Information("[注入] matrix_inject_enabled=false，按配置跳过 A 端 JVM 注入");
            return false;
        }

        if (!NirvanaConfig.GetValue("matrix_jvm_bserver_enabled", () => true)) {
            Log.Information("[注入] matrix_jvm_bserver_enabled=false，跳过 A 端 JVM proxy 注入");
            return false;
        }

        var dll = ResolveNativeProtocolDll();
        if (dll == null) {
            Log.Error("[注入] 未找到 MinecraftProxy_msvc.dll；请先运行 MatrixNative/JvmProxyNative/build.bat，或配置 matrix_hook_dll_path");
            return false;
        }

        if (IsModuleLoaded(javaPid, dll)) {
            Log.Information("[注入] A 端 PID={0} 已加载 JVM 代理：{1}", javaPid, dll);
            return true;
        }

        var runtimeReady = WaitForJvmRuntime(javaPid, timeoutMs);
        if (!runtimeReady) {
            Log.Warning("[注入] A 端 PID={0} 未在 {1}s 内观察到 jvm.dll，仍尝试一次 LoadLibraryW（native DLL 会继续等待 JVM）",
                javaPid, timeoutMs / 1000);
        }

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++) {
            if (IsModuleLoaded(javaPid, dll)) {
                return true;
            }

            Log.Information("[注入] A 端 JVM 注入尝试 {0}/{1}（PID={2}）", attempt, maxAttempts, javaPid);
            if (InjectDll(javaPid, dll)) {
                var verifyUntil = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < verifyUntil) {
                    if (IsModuleLoaded(javaPid, dll)) {
                        Log.Information("[注入] A 端 JVM 代理已加载，等待 native JVMTI/Netty 初始化");
                        return true;
                    }

                    Thread.Sleep(250);
                }

                // LoadLibraryW succeeded but the module list can be delayed by
                // a protected JVM; one retry is safer than declaring failure.
                Log.Warning("[注入] LoadLibraryW 已返回成功，但暂未在模块列表中看到代理 DLL");
            }

            if (attempt < maxAttempts) {
                Thread.Sleep(1000);
            }
        }

        Log.Error("[注入] A 端 JVM 代理注入失败（PID={0}）", javaPid);
        return false;
    }

    private static bool WaitForJvmRuntime(int pid, int timeoutMs) {
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1000, timeoutMs));
        while (DateTime.UtcNow < deadline) {
            try {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) {
                    return false;
                }

                process.Refresh();
                if (process.Modules.Cast<ProcessModule>().Any(module =>
                        string.Equals(module.ModuleName, "jvm.dll", StringComparison.OrdinalIgnoreCase))) {
                    Log.Information("[注入] 已检测到 A 端 JVM 模块（PID={0}）", pid);
                    return true;
                }
            } catch {
                // The module snapshot can race JVM startup or be denied; retry.
            }

            Thread.Sleep(250);
        }

        return false;
    }

    private static bool IsModuleLoaded(int pid, string dllPath) {
        var moduleName = Path.GetFileName(dllPath);
        if (string.IsNullOrWhiteSpace(moduleName)) {
            return false;
        }

        try {
            using var process = Process.GetProcessById(pid);
            return process.Modules.Cast<ProcessModule>().Any(module =>
                string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(module.FileName, dllPath, StringComparison.OrdinalIgnoreCase));
        } catch {
            return false;
        }
    }

    /// <summary>
    /// 向任意目标进程注入 Native 协议 Hook（通用）。与 <see cref="InjectIntoWhiteClient"/> 同一套机制，
    /// 仅语义不同：此处注入目标是"自定义客户端"进程，而非白端自身
    /// （白端作为影子端只登录不进服，不被注入）。受 matrix_inject_enabled / matrix_hook_dll_path 控制。
    /// </summary>
    public static bool InjectIntoTarget(int targetPid) => InjectIntoTargetDetailed(targetPid).Ok;

    /// <summary>
    /// 与 <see cref="InjectIntoTarget"/> 相同，但额外返回失败原因，便于 API 把可读原因回传前端，
    /// 避免只有一个 injected=false 让用户无从排查。
    /// </summary>
    public static (bool Ok, string Reason) InjectIntoTargetDetailed(int targetPid) {
        Log.Information("[注入] 开始向自定义客户端进程注入（PID={0}）", targetPid);
        if (targetPid <= 0) {
            const string r = "目标进程 PID 无效";
            Log.Warning("[注入] {0}（{1}），跳过注入", r, targetPid);
            return (false, r);
        }

        if (!NirvanaConfig.GetValue("matrix_inject_enabled", () => false)) {
            const string r = "Matrix 注入开关(matrix_inject_enabled)未开启，请到「系统设置」中打开";
            Log.Warning("[注入] {0}", r);
            return (false, r);
        }

        var dll = NirvanaConfig.GetValue("matrix_hook_dll_path", () => string.Empty);
        if (string.IsNullOrWhiteSpace(dll)) {
            const string r = "未配置 Hook DLL 路径(matrix_hook_dll_path)。注入功能需要一个实现 Native 协议的原生 Hook DLL，"
                           + "但本项目并未包含该 DLL 源码，需你自行提供后在「系统设置」中填写其完整路径";
            Log.Error("[注入] {0}", r);
            return (false, r);
        }

        if (!File.Exists(dll)) {
            var r = $"Hook DLL 文件不存在：{dll}，请检查「系统设置」中的路径是否正确";
            Log.Error("[注入] {0}", r);
            return (false, r);
        }

        bool ok;
        try {
            ok = InjectDll(targetPid, dll);
        } catch (Exception ex) {
            var r = $"注入过程异常：{ex.Message}";
            Log.Error("[注入] {0}", r);
            return (false, r);
        }

        if (ok) {
            Log.Information("[注入] 注入请求已发出，等待 Hook DLL 加载 Native 协议…");
            NotifyInjectionSuccess(targetPid, NirvanaConfig.GetValue("matrix_inject_chat_text", () => "[Matrix] 注入成功"));
            return (true, "注入成功");
        }

        const string fail = "远线程注入失败，常见原因：Q盒 权限不足（请以管理员身份运行）、目标进程位数与 DLL 不匹配（32/64 位）、或被反作弊/杀软拦截；具体 Win32 错误码见上方日志";
        Log.Error("[注入] 向 PID={0} 注入失败：{1}", targetPid, fail);
        return (false, fail);
    }

    #region 代理客户端进程检测（基于 GetExtendedTcpTable）

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tableClass, int reserved);

    private const int AF_INET = 2;                  // IPv4
    private const int TCP_TABLE_OWNER_PID_ALL = 5;  // TCP_TABLE_OWNER_PID_ALL
    private const uint MIB_TCP_STATE_ESTABLISHED = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid {
        public uint State;     // MIB_TCP_STATE
        public uint LocalAddr; // 网络字节序
        public uint LocalPort; // 网络字节序
        public uint RemoteAddr;// 网络字节序
        public uint RemotePort;// 网络字节序
        public int Pid;
    }

    /// <summary>
    /// 通过 IPHelper 的 GetExtendedTcpTable 枚举全部 IPv4 TCP 连接（含 PID）。
    /// </summary>
    private static List<MibTcpRowOwnerPid> GetAllTcpRowsOwnerPid() {
        var rows = new List<MibTcpRowOwnerPid>();
        var bufSize = 0;
        // 第一次调用：获取所需缓冲区大小（预期返回 ERROR_INSUFFICIENT_BUFFER = 122）
        GetExtendedTcpTable(IntPtr.Zero, ref bufSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (bufSize <= 0) {
            return rows;
        }

        IntPtr buf = IntPtr.Zero;
        try {
            buf = Marshal.AllocHGlobal(bufSize);
            var ret = GetExtendedTcpTable(buf, ref bufSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (ret != 0) {
                return rows;
            }

            var numEntries = Marshal.ReadInt32(buf);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var rowPtr = IntPtr.Add(buf, 4); // 跳过 dwNumEntries
            for (var i = 0; i < numEntries; i++) {
                rows.Add(Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        } finally {
            if (buf != IntPtr.Zero) {
                Marshal.FreeHGlobal(buf);
            }
        }

        return rows;
    }

    /// <summary>主机字节序端口 -> 网络字节序(大端)。</summary>
    private static ushort Htons(ushort port) => (ushort)((port << 8) | (port >> 8));

    /// <summary>
    /// 查找"已连接到指定代理(远端地址 = host:port 且 ESTABLISHED)"的客户端进程 PID。
    /// 用于"白端影子端 + 自定义客户端"流程：用户用自己的启动器(如 PCL)连接布吉岛代理
    /// (默认 127.0.0.1:25565) 进服后，Q盒 通过本方法定位该客户端进程并注入。
    /// 排除自身(Q盒)进程；若存在多个匹配，优先返回非 java/javaw 的启动器进程。
    /// 仅支持 IPv4（127.0.0.1 / localhost 解析到 127.0.0.1）。
    /// </summary>
    /// <param name="requirePersistent">
    /// 是否要求连接是「持久的」。MC 的多人游戏列表每隔几秒就会对服务器条目做一次 Status ping，
    /// 那种连接拿到响应就立刻断开，但快照里同样是 ESTABLISHED，且和真正进服用的是同一个
    /// java 进程 —— 只看 PID 根本分不出来，会把"还停在服务器列表页"误报成"已进服"。
    /// 开启后改为间隔采样两次，只认两次都存在的同一条连接（按本地端口判定）：
    /// 进服连接的本地端口全程不变，而每次 ping 都是新的临时端口，自然被滤掉。
    /// </param>
    /// <returns>客户端进程 PID；未找到返回 -1</returns>
    public static int FindClientPidConnectedToProxy(string host, int port, bool verbose = true, bool requirePersistent = true) {
        if (string.IsNullOrWhiteSpace(host) || port <= 0) {
            return -1;
        }

        // localhost -> 127.0.0.1
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) {
            host = "127.0.0.1";
        }
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) {
            return -1;
        }

        // IPAddress.GetAddressBytes 对 IPv4 返回网络字节序，与结构体内地址字段一致
        var targetAddr = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
        var targetPortNet = Htons((ushort)port);
        var selfPid = Process.GetCurrentProcess().Id;

        // 采样一次：返回 本地端口 -> PID
        Dictionary<ushort, int> Sample() {
            var map = new Dictionary<ushort, int>();
            foreach (var row in GetAllTcpRowsOwnerPid()) {
                if (row.RemoteAddr != targetAddr) {
                    continue;
                }
                if ((ushort)row.RemotePort != targetPortNet) {
                    continue;
                }
                if (row.State != MIB_TCP_STATE_ESTABLISHED) {
                    continue;
                }
                if (row.Pid <= 0 || row.Pid == selfPid) {
                    continue;
                }
                map[(ushort)row.LocalPort] = row.Pid;
            }
            return map;
        }

        var first = Sample();
        if (first.Count == 0) {
            if (verbose) {
                Log.Warning("[注入] 未找到通过代理 {0}:{1} 连接的客户端进程（ESTABLISHED 状态）；请确认你的启动器已用该代理地址进服", host, port);
            }
            return -1;
        }

        var candidates = new List<int>();
        if (requirePersistent) {
            // 复采样取交集：ping 连接活不过这个间隔，进服连接的本地端口则保持不变
            System.Threading.Thread.Sleep(1200);
            var second = Sample();
            foreach (var (localPort, pid) in first) {
                if (second.TryGetValue(localPort, out var samePid) && samePid == pid) {
                    candidates.Add(pid);
                }
            }

            if (candidates.Count == 0) {
                if (verbose) {
                    Log.Warning("[注入] 检测到 {0} 条连向 {1}:{2} 的短命连接，但它们在 1.2 秒内就断开了 —— "
                              + "这是「多人游戏列表刷新(Status ping)」的特征，不是真正进服。"
                              + "请在启动器里点进服务器、真正进入游戏世界后再点注入", first.Count, host, port);
                }
                return -1;
            }
        } else {
            candidates.AddRange(first.Values);
        }

        candidates = candidates.Distinct().ToList();

        // 打印全部候选（含进程名），便于排查选错目标
        foreach (var pid in candidates) {
            Log.Information("[注入] 候选连接进程：PID={0}（进程名={1}）", pid, SafeProcessName(pid));
        }
        Log.Information("[注入] 共检测到 {0} 个{1}连接代理 {2}:{3} 的候选进程",
            candidates.Count, requirePersistent ? "持续" : "", host, port);

        // 注入策略：只要存在连到 127.0.0.1:25565 的进程即注入，不做进程类型（java/javaw 等）限制。
        // （即"连上代理就注入，不管是什么进程"）
        var target = candidates[0];
        Log.Information("[注入] 选定注入目标（连接代理即注入，不限进程类型）：PID={0}（进程名={1}）", target, SafeProcessName(target));
        return target;
    }

    /// <summary>安全获取进程名（进程已退出等异常返回 "未知"）。</summary>
    private static string SafeProcessName(int pid) {
        try {
            return Process.GetProcessById(pid).ProcessName;
        } catch {
            return "未知(进程可能已退出)";
        }
    }

    #endregion
}

/// <summary>
/// Native 协议 Hook DLL 的导出约定（由 Hook DLL 实现，注入后由 LoadLibrary 触发 DllMain 加载原生协议）。
/// Matrix 侧仅负责注入，具体协议逻辑在 DLL 内完成：
///   - 挂接盒子的登录/匹配流程，使代理进服后的会话能正常上报机器码(见 MachineCodeProvider)；
///   - 透传 SAuth / Cookie（见 CookieConverter）给游戏进程。
/// </summary>
public static class NativeProtocolHook {
    /// <summary>Hook DLL 约定的导出函数名（供文档/调试参考，非必须）。</summary>
    public const string InstallExport = "InstallNativeProtocol";
}
