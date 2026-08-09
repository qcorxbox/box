using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nirvana.Common;
using Nirvana.Common.Manager;
using Nirvana.Common.Utils;
using Nirvana.Public.Entities.Update;
using Serilog;

namespace Nirvana.Public.Utils.Update;

public static class UpdateTools {
    
    // 检查更新
    public static void CheckUpdate(string[] args)
    {
        CheckUpdateAsync(args).GetAwaiter().GetResult();
    }

    // 检查更新
    private static async Task CheckUpdateAsync(string[] args)
    {
        if (InfoManager.FantnelInfo == null) {
            Log.Error("无法连接至服务器！");
            Thread.Sleep(6000);
            Environment.Exit(1);
            return;
        }

        if (!PublicProgram.UpdateVersion.Equals(InfoManager.FantnelInfo.UpdateVersions)) {
            Log.Error("当前版本已被禁用，请前往官网重新下载！");
            Thread.Sleep(6000);
            Environment.Exit(1);
            return;
        }

        // Q盒 构建：永久禁用所有自动更新，保留本地自定义前端与静态资源
        Log.Information("Q盒构建：已跳过所有自动更新检查（保留本地前端）。");
        return;

        // --- Q盒 ---
        var update = 0; // 0:正常检查 1:不检查 2:已被检查
        if (args.Any(arg => arg == "--update_false")) {
            update = 2;
        }

        // 正常检查
        if (update == 0 && PublicProgram.Release) {
            await new EntityUpdate {
                Mode = PathUtil.SystemArch,
                Name = "Q盒",
                SafeMode = true,
                Command = ""
            }.CheckUpdateSafe();
        }

        // --- Q盒 UI ---
        // 已永久禁用前端自动更新：保留本地 Q盒 自定义界面，不被官网旧版覆盖
        // update = 0; // 0:正常检查 1:不检查 2:已被检查
        // if (args.Any(arg => arg == "--update_ui_false")) {
        //     update = 2;
        // }
        // if (update == 0) {
        //     await new EntityUpdate {
        //         Mode = "ui." + ConfigUtil.GetConfig("themeValue", RestartTools.Get("default_skin_id", args, "nirvana")),
        //         Name = "Q盒 UI"
        //     }.CheckUpdateSafe();
        // }

        // --- Static ---
        // 已永久禁用静态资源自动更新：同上，保留本地 Q盒 前端
        // update = 0; // 0:正常检查 1:不检查 2:已被检查
        // if (args.Any(arg => arg == "--update_static_false")) {
        //     update = 2;
        // }
        // if (update == 0) {
        //     await new EntityUpdate {
        //         Mode = "static"
        //     }.CheckUpdateSafe();
        // }

        // --- Static System ---
        // 已永久禁用系统静态资源自动更新
        // update = 0; // 0:正常检查 1:不检查 2:已被检查
        // if (args.Any(arg => arg == "--update_static_system_false")) {
        //     update = 2;
        // }
        // if (update == 0) {
        //     await new EntityUpdate {
        //         Mode = "static." + PathUtil.DetectOperating,
        //         Name = "Resource System"
        //     }.CheckUpdateSafe();
        // }

        // --- Static Linux System ---
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) {
            update = 0; // 0:正常检查 1:不检查 2:已被检查
            if (args.Any(arg => arg == "--update_static_linux_system_false")) {
                update = 2;
            }

            if (update == 0) {
                await new EntityUpdate {
                    Mode = "static." + PathUtil.SystemArch,
                    Name = "Resource Linux"
                }.CheckUpdateSafe();
            }
        }
    }
}