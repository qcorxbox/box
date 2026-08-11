using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nirvana.Common;
using Nirvana.Common.Entities;
using Nirvana.Common.Entities.Login;
using Nirvana.Common.Entities.Nirvana;
using Nirvana.Common.Manager;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.CodeTools;
using Nirvana.Game.Launcher.Entities;
using Nirvana.Game.Launcher.Matrix;
using Nirvana.Game.Launcher.Services.Java;
using Nirvana.Game.Launcher.Utils;
using Nirvana.Public.Manager;
using Nirvana.WPFLauncher.Entities.WPFLauncher.Minecraft;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.Texture;
using Nirvana.WPFLauncher.Http;
using Nirvana.WPFLauncher.Protocol;
using Nirvana.WPFLauncher.Utils;
using Serilog;

namespace Nirvana.Public.Message;

public static class LaunchMessage {
    // 启动游戏
    public static async Task<LauncherService> LaunchGame(string id, string name, string mode = "net")
    {
        if ("rental".Equals(mode)) {
            return await LaunchGameRental(id, name);
        }

        return await LaunchGameNet(id, name);
    }

    /// <summary>
    /// 白端影子端启动结果。
    /// </summary>
    public sealed class ShadowClientResult {
        /// <summary>白端游戏进程 PID。</summary>
        public int Pid { get; init; }
        /// <summary>本次白端使用的固定机器码（自定义客户端注入时完全复用该值）。</summary>
        public string? MachineCode { get; init; }
        /// <summary>游戏窗口是否已出现。</summary>
        public bool WindowReady { get; init; }
        /// <summary>白端登录使用的角色名。</summary>
        public string? RoleName { get; init; }
        /// <summary>Matrix 是否已注入白端进程。</summary>
        public bool Injected { get; init; }
    }

