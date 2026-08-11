using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Nirvana.Cipher.Cipher.Nirvana;
using Nirvana.Cipher.Cipher.Nirvana.Protocols;
using Nirvana.Common;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.Progress;
using Nirvana.Game.Launcher.Entities;
using Nirvana.Game.Launcher.Services.Java.RPC;
using Nirvana.Game.Launcher.Utils;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.Texture;
using Nirvana.WPFLauncher.Protocol;
using Nirvana.WPFLauncher.Utils;
using Serilog;

namespace Nirvana.Game.Launcher.Services.Java;

public sealed class LauncherService : IDisposable {
    private readonly Skip32Cipher? _skip32;

    private readonly int _socketPort;
    private AuthLibProtocol? _authLibProtocol;

    private bool _disposed;

    private GameRpcService? _gameRpcService;

    private EntityModsList? _modList;

    public LauncherService(EntityLaunchGame entityLaunchGame)
    {
        Entity = entityLaunchGame;
        _skip32 = new Skip32Cipher("SaintSteve".ToCharArray().Select(c => (byte)c).ToArray());
        _socketPort = Tools.GetUnusedPort(9876);
    }

    public EntityLaunchGame Entity { get; }

    /// <summary>本次启动是否成功向游戏进程注入 Native 协议 Hook（Matrix 进程注入）。</summary>
    public bool MatrixInjected { get; set; }

    private Process? GameProcess { get; set; }

    /// <summary>本次启动的游戏工作目录（含 .minecraft）。供双保险②把机器码/序列号 JSON 写进客户端可读取的位置。</summary>
    public string GameWorkDirectory { get; private set; } = string.Empty;

    public void Dispose()
    {
        Dispose(true);
    }

    private Process? GetProcess()
    {
        return GameProcess;
    }

    public int GetPid()
    {
        var process = GetProcess();
        if (process == null) {
            return -1;
        }

        return process.Id;
    }

    public Task ShutdownAsync()
    {
        try {
            _gameRpcService?.CloseControlConnection();
            if (IsRunning()) {
                _authLibProtocol?.Dispose();
                _gameRpcService?.CloseControlConnection();
                GameProcess?.Kill();
            }
        } catch (Exception ex) {
            Log.Warning(ex, "Error occurred during shutdown");
        }

        return Task.CompletedTask;
    }

    /**
     * 是否运行中
     * @return 真:正在运行
     */
    public bool IsRunning()
    {
        return GameProcess is { HasExited: false };
    }

    public async Task<LauncherService> LaunchGameAsync()
    {
        try {
            await ExecuteLaunchStepsAsync();
        } catch (Exception ex) {
            Log.Error(ex, "Failed to launch game");
            throw;
        }

        return this;
    }

