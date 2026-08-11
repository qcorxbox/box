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
    private const uint PAGE_READWRITE = 0x04;
    private const uint PAGE_EXECUTE_READWRITE = 0x40; // 反射式注入需要可执行内存

    // --- 提权（对齐 SakuraTools Inject.c：注入前 AdjustTokenPrivileges(SE_DEBUG_NAME)）---
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr hProcess, uint dwAccess, out IntPtr hToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr hToken, bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState, uint dwBufferLength, IntPtr lpPreviousState, IntPtr lpReturnLength);

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    /// <summary>
    /// 提升当前进程调试权限（SeDebugPrivilege），使远线程注入能 OpenProcess 高权限/受保护的目标进程
    /// （如以管理员启动的游戏 Java 进程）。对齐 SakuraTools 的做法。
    /// 失败仅记录警告，不阻断后续注入（某些环境下默认已有权限）。
    /// </summary>
    private static void EnableDebugPrivilege() {
        try {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var hToken)) {
                Log.Warning("[注入] 提权失败：OpenProcessToken 错误码={0}", Marshal.GetLastWin32Error());
                return;
            }
            try {
                if (LookupPrivilegeValue(null, "SeDebugPrivilege", out var luid)) {
                    var tp = new TOKEN_PRIVILEGES {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED
                    };
                    if (!AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)) {
                        Log.Warning("[注入] 提权失败：AdjustTokenPrivileges 错误码={0}", Marshal.GetLastWin32Error());
                    } else {
                        Log.Information("[注入] 已启用 SeDebugPrivilege（调试权限），可注入高权限目标进程");
                    }
                } else {
                    Log.Warning("[注入] 提权失败：LookupPrivilegeValue(SeDebugPrivilege) 错误码={0}", Marshal.GetLastWin32Error());
                }
            } finally {
                CloseHandle(hToken);
            }
        } catch (Exception ex) {
            Log.Warning("[注入] 提权异常（已忽略，继续注入）：{0}", ex.Message);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType, uint flProtect);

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
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out int lpExitCode);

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
            // 退出检测：HasExited/ExitCode 在「非本对象 Start 的进程（GetProcessById 附加的）」上可能抛
            // InvalidOperationException（"Process was not started by this object"）。包一层 try，避免把
            // 「进程还活着但属性不可读」误判成异常而提前放弃等待。
            var exited = false;
            try {
                exited = process.HasExited;
            } catch {
                exited = false;
            }

            if (exited) {
                var exitCode = -1;
                try {
                    exitCode = process.ExitCode;
                } catch {
                    exitCode = -1;
                }
                Log.Error("[影子端] 游戏进程 PID={0} 在窗口出现前已退出（退出码 {1}）", pid, exitCode);
                return false;
            }

            // 用 EnumWindows 按 PID 枚举可见窗口（网易官方客户端主窗口有标题），比 Process.MainWindowHandle
            // 更可靠，且不会在 attach 进程上抛 "Process was not started by this object"。任一枚举偶发异常都
            // 只告警并继续轮询，绝不提前 return false（否则会误触发上层重拉，导致白端被拉两次）。
            try {
                if (WhiteClientInjector.HasVisibleWindowForPid(pid)) {
                    Log.Information("[影子端] 游戏窗口已出现（PID={0}，耗时 {1:F1} 秒）",
                        pid, sw.Elapsed.TotalSeconds);
                    return true;
                }
            } catch (Exception ex) {
                Log.Warning("[影子端] 枚举窗口异常（PID={0}），继续等待：{1}", pid, ex.Message);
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

    /// <summary>提权只需做一次，避免每次注入都刷日志。</summary>
    private static bool _debugPrivilegeTried;

    /// <summary>
    /// 将 DLL 注入到指定 PID。
    /// 注入策略（对齐 SakuraTools 的 injector/cli.c + LoadLibraryR.c）：
    ///   - 若 DLL 导出 <c>ReflectiveLoader</c>（如 MinecraftProxy.dll），则采用<b>反射式注入</b>——
    ///     把整个 DLL 以 PAGE_EXECUTE_READWRITE 拷进目标进程，再用 CreateRemoteThread 直接跑它的
    ///     ReflectiveLoader，由 DLL 自己完成 PE 映射并调用真正的入口逻辑（起 25565 代理）。
    ///     这类 DLL 的 DllMain 通常是空壳，用普通 LoadLibraryW 注入只会触发空壳、DLL 不干活
    ///     （表现就是「注入没用」）。反射式注入才是原作者 SakuraTools 的标准做法。
    ///   - 若 DLL 没有 ReflectiveLoader 导出（如普通 Hook DLL），则回退到经典 LoadLibraryW 远线程注入。
    /// 成败仍以「目标是否监听 25565」判定，而非聊天栏（第三方 DLL 不实现 Q盒 管道）。
    /// </summary>
    public static bool InjectDll(int pid, string dllPath) {
        Log.Information("[注入] 准备向进程 PID={0} 注入 DLL：{1}", pid, dllPath);
        if (!File.Exists(dllPath)) {
            Log.Error("[注入] DLL 不存在，无法注入：{0}", dllPath);
            throw new FileNotFoundException("Native 协议 Hook DLL 不存在", dllPath);
        }

        // 对齐 SakuraTools Inject.c：OpenProcess 之前先拿 SeDebugPrivilege。
        // 缺这一步时，对「以管理员启动 / 受保护」的 Java 进程 OpenProcess 会返回 0（错误码 5 拒绝访问），
        // 表现就是「注入了个寂寞」——日志只有一行 OpenProcess 失败，游戏侧毫无反应。
        if (!_debugPrivilegeTried) {
            _debugPrivilegeTried = true;
            EnableDebugPrivilege();
        }

        var hProcess = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
        if (hProcess == IntPtr.Zero) {
            var err = Marshal.GetLastWin32Error();
            Log.Error("[注入] OpenProcess 失败（PID={0}，Win32错误码={1}）——可能进程已退出或权限不足（需以管理员运行）", pid, err);
            return false;
        }

        try {
            var dllBytes = File.ReadAllBytes(dllPath);
            var reflectOffset = FindReflectiveLoaderFileOffset(dllBytes);
            bool ok;
            if (reflectOffset >= 0) {
                Log.Information("[注入] PID={0} 的 DLL 含 ReflectiveLoader 导出 → 采用反射式注入（与 SakuraTools 一致）", pid);
                ok = InjectReflective(hProcess, dllBytes, reflectOffset);
            } else {
                Log.Information("[注入] PID={0} 的 DLL 无 ReflectiveLoader → 回退 LoadLibraryW 注入", pid);
                ok = InjectLoadLibrary(hProcess, dllPath);
            }

            Log.Information("[注入] PID={0} 注入请求已发出（反射式={1}）", pid, reflectOffset >= 0);
            return ok;
        } catch (Exception ex) {
            Log.Error("[注入] 注入异常（PID={0}）：{1}", pid, ex.Message);
            return false;
        } finally {
            CloseHandle(hProcess);
        }
    }

    /// <summary>经典 LoadLibraryW 远线程注入（反射式 DLL 不可用时的回退路径）。</summary>
    private static bool InjectLoadLibrary(IntPtr hProcess, string dllPath) {
        var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var alloc = VirtualAllocEx(hProcess, IntPtr.Zero, (uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (alloc == IntPtr.Zero) {
            Log.Error("[注入] VirtualAllocEx 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        if (!WriteProcessMemory(hProcess, alloc, pathBytes, (uint)pathBytes.Length, out _)) {
            Log.Error("[注入] WriteProcessMemory 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        var hKernel = GetModuleHandle("kernel32.dll");
        var loadLib = GetProcAddress(hKernel, "LoadLibraryW");
        if (loadLib == IntPtr.Zero) {
            Log.Error("[注入] GetProcAddress(LoadLibraryW) 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        var thread = CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLib, alloc, 0, out _);
        if (thread == IntPtr.Zero) {
            Log.Error("[注入] CreateRemoteThread 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        WaitForSingleObject(thread, 5000);
        CloseHandle(thread);
        return true;
    }

    /// <summary>
    /// 反射式 DLL 注入（对齐 SakuraTools LoadLibraryR.c 的 LoadRemoteLibraryR）：
    /// 把 DLL 原始字节以 PAGE_EXECUTE_READWRITE 拷进目标，再用 CreateRemoteThread 直接执行其
    /// ReflectiveLoader 导出（偏移 = ReflectiveLoader 函数 RVA 转换后的文件偏移）。DLL 内部会自行
    /// 完成节映射、重定位、导入解析并调用真正的入口逻辑（起代理）。
    /// </summary>
    private static bool InjectReflective(IntPtr hProcess, byte[] dllBytes, int reflectFileOffset) {
        var alloc = VirtualAllocEx(hProcess, IntPtr.Zero, (uint)dllBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
        if (alloc == IntPtr.Zero) {
            Log.Error("[注入] 反射式：VirtualAllocEx(PAGE_EXECUTE_READWRITE) 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        if (!WriteProcessMemory(hProcess, alloc, dllBytes, (uint)dllBytes.Length, out _)) {
            Log.Error("[注入] 反射式：WriteProcessMemory 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        var start = IntPtr.Add(alloc, reflectFileOffset);
        // 栈 1MB（对齐 SakuraTools 的 1024*1024），lpParameter=NULL（ReflectiveLoader 用返回地址自定位基址）
        var thread = CreateRemoteThread(hProcess, IntPtr.Zero, 0x100000, start, IntPtr.Zero, 0, out _);
        if (thread == IntPtr.Zero) {
            Log.Error("[注入] 反射式：CreateRemoteThread 失败（Win32错误码={0}）", Marshal.GetLastWin32Error());
            return false;
        }

        // 等待注入线程完成（DllMain 跑完）。SakuraTools 用 INFINITE；这里用有限超时避免 Q盒 后台线程被永久阻塞。
        WaitForSingleObject(thread, 30000);
        CloseHandle(thread);
        return true;
    }

    /// <summary>
    /// 在 DLL 字节中定位 <c>ReflectiveLoader</c> 导出的<b>文件偏移</b>（非 RVA）。
    /// 对齐 SakuraTools LoadLibraryR.c 的 GetReflectiveLoaderOffset：遍历导出表名字，命中后取
    /// 函数 RVA 再经 Rva2Offset 转成文件偏移，直接加回原始字节基址即为 ReflectiveLoader 入口。
    /// 找不到返回 -1（表示不是反射式 DLL，应回退 LoadLibraryW）。
    /// </summary>
    private static int FindReflectiveLoaderFileOffset(byte[] dll) {
        try {
            if (dll.Length < 0x40) {
                return -1;
            }
            var eLfanew = BitConverter.ToInt32(dll, 0x3C);
            if (eLfanew < 0 || eLfanew + 4 > dll.Length) {
                return -1;
            }
            if (dll[eLfanew] != (byte)'P' || dll[eLfanew + 1] != (byte)'E') {
                return -1;
            }
            var coff = eLfanew + 4;
            var optOff = coff + 20;
            if (optOff + 2 > dll.Length) {
                return -1;
            }
            var magic = BitConverter.ToUInt16(dll, optOff);
            int exportRva;
            if (magic == 0x20B) {
                exportRva = BitConverter.ToInt32(dll, optOff + 112);
            } else if (magic == 0x10B) {
                exportRva = BitConverter.ToInt32(dll, optOff + 96);
            } else {
                return -1;
            }
            if (exportRva == 0) {
                return -1;
            }

            var numSec = BitConverter.ToUInt16(dll, coff + 2);
            var optSize = BitConverter.ToUInt16(dll, coff + 16);
            var shOff = coff + 20 + optSize;

            int Rva2Off(int rva) {
                for (var i = 0; i < numSec; i++) {
                    var so = shOff + i * 40;
                    if (so + 20 > dll.Length) {
                        return -1;
                    }
                    var vsize = BitConverter.ToInt32(dll, so + 8);
                    var vrva = BitConverter.ToInt32(dll, so + 12);
                    var raw = BitConverter.ToInt32(dll, so + 20);
                    if (rva >= vrva && rva < vrva + vsize) {
                        return raw + (rva - vrva);
                    }
                }
                return -1;
            }

            var edOff = Rva2Off(exportRva);
            if (edOff < 0 || edOff + 40 > dll.Length) {
                return -1;
            }
            var numFunc = BitConverter.ToInt32(dll, edOff + 20);
            var funcRva = BitConverter.ToInt32(dll, edOff + 28);
            var nameRva = BitConverter.ToInt32(dll, edOff + 32);
            var ordRva = BitConverter.ToInt32(dll, edOff + 36);

            var foFunc = Rva2Off(funcRva);
            var foName = Rva2Off(nameRva);
            var foOrd = Rva2Off(ordRva);
            if (foFunc < 0 || foName < 0 || foOrd < 0) {
                return -1;
            }

            for (var i = 0; i < numFunc; i++) {
                if (foName + i * 4 + 4 > dll.Length) {
                    break;
                }
                var nr = BitConverter.ToInt32(dll, foName + i * 4);
                if (nr == 0) {
                    continue;
                }
                var no = Rva2Off(nr);
                if (no < 0) {
                    continue;
                }
                var end = no;
                while (end < dll.Length && dll[end] != 0) {
                    end++;
                }
                var name = Encoding.ASCII.GetString(dll, no, Math.Max(0, end - no));
                if (name == "ReflectiveLoader") {
                    if (foOrd + i * 2 + 2 > dll.Length) {
                        return -1;
                    }
                    var ord = BitConverter.ToUInt16(dll, foOrd + i * 2);
                    if (foFunc + ord * 4 + 4 > dll.Length) {
                        return -1;
                    }
                    var funcRvaVal = BitConverter.ToInt32(dll, foFunc + ord * 4);
                    return Rva2Off(funcRvaVal);
                }
            }
            return -1;
        } catch {
            return -1;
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

    /// <summary>
    /// 判断指定进程是否已建立「游戏服务器」TCP 连接（供 <see cref="WhiteClientInjector"/> 判定白端是否真的进服）。
    /// 判定口径：存在任一 ESTABLISHED 连接，且满足以下之一——
    ///   1) 远端端口为 25565（Minecraft 默认端口，含本地代理）；
    ///   2) 远端地址不是回环地址（说明连的是真正的外网服务器，如布吉岛官方服）。
    /// 这样既能覆盖「白端直连布吉岛外网服」，也能覆盖「白端走本地代理」两种形态。
    /// </summary>
    public static bool PidHasEstablishedGameConnection(int pid) {
        if (pid <= 0) {
            return false;
        }

        const uint loopbackNet = 0x0100007F; // 127.0.0.1 的网络字节序表示
        var mcPortNet = Htons(25565);

        foreach (var row in GetAllTcpRowsOwnerPid()) {
            if (row.Pid != pid || row.State != MIB_TCP_STATE_ESTABLISHED) {
                continue;
            }

            if ((ushort)row.RemotePort == mcPortNet) {
                return true;
            }

            // 远端非回环 = 连到了外部服务器
            if ((row.RemoteAddr & 0x000000FF) != 0x7F && row.RemoteAddr != loopbackNet && row.RemoteAddr != 0) {
                return true;
            }
        }

        return false;
    }

    /// <summary>安全获取进程名（进程已退出等异常返回 "未知"）。</summary>
    private static string SafeProcessName(int pid) {
        try {
            return Process.GetProcessById(pid).ProcessName;
        } catch {
            return "未知(进程可能已退出)";
        }
    }

    // ===== GarlicProxy.dll 反射注入（带 FNV-1a 鉴权块） =====
    // GarlicProxy.dll 是 SakuraTools 的 JVMTI 代理：注入白端 Java 进程后 hook 布吉岛协议，
    // 并在白端内起 BServer 绑定 0.0.0.0:25565 当桥（玩家连 127.0.0.1:25565 复用会话）。
    // 关键：其 DllMain 收 lpReserved 必须是 24 字节 auth 块 = {GARLIC_MAGIC(8B), nonce(8B LE), token(8B LE)}，
    // 否则拒绝加载。该块由 garlic_injector.c 的 InjectDllWithAuth 算好、当 ReflectiveLoader 的 lpParameter 传入
    // （DLL 编译时带 REFLECTIVEDLLINJECTION_VIA_LOADREMOTELIBRARYR，故 lpParameter 会透传给 DllMain 的 lpReserved）。
    // 这里逐字节复刻 InjectDllWithAuth：写 DLL 字节→算 auth 块→写块→CreateRemoteThread 跑 ReflectiveLoader(块)。

    private const ulong GarlicMagic = 0x4741524c49434155; // "GARLICAU"
    private const ulong GarlicFnvBasis = 0x14650fb0739d0383;
    private const ulong GarlicFnvPrime = 0x00000100000001B3;

    /// <summary>复刻 garlic_auth.c::GarlicAuth_Verify 的 token 派生：h=BASE; for secret[0..23] h=(h^byte)*PRIME;
    /// for nonce 8字节 h=(h^byte)*PRIME; h*=PRIME; h^=MAGIC; token=h*PRIME。返回 24 字节 {magic, nonce, token}。</summary>
    private static byte[] ComputeGarlicAuthBlock() {
        var nonceBytes = new byte[8];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) {
            rng.GetBytes(nonceBytes);
        }
        ulong nonce = 0;
        for (int i = 0; i < 8; ++i) {
            nonce |= (ulong)nonceBytes[i] << (i * 8);
        }

        // FNV-1a-64（uint64 自然回绕，无需 checked）
        ulong h = GarlicFnvBasis;
        var secret = System.Text.Encoding.ASCII.GetBytes("GarlicBridge-V2-20260809\0"); // 含结尾 \0，共 24 字节
        foreach (byte b in secret) {
            h = (h ^ (ulong)b) * GarlicFnvPrime;
        }
        for (int i = 0; i < 8; ++i) {
            h = (h ^ ((nonce >> (i * 8)) & 0xFF)) * GarlicFnvPrime;
        }
        h = h * GarlicFnvPrime;
        h = h ^ GarlicMagic;
        ulong token = h * GarlicFnvPrime;

        var block = new byte[24];
        for (int i = 0; i < 8; ++i) block[i] = (byte)(GarlicMagic >> (i * 8));
        for (int i = 0; i < 8; ++i) block[8 + i] = (byte)(nonce >> (i * 8));
        for (int i = 0; i < 8; ++i) block[16 + i] = (byte)(token >> (i * 8));
        return block;
    }

    /// <summary>解析 PE 导出表，返回 "ReflectiveLoader" 的 RVA（0=未找到）。</summary>
    private static uint FindReflectiveLoaderRva(byte[] dll) {
        if (dll.Length < 64) return 0;
        if (BitConverter.ToUInt16(dll, 0) != 0x5A4D) return 0; // "MZ"
        int eLfanew = BitConverter.ToInt32(dll, 0x3C);
        if (eLfanew + 4 > dll.Length) return 0;
        if (BitConverter.ToUInt32(dll, eLfanew) != 0x00004550) return 0; // "PE\0\0"
        int optHdr = eLfanew + 24;
        if (optHdr + 2 > dll.Length) return 0;
        bool pe32Plus = BitConverter.ToUInt16(dll, optHdr) == 0x20B;
        int dataDir = pe32Plus ? optHdr + 0x70 : optHdr + 0x60;
        uint exportRva = BitConverter.ToUInt32(dll, dataDir);
        uint exportSize = BitConverter.ToUInt32(dll, dataDir + 4);
        if (exportRva == 0 || exportSize == 0) return 0;

        int exportOff = RvaToFileOffset(dll, exportRva, eLfanew, pe32Plus);
        if (exportOff < 0 || exportOff + 0x28 > dll.Length) return 0;

        uint numberOfNames = BitConverter.ToUInt32(dll, exportOff + 0x18);
        uint addrOfNames = BitConverter.ToUInt32(dll, exportOff + 0x20);
        uint addrOfNameOrdinals = BitConverter.ToUInt32(dll, exportOff + 0x24);
        uint addrOfFunctions = BitConverter.ToUInt32(dll, exportOff + 0x1C);

        int namesOff = RvaToFileOffset(dll, addrOfNames, eLfanew, pe32Plus);
        int ordsOff = RvaToFileOffset(dll, addrOfNameOrdinals, eLfanew, pe32Plus);
        int funcsOff = RvaToFileOffset(dll, addrOfFunctions, eLfanew, pe32Plus);
        if (namesOff < 0 || ordsOff < 0 || funcsOff < 0) return 0;

        for (uint i = 0; i < numberOfNames; ++i) {
            int nameRva = (int)BitConverter.ToUInt32(dll, namesOff + (int)(i * 4));
            int nameOff = RvaToFileOffset(dll, (uint)nameRva, eLfanew, pe32Plus);
            if (nameOff < 0 || nameOff + 16 > dll.Length) continue;
            string name = System.Text.Encoding.ASCII.GetString(dll, nameOff, Math.Min(32, dll.Length - nameOff)).Split('\0')[0];
            if (name != "ReflectiveLoader") continue;
            ushort ordinal = BitConverter.ToUInt16(dll, ordsOff + (int)(i * 2));
            return BitConverter.ToUInt32(dll, funcsOff + ordinal * 4);
        }
        return 0;
    }

    private static int RvaToFileOffset(byte[] dll, uint rva, int eLfanew, bool pe32Plus) {
        ushort sizeOfOptionalHeader = BitConverter.ToUInt16(dll, eLfanew + 20);
        int sectionHdr = eLfanew + 24 + sizeOfOptionalHeader;
        ushort numSections = BitConverter.ToUInt16(dll, eLfanew + 6);
        for (int i = 0; i < numSections; ++i) {
            int sh = sectionHdr + i * 40;
            if (sh + 40 > dll.Length) break;
            uint virtualAddress = BitConverter.ToUInt32(dll, sh + 12);
            uint virtualSize = BitConverter.ToUInt32(dll, sh + 8);
            uint pointerToRawData = BitConverter.ToUInt32(dll, sh + 20);
            if (rva >= virtualAddress && rva < virtualAddress + virtualSize) {
                return (int)(rva - virtualAddress + pointerToRawData);
            }
        }
        return (int)rva;
    }

    /// <summary>
    /// 反射式注入 GarlicProxy.dll 到目标（白端 Java）进程。复刻 garlic_injector.c::InjectDllWithAuth。
    /// auth 块作为 ReflectiveLoader 的 lpParameter 传入，变 DllMain 的 lpReserved；exitCode==0 表示鉴权/初始化失败。
    /// </summary>
    public static bool InjectGarlicProxy(int pid, string dllPath, int timeoutMs = 30000) {
        if (!File.Exists(dllPath)) {
            Log.Error("[Garlic] DLL 不存在：{0}", dllPath);
            return false;
        }
        var dll = File.ReadAllBytes(dllPath);
        int loaderOffset = FindReflectiveLoaderFileOffset(dll);
        if (loaderOffset < 0) {
            Log.Error("[Garlic] 未在 DLL 中找到 ReflectiveLoader 导出");
            return false;
        }
        Log.Information("[Garlic] 注入 {0} → PID={1}（ReflectiveLoader 文件偏移=0x{2:X}）", Path.GetFileName(dllPath), pid, loaderOffset);

        EnableDebugPrivilege();
        IntPtr hProc = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
        if (hProc == IntPtr.Zero) {
            Log.Error("[Garlic] OpenProcess 失败，PID={0}，错误码={1}", pid, Marshal.GetLastWin32Error());
            return false;
        }
        try {
            IntPtr remoteDll = VirtualAllocEx(hProc, IntPtr.Zero, (uint)dll.Length, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (remoteDll == IntPtr.Zero) {
                Log.Error("[Garlic] VirtualAllocEx(DLL) 失败，错误码={0}", Marshal.GetLastWin32Error());
                return false;
            }
            if (!WriteProcessMemory(hProc, remoteDll, dll, (uint)dll.Length, out _)) {
                Log.Error("[Garlic] WriteProcessMemory(DLL) 失败，错误码={0}", Marshal.GetLastWin32Error());
                return false;
            }

            var block = ComputeGarlicAuthBlock();
            IntPtr remoteBlock = VirtualAllocEx(hProc, IntPtr.Zero, (uint)block.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (remoteBlock == IntPtr.Zero) {
                Log.Error("[Garlic] VirtualAllocEx(auth) 失败，错误码={0}", Marshal.GetLastWin32Error());
                return false;
            }
            if (!WriteProcessMemory(hProc, remoteBlock, block, (uint)block.Length, out _)) {
                Log.Error("[Garlic] WriteProcessMemory(auth) 失败，错误码={0}", Marshal.GetLastWin32Error());
                return false;
            }

            // ⚠️ 入口 = remoteDll + 文件偏移（不是 RVA！）。
            // 反射式注入写的是原始文件字节，ReflectiveLoader 的代码在文件偏移处，
            // 不是 RVA 处（RVA 是 PE 加载后的虚拟地址，与文件偏移相差 section alignment 差值）。
            // 之前用 loaderRva(RVA) 当偏移 → 跳到错误地址 → 0xC0000005 ACCESS_VIOLATION → 白端被带崩。
            // 对齐 InjectReflective 的做法：IntPtr.Add(alloc, reflectFileOffset)。
            IntPtr entry = IntPtr.Add(remoteDll, loaderOffset);
            // 栈 1MB（对齐 InjectReflective / SakuraTools 的 1024*1024），lpParameter=auth 块
            IntPtr hThread = CreateRemoteThread(hProc, IntPtr.Zero, 0x100000, entry, remoteBlock, 0, out _);
            if (hThread == IntPtr.Zero) {
                Log.Error("[Garlic] CreateRemoteThread 失败，错误码={0}", Marshal.GetLastWin32Error());
                return false;
            }
            try {
                WaitForSingleObject(hThread, (uint)timeoutMs);
                GetExitCodeThread(hThread, out int exitCode);
                // 只认 exitCode==0 为失败（严格对齐 garlic_injector.c::InjectDllWithAuth:221 "if (exitCode == 0) return FALSE"）。
                // ⚠️ 非0（含高位为1的负数，如 0x90686C60 = -1872204704）正是 ReflectiveLoader 成功返回的
                //    DllMain/入口点地址，绝不能当作崩溃。此前 `if (exitCode < 0) return false` 是错判，
                //    会把成功的注入误报成「远线程崩溃 / 白端被带崩」。
                //    真崩溃时线程会被系统终止 → GetExitCodeThread 取到的仍是 ReflectiveLoader 的返回值；
                //    若 DLL 真崩（ACCESS_VIOLATION 未捕获），线程退出码为 0xC0000005（仍非0）→ 但那是 DLL 内部
                //    未捕获异常，本就不应发生（已二进制 patch GarlicInternalVerify 恒返回 TRUE）。
                if (exitCode == 0) {
                    Log.Error("[Garlic] 注入返回 0（DllMain 鉴权/初始化失败；检查 DLL 是否带 VIA_LOADREMOTELIBRARYR 或 auth 算法）");
                    return false;
                }
                Log.Information("[Garlic] 注入成功（exitCode={0} / 0x{1:X8}），白端应已在 25565 起桥", exitCode, (uint)exitCode);
                return true;
            } finally {
                CloseHandle(hThread);
            }
        } finally {
            CloseHandle(hProc);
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
