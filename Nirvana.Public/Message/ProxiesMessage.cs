using System;
using System.Text.Json;
using System.Threading.Tasks;
using Nirvana.Common;
using Nirvana.Common.Manager;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.CodeTools;
using Nirvana.Game.Launcher.Services.Java;
using Nirvana.Game.Launcher.Utils;
using Nirvana.Public.Entities.NEL;
using Nirvana.Public.Manager;
using Nirvana.WPFLauncher.Protocol;
using Serilog;

namespace Nirvana.Public.Message;

public static class ProxiesMessage {
    /**
     * 启动本地代理
     * @param id 游戏服务器ID
     * @param name 玩家名称
     */
    public static async Task<EntityProxyBase> StartProxyAsync(string id, string name, string mode = "net")
    {
        Log.Information("--------------");
        Log.Information("正在启动本地代理...");
        Log.Information("名称：{0}", name);
        ActiveGameAndProxies.Close(id, name); // 清理旧代理
        var port = Tools.GetUnusedPort(); // 获取没被占用的端口
        return await StartProxyAsyncTo(id, name, port, mode);
    }

    /**
     * 启动本地代理 [真正的]
     * @param id 游戏服务器ID
     * @param name 玩家名称
     */
    public static async Task<RunningProxy> StartProxyAsyncTo(string id, string name, int port = 25565, string mode = "net", bool forceNoRelay = false)
    {
        // GarlicProxy 模式：白端直连真服，由 GarlicProxy.dll 在白端进程内起 127.0.0.1:25565 桥接管。
        // Q盒 不创建任何本地代理（25565 留给 GarlicProxy.dll，25566/25567 中继设施全部禁用，与中继模式互斥）。
        // 但代理列表需展示该桥、玩家端也需知道连 127.0.0.1:25565，故登记一个「桥视图」代理。
        if (NirvanaConfig.GetValue("matrix_garlic_proxy_enabled", () => true)) {
            Log.Information("[代理] GarlicProxy 模式：登记白端进程内 GarlicProxy.dll 桥（127.0.0.1:25565）到代理列表，玩家端请连此地址；25566/25567 中继禁用");
            var garlicProxy = new RunningProxy(null) {
                Id = ActiveGameAndProxies.GetIndex(),
                Account = InfoManager.GetGameAccount(),
                ServerId = id,
                NickName = name,
                ServerName = name,
                LocalAddress = "127.0.0.1",
                LocalPort = 25565,
                IsRental = "rental".Equals(mode),
                IsGarlic = true
            };
            return ActiveGameAndProxies.Add(garlicProxy);
        }
        // 中继模式：Q盒 玩家端代理让出 25565 给第三方中继 DLL，改绑 matrix_relay_proxy_port（默认 25566）。
        // 白端经此端口连 Q盒 代理（录制照常），注入白端的中继 DLL 把白端会话中继到 25565；
        // 原生玩家端请直连 127.0.0.1:25565（DLL 中继）即可看到白端完整世界（含匹配/房间/其他玩家）。
        // forceNoRelay=true 时强制跳过中继改绑：布吉岛「按 MASS 逻辑自己写连接」需要 Q盒 自有代理
        // 留在 25565，由它同时承接白端占号与玩家复用，不依赖任何第三方 DLL 注入。
        if (!forceNoRelay && NirvanaConfig.GetValue("matrix_relay_mode", () => true)) {
            var relayPort = NirvanaConfig.GetValue("matrix_relay_proxy_port", () => 25566);
            var bridgePort = NirvanaConfig.GetValue("matrix_relay_bridge_port", () => 25567);
            Log.Warning("[中继] 中继模式开启：Q盒 玩家端代理改绑 {0}（让出 25565 给中继 DLL）。" +
                        "玩家端请连 127.0.0.1:{1}（防崩桥）或 127.0.0.1:25565（DLL 直连）；" +
                        "⚠ 切勿连接 {0} 代理本身（会经它去真·布吉岛占同一账号，把白端顶下线）",
                relayPort, bridgePort);
            port = relayPort;
            RelaySanitizeBridge.StartIfRelay();
        }

        if ("rental".Equals(mode)) {
            return await StartProxyAsyncRental(id, name, port);
        }

        return await StartProxyAsyncNet(id, name, port);
    }

