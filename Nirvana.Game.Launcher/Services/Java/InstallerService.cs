using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nirvana.Common;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.Progress;
using Nirvana.Game.Launcher.Utils;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.GameMods;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.Texture;
using Nirvana.WPFLauncher.Protocol;
using Nirvana.WPFLauncher.Utils;
using Serilog;

namespace Nirvana.Game.Launcher.Services.Java;

public static class InstallerService {
    /// <summary>
    /// 按 gameId 串行化"游戏组件"下载/解压。
    /// 代理(ProxiesMessage)与白端影子端(LauncherService)会共用同一份组件缓存
    /// (.game_cache\Game\{gameId}.7z 与解压目录)，若不串行，二者会并发写同一文件 / 互相删除对方的解压产物，
    /// 导致"解压时找不到文件"的致命错误。串行后第二个调用者命中 MD5 缓存直接跳过，无需重复下载。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ComponentLocks = new();
    /// <summary>
    /// 判断某个 gameId 是否应使用网易官方客户端（与 MASS 同款的隐藏 Forge 加载/带网易 LOGO 版本）。
    /// 配置项 <c>matrix_use_netease_official_client</c> 关闭，或 gameId 不在 <c>matrix_netease_official_gameids</c> 时返回 false。
    /// </summary>
    public static bool UseNeteaseOfficialClient(string? gameId)
    {
        if (string.IsNullOrEmpty(gameId)) {
            return false;
        }
        bool enabled;
        try {
            enabled = NirvanaConfig.GetValue<bool>("matrix_use_netease_official_client");
        } catch (Exception) {
            return false;
        }
        if (!enabled) {
            return false;
        }
        string ids;
        try {
            ids = NirvanaConfig.GetValue<string>("matrix_netease_official_gameids");
        } catch (Exception) {
            ids = "4661334467366178884";
        }
        return ids.Split(',')
            .Select(x => x.Trim())
            .Any(x => x.Equals(gameId, StringComparison.Ordinal));
    }

    public static async Task PrepareMinecraftClient(EnumGameVersion gameVersion, string? gameId = null)
    {
        var versionName = Enum.GetName(gameVersion);

        // 网易官方客户端：直接走官方 CDN 三件套，解压到独立的 BaseNetease 目录（与共享 Base 隔离，不污染其他 1.20 游戏）。
        if (UseNeteaseOfficialClient(gameId)) {
            await PrepareNeteaseOfficialClient(gameVersion, versionName);
            return;
        }

        var md5Path = Path.Combine(PathUtil.GameBasePath, "GAME_BASE.MD5");
        var zipPath = Path.Combine(PathUtil.CachePath, "GameBase.zip");

        var minecraftClientLibs = await NPFLauncher.GetMinecraftClientLibsAsync();
        await ProcessPackage(minecraftClientLibs.Url, zipPath, PathUtil.GameBasePath, md5Path, minecraftClientLibs.Md5, "base package");

        var versionMd5File = Path.Combine(PathUtil.GameBasePath, versionName + ".MD5");
        var versionZip = Path.Combine(PathUtil.CachePath, versionName + ".zip");

        var versionResult = await NPFLauncher.GetMinecraftClientLibsAsync(gameVersion);
        await ProcessPackage(versionResult.Url, versionZip, PathUtil.GameBasePath, versionMd5File, versionResult.Md5, versionName + " package");

        var libMd5File = Path.Combine(PathUtil.GameBasePath, versionName + "_Lib.MD5");
        var libZip = Path.Combine(PathUtil.CachePath, versionName + "_Lib.7z");

        await ProcessPackage(versionResult.CoreLibUrl, libZip, PathUtil.CachePath, libMd5File, versionResult.CoreLibMd5, versionName + " libraries");
        InstallCoreLibs(Path.Combine(PathUtil.CachePath, versionName + "_libs"), gameVersion);
    }

