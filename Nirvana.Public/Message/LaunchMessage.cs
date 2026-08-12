using System.IO;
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
        // 按 MASS 的逻辑实现（原生）：本地代理(127.0.0.1:25565)中转 + 影子端占号 + 原生 Hook 叠加，
        // 全部在 Q盒 自有进程内完成，不依赖受 DNGuard 保护的 MASS 二进制。
        var account = InfoManager.GetGameAccount();
        if (account == null || !account.IsNotNuLl()) {
            throw new ErrorCodeException(ErrorCode.LogInNot);
        }

        Log.Information("--------------");
        Log.Information("[影子端] 正在启动白端影子端（带窗口）…");

        // 1) 先生成并缓存白端机器码——必须在启动进程之前，
        //    这样白端进程整个登录链路上报的都是这个机器码，自定义客户端注入后才能完全复用。
        var mc = MachineCodeProvider.GenerateShadowMachineCode();
        Log.Information("[影子端] 已生成白端机器码：{0}", mc);

        // 2) 走完整启动链路，真正拉起带窗口的白端游戏进程（对齐 MSS Headless=false 分支）
        var launcher = "rental".Equals(mode)
            ? await LaunchGameRental(id, name)
            : await LaunchGameNet(id, name);

        var pid = launcher.GetPid();
        Log.Information("[影子端] 白端游戏进程已启动：PID={0}，角色={1}", pid, launcher.Entity.RoleName);

        // 3) 等待主窗口出现（对齐 MSS 的 ShadowJavaGame.WaitWindow()）
        var windowReady = ProcessInjector.WaitForGameWindow(pid);

        if (windowReady) {
            Log.Information("[影子端] 白端影子端已就位（窗口已显示，PID={0}），白端机器码：{1}", pid, mc);
        } else {
            Log.Warning("[影子端] 白端进程已启动但窗口未在超时内出现（PID={0}），白端机器码：{1}；如仍在加载资源可稍后再试注入", pid, mc);
        }

        return new ShadowClientResult {
            Pid = pid,
            MachineCode = mc,
            WindowReady = windowReady,
            RoleName = launcher.Entity.RoleName,
            Injected = launcher.MatrixInjected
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

        var proxy = ActiveGameAndProxies.FindProxy(id, name);
        if (proxy == null) {
            throw new ErrorCodeException(ErrorCode.NotFound);
        }

        string host = proxy.LocalAddress;
        int port = proxy.LocalPort;

        Log.Information("--------------");
        Log.Information("正在检测经代理({0}:{1})进服的自定义客户端…", host, port);

        var pid = ProcessInjector.FindClientPidConnectedToProxy(host, port);
        if (pid <= 0) {
            throw new ErrorCodeException(ErrorCode.NotFound,
                $"未检测到「已进服」的客户端。请注意：停在多人游戏列表页不算——那只会产生几百毫秒的 Status ping 连接。"
                + $"正确做法是在启动器(如PCL)里把服务器地址填成 {host}:{port}，双击进入游戏世界后，再回来点「注入自定义客户端」");
        }

        var procName = "未知";
        try {
            procName = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
        } catch {
            // 进程可能刚退出，保持"未知"
        }

        Log.Information("已检测到自定义客户端进程 PID={0}（进程名={1}），按新策略不再注入（注入会被网易反作弊判定为外挂秒封）", pid, procName);
        Log.Information("玩家进服时已由代理在聊天栏自动发送欢迎消息；本步骤仅做进程检测与机器码复用。");
        var mc = MachineCodeProvider.GetShadowMachineCode();
        var injected = false;
        const string reason = "按新策略不再注入自定义客户端：注入会被网易反作弊判定为外挂秒封，欢迎消息已在玩家进服时由代理自动发送";
        return new CustomClientInjectResult {
            Pid = pid,
            Injected = injected,
            MachineCode = mc,
            Reason = reason,
            ProcessName = procName
        };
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

        // Matrix：A 端 Java 进程启动后自动等待 jvm.dll，再注入 JVM/JVMTI 代理。
        // native DLL 自己继续等待 Minecraft ClassLoader 并安装 Netty relay/BServer。
        launcherService.MatrixInjected = ProcessInjector.InjectJvmProxyAfterLaunch(launcherService.GetPid());

        return launcherService;
    }

    private static async Task<LauncherService> LaunchGameNet(string id, string name)
    {
        // 清理旧白端（仅关旧白端，保留代理——代理是白端进服的本地通道）
        ActiveGameAndProxies.CloseLauncher(id, name);

        Log.Information("--------------");
        Log.Information("正在启动白端游戏...");
        Log.Information("名称：{0}", name);

        // 服务器详细信息
        var server = await NPFLauncher.GetNetGameDetailByIdAsync(id);

        // 服务器版本
        var version = server.McVersionList[0]; // 1.20
        var gameVersion = GameVersionUtil.GetEnumFromGameVersion(version.Name);

        // 检测并自动安装java环境
        ExEnvironment(gameVersion);

        // 服务器角色信息
        var character = await ServersGameMessage.GetUserName(server.EntityId, name);
        if (character == null) {
            throw new ErrorCodeException(ErrorCode.NotFoundName);
        }

        // 服务器地址
        var address = await NPFLauncher.GetNetGameServerAddressAsync(server.EntityId);

        // 若已存在同名代理，白端走代理进服（代理需保留，不可关闭）
        var proxyNet = ActiveGameAndProxies.FindProxy(id, name);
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
            GameVersion = version.Name,
            Account = InfoManager.GetGameAccount(),
            ServerIp = serverIp,
            ServerPort = serverPort,
            LoadCoreMods = true
        };

        // 启动白端游戏
        var launcherService = new LauncherService(launchRequest);
        await launcherService.LaunchGameAsync();
        ActiveGameAndProxies.Add(launcherService);

        // Matrix：A 端 Java 进程启动后自动等待 jvm.dll，再注入 JVM/JVMTI 代理。
        // native DLL 自己继续等待 Minecraft ClassLoader 并安装 Netty relay/BServer。
        launcherService.MatrixInjected = ProcessInjector.InjectJvmProxyAfterLaunch(launcherService.GetPid());

        return launcherService;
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