    private async Task ExecuteLaunchStepsAsync()
    {
        var enumVersion = GameVersionConverter.Convert(Entity.GameVersionId);

        // 预置白端（MASS 影子端）模式：游戏实例(.minecraft)已完整存在于 PrebuiltGameDir
        // （versions/libraries/assets/mods/natives 全齐，是从开发机 E:\MCLDownload\Game\.minecraft 搬来的 Forge 1.20.1 实例），
        // 跳过 CDN 下载/核心模组/不兼容大模组清理，直接用该目录按 MASS 真实命令拼 Forge 启动。
        // 默认目录跟随安装目录（.game_cache/ShadowWhite/.minecraft），仅在它不存在且开发机遗留 E:\托盒\shadow\.minecraft 存在时回退。
        if (Entity.UsePrebuiltGameDir) {
            var prebuilt = string.IsNullOrWhiteSpace(Entity.PrebuiltGameDir)
                ? NirvanaConfig.GetValue("matrix_shadow_gamedir", () => ResolveShadowGameDir())
                : Entity.PrebuiltGameDir;
            // 配置给出的预置目录不存在时，再尝试开发机遗留的 E:\托盒\shadow\.minecraft（平滑过渡），仍不存在才回退 CDN。
            if (!Directory.Exists(prebuilt) && Directory.Exists(@"E:\托盒\shadow\.minecraft")) {
                prebuilt = @"E:\托盒\shadow\.minecraft";
            }
            if (string.IsNullOrWhiteSpace(prebuilt) || !Directory.Exists(prebuilt)) {
                // 预置白端目录不存在（常见于部署到没有 E: 盘的机器，或未把实例拷入安装目录）：
                // 不再直接抛 DirectoryNotFoundException 崩白端，而是回退到 CDN 下载路径（PrepareGameRuntime
                // 会从网易官方客户端 Base 自动准备 Forge 1.20.1 实例并剔除 heypixel），保证任意机器都能起白端。
                Log.Warning("[影子端] 预置白端目录不存在：{0}，回退到 CDN 下载路径（自动准备实例）", prebuilt);
                Entity.UsePrebuiltGameDir = false;
                // 不 return，继续往下走 CDN 下载路径
            } else {
                GameWorkDirectory = prebuilt;

                // 仍允许把模组源目录增量覆盖进白端 mods（实例已自带 13 个 MASS 模组，此处可补充/覆盖最新版）
                if (Entity.CopyShadowMods) {
                    CopyShadowModsIntoWorkDir(GameWorkDirectory);
                }

                // 保留白端实例里的 heypixel 模组与 native/MaxHook.dll（用户硬性要求"模组不能删"）。
                // RemoveIncompatibleLargeMods 由 removeHeypixelProtocolMod 开关门控，默认 false（不剔除）；
                // 且 GarlicProxy 注入已默认关闭，MaxHook 反作弊钩子与启动器零冲突，无需清理。
                InstallerService.RemoveIncompatibleLargeMods(Entity.GameId, Path.Combine(GameWorkDirectory, "mods"));

                var commandService = InitializeLauncher(enumVersion, GameWorkDirectory);
                LaunchRpcService(enumVersion, commandService.RpcPort);
                StartAuthenticationService();
                await StartGameProcessAsync(commandService);
                return;
            }
        }

        _modList = await InstallGameModsAsync(enumVersion);
        await PrepareMinecraftClientAsync(enumVersion, Entity.GameId);
        var workingDirectory = SetupGameRuntime();
        ApplyCoreMods(workingDirectory);

        // GarlicProxy 模式：ApplyCoreMods 之后把 E:\托盒\mods 拷进白端 mods，确保 Forge 加载期即包含这些服务端 mod，
        // 且不会被下方「不兼容大模组」清理逻辑删掉（CopyShadowMods 由 LaunchMessage 在 GarlicProxy 模式下置 true）。
        if (Entity.CopyShadowMods) {
            CopyShadowModsIntoWorkDir(workingDirectory);
        }

        var commandService2 = InitializeLauncher(enumVersion, workingDirectory);
        LaunchRpcService(enumVersion, commandService2.RpcPort);
        StartAuthenticationService();
        await StartGameProcessAsync(commandService2);
    }

    private async Task<EntityModsList?> InstallGameModsAsync(EnumGameVersion enumVersion)
    {
        return await InstallerService.InstallGameMods(enumVersion, Entity.GameId, Entity.GameType == EnumGType.ServerGame);
    }

    private static async Task PrepareMinecraftClientAsync(EnumGameVersion enumVersion, string gameId)
    {
        await InstallerService.PrepareMinecraftClient(enumVersion, gameId);
    }

    private string SetupGameRuntime()
    {
        var path = InstallerService.PrepareGameRuntime(Entity.GameId, Entity.RoleName, Entity.GameType);
        GameWorkDirectory = Path.Combine(path, ".minecraft");
        return GameWorkDirectory;
    }

    private void ApplyCoreMods(string workingDirectory)
    {
        var text = Path.Combine(workingDirectory, "mods");
        if (Entity.LoadCoreMods)
            InstallerService.InstallCoreMods(Entity.GameId, text);
        else
            RemoveCoreModFiles(text);

        // InstallCoreMods 会把 PrepareGameRuntime 阶段已剔除的超大模组重新拷回来, 这里必须再过滤一次
        if (Entity.GameType == EnumGType.NetGame) {
            InstallerService.RemoveIncompatibleLargeMods(Entity.GameId, text);
        }
    }

    private static void RemoveCoreModFiles(string modsPath)
    {
        var array = FileUtil.EnumerateFiles(modsPath, "jar");
        foreach (var text in array) {
            if (text.Contains("@3")) {
                FileUtil.DeleteFileSafe(text);
            }
        }
    }