    /// <summary>
    /// 下载网易官方客户端三件套（base/version/corelib）到独立的 <see cref="PathUtil.GameBaseNeteasePath"/> 目录。
    /// MD5 采用固定哨兵串（官方包 md5 未知，且 URL 固定可信），ProcessPackage 据此判断“已下载”从而跳过重复下载。
    /// 三个 URL 来自 MASS 拉起布吉岛白端时的实测下载日志，与 MASS 完全一致。
    /// </summary>
    private static async Task PrepareNeteaseOfficialClient(EnumGameVersion gameVersion, string versionName)
    {
        var baseUrl = NirvanaConfig.GetValue<string>("matrix_netease_base_url");
        var versionUrl = NirvanaConfig.GetValue<string>("matrix_netease_version_url");
        var coreLibUrl = NirvanaConfig.GetValue<string>("matrix_netease_corelib_url");

        const string md5Base = "netease_official_base";
        const string md5Version = "netease_official_version";
        const string md5CoreLib = "netease_official_corelib";

        var zipPath = Path.Combine(PathUtil.CachePath, "GameBaseNetease.zip");
        var md5BasePath = Path.Combine(PathUtil.GameBaseNeteasePath, "GAME_BASE_NETEASE.MD5");
        await ProcessPackage(baseUrl, zipPath, PathUtil.GameBaseNeteasePath, md5BasePath, md5Base, "netease official base package");

        var versionZip = Path.Combine(PathUtil.CachePath, versionName + "_netease.zip");
        var versionMd5File = Path.Combine(PathUtil.GameBaseNeteasePath, versionName + "_NETEASE.MD5");
        await ProcessPackage(versionUrl, versionZip, PathUtil.GameBaseNeteasePath, versionMd5File, md5Version, "netease official version package");

        // corelib 解压到专属目录 libExtractDir，InstallCoreLibs 从同一目录递归读取，
        // 不再依赖 7z 内部根目录名（避免“解压到 CachePath 根”却“去 CachePath\xxx 子目录找”的路径错位崩溃）。
        // 用新的 md5 哨兵文件名，确保上一轮失败残留的旧哨兵不会短路跳过本次解压。
        var libExtractDir = Path.Combine(PathUtil.CachePath, versionName + "_libs_netease");
        var libZip = Path.Combine(PathUtil.CachePath, versionName + "_Lib_netease.7z");
        var libMd5File = Path.Combine(PathUtil.GameBaseNeteasePath, versionName + "_LIB_NETEASE_DONE.MD5");
        await ProcessPackage(coreLibUrl, libZip, libExtractDir, libMd5File, md5CoreLib, "netease official libraries");
        // 网易官方客户端版本包内部以 "1.20" 命名版本目录（非 "1.20.6"），
        // corelib 的 1.20.dat / jar 必须落到同一个 versions\1.20\ 目录，不能落到 1.20.6。
        InstallCoreLibs(libExtractDir, gameVersion, PathUtil.GameBaseNeteaseMcPath, "1.20");
    }

