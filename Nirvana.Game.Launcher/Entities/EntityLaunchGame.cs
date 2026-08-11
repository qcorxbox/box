using System.Text.Json.Serialization;
using Nirvana.Common.Entities.Login;
using Nirvana.WPFLauncher.Entities.WPFLauncher.Minecraft;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.Texture;

namespace Nirvana.Game.Launcher.Entities;

public class EntityLaunchGame {
    [JsonPropertyName("game_name")]
    [JsonInclude]
    public string GameName { get; set; } = string.Empty;

    [JsonPropertyName("game_id")]
    [JsonInclude]
    public string GameId { get; init; } = string.Empty;

    [JsonPropertyName("role_name")]
    [JsonInclude]
    public string RoleName { get; init; } = string.Empty;

    [JsonPropertyName("client_type")]
    [JsonInclude]
    public EnumGameClientType ClientType { get; set; }

    [JsonPropertyName("game_type")]
    [JsonInclude]
    public EnumGType GameType { get; init; }

    [JsonPropertyName("game_version_id")]
    [JsonInclude]
    public int GameVersionId { get; init; }

    [JsonPropertyName("game_version")]
    [JsonInclude]
    public string GameVersion { get; init; } = string.Empty;

    [JsonPropertyName("account")]
    [JsonInclude]
    public required EntityUserInfo Account { get; init; }

    [JsonPropertyName("server_ip")]
    [JsonInclude]
    public string ServerIp { get; init; } = string.Empty;

    [JsonPropertyName("server_port")]
    [JsonInclude]
    public int ServerPort { get; init; }

    [JsonPropertyName("load_core_mods")]
    [JsonInclude]
    public bool LoadCoreMods { get; init; }

    [JsonPropertyName("id")]
    [JsonInclude]
    public required int Id { get; set; }

    /**
     * 清理 相同/过期 的代理
     * @param gameUser 游戏用户
     * @param serverId 服务器ID
     * @param nickname 昵称
     * @return 是否为同一个用户
     */
    public bool Equals(EntityAccount gameAccount, string serverId, string nickname)
    {
        if (gameAccount.UserId != null) {
            if (Equals(gameAccount.UserId, serverId, nickname)) {
                return true;
            }
        }

        return Equals(gameAccount);
    }

    /**
     * 判断是否为同一个用户, 服务器, 昵称
     * 主要是为了清理相同的代理，避免重复启动
     * @param userId 用户ID
     * @param serverId 服务器ID
     * @param nickname 昵称
     * @return 是否为同一个用户
     */
    private bool Equals(string userId, string serverId, string nickname)
    {
        return userId == Account.UserId && serverId == GameId && nickname == RoleName;
    }

    /**
     * 判断是否为同一个用户, 但是Token不同
     * 主要是为了清理过期的代理
     * @param userId 用户ID
     * @param userToken 用户Token
     * @return 是否为同一个用户
     */
    private bool Equals(EntityAccount? gameUser)
    {
        return gameUser?.UserId == Account.UserId && gameUser?.Token != Account.Token;
    }

    /// <summary>
    /// 布吉岛(Bukkit)启动是否启用 Native 机器码伪装。
    /// 开启后，登录/启动链路上报的机器码(DeviceId/Udid)将被替换，
    /// 具体值由 <see cref="BukkitMachineCodeSpoofValue"/> 决定（为空则随机生成）。
    /// 内部走 MachineCodeProvider（仿 Mass 的 HwidSpoof / hwid-spoof）。
    /// </summary>
    [JsonPropertyName("bukkit_native_mc_spoof")]
    public bool BukkitNativeMachineCodeSpoof { get; set; }

    /// <summary>
    /// 自定义伪装机器码。仅当 <see cref="BukkitNativeMachineCodeSpoof"/> 为 true 且本字段非空时生效；
    /// 为空则使用随机伪装（仿 Mass GenerateRandomDiskStoreInfo）。
    /// </summary>
    [JsonPropertyName("bukkit_native_mc_spoof_value")]
    public string BukkitMachineCodeSpoofValue { get; set; } = string.Empty;

    /// <summary>
    /// 启动类型：
    ///   Official -> 启动官方《我的世界》盒子白端（JVM 客户端，默认）；
    ///   Custom   -> 启动用户自定义客户端 exe（经 <see cref="LaunchPath"/> 指定的第三方/别的登录端，
    ///                配合布吉岛代理进服，并复用白端机器码）。
    /// </summary>
    public EnumLaunchType LaunchType { get; set; } = EnumLaunchType.Official;

    /// <summary>
    /// 自定义客户端 exe 完整路径（仅当 <see cref="LaunchType"/> 为 Custom 时生效）。
    /// 由 Q盒 设置中的 custom_client_path 注入。
    /// </summary>
    public string LaunchPath { get; set; } = string.Empty;

    /// <summary>
    /// GarlicProxy 模式：启动白端时把 <see cref="MatrixShadowModsSrc"/> 指定目录里的模组
    /// （默认 E:\托盒\mods）拷进本白端 .minecraft/mods。必须在 ApplyCoreMods 之后、JVM 启动之前执行，
    /// 否则会被「不兼容大模组」清理逻辑删掉。由 LaunchMessage 在 GarlicProxy 模式下置 true。
    /// </summary>
    public bool CopyShadowMods { get; set; }

    /// <summary>
    /// GarlicProxy 模式下要拷入白端 mods 的源目录（默认 E:\托盒\mods），可由 matrix_shadow_mods_src 覆盖。
    /// </summary>
    public string MatrixShadowModsSrc { get; set; } = string.Empty;

    /// <summary>
    /// 预置白端（MASS 影子端）模式：游戏实例(.minecraft)已完整存在于 <see cref="PrebuiltGameDir"/>，
    /// 由 Q盒 直接启动该目录、不再走 InstallerService 的 CDN 下载/拷贝流程（文件夹自包含
    /// versions/libraries/assets/mods/natives）。配合 matrix_garlic_proxy_enabled 实现
    /// "启动影子端按钮 → 拉起 MASS 影子端 → 注入 GarlicProxy.dll 桥接"。
    /// 仅对 布吉岛(net) 白端生效；目录路径可由 matrix_shadow_gamedir 覆盖。
    /// </summary>
    public bool UsePrebuiltGameDir { get; set; }

    /// <summary>
    /// 预置白端 .minecraft 目录的完整绝对路径（如 E:\托盒\shadow\.minecraft）。
    /// 为空时视为未配置预置目录。
    /// </summary>
    public string PrebuiltGameDir { get; set; } = string.Empty;
}