    /// <summary>
    /// 白端影子端：真正启动一个带窗口的白端游戏进程，登录占号并生成/持有白端机器码。
    ///
    /// 参照 Mass/MSS 的 <c>Matrix.Core.Java.ShadowJavaGame</c> 实现：
    /// 其 <c>EntityLaunchFakeJavaGame.Headless</c> 默认为 <c>false</c>，即影子端默认会
    /// 真正拉起游戏进程并显示窗口，随后用 <c>WaitWindow()</c> 等待主窗口出现，
    /// 之后才认为影子端"已就位"。只生成机器码而不起进程是拿不到有效登录凭据的。
    ///
    /// 布吉岛单号限制下，影子端负责登录持号，真正进服的是用户自定义客户端，
    /// 且自定义客户端会"完全复用影子端机器码"（见 <see cref="LaunchCustomClient"/>）。
    /// </summary>
    public static async Task<ShadowClientResult> LaunchShadowClient(string id, string name, string mode = "net")
    {
        // 按 MASS 的逻辑：若启用 use_mass_backend 且 MASS 发行版已安装，则转交 MASS 子进程驱动
        // （白端登录占号 + 本地代理 127.0.0.1:25565 由 MASS 负责，Q盒 不注入白端，规避布吉岛反作弊封号）；
        // 否则走 Q盒 原生直连（matrix_shadow_direct）。守卫 ResolveMassDir()!=null 确保 MASS 缺失时安全回退原生。
        if (MassOrchestrator.Enabled && MassOrchestrator.ResolveMassDir() != null) {
            Log.Information("[MASS] use_mass_backend=true 且已检测到 MASS 发行版，转交 MASS 后端编排影子端");
            return await LaunchShadowClientViaMass(id, name, mode);
        }

        // 原生路径：直接启动 Java+Forge 游戏进程连接布吉岛服务器，不注入任何 DLL。
        // MASS 参考：ShadowJavaCommand.BuildStartInfo —— Forge 启动 + --server pc.bjdmc.net --port 25565
        var account = InfoManager.GetGameAccount();
        if (account == null || !account.IsNotNuLl()) {
            throw new ErrorCodeException(ErrorCode.LogInNot);
        }

        Log.Information("--------------");
        Log.Information("[影子端] 正在启动白端影子端（带窗口）…");

        // 1) 先生成并缓存白端机器码——必须在启动进程之前，
        //    这样白端进程整个登录链路上报的都是这个机器码，自定义客户端注入后才能完全复用。
        var mc = MachineCodeProvider.GenerateShadowMachineCode();
        Log.Information("[影子端] 已取白端真实机器码(HWID)：{0}（{1} 位，来源：{2}）",
            mc, mc.Length, MachineCodeProvider.LastShadowSource);

        // 双保险①：把机器码/序列号编进 SAuth 令牌（服务端侧身份，无需注入/无需 MASS）。
        // 后续任何 GenerateSAuth 调用（deviceid/udid/machine_code 字段）都会用这个值，
        // 客户端鉴权时自动带上去——本质就是用户说的「用 JSON 把机器码/序列号交给客户端」。
        MachineCodeProvider.CustomValue = mc;
        MachineCodeProvider.ActiveMode = MachineCodeSpoofMode.Custom;

        // 2) 走完整启动链路，真正拉起带窗口的白端游戏进程（对齐 MSS Headless=false 分支）
        //    布吉岛「按 MASS 逻辑自己写连接」：由 Q盒 自己的协议级代理(Interceptor)在 127.0.0.1:25565 接管
        //    白端登录占号 + 玩家端复用同一会话（完全复用白端机器码，无需注入白端、无需 MASS 子进程）。
        //    与裸 TCP 中继(MatrixShadowProxy，无法交接 Minecraft 逐连接加密握手)不同，Interceptor 是 Q盒 自有的
        //    MITM 代理，正好对应 MASS 那套「占号但玩家免二次登录」逻辑的原语。代理须先于白端启动，
        //    白端随后经 ActiveGameAndProxies.FindProxy 连上来占号，玩家端也连同一端口即复用会话。
        //
        //    GarlicProxy 模式（matrix_garlic_proxy_enabled，默认开）：改走 SakuraTools 的 GarlicProxy.dll 桥接方案——
        //    白端由 GarlicProxy.dll 在其 Java 进程内 hook netty 并起 25565 BServer 当桥（玩家连 127.0.0.1:25565
        //    复用白端布吉岛会话）。此时必须关掉 Q盒 自有 25565 Interceptor，否则两者抢端口。
        var garlicEnabled = NirvanaConfig.GetValue("matrix_garlic_proxy_enabled", () => true);
        if (!(MassOrchestrator.Enabled && MassOrchestrator.ResolveMassDir() != null)
            && NirvanaConfig.GetValue("matrix_shadow_proxy_enabled", () => true)
            && !garlicEnabled) {
            try {
                // 先清掉同名旧代理（如旧架构的 25566 中继代理 / 25567 防崩桥），否则白端 FindProxy 会命中先注册的
                // 中继代理而非本 25565 Interceptor，导致 MASS 逻辑（白端占号 + 玩家复用同一会话）失效。
                ActiveGameAndProxies.Close(id, name);
                await ProxiesMessage.StartProxyAsyncTo(id, name, 25565, forceNoRelay: true);
                Log.Information("[影子端] 已启动 Q盒 自有本地代理 127.0.0.1:25565（MASS 逻辑：白端占号 + 玩家复用）");
            } catch (Exception ex) {
                Log.Warning("[影子端] 启动 Q盒 自有本地代理失败：{0}；白端将直连真实服（不桥接）", ex.Message);
            }
        } else if (garlicEnabled) {
            // GarlicProxy 模式：Q盒 不启动自有 25565 Interceptor（避免与 GarlicProxy.dll 进程内 25565 桥抢端口）。
            // 但仍要清掉同名旧代理（中继模式的 25566 / 旧 25565 Interceptor / 25567 防崩桥），否则：
            //  ① 残留 25565 代理占住端口 → GarlicProxy.dll 在白端内起 25565 桥失败（端口被占）；
            //  ② 残留 25566 中继代理会让 FindProxy 把白端路由到 25566 而非真服 25565 → GarlicProxy 桥不触发。
            // 等价于「与 matrix_relay_mode 互斥」：GarlicProxy 模式下绝不走中继/Interceptor，白端直连真服。
            ActiveGameAndProxies.Close(id, name);
            Log.Information("[影子端] GarlicProxy 模式：跳过 Q盒 自有 25565 拦截器，已清理同名旧代理（避免端口/路由冲突），改由 GarlicProxy.dll 在白端进程内起 25565 桥");
        }
        // 0) 提交额度守卫：白端崩溃真凶是系统提交额度/页面文件被泄漏的音频服务吃光，
        //    起白端前先检测，不足则尝试自动重启 DTS 音频服务赎回余量（无需手动跑 fix_commit.ps1）。
        Nirvana.Game.Launcher.Services.MemoryCommitGuard.EnsureHeadroomBeforeLaunch();

        // 白端实例选择与 garlic 注入解耦：
        //  · usePrebuiltGameDir / copyShadowMods 由 matrix_use_netease_official_client 决定
        //    （关=用 MASS 预置 1.20.1 实例+模组，即「之前叫你启动的白端」；开=网易官方客户端 build）
        //  · connectWhiteDirectly 仍由 garlic 决定（开=白端直连真服由 GarlicProxy 桥接；关=走 Q盒 自有 25565 Interceptor，零注入）
        var usePrebuilt = !NirvanaConfig.GetValue("matrix_use_netease_official_client", () => true);
        var launcher = "rental".Equals(mode)
            ? await LaunchGameRental(id, name)
            : await LaunchGameNet(id, name, copyShadowMods: usePrebuilt, usePrebuiltGameDir: usePrebuilt, connectWhiteDirectly: garlicEnabled);

        var pid = launcher.GetPid();
        Log.Information("[影子端] 白端游戏进程已启动：PID={0}，角色={1}", pid, launcher.Entity.RoleName);

        // 双保险②：把机器码/序列号写成 on-disk JSON 供布吉岛客户端读取。
        // 目标为布吉岛影子端(gameId=4661334467366178884) 或 开启 matrix_shadow_direct 时写，
        // 默认对布吉岛生效、无需额外开关；真实落盘路径/字段由 matrix_mc_json_dir / matrix_mc_json_filename 配置。
        var isBjdmcShadow = "4661334467366178884".Equals(id, StringComparison.Ordinal);
        if (isBjdmcShadow || NirvanaConfig.GetValue("matrix_shadow_direct", () => false)) {
            var jsonPath = MachineCodeProvider.WriteShadowDeliveryJson(launcher.GameWorkDirectory);
            if (jsonPath != null) {
                Log.Information("[影子端] 已写入机器码/序列号交付 JSON（双保险②）：{0}", jsonPath);
            } else {
                Log.Warning("[影子端] 机器码/序列号 on-disk JSON 未写入（已禁用或失败）");
            }
        }

        // 3) 等待主窗口出现（对齐 MSS 的 ShadowJavaGame.WaitWindow()）
        var windowReady = ProcessInjector.WaitForGameWindow(pid);

        if (windowReady) {
            Log.Information("[影子端] 影子端已就位（窗口已显示，PID={0}），白端机器码：{1}", pid, mc);
        } else {
            Log.Warning("[影子端] 进程已启动但窗口未在超时内出现（PID={0}），白端机器码：{1}", pid, mc);
        }

        // 4) GarlicProxy 模式：白端窗口就位、且【已真正登录进房间】(白端日志出现 ReplyJoinGame) 后，
        //    再向白端 Java 进程注入 GarlicProxy.dll。
        //    ★ 攻克 GarlicProxy×MaxHook 钩子冲突（保留 Sakura 桥）★
        //    原逻辑在 windowReady（主窗口出现）即注入，此时 netty 登录握手尚未发生，
        //    GarlicProxy 的 JVMTI RetransformClasses 与 heypixel 的 MaxHook 反作弊原生 detour
        //    会在「白端↔布吉岛 登录连接」的 channelActive 期并发改写同一方法 → 0xc0000409 栈缓冲溢出强杀白端
        //    （无 hs_err，事件日志出错模块标 MaxHook.dll；11:01/14:22 成功、14:21 崩 = 典型的握手期竞态）。
        //    判定登录完成的黄金信号 = 白端日志出现 "ReplyJoinGame"（已进入房间）：此时登录连接的 channelActive
        //    早已 firing 完毕、MaxHook 钩子已稳定落定，GarlicProxy 注入后其 RetransformClasses 只作用在
        //    【之后新建的连接】(玩家经 25565 桥接入的本地回环连接，MaxHook 不 hook 回环) → 不再相撞。桥接不丢。
        bool garlicInjected = false;
        if (garlicEnabled && windowReady) {
            // 先等登录连接建立（TCP ESTABLISHED），再等白端日志出现 ReplyJoinGame（握手彻底完成）；最多等 150s。
            // 超时仍注入：白端若一直连不上/未进房间，说明没有活跃的登录握手，注入无冲突风险。
            const int garlicInjectWaitMs = 150_000;
            var gsw = System.Diagnostics.Stopwatch.StartNew();
            bool connected = false;
            while (gsw.ElapsedMilliseconds < garlicInjectWaitMs) {
                if (ProcessInjector.PidHasEstablishedGameConnection(pid)) { connected = true; break; }
                System.Threading.Thread.Sleep(2000);
            }
            bool loginDone = false;
            if (connected) {
                // 登录连接已建立，继续轮询白端日志，直到出现 ReplyJoinGame（已进入房间 = 登录握手彻底完成）。
                var logDir = System.IO.Path.Combine(launcher.GameWorkDirectory, "logs");
                var candidates = new System.Collections.Generic.List<string>();
                foreach (var f in new[] { "whiteclient_jvm.log", "latest.log" }) {
                    var p = System.IO.Path.Combine(logDir, f);
                    if (System.IO.File.Exists(p)) candidates.Add(p);
                }
                while (gsw.ElapsedMilliseconds < garlicInjectWaitMs) {
                    bool found = false;
                    foreach (var c in candidates) {
                        try {
                            using var sr = new System.IO.StreamReader(c);
                            string line;
                            while ((line = sr.ReadLine()) != null) {
                                if (line.Contains("ReplyJoinGame")) { found = true; break; }
                            }
                        } catch { /* 文件被占用/暂不可读，下一轮重试 */ }
                        if (found) break;
                    }
                    if (found) { loginDone = true; break; }
                    System.Threading.Thread.Sleep(1500);
                }
            }
            if (loginDone) {
                // 登录连接的 channelActive + MaxHook 钩子已稳定，再等 2s 缓冲确保完全落定后注入。
                Log.Information("[Garlic] 白端已登录进房间（ReplyJoinGame），MaxHook 钩子已稳定，额外等待 2s 后注入 GarlicProxy.dll（避开登录期钩子冲突）");
                System.Threading.Thread.Sleep(2000);
            } else if (connected) {
                Log.Warning("[Garlic] 等待白端登录完成(ReplyJoinGame)超时（{0}s），仍注入 GarlicProxy.dll（未检测到活跃登录握手，冲突风险低）", garlicInjectWaitMs / 1000);
            } else {
                Log.Warning("[Garlic] 等待白端连接布吉岛超时（{0}s），仍注入 GarlicProxy.dll（未检测到活跃登录连接，冲突风险低）", garlicInjectWaitMs / 1000);
            }
            garlicInjected = TryInjectGarlicProxy(pid);
        }

        return new ShadowClientResult {
            Pid = pid,
            MachineCode = mc,
            WindowReady = windowReady,
            RoleName = launcher.Entity.RoleName,
            Injected = garlicEnabled ? garlicInjected : launcher.MatrixInjected
        };
    }