    private static void InstallCoreLibs(string libPath, EnumGameVersion gameVersion, string? targetMcPath = null, string? versionFolderName = null)
    {
        var baseMc = targetMcPath ?? PathUtil.GameBaseMcPath;
        var gameVersionFromEnum = versionFolderName ?? GameVersionUtil.GetGameVersionFromEnum(gameVersion);
        var fileList = Directory.GetFiles(libPath, "*", SearchOption.AllDirectories);
        var librariesDir = Path.Combine(baseMc, "libraries");
        var javaList = Directory.Exists(librariesDir)
            ? Directory.GetFiles(librariesDir, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        foreach (var filePath in fileList) {
            var fileName = Path.GetFileName(filePath);
            if (!fileName.EndsWith(".jar")) {
                var path = Path.Combine(baseMc, "versions", gameVersionFromEnum, fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(filePath, path, true);
                Log.Information("Installed {0} to {1}", filePath, path);
                continue;
            }

            var flag = true;
            foreach (var javaPath in javaList) {
                var javaFileName = Path.GetFileName(javaPath);
                if (fileName.Equals(javaFileName)) {
                    flag = false;
                    File.Copy(filePath, javaPath, true);
                    Log.Information("Installed {0} to {1}", filePath, javaPath);
                    break;
                }
            }

            if (flag) {
                Log.Warning("Failed to install {0}", fileName);
            }
        }
    }

    private static async Task ProcessPackage(string url, string zipPath, string extractTo, string md5Path, string md5, string label)
    {
        // 已经下载过，且md5匹配，直接返回
        if (File.Exists(md5Path) && await File.ReadAllTextAsync(md5Path) == md5) {
            return;
        }

        var uiProgress = SyncCallback.Create();
        await DownloadUtil.DownloadAsync(url, zipPath, label, uiProgress);
        await CompressionUtil.ExtractAsync(zipPath, extractTo, label, uiProgress);
        await File.WriteAllTextAsync(md5Path, md5);
        if (Tools.IsReleaseVersion()) {
            FileUtil.DeleteFileSafe(zipPath);
        }
    }

    public static async Task<EntityModsList?> InstallGameMods(EnumGameVersion gameVersion, string gameId, bool isRental = false)
    {
        EntityQuerySearchByGameResponse? entity;
        try {
            entity = await NPFLauncher.GetGameCoreModListAsync(gameVersion, isRental);
        } catch (Exception ex) {
            // 网易官方客户端（白端影子端）的鉴权模组由客户端自理，x19 网关 /game-auth-item-list 在
            // (McVersionId, GameType) 下可能返回 entity:null（消息"操作失败"）→ SafeEntity 抛异常。
            // 此类模组对官方客户端非必需，查询失败不应中断整个启动，降级为"无核心模组"继续即可。
            Log.Warning("[模组] 获取核心模组列表失败（McVersionId={0}, GameType={1}），跳过模组安装以继续启动：{2}",
                (int)gameVersion, isRental ? 8 : 2, ex.Message);
            return null;
        }
        if (entity?.IidList == null) {
            return null;
        }

        var entities = await NPFLauncher.GetGameCoreModDetailsListAsync(entity.IidList);
        var modList = new EntityModsList();

        var uiProgress = SyncCallback.Create();

        var corePath = Path.Combine(PathUtil.GameModsPath, gameId);
        var idx = 0;

        foreach (var entityComponentDownloadInfoResponse in entities) {
            foreach (var subEntity in entityComponentDownloadInfoResponse.SubEntities) {
                modList.Mods.Add(new EntityModsInfo {
                    ModPath = $"{entityComponentDownloadInfoResponse.ItemId}@{entityComponentDownloadInfoResponse.MTypeId}@0.jar",
                    Id = $"{entityComponentDownloadInfoResponse.ItemId}@{entityComponentDownloadInfoResponse.MTypeId}@0.jar",
                    Iid = entityComponentDownloadInfoResponse.ItemId,
                    Md5 = subEntity.JarMd5.ToUpper()
                });
                idx++;
                var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(subEntity.ResName);
                var jar = Path.Combine(corePath, $"{fileNameWithoutExtension}@{entityComponentDownloadInfoResponse.MTypeId}@{entityComponentDownloadInfoResponse.EntityId}.jar");
                if (File.Exists(jar) && FileUtil.EqualsMd5FromFile(jar, subEntity.JarMd5)) {
                    continue;
                }

                var archive = Path.Combine(corePath, subEntity.ResName);
                await DownloadUtil.DownloadAsync(subEntity.ResUrl, archive, dp => {
                    uiProgress.Report(new SyncProgressBarUtil.ProgressReport {
                        Percent = dp,
                        Message = $"Downloading core mod {idx}/{entities.Length}"
                    });
                });
                var extractDir = Path.Combine(corePath, fileNameWithoutExtension);
                FileUtil.DeleteDirectorySafe(extractDir);
                await CompressionUtil.ExtractAsync(archive, extractDir, p => {
                    uiProgress.Report(new SyncProgressBarUtil.ProgressReport {
                        Percent = p,
                        Message = $"Extracting core mod {idx}/{entities.Length}"
                    });
                });
                if (Tools.IsReleaseVersion()) {
                    FileUtil.DeleteFileSafe(archive);
                }

                var array = FileUtil.EnumerateFiles(extractDir, "jar");
                foreach (var t in array) {
                    FileUtil.CopyFileSafe(t, jar);
                }

                FileUtil.DeleteDirectorySafe(extractDir);
            }
        }

        var compDir = Path.Combine(PathUtil.CachePath, "Game", gameId);
        Directory.CreateDirectory(compDir);
        var compArchive = compDir + ".7z";

        // 同一 gameId 的组件下载/解压由代理与白端(影子端)共用，必须串行，避免并发写同一 .7z / 互相删除解压产物
        var componentLock = ComponentLocks.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));
        await componentLock.WaitAsync();
        try {
            var netGameComponentDownloadList = await NPFLauncher.GetNetGameComponentDownloadListAsync(gameId);
            foreach (var subEntity in netGameComponentDownloadList.SubEntities) {
                var extractDir = Path.Combine(compDir, gameId + ".MD5");
                var flag = File.Exists(extractDir) && await File.ReadAllTextAsync(extractDir) == subEntity.ResMd5;
                var archive = Path.Combine(compDir, gameId + ".json");

                if (flag && File.Exists(archive)) {
                    var json = await File.ReadAllTextAsync(archive);
                    var entityModsInfos = JsonSerializer.Deserialize<EntityModsList>(json)?.Mods;
                    if (entityModsInfos != null) {
                        foreach (var mod in entityModsInfos) {
                            modList.Mods.Add(mod);
                        }
                    }

                    continue;
                }

                // 下载组件包并校验产物，最多重试 3 次。
                // 必须确认 .7z 真实落盘且非空后再解压，否则会出现"文件不存在"的致命解压错误。
                var downloaded = false;
                for (var attempt = 0; attempt < 3 && !downloaded; attempt++) {
                    try {
                        FileUtil.DeleteFileSafe(compArchive);                 // 清掉可能存在的残缺 .7z
                        FileUtil.DeleteFileSafe(compArchive + ".download");  // 清掉上次遗留的临时文件
                        await DownloadUtil.DownloadAsync(subEntity.ResUrl, compArchive, p => {
                            uiProgress.Report(new SyncProgressBarUtil.ProgressReport {
                                Percent = p,
                                Message = "Downloading Game Assets"
                            });
                        });
                    } catch (Exception ex) {
                        Log.Warning("组件包下载失败(第 {0} 次): {1}", attempt + 1, ex.Message);
                        await Task.Delay(500 * (attempt + 1));
                        continue;
                    }

                    if (File.Exists(compArchive) && new FileInfo(compArchive).Length > 0) {
                        downloaded = true;
                    } else {
                        Log.Warning("组件包下载后文件缺失或为空(第 {0} 次)，重试", attempt + 1);
                        await Task.Delay(500 * (attempt + 1));
                    }
                }

                if (!downloaded) {
                    Log.Warning("组件包下载失败，跳过该服务器组件: {0}", subEntity.ResUrl);
                    continue; // 不尝试解压缺失文件，避免致命错误
                }

                FileUtil.DeleteDirectorySafe(compDir);
                await CompressionUtil.ExtractAsync(compArchive, compDir, p => {
                    uiProgress.Report(new SyncProgressBarUtil.ProgressReport {
                        Percent = p,
                        Message = "Extracting game assets"
                    });
                });
                if (Tools.IsReleaseVersion()) {
                    FileUtil.DeleteFileSafe(compArchive);
                }

                var array2 = FileUtil.EnumerateFiles(Path.Combine(compDir, ".minecraft", "mods"), "jar");
                var serverModsList = new EntityModsList();
                foreach (var path in array2) {
                    var jar = Path.GetFileName(path);
                    serverModsList.Mods.Add(new EntityModsInfo {
                        Name = "",
                        Version = "",
                        ModPath = jar,
                        Id = jar,
                        Iid = jar.Split('@')[0],
                        Md5 = FileUtil.ComputeMd5FromFile(path)
                    });
                }

                modList.Mods.AddRange(serverModsList.Mods);
                await File.WriteAllTextAsync(extractDir, subEntity.ResMd5);
                await File.WriteAllTextAsync(archive, JsonSerializer.Serialize(serverModsList));
            }
        } catch (Exception) {
            Log.Warning("Download game Component failed");
        } finally {
            componentLock.Release();
        }

        SyncProgressBarUtil.ProgressBar.ClearCurrent();
        return modList;
    }

