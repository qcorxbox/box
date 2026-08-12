using System;
using System.Text.Json;
using System.Threading.Tasks;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.CodeTools;
using Nirvana.Game.Launcher.Matrix;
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
        // JVM BServer owns 25565 after A is injected. Keep the existing
        // external A->remote proxy on the next free port so both paths can
        // coexist without changing the normal proxy pipeline.
        var startPort = ProcessInjector.IsJvmBServerAvailable() ? 25566 : 25565;
        var port = Tools.GetUnusedPort(startPort); // 获取没被占用的端口
        return await StartProxyAsyncTo(id, name, port, mode);
    }

    /**
     * 启动本地代理 [真正的]
     * @param id 游戏服务器ID
     * @param name 玩家名称
     */
    public static async Task<RunningProxy> StartProxyAsyncTo(string id, string name, int port = 25565, string mode = "net")
    {
        // The injected JVM owns 25565 for B clients. Keep callers that use the
        // older explicit StartProxyAsyncTo(..., 25565) entry point from
        // colliding with that listener; the normal auto-port path already does
        // the same selection in StartProxyAsync.
        if (port == 25565 && ProcessInjector.IsJvmBServerAvailable()) {
            port = Tools.GetUnusedPort(25566);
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