    /// <summary>
    /// GarlicProxy 模式：把源目录（默认 E:\托盒\mods，可由 matrix_shadow_mods_src 覆盖）里的模组文件
    /// 拷进白端 .minecraft/mods。在 ApplyCoreMods 之后调用，避免被「不兼容大模组」清理逻辑删掉。
    /// 仅拷贝普通文件（jar 等），不递归子目录；已存在则覆盖。失败仅告警，不阻断白端启动。
    ///
    /// ⚠️ 用户硬性要求"模组不能删"：白端必须保留 heypixel 等全部模组。
    /// 该模组内置的 MaxHook.dll 此前与本启动器注入的 GarlicProxy.dll 在登录期 netty 握手时钩子链冲突，
    /// 触发 0xc0000409 栈缓冲溢出把白端进程强杀；但 GarlicProxy 注入已默认关闭（matrix_garlic_proxy_enabled=false
    /// → 白端走自写 25565 代理、不注入任何 DLL），故 MaxHook 反作弊钩子与启动器零冲突，无需剔除。
    /// 仅当 removeHeypixelProtocolMod=true（显式开启）时才跳过 heypixel 反作弊模组与 >50MB 大模组。
    /// </summary>
    private void CopyShadowModsIntoWorkDir(string workingDirectory)
    {
        var src = string.IsNullOrWhiteSpace(Entity.MatrixShadowModsSrc)
            ? NirvanaConfig.GetValue("matrix_shadow_mods_src", () => ResolveShadowModsSrc())
            : Entity.MatrixShadowModsSrc;
        // 配置源目录不存在时，再尝试开发机遗留的 E:\托盒\mods（平滑过渡），仍不存在才跳过（模组由 CDN 提供）。
        if (!Directory.Exists(src) && Directory.Exists(@"E:\托盒\mods")) {
            src = @"E:\托盒\mods";
        }
        if (string.IsNullOrWhiteSpace(src) || !Directory.Exists(src)) {
            Log.Warning("[影子端mods] 源目录不存在或为空，跳过模组拷贝：{0}", src);
            return;
        }
        var dest = Path.Combine(workingDirectory, "mods");
        try {
            Directory.CreateDirectory(dest);
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(src)) {
                var name = Path.GetFileName(file);
                var size = new FileInfo(file).Length;
                // 默认不剔除 heypixel 等模组：用户硬性要求"模组不能删"，且 GarlicProxy 注入已默认关闭
                // （matrix_garlic_proxy_enabled=false → 白端走自写 25565 代理、不注入任何 DLL），白端与 heypixel 的
                // MaxHook.dll 反作弊钩子零冲突，无需剔除。仅当 removeHeypixelProtocolMod=true 时才跳过
                // heypixel 反作弊模组（约 78MB，jar id=4689645918625526379）与任何 >50MB 大模组，
                // 以兼容极少数仍强制开启注入的场景。
                if (InstallerService.ShouldRemoveHeypixelMod()
                    && (name.Contains("4689645918625526379") || size > 50_000_000)) {
                    Log.Warning("[影子端mods] 跳过不兼容大模组(防 heypixel/MaxHook 冲突)：{0} ({1}MB)", name, size / 1024 / 1024);
                    continue;
                }
                File.Copy(file, Path.Combine(dest, name), overwrite: true);
                copied++;
            }
            Log.Information("[影子端mods] 已将 {0} 个模组文件拷入白端 mods：{1}", copied, dest);
        } catch (Exception ex) {
            Log.Error("[影子端mods] 拷贝模组失败（已忽略）：{0}", ex.Message);
        }
        // 收口清理：仅当 removeHeypixelProtocolMod=true 时，RemoveIncompatibleLargeMods 才会删 heypixel jar 与
        // 残留 native/MaxHook*.dll（内部按 gameId=4661334467366178884 守卫，且受 ShouldRemoveHeypixelMod 开关门控）。
        // 默认开关为 false（保留模组），此处为空操作，不会动任何文件。
        try {
            InstallerService.RemoveIncompatibleLargeMods(Entity.GameId, dest);
        } catch (Exception ex) {
            Log.Warning(ex, "[影子端mods] 收口清理失败（可手动检查 mods 内 4689645918625526379*.jar 与 native/MaxHook*.dll）");
        }
    }

    /// <summary>
    /// 解析白端预置实例目录：优先可移植默认（安装目录 .game_cache/ShadowWhite/.minecraft），
    /// 仅当可移植目录不存在且开发机遗留的 E:\托盒\shadow\.minecraft 存在时回退到它（平滑过渡）。
    /// 两者都不存在则返回可移植默认，由调用方判断缺失→回退 CDN 下载路径。
    /// </summary>
    private static string ResolveShadowGameDir()
    {
        var portable = Path.Combine(PathUtil.CachePath, "ShadowWhite", ".minecraft");
        if (Directory.Exists(portable)) return portable;
        var legacy = @"E:\托盒\shadow\.minecraft";
        if (Directory.Exists(legacy)) return legacy;
        return portable;
    }

    /// <summary>
    /// 解析白端增量模组源目录：优先可移植默认（安装目录 resources/shadowmods），
    /// 仅当可移植目录不存在且开发机遗留的 E:\托盒\mods 存在时回退。两者都不存在则返回可移植默认
    /// （CopyShadowModsIntoWorkDir 会因目录不存在而跳过，模组改由 CDN 下载路径的 InstallCoreMods 提供）。
    /// </summary>
    private static string ResolveShadowModsSrc()
    {
        var portable = Path.Combine(PathUtil.ResourcePath, "shadowmods");
        if (Directory.Exists(portable)) return portable;
        var legacy = @"E:\托盒\mods";
        if (Directory.Exists(legacy)) return legacy;
        return portable;
    }

    private CommandService InitializeLauncher(EnumGameVersion enumVersion, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(_skip32);

        var commandService = new CommandService {
            GameVersion = enumVersion,
            LauncherGame = Entity,
            WorkPath = workingDirectory,
            Uuid = _skip32.GenerateRoleUuid(Entity.RoleName, Convert.ToUInt32(Entity.Account.GetUserId())),
            SocketPort = _socketPort,
            ProtocolVersion = X19.GameVersion,
            RpcPort = Tools.GetUnusedPort(11413)
        };

        return commandService.Init();
    }

    private void LaunchRpcService(EnumGameVersion gameVersion, int rpcPort)
    {
        var text = Path.Combine(PathUtil.CachePath, "Skins");
        Directory.CreateDirectory(text);
        _gameRpcService = new GameRpcService(rpcPort, Entity, gameVersion);
        _gameRpcService.Connect(text);
    }

    private void StartAuthenticationService()
    {
        _authLibProtocol = new AuthLibProtocol(_socketPort, JsonSerializer.Serialize(_modList), Entity.GameVersion, Entity.Account);
        _authLibProtocol.Start();
        Log.Information("[AuthSock] Control connection started on port {0}", _socketPort);
    }

    private async Task StartGameProcessAsync(CommandService commandService)
    {
        var process = commandService.StartGame();
        if (process != null) {
            await HandleSuccessfulLaunch(process);
        } else {
            HandleFailedLaunch();
        }
    }

    private Task HandleSuccessfulLaunch(Process process)
    {
        GameProcess = process;
        GameProcess.EnableRaisingEvents = true;
        SyncProgressBarUtil.ProgressBar.ClearCurrent();
        Log.Information("Game launched successfully. Game Version: {0}, Process ID: {1}, Role: {2}", Entity.GameVersion, process.Id, Entity.RoleName);
        return Task.CompletedTask;
    }

    private void HandleFailedLaunch()
    {
        SyncProgressBarUtil.ProgressBar.ClearCurrent();
        Log.Error("Game launch failed. Game Version: {0}, Role: {1}", Entity.GameVersion, Entity.RoleName);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) {
            return;
        }

        if (disposing) {
            try {
                _authLibProtocol?.Dispose();
                _gameRpcService?.CloseControlConnection();
                if (GameProcess is { HasExited: false }) {
                    GameProcess.Kill();
                    GameProcess.Dispose();
                }
            } catch (Exception ex) {
                Log.Warning(ex, "Error occurred during disposal");
            }
        }

        _disposed = true;
    }
}