    private static void InstallCustomMods(string mods, string gameId)
    {
        FileUtil.CopyDirectory(Path.Combine(PathUtil.CustomModsPath, gameId), mods, true);
    }

    public static string PrepareGameRuntime(string gameId, string roleName, EnumGType gameType)
    {
        var path = Path.Combine(PathUtil.GamePath, "Runtime", gameId + "-" + roleName);
        var minecraft = Path.Combine(path, ".minecraft");
        var mods = Path.Combine(minecraft, "mods");

        InstallCustomMods(mods, gameId); // 会创建mods目录

        if (gameType == EnumGType.NetGame) {
            FileUtil.CleanDirectorySafe(mods);
            // 网易官方客户端（布吉岛影子端）从独立的 BaseNetease 目录复制，避免污染共享 Base。
            var sourceDir = UseNeteaseOfficialClient(gameId)
                ? PathUtil.GameBaseNeteaseMcPath
                : Path.Combine(PathUtil.GamePath, gameId, ".minecraft");
            FileUtil.CopyDirectory(sourceDir, minecraft, true);
            RemoveIncompatibleLargeMods(gameId, mods);
        }

        return path;
    }

    /// <summary>
    /// 剔除 heypixel 的超大客户端模组(HeyPixelMod, 约 78MB)。
    /// 该模组内置 <c>lib/MaxHook.x64.dll</c>(约 24MB) 与 <c>lib/MinHook.x64/x86.dll</c>,
    /// 属于服务端下发的客户端保护/反作弊模块, 会对 Windows API 做 inline hook,
    /// 与本启动器的 QBoxHook 远线程注入存在冲突与被检测风险。
    ///
    /// 但实测保留该模组时可正常进服(服务端自定义方块/物品资源也依赖它)。
    /// 由于该模组反作弊钩子(MaxHook.dll)与本启动器注入(GarlicProxy)冲突会致白端登录期栈溢出强杀，
    /// <see cref="ShouldRemoveHeypixelMod"/> 现<b>默认开启剔除</b>(仅作用于白端占号客户端 gameId=4661334467366178884)，
    /// 在配置项 <c>removeHeypixelProtocolMod</c> 显式设为 false 时可回退保留。
    ///
    /// 注意: 必须在 <see cref="InstallCoreMods"/> 之后再调用一次, 否则核心模组会把已剔除的文件重新拷回来。
    /// </summary>
    public static void RemoveIncompatibleLargeMods(string gameId, string modsPath)
    {
        if (!"4661334467366178884".Equals(gameId) || !Directory.Exists(modsPath)) {
            return;
        }

        if (!ShouldRemoveHeypixelMod()) {
            return;
        }

        // 注意: 第三个参数是扩展名而非通配符, 传 "*.jar" 会被拼成 "*.*.jar" 导致过滤失效
        foreach (var filePath in FileUtil.GetFilesByDirectoryByFileSize(modsPath, 50_000_000, "jar")) {
            var sizeMb = new FileInfo(filePath).Length / 1024 / 1024;
            var removed = FileUtil.DeleteFileSafe(filePath);
            Log.Warning("[Mods] Removed heypixel protection mod ({0}MB): {1} -> {2}", sizeMb, Path.GetFileName(filePath), removed ? "OK" : "FAILED");
        }

        // heypixel 的反作弊钩子 MaxHook.dll 会被抽取到 native/ 目录并常驻加载；
        // 仅删 jar 不够——残留的 MaxHook*.dll 仍会在登录期 netty 握手时栈溢出强杀白端。
        // 必须一并清除 native/MaxHook*.dll（含子目录），否则旧文件被静默加载照样崩。
        try {
            var nativeDir = Path.Combine(Directory.GetParent(modsPath)!.FullName, "native");
            if (Directory.Exists(nativeDir)) {
                foreach (var hook in Directory.GetFiles(nativeDir, "MaxHook*.dll", SearchOption.AllDirectories)) {
                    var removed = FileUtil.DeleteFileSafe(hook);
                    Log.Warning("[Mods] Removed leftover heypixel hook: {0} -> {1}", hook, removed ? "OK" : "FAILED");
                }
            }
        } catch (Exception ex) {
            Log.Warning(ex, "[Mods] 清理残留 MaxHook.dll 失败（可手动删除 native/MaxHook*.dll）");
        }
    }