    /// <summary>
    /// MASS 后端编排版"影子端/启动"：不启动 Q盒 自身的 Java 白端，而是把 MASS 作为子进程整体驱动
    /// （复制 Q盒 当前账号 + SAuth 进 MASS 的 settings.json，最小化启动 Mass.WinUI.exe，等待其本地代理
    /// 127.0.0.1:25565 就绪），随后轮询检测"经 MASS 代理进服"的客户端并向其注入 QBoxHook，
    /// 实现"完全调用 MASS 功能 + 叠加 Q盒 自有功能（聊天注入等）"。
    /// 现有原生白端流程在 <see cref="MassOrchestrator.Enabled"/> 关闭时仍是默认/回退路径。
    /// </summary>
    private static async Task<ShadowClientResult> LaunchShadowClientViaMass(string id, string name, string mode = "net")
    {
        var account = InfoManager.GetGameAccount();
        if (account == null || !account.IsNotNuLl()) {
            throw new ErrorCodeException(ErrorCode.LogInNot);
        }

        var sauthJson = MatrixSession.SauthJson;
        Log.Information("--------------");
        Log.Information("[MASS] 启用 MASS 后端编排：由 MASS 负责登录/影子端/本地代理，Q盒 仅在其客户端上叠加注入");

        var result = MassOrchestrator.StartMassBackend(account, sauthJson);
        if (!result.Ok) {
            Log.Warning("[MASS] MASS 后端启动失败（{0}）；请在系统设置关闭 use_mass_backend 后改用原生流程", result.Reason);
            return new ShadowClientResult {
                Pid = result.MassPid,
                MachineCode = null,
                WindowReady = false,
                RoleName = null,
                Injected = false
            };
        }

        if (!result.ProxyReady) {
            Log.Warning("[MASS] 本地代理尚未就绪（可能需在 MASS 窗口中手动点『启动』）。代理就绪后，请用你的启动器(如PCL)连接 {0}:{1} 进服，再点『注入自定义客户端』", result.ProxyHost, result.ProxyPort);
            return new ShadowClientResult {
                Pid = result.MassPid,
                MachineCode = null,
                WindowReady = false,
                RoleName = null,
                Injected = false
            };
        }

        // 代理已就绪：轮询等待客户端连入 MASS 代理（MASS 自动起影子端，或用户用自有启动器连入）
        var (host, port) = MassOrchestrator.GetProxyEndpoint();
        var waitSec = MassOrchestrator.ClientWaitSec;
        Log.Information("[MASS] 本地代理已就绪（{0}:{1}），轮询等待客户端连入（最长 {2}s）…", host, port, waitSec);

        int clientPid = -1;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitSec * 1000) {
            clientPid = ProcessInjector.FindClientPidConnectedToProxy(host, port, verbose: false);
            if (clientPid > 0) {
                break;
            }
            await Task.Delay(1000);
        }