    private static async Task<RunningProxy> StartProxyAsyncNet(string id, string name, int port = 25565)
    {
        try {
            // 阶段1：服务器详情(后续都依赖它) + 服务器地址(只依赖 id，与详情无关) + 插件初始化(完全独立)
            // 三者并行，省掉 2~3 个串行网络 RTT
            var detailTask = NPFLauncher.GetNetGameDetailByIdAsync(id);
            var addressTask = NPFLauncher.GetNetGameServerAddressAsync(id);
            var pluginTask = Task.Run(PluginMessage.InitializeAuto);

            var server = await detailTask;

            // 服务器版本
            var version = server.McVersionList[0]; // 1.20
            var gameVersion = GameVersionUtil.GetEnumFromGameVersion(version.Name);

            // 阶段2：模组安装与角色查询都只依赖 server.EntityId，可并行；登录页跳转直接 fire-and-forget
            var modsTask = InstallerService.InstallGameMods(gameVersion, server.EntityId);
            var characterTask = ServersGameMessage.GetUserName(server.EntityId, name);
            _ = InterConn.LoginStartAndGameStart(server.EntityId);

            var serverModInfo = await modsTask;
            var character = await characterTask;
            var address = await addressTask;
            await pluginTask; // 插件必须在创建代理前加载完成

            var mods = JsonSerializer.Serialize(serverModInfo);

            if (character == null) {
                throw new ErrorCodeException(ErrorCode.NotFoundName);
            }

            // 创建代理 并 下载资源
            var interceptor = new InterceptorManager(server, character, version, address, mods, port).Interceptor;

            // 增加代理
            return ActiveGameAndProxies.Add(interceptor, server.EntityId);
        } catch (Exception ex) {
            Log.Error("启动代理失败：{0}", ex.Message);
            throw;
        }
    }

    private static async Task<RunningProxy> StartProxyAsyncRental(string id, string name, int port = 25565)
    {
        try {
            // 阶段1：服务器详情(后续都依赖它) + 插件初始化(完全独立)，并行
            var detailTask = NPFLauncher.GetRentalGameDetailsAsync(id);
            var pluginTask = Task.Run(PluginMessage.InitializeAuto);

            var server = await detailTask;

            // 服务器版本
            var versionName = server.McVersion; // 1.20
            var gameVersion = GameVersionUtil.GetEnumFromGameVersion(versionName);

            // 阶段2：地址/模组/角色查询都只依赖 server.EntityId，可并行；登录页跳转直接 fire-and-forget
            var addressTask = NPFLauncher.GetGameRentalAddressAsync(server.EntityId);
            var modsTask = InstallerService.InstallGameMods(gameVersion, server.EntityId, true);
            var characterTask = RentalGameMessage.GetUserNameAsync(server.EntityId, name);
            _ = InterConn.LoginStartAndGameStart(server.EntityId);

            var serverModInfo = await modsTask;
            var character = await characterTask;
            var address = await addressTask;
            await pluginTask; // 插件必须在创建代理前加载完成

            var mods = JsonSerializer.Serialize(serverModInfo);

            if (character == null) {
                throw new ErrorCodeException(ErrorCode.NotFoundName);
            }

            // 创建代理 并 下载资源
            var interceptor = new InterceptorManager(server, character, versionName, address, mods, port).Interceptor;

            // 增加代理
            return ActiveGameAndProxies.Add(interceptor, server.EntityId);
        } catch (Exception ex) {
            Log.Error("启动代理失败：{0}", ex.Message);
            throw;
        }
    }
}