    /// <summary>
    /// 读取"是否剔除 heypixel 保护模组"开关。配置项缺失时返回 false(保持现状)。
    /// <see cref="NirvanaConfig.GetValue{T}"/> 在键不存在时会抛 <see cref="KeyNotFoundException"/>, 必须捕获。
    /// </summary>
    internal static bool ShouldRemoveHeypixelMod()
    {
        try {
            return NirvanaConfig.GetValue<bool>("removeHeypixelProtocolMod");
        } catch (Exception) {
            // 默认关闭剔除：用户硬性要求保留 heypixel 模组（"模组不能删"），且本启动器的 GarlicProxy
            // 注入已默认关闭(matrix_garlic_proxy_enabled=false)，白端改走自写 25565 代理、不注入任何 DLL，
            // 与 heypixel 的 MaxHook.dll 反作弊钩子零冲突，故无需剔除。仅当确实需要剔除 heypixel 时，
            // 才在配置显式设 removeHeypixelProtocolMod=true（但会丢 heypixel 自定义方块/物品资源，现已不推荐）。
            return false;
        }
    }

    public static void InstallCoreMods(string gameId, string targetModsPath)
    {
        var text = Path.Combine(PathUtil.GameModsPath, gameId);
        if (!Directory.Exists(text)) {
            return;
        }

        Directory.CreateDirectory(targetModsPath);
        var array = FileUtil.EnumerateFiles(text);
        foreach (var text2 in array) {
            var text3 = Path.Combine(targetModsPath, Path.GetRelativePath(text, text2));
            var dir = Path.GetDirectoryName(text3);
            if (dir == null) {
                continue;
            }

            Directory.CreateDirectory(dir);
            FileUtil.CopyFileSafe(text2, text3);
        }
    }
}