        if (clientPid <= 0) {
            Log.Warning("[MASS] 未在 {0}s 内检测到经 MASS 代理进服的客户端；代理已就绪，可用『注入自定义客户端』随时叠加注入", waitSec);
            return new ShadowClientResult {
                Pid = result.MassPid,
                MachineCode = null,
                WindowReady = true,
                RoleName = null,
                Injected = false
            };
        }

        // 客户端已连入：向其注入 QBoxHook，叠加 Q盒 自有功能（聊天注入等）
        var procName = "未知";
        try {
            procName = System.Diagnostics.Process.GetProcessById(clientPid).ProcessName;
        } catch {
            // 进程可能刚退出
        }

        Log.Information("[MASS] 检测到经 MASS 代理进服的客户端 PID={0}（{1}），按新策略不再注入（注入会被网易反作弊判定为外挂秒封）", clientPid, procName);
        Log.Information("[MASS] 玩家进服时已由代理在聊天栏自动发送欢迎消息");
        var injected = false;
        var reason = "按新策略不再注入：注入会被网易反作弊判定为外挂秒封，欢迎消息已在玩家进服时由代理自动发送";

        return new ShadowClientResult {
            Pid = clientPid,
            MachineCode = null, // 机器码由 MASS 内部持有，Q盒 不再生成自有影子端机器码
            WindowReady = true,
            RoleName = null,
            Injected = injected
        };
    }

    /// <summary>
    /// 自定义客户端注入结果：检测并注入"经代理进服的用户自定义客户端"。
    /// </summary>
    public sealed class CustomClientInjectResult {
        public int Pid { get; init; }
        public bool Injected { get; init; }
        public string? MachineCode { get; init; }
        /// <summary>注入成败的可读原因（失败时用于前端提示，避免只有 injected=false 无从排查）。</summary>
        public string? Reason { get; init; }
        /// <summary>被选定为注入目标的进程名，便于确认是否选错了进程。</summary>
        public string? ProcessName { get; init; }
    }

    /// <summary>
    /// 自定义客户端：由用户用自己的启动器(如 PCL)自行启动，并连接到布吉岛代理(默认 127.0.0.1:25565)；
    /// Q盒 只负责检测"已连接到该代理"的客户端进程，并向其注入 Native 协议 Hook（完全复用白端机器码）。
    /// 白端是影子端(仅登录占号、不进服、不占服人数)，因此注入目标是用户自定义客户端进程，而非白端自身。
    /// </summary>
    public static async Task<CustomClientInjectResult> LaunchCustomClient(string id, string name, string mode = "net")
    {
        // 解析代理端点：Q盒 自有本地代理（默认 127.0.0.1:25565）是自定义客户端进服的本地通道
        ActiveGameAndProxies.CloseLauncher(id, name);

        var garlicEnabled = NirvanaConfig.GetValue("matrix_garlic_proxy_enabled", () => true);
        var proxy = ActiveGameAndProxies.FindProxy(id, name);
        string host;
        int port;
        if (proxy == null) {
            // GarlicProxy 模式：玩家端连的是白端进程内 GarlicProxy.dll 起的 127.0.0.1:25565 桥，
            // 没有 Q盒 自有代理可找。此时以 127.0.0.1:25565 作为检测目标，直接探测玩家客户端。
            if (garlicEnabled) {
                Log.Information("[自定义客户端] GarlicProxy 模式：未找到 Q盒 自有代理，改以 127.0.0.1:25565（GarlicProxy 桥）为检测目标");
                host = "127.0.0.1";
                port = 25565;
            } else {
                throw new ErrorCodeException(ErrorCode.NotFound);
            }
        } else {
            host = proxy.LocalAddress;
            port = proxy.LocalPort;
        }

        Log.Information("--------------");
        Log.Information("正在检测经代理({0}:{1})进服的自定义客户端…", host, port);

        // 玩家端可能连在三个端口中的任意一个，逐个探测：
        //   · proxy.LocalPort      —— Q盒 自带玩家端代理（中继模式下为 25566）
        //   · matrix_relay_bridge_port —— 防崩桥（默认 25567，直通模式下玩家端应连这里）
        //   · 25565                —— 注入白端的 MinecraftProxy.dll 直连口
        var probePorts = new List<int> { port };
        try {
            var bridge = NirvanaConfig.GetValue<int>("matrix_relay_bridge_port");
            if (bridge > 0 && !probePorts.Contains(bridge)) {
                probePorts.Add(bridge);
            }
        } catch {
            // 配置项缺失，忽略
        }
        if (!probePorts.Contains(25565)) {
            probePorts.Add(25565);
        }

        var pid = -1;
        foreach (var probe in probePorts) {
            pid = ProcessInjector.FindClientPidConnectedToProxy(host, probe, verbose: false);
            if (pid > 0) {
                Log.Information("已在端口 {0} 上检测到自定义客户端连接（PID={1}）", probe, pid);
                break;
            }
        }

        var mc = MachineCodeProvider.GetShadowMachineCode();
        bool injected;
        string reason;
        string dll;

        if (pid <= 0) {
            // 自动检测落空 —— 绝不再抛异常（旧实现抛 NotFound，前端只能看到一坨异常堆栈，
            // 用户连弹窗都见不到）。改为枚举本机 MC 客户端进程，弹窗让用户自己挑。
            Log.Warning("在端口 {0} 上均未检测到经代理进服的客户端，转入「手动挑选注入目标」弹窗",
                string.Join("/", probePorts));

            var picked = await Task.Run(() => WhiteClientInjector.PickAndInjectCustomClient(
                new[] { WhiteClientInjector.TrackedPid }));

            return new CustomClientInjectResult {
                Pid = picked.Pid,
                Injected = picked.Ok,
                MachineCode = mc,
                Reason = picked.Reason,
                ProcessName = picked.Pid > 0 ? SafeProcName(picked.Pid) : "未知"
            };
        }

        var procName = SafeProcName(pid);

        Log.Information("已检测到自定义客户端进程 PID={0}（进程名={1}），弹出注入确认框…", pid, procName);

        // 弹出 Windows 原生确认框：点「是」→ 注入 Hook DLL（默认 resources/MinecraftProxy.dll）到该客户端进程；
        // 点「否」→ 跳过。弹窗为阻塞调用，放到线程池避免卡住 HTTP 请求线程的同步上下文。
        (injected, reason, dll) = await Task.Run(
            () => WhiteClientInjector.ConfirmAndInjectCustomClient(pid, procName));

        if (injected) {
            Log.Information("自定义客户端注入完成：PID={0}，DLL={1}", pid, dll);
        } else {
            Log.Warning("自定义客户端未注入：{0}", reason);
        }

        return new CustomClientInjectResult {
            Pid = pid,
            Injected = injected,
            MachineCode = mc,
            Reason = reason,
            ProcessName = procName
        };
    }

    /// <summary>安全取进程名：进程已退出/无权限时返回「未知」，绝不抛异常。</summary>
    private static string SafeProcName(int pid) {
        try {
            return System.Diagnostics.Process.GetProcessById(pid).ProcessName;
        } catch {
            return "未知";
        }
    }

    private static async Task<LauncherService> LaunchGameRental(string id, string name)
    {
        // 清理旧白端（仅关旧白端，保留代理——代理是白端进服的本地通道）
        ActiveGameAndProxies.CloseLauncher(id, name);

        Log.Information("--------------");
        Log.Information("正在启动白端游戏...");
        Log.Information("名称：{0}", name);

        // 服务器详细信息
        var server = await NPFLauncher.GetRentalGameDetailsAsync(id);

        // 服务器版本
        var versionName = server.McVersion; // 1.20
        var gameVersion = GameVersionUtil.GetEnumFromGameVersion(versionName);

        // 检测并自动安装java环境
        ExEnvironment(gameVersion);

        // 服务器角色信息
        var character = await RentalGameMessage.GetUserNameAsync(server.EntityId, name);
        if (character == null) {
            throw new ErrorCodeException(ErrorCode.NotFoundName);
        }

        // 服务器地址
        var address = await NPFLauncher.GetGameRentalAddressAsync(server.EntityId);

        // 若已存在同名代理，白端走代理进服（代理需保留，不可关闭）
        var proxyRental = ActiveGameAndProxies.FindProxy(id, name);
        var serverIp = proxyRental != null ? proxyRental.LocalAddress : address.McServerHost;
        var serverPort = proxyRental != null ? proxyRental.LocalPort : address.McServerPort;

        var launchRequest = new EntityLaunchGame {
            Id = ActiveGameAndProxies.GetIndex(),
            GameName = server.ServerName,
            GameId = server.EntityId,
            RoleName = character.Name,
            ClientType = EnumGameClientType.Java,
            GameType = EnumGType.ServerGame,
            GameVersionId = (int)gameVersion,
            GameVersion = versionName,
            Account = InfoManager.GetGameAccount(),
            ServerIp = serverIp,
            ServerPort = serverPort,
            LoadCoreMods = true
        };

        // 启动白端游戏
        var launcherService = new LauncherService(launchRequest);
        await launcherService.LaunchGameAsync();
        ActiveGameAndProxies.Add(launcherService);

        // 不注入任何 DLL —— 用户明确要求「不要注入了」，按 MASS 影子端方式直接启动游戏连服。

        return launcherService;
    }

    private static async Task<LauncherService> LaunchGameNet(string id, string name, bool copyShadowMods = false, bool usePrebuiltGameDir = false, bool connectWhiteDirectly = false)
    {
        // 清理旧白端（仅关旧白端，保留代理——代理是白端进服的本地通道）
        ActiveGameAndProxies.CloseLauncher(id, name);

        Log.Information("--------------");
        Log.Information("正在启动白端游戏...");
        Log.Information("名称：{0}", name);

        // 服务器详细信息
        var server = await NPFLauncher.GetNetGameDetailByIdAsync(id);

        // 服务器版本
        var version = server.McVersionList[0]; // Heypixel 常只返回 "1.20" 大版本号
        // 布吉岛(Heypixel, gameId=4661334467366178884) 网易官方客户端包(1.20-227372_1720486851.7z) 经实测/还原的
        // 原版 MASS 代码双重确认 = Forge 1.20.1 / Java 17，并非 1.20.6。用户口中的 "1.20.6" 是网易/MASS 启动器的
        // 显示版本标签(见 E:/Mass.WinUI/resources/images/game/1.20.6-*.png)，不是 MC 协议/Forge 构建版本。
        // 因此服务端回 "1.20" → V_1_20(Java17 + versions/1.20 目录) 即正确链路；
        // 切勿归一成 1.20.6：V_1_20_6 会走 JRE21，与 1.20.1 Forge 客户端 JVM 版本错配导致启动异常。
        var versionName = version.Name;
        var gameVersion = GameVersionUtil.GetEnumFromGameVersion(versionName);
        if (gameVersion == EnumGameVersion.NONE) {
            gameVersion = EnumGameVersion.V_1_20;
        }

        // 检测并自动安装java环境
        ExEnvironment(gameVersion);

        // 服务器角色信息
        var character = await ServersGameMessage.GetUserName(server.EntityId, name);
        if (character == null) {
            throw new ErrorCodeException(ErrorCode.NotFoundName);
        }

        // 服务器地址（真服）
        var address = await NPFLauncher.GetNetGameServerAddressAsync(server.EntityId);

        // 白端目标地址：
        //  · connectWhiteDirectly（GarlicProxy / 预置白端模式）：白端必须【直连真服 pc.bjdmc.net:25565】，
        //    GarlicProxy.dll 才能 hook 白端→真服的 netty 连接并在白端进程内起 127.0.0.1:25565 桥；
        //    绝不可走 Q盒 任何代理（中继模式残留的 25566 代理会让白端连错端口，导致 GarlicProxy 桥不触发；
        //    残留的 25565 代理还会占住端口使 GarlicProxy.dll 起桥失败）。故此处直接忽略 FindProxy。
        //  · 原生 MASS 逻辑（Q盒 自有 25565 Interceptor）：白端走 FindProxy 找到的 127.0.0.1:25565 代理占号，
        //    玩家端连同一端口即由 GameConnection.TryTakeOverWhiteSession 复用白端已认证会话。
        var proxyNet = connectWhiteDirectly ? null : ActiveGameAndProxies.FindProxy(id, name);
        var serverIp = proxyNet != null ? proxyNet.LocalAddress : address.Host;
        var serverPort = proxyNet != null ? proxyNet.LocalPort : address.Port;

        var launchRequest = new EntityLaunchGame {
            Id = ActiveGameAndProxies.GetIndex(),
            GameName = server.Name,
            GameId = server.EntityId,
            RoleName = character.Name,
            ClientType = EnumGameClientType.Java,
            GameType = EnumGType.NetGame,
            GameVersionId = (int)gameVersion,
            GameVersion = versionName,
            Account = InfoManager.GetGameAccount(),
            ServerIp = serverIp,
            ServerPort = serverPort,
            LoadCoreMods = true,
            // GarlicProxy 模式：把模组源目录（默认跟随安装目录的 resources/shadowmods，开发机遗留 E:\托盒\mods 回退）拷进白端 mods
            CopyShadowMods = copyShadowMods,
            MatrixShadowModsSrc = NirvanaConfig.GetValue("matrix_shadow_mods_src", () => {
                var p = Path.Combine(PathUtil.ResourcePath, "shadowmods");
                return Directory.Exists(p) ? p : (Directory.Exists(@"E:\托盒\mods") ? @"E:\托盒\mods" : p);
            }),
            // 预置白端（MASS 影子端）模式：直接启动预置实例（默认跟随安装目录的 .game_cache/ShadowWhite/.minecraft，
            // 开发机遗留 E:\托盒\shadow\.minecraft 回退；都不存在则回退到 CDN 下载路径，绝不硬性要求 E: 盘）。
            // 跳过 Q盒 自己的 CDN 下载/核心模组拷贝，改由 CommandService 照 MASS 真实启动命令拼 Forge 模块启动。
            UsePrebuiltGameDir = usePrebuiltGameDir,
            PrebuiltGameDir = usePrebuiltGameDir
                ? NirvanaConfig.GetValue("matrix_shadow_gamedir", () => {
                    var p = Path.Combine(PathUtil.CachePath, "ShadowWhite", ".minecraft");
                    return Directory.Exists(p) ? p : (Directory.Exists(@"E:\托盒\shadow\.minecraft") ? @"E:\托盒\shadow\.minecraft" : p);
                })
                : string.Empty
        };

        // 启动白端游戏
        var launcherService = new LauncherService(launchRequest);
        await launcherService.LaunchGameAsync();
        ActiveGameAndProxies.Add(launcherService);

        // 不注入任何 DLL —— 用户明确要求「不要注入了」，按 MASS 影子端方式直接启动游戏连服。

        return launcherService;
    }

    /// <summary>
    /// 中继模式：把 matrix_relay_dll_path 指定的第三方「数据转接」DLL（如 MinecraftProxy.dll）注入白端进程。
    /// 注入后由该 DLL 在 127.0.0.1:25565 开 B 侧中继，把白端会话共享给原生玩家端（匹配/房间/其他玩家数据可达）。
    /// 复用 ProcessInjector.InjectDll（LoadLibraryW 远线程注入）。受 matrix_inject_relay_into_white / matrix_relay_dll_path 控制；
    /// 失败仅告警，不阻断白端启动。⚠ 白端注入会被布吉岛(Heypixel)反作弊检测，有封号风险（用户已确认覆盖默认禁令）。
    /// </summary>
    private static void TryInjectRelayDll(int whiteClientPid) {
        // GarlicProxy 模式由 GarlicProxy.dll 接管桥接，不注入第三方中继 DLL（与中继模式互斥）
        if (NirvanaConfig.GetValue("matrix_garlic_proxy_enabled", () => true)) {
            Log.Information("[中继] GarlicProxy 模式：跳过第三方中继 DLL 注入（由 GarlicProxy.dll 接管）");
            return;
        }
        // 中继模式总开关 或 单独的「注入白端」开关任一为真即可触发；relay_mode 开启即代表用户已确认要接中继 DLL
        var relayMode = NirvanaConfig.GetValue("matrix_relay_mode", () => true);
        var injectRelay = NirvanaConfig.GetValue("matrix_inject_relay_into_white", () => false);
        if (!relayMode && !injectRelay) {
            return;
        }
        if (whiteClientPid <= 0) {
            Log.Warning("[中继] 白端 PID 无效（{0}），跳过中继 DLL 注入", whiteClientPid);
            return;
        }
        // 未显式配置路径时，默认使用随包发布的 resources/MinecraftProxy.dll（后端 Fantnel.exe 所在目录下的 resources）
        var dll = NirvanaConfig.GetValue("matrix_relay_dll_path", () => string.Empty);
        if (string.IsNullOrWhiteSpace(dll)) {
            dll = System.IO.Path.Combine(System.AppContext.BaseDirectory, "resources", "MinecraftProxy.dll");
        }
        if (!File.Exists(dll)) {
            Log.Error("[中继] 中继 DLL 不存在：{0}，跳过注入", dll);
            return;
        }
        Log.Warning("[中继] 即将向白端注入第三方中继 DLL（覆盖「不注入白端」默认禁令，布吉岛反作弊有封号风险）：{0}", dll);
        try {
            var ok = ProcessInjector.InjectDll(whiteClientPid, dll);
            Log.Information("[中继] 白端中继 DLL 注入请求已发出（PID={0}，结果={1}）", whiteClientPid, ok);
        } catch (Exception ex) {
            Log.Error("[中继] 向白端注入中继 DLL 失败：{0}", ex.Message);
        }
    }

    /// <summary>
    /// GarlicProxy 模式：向白端 Java 进程注入 GarlicProxy.dll（SakuraTools 的 JVMTI 代理，hook netty + 起 25565 桥）。
    /// DLL 查找优先级：① matrix_garlic_dll_path 用户配置 → ② 安装目录内 bundled GarlicProxy.dll（自包含）→ ③ 开发机默认路径。
    /// 失败仅告警，不阻断白端启动（白端无桥时玩家端无法复用会话，但白端自身仍能登录占号）。
    /// </summary>
    private static bool TryInjectGarlicProxy(int whiteClientPid) {
        if (whiteClientPid <= 0) {
            Log.Warning("[Garlic] 白端 PID 无效（{0}），跳过 GarlicProxy 注入", whiteClientPid);
            return false;
        }
        // DLL 查找优先级：① 用户配置 matrix_garlic_dll_path → ② 安装目录内 bundled GarlicProxy.dll
        // （打包后随 Q盒 安装到 {app}，自包含）→ ③ 开发机默认路径。
        var candidates = new List<string>();
        var cfgPath = NirvanaConfig.GetValue("matrix_garlic_dll_path", () => string.Empty);
        if (!string.IsNullOrWhiteSpace(cfgPath)) candidates.Add(cfgPath);
        candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GarlicProxy.dll"));
        candidates.Add(Path.Combine(PathUtil.ResourcePath, "GarlicProxy.dll"));
        var dll = candidates.FirstOrDefault(File.Exists);
        if (string.IsNullOrWhiteSpace(dll)) {
            Log.Error("[Garlic] 未找到 GarlicProxy.dll（已查：{0}），跳过注入",
                string.Join("; ", candidates));
            return false;
        }
        Log.Information("[Garlic] 即将向白端注入 GarlicProxy.dll（hook netty + 起 25565 桥）：PID={0}，DLL={1}", whiteClientPid, dll);
        try {
            var ok = ProcessInjector.InjectGarlicProxy(whiteClientPid, dll);
            if (ok) {
                Log.Information("[Garlic] GarlicProxy.dll 注入成功，白端应在 127.0.0.1:25565 起桥；玩家端连此端口即可复用白端会话");
            } else {
                Log.Error("[Garlic] GarlicProxy.dll 注入失败（详见上方日志）；玩家端将无法经此桥接入");
            }
            return ok;
        } catch (Exception ex) {
            Log.Error("[Garlic] 注入 GarlicProxy.dll 异常：{0}", ex.Message);
            return false;
        }
    }

    private static void ExEnvironment(EnumGameVersion gameVersion)
    {
        ExEnvironmentByJava(gameVersion).GetAwaiter().GetResult();
    }

    // 检测并自动安装java环境
    private static async Task ExEnvironmentByJava(EnumGameVersion gameVersion)
    {
        // 检查并安装Java环境
        string javaName;
        string javaPath;

        switch (gameVersion) {
            case >= EnumGameVersion.V_1_20_6:
                javaName = "jdk21";
                javaPath = PathUtil.Jre21Path;
                break;
            case >= EnumGameVersion.V_1_16:
                javaName = "jdk17";
                javaPath = PathUtil.Jre17Path;
                break;
            default:
                javaName = "jre8";
                javaPath = PathUtil.Jre8Path;
                break;
        }

        var id = PublicProgram.Mode + "." + PublicProgram.Arch + "." + javaName + ".java";
        var response = await X19Extensions.Nirvana.ApiAsync<EntityResponse<EntityMd5AndUrl>>("/api/fantnel/resource/md5?id=" + id);
        if (response?.Data == null) {
            throw new ErrorCodeException(ErrorCode.NotFound);
        }

        var md5File = Path.Combine(PathUtil.JavaPath, javaName + ".md5");
        if (File.Exists(md5File)) {
            var fileMd5 = await File.ReadAllTextAsync(md5File);
            if (fileMd5 == response.Data.Md5) {
                Log.Information("Java Path: {0}", javaPath);
                return;
            }
        }

        var filePath = Path.Combine(javaPath, javaName + ".zip");
        await DownloadUtil.DownloadAsync(response.Data.Url, filePath, javaName);
        await CompressionUtil.ExtractAsync(filePath, javaPath, javaName);
        await File.WriteAllTextAsync(md5File, response.Data.Md5);
        Log.Information("Java Path: {0}", javaPath);
    }
}