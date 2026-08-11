using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nirvana.Common.Entities;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.CodeTools;
using Serilog;

namespace Nirvana.Common;

public class NirvanaConfig {
    private static readonly List<IConfigValue> ConfigValues = [
        new ConfigValue<bool>(true) {
            Name = "hideAccount"
        }, // 隐藏账号
        new ConfigValue<bool>(true) {
            Name = "chatEnable"
        }, // 聊天功能
        new ConfigValue<int>(3072) {
            Name = "gameMemory"
        }, // 游戏内存（3G）
        new ConfigValue<string>("-XX:+UseG1GC -XX:-UseAdaptiveSizePolicy -XX:-OmitStackTraceInFastThrow -Djdk.lang.Process.allowAmbiguousCommands=true -Dfml.ignoreInvalidMinecraftCertificates=True -Dfml.ignorePatchDiscrepancies=True -Dlog4j2.formatMsgNoLookups=true") {
            Name = "jvmArgs"
        }, // 虚拟机参数
        new ConfigValue<string>(string.Empty) {
            Name = "gameArgs"
        }, // 游戏参数
        new ConfigValue<bool>(true) {
            Name = "autoLoginGame"
        }, // 主动登录游戏
        new ConfigValue<bool>(false) {
            Name = "autoLoginGame163Email"
        }, // 主动登录 163Email
        new ConfigValue<bool>(true) {
            Name = "autoLoginGameCookie"
        }, // 主动登录 Cookie
        new ConfigValue<bool>(true) {
            Name = "useJavaW"
        }, // 使用 javaw.exe
        new ConfigValue<bool>(true) {
            Name = "autoUpdatePlugin"
        }, // 自动更新插件
        new ConfigValue<string> {
            Name = "account"
        }, // 涅槃账号
        new ConfigValue<string> {
            Name = "token"
        }, // 涅槃在线密钥
        new ConfigValue<JsonNode> {
            Name = "netease_device"
        }, // 163Email 设备 ID
        new ConfigValue<string> {
            Name = "netease_unique"
        }, // 163Email 唯一标识
        new ConfigValue<string> {
            Name = "bukkit_native_mc_spoof_mode"
        }, // 布吉岛(Bukkit) Native 机器码伪装模式：None / Random / Custom
        new ConfigValue<string> {
            Name = "bukkit_native_mc_spoof_value"
        }, // 布吉岛(Bukkit) Native 机器码伪装自定义值（Custom 模式生效）
        new ConfigValue<bool>(false) {
            Name = "matrix_inject_enabled"
        }, // Matrix：进程注入（自动检测我的世界盒子并注入 Native 协议 Hook）
        new ConfigValue<bool>(false) {
            Name = "matrix_inject_white_client"
        }, // Matrix：是否向白端进程注入 Hook。影子端模式下白端只是「认证工具人」，不需要注入；
           // 而布吉岛(Heypixel)反作弊会扫描游戏进程已加载模块，注入 QBoxHook.dll 会被判为外挂。
           // 因此默认关闭，只注入真正游玩的自定义客户端。
        new ConfigValue<string> {
            Name = "matrix_box_process_names"
        }, // 盒子进程名(逗号分隔)，默认见 ProcessInjector.BoxProcessNames
        new ConfigValue<string> {
            Name = "matrix_hook_dll_path"
        }, // Native 协议 Hook DLL 路径
        new ConfigValue<bool>(false) {
            Name = "matrix_skip_newbie_guide"
        }, // 启动优化：拦截新手引导
        new ConfigValue<bool>(false) {
            Name = "matrix_skip_news_popup"
        }, // 启动优化：拦截新闻弹窗
        new ConfigValue<bool>(false) {
            Name = "matrix_skip_opening_cg"
        }, // 启动优化：拦截开场 CG
        new ConfigValue<bool>(true) {
            Name = "matrix_inject_chat_enabled"
        }, // Matrix：注入成功后是否在游戏聊天栏提示（经命名管道通知 Hook DLL）
        new ConfigValue<string>("[Matrix] 注入成功") {
            Name = "matrix_inject_chat_text"
        }, // Matrix：注入成功后聊天栏提示文本（Hook DLL 负责写进 MC 聊天栏）
        new ConfigValue<string>(string.Empty) {
            Name = "matrix_custom_packet_whitelist"
        }, // 玩家端自定义包白名单（逗号分隔的 packet id，如 "130,131"）：网易自定义 clientbound 包(id>=128)
           // 玩家端 26.2+VFP 无法翻译会误解码崩溃，默认全部丢弃（房间为空但稳定）；把携带房间/玩家数据的少数 id 加入此处即可放行
        new ConfigValue<bool>(false) {
            Name = "matrix_custom_packet_forward_all"
        }, // 中继模式：玩家端若为网易原生客户端，可全量转发自定义包(id>=128)（匹配/房间/其他玩家数据可达）。
           // 设为 true 时忽略白名单、不再丢弃任何自定义包。仅当玩家端为原生 1.20.6 客户端时安全，VFP 玩家端会崩。
        new ConfigValue<string> {
            Name = "matrix_relay_dll_path"
        }, // 第三方「数据转接」中继 DLL 完整路径（如 MinecraftProxy.dll）。中继模式下注入白端，
           // 由它在 127.0.0.1:25565 开 B 侧中继，把白端会话共享给原生玩家端。须为 x64 原生 DLL。
        new ConfigValue<bool>(false) {
            Name = "matrix_inject_relay_into_white"
        }, // 是否把 matrix_relay_dll_path 指定的中继 DLL 注入白端进程（覆盖「不注入白端」默认禁令，已确认）。
           // 注入方式复用 ProcessInjector 的 LoadLibraryW 远线程注入。⚠ 白端注入会被布吉岛(Heypixel)反作弊检测，有封号风险。
        new ConfigValue<bool>(true) {
            Name = "matrix_relay_mode"
        }, // 中继模式总开关：开启后 Q盒 玩家端代理改绑 matrix_relay_proxy_port（默认 25566）以让出 25565，
           // 由注入白端的中继 DLL 在 25565 提供 B 侧中继；原生玩家端直连 127.0.0.1:25565 即可看到白端完整世界（含匹配）。
           // 2026-08-09 起默认开启：用户明确要求以第三方MinecraftProxy.dll中继作为默认通讯方式（替代Q盒自带录制回放）。
           // ⚠ 中继为「原始字节转发」，玩家端必须与白端同版本(1.20.6)，否则实体数据等包会因协议布局不同而崩溃；
           //    若玩家端为 26.2+VFP，须确认 VFP 能正确翻译，否则仍会崩在 set_entity_data。
        new ConfigValue<int>(25566) {
            Name = "matrix_relay_proxy_port"
        }, // 中继模式下 Q盒 玩家端代理绑定的本地端口（让出 25565 给中继 DLL）。默认 25566。
        new ConfigValue<int>(25567) {
            Name = "matrix_relay_bridge_port"
        }, // 中继模式「防崩桥」监听端口：玩家端请连此端口（而非 25565）。桥上游连 DLL 的 25565，
           // 在把 1.20.6 客户端包喂给 26.2 玩家端前，按 matrix_relay_drop_packets 丢弃会崩的包（如 set_entity_data）。DLL 仍在链路中。
        new ConfigValue<string>("89,129") {
            Name = "matrix_relay_drop_packets"
        }, // 中继桥对「上游→玩家」方向丢弃的 1.20.6 客户端包 id 列表（逗号分隔，十进制）。
           // 默认 89 = set_entity_data（1.20.6 客户端 id 0x59）：26.2 玩家端 SynchedEntityData 槽位不足会 IndexOutOfBounds 崩溃。
           // 默认 129 = transfer（1.20.6 客户端 PLAY id 0x81）：网易在 transfer 包追加 18 字节自定义字段，
           //   26.2 玩家端(VFP)按标准 1.20.6 长度解码时报 "found 18 bytes extra" 崩溃。
           // 若还崩在别的包，把对应 1.20.6 客户端 PLAY id 加进来即可（如新增逗号分隔项，重启 Q盒 生效）。
        new ConfigValue<bool>(true) {
            Name = "matrix_disable_replay_takeover"
        }, // 【直通模式】中继模式下禁用 Q盒 自带的「录制白端会话 → 玩家端接管回放」链路（默认开启）。
           // 原因：录制回放要把白端 Configuration+Play 初始帧全缓存下来再逐帧喂给玩家端，
           //   一旦白端中途回配置阶段/换代/触顶，缓存与真实状态错位就会崩玩家端（历史上崩过 transfer、
           //   set_entity_data、set_player_team 等多种包），且吃内存、时序脆弱。
           // 直通模式改由注入白端的 MinecraftProxy.dll 在 25565 直接把白端实时下行喂给玩家端，
           //   没有缓存、没有回放、没有时序拼接，稳定性显著更好。
           // 开启后：玩家端连 Q盒 代理端口(25566)不再触发接管，会被拒绝并提示改连中继桥/DLL 端口；
           //   同时白端下行不再进录制缓存（省内存）。要退回旧录制回放链路时把本项设为 false。
        new ConfigValue<bool>(true) {
            Name = "matrix_passthrough_require_injection"
        }, // 直通模式的安全阀（默认开启）：只有「白端已成功注入 MinecraftProxy.dll」时，
           //   matrix_disable_replay_takeover 才真正生效。
           // 没有这个阀门时，白端一旦没注入（用户没点弹窗、注入被杀软拦、权限不足…），
           //   玩家端会既拿不到 DLL 直供数据、也拿不到回放数据，进服后一片空白随即被踢回服务器列表。
           // 开启后未注入时自动回退到旧的录制回放链路（保证能玩），注入成功后自动切换到直通。
           // 若你确定要「无论如何都不录制」，把本项设为 false。
        new ConfigValue<bool>(false) {
            Name = "matrix_no_shadow"
        }, // 影子端「会话接管」链路总开关（MASS 逻辑核心）。
           // false=启用「录制白端会话 → 玩家端接管回放复用」链路：白端经 Q盒 本地代理占号登录，
           //   玩家端连同一端口即骑到白端已认证的上游会话上（无需二次登录、不占第二个号）——即 MASS 的「占号但玩家还能进」。
           // true=停用该链路：玩家端无法复用白端会话（直连模式需改由注入白端的中继 DLL 在 25565 直供，
           //   但白端注入已被禁用，故 true 下玩家端拿不到数据）。
           // 当前布吉岛影子端「按 MASS 逻辑自己写连接」依赖此链路，默认 false。
           // 要退回旧的「无影子端 + 即时注入白端」架构，把本项设为 true。
        new ConfigValue<bool>(true) {
            Name = "matrix_client_auto_inject"
        }, // 即时注入器总开关：后台扫描 MC 窗口，命中即刻注入 DLL（对齐 SakuraTools injector 的行为）。
        new ConfigValue<int>(200) {
            Name = "matrix_inject_scan_interval_ms"
        }, // 即时注入器扫描间隔（毫秒）。SakuraTools 用 50ms；默认 200ms 更省 CPU 且足够「瞬间」。
        new ConfigValue<string>("布吉岛,Bujidao,HeyPixel,Heypixel,Minecraft,我的世界") {
            Name = "matrix_inject_window_keywords"
        }, // 即时注入器：窗口标题命中其中任一关键字即注入（逗号分隔）。
           // 同时覆盖「布吉岛服务器」与「通用 MC 客户端」两类标题——旧实现死等"布吉岛"三个字，
           // 而网易端/第三方端标题未必带它，一等就是永远，表现为「注入了个寂寞」。
        new ConfigValue<bool>(true) {
            Name = "matrix_inject_require_keyword"
        }, // 即时注入器：是否必须命中标题关键字。设为 false = 任意 Java 进程一开窗就注入（激进模式）。
        new ConfigValue<string>("javaw,java") {
            Name = "matrix_inject_process_hints"
        }, // 即时注入器：候选进程名关键字（逗号分隔，去 .exe）。只有命中的进程才会被考虑注入。
        new ConfigValue<bool>(true) {
            Name = "matrix_inject_popup_on_success"
        }, // 即时注入器：注入完成后弹一次 Windows 原生提示框，告知成败与 25565 端口状态。
           // 关掉后注入全程静默（仅写日志）。
        new ConfigValue<string> {
            Name = "custom_client_path"
        }, // 自定义客户端 exe 完整路径（白端影子端 + 自定义客户端进服流程使用）
        new ConfigValue<string> {
            Name = "custom_client_args"
        }, // 自定义客户端启动参数模板（占位符：{proxy_host}{proxy_port}{server_ip}{server_port}{token}{machinecode}{server_id}{role}）
        new ConfigValue<bool>(true) {
            Name = "matrix_mc_json_enabled"
        }, // 双保险②：是否把机器码/序列号写成 on-disk JSON 供布吉岛客户端读取（路径/字段见下）。与 SAuth 令牌通道（①）互补。
        new ConfigValue<string>(string.Empty) {
            Name = "matrix_mc_json_dir"
        }, // on-disk JSON 目录：空=落在游戏工作目录；相对路径则相对游戏工作目录；绝对路径直接用。默认空。
        new ConfigValue<string>("device_code.json") {
            Name = "matrix_mc_json_filename"
        }, // on-disk JSON 文件名，默认 device_code.json。
        new ConfigValue<bool>(true) {
            Name = "matrix_mc_json_include_serial"
        }, // 是否在 JSON 里额外写入 serial（系统盘卷序列号，GetVolumeInformationA 同款值）。
        new ConfigValue<bool>(false) {
            Name = "matrix_shadow_direct"
        }, // 影子端直连模式：true=Q盒 用自己的布吉岛账号直连 pc.bjdmc.net:25565 拉起影子端（不 MASS、不桥接、不注入）；
            // false=沿用现有「启动用户自己的 net/rental 服」白端流程。目标服地址/GameId/版本见 matrix_shadow_* 配置。
        new ConfigValue<bool>(false) {
            Name = "matrix_use_netease_official_client"
        }, // 是否对命中 matrix_netease_official_gameids 的游戏（布吉岛影子端）改用网易官方客户端 build（与 MASS 同款：
           // 隐藏 Forge 加载动画、带网易 LOGO）；false（默认）= 用 Q盒 默认开放 Forge 客户端 + MASS 预置 1.20.1 实例
           // （即「之前叫你启动的白端」，带 Forge + heypixel 模组，不走网易官方 CDN）。
           // 注意：本开关只影响 CDN 回退路径的 build 选择；usePrebuiltGameDir（是否用预置实例）由 LaunchMessage 按
           // !matrix_use_netease_official_client 解耦决定，与 garlic 注入无关。预置实例模式下 CommandService 会直接把
           // _mcBasePath 覆写为预置目录并在 BuildCommandForPrebuiltForge 内拼 Forge 命令，不经过下方官方/开放分支。
        new ConfigValue<string>("4661334467366178884") {
            Name = "matrix_netease_official_gameids"
        }, // 逗号分隔：哪些 gameId 走网易官方客户端。默认布吉岛影子端。
        new ConfigValue<string>("https://x19.gdl.netease.com/mc_client/base-150832_1642684473.7z") {
            Name = "matrix_netease_base_url"
        }, // 网易官方客户端 base 包（.minecraft 基础结构/资源）。来源：MASS 下载日志实锤。
        new ConfigValue<string>("https://x19.gdl.netease.com/mc_client/1.20-227372_1720486851.7z") {
            Name = "matrix_netease_version_url"
        }, // 网易官方客户端 version 包（versions/1.20/1.20.jar + 1.20.json 官方版本清单）。
        new ConfigValue<string>("https://x19.gdl.netease.com/core_lib/CoreLibs_1020000__v2_1743489593.7z") {
            Name = "matrix_netease_corelib_url"
        }, // 网易官方客户端 libraries 包（Forge/native libs）。三个 URL 与 MASS 拉起布吉岛白端时完全一致。
        new ConfigValue<bool>(false) {
            Name = "use_mass_backend"
        }, // 是否按 MASS 逻辑驱动布吉岛影子端：true=由 MASS 子进程负责白端登录占号 + 本地代理 127.0.0.1:25565，
          // Q盒 仅检测经代理进服的玩家客户端并叠加自有功能（默认不注入玩家端以避网易反作弊封号）。
          // MASS 发行版需存在（优先 resources/mass，或配置 mass_install_path），缺失时本开关自动失效回退原生直连。
        new ConfigValue<bool>(true) {
            Name = "matrix_shadow_proxy_enabled"
        } // 布吉岛影子端「按 MASS 逻辑自己写连接」总开关（默认开）。
          // true=由 Q盒 自身协议级代理(Interceptor，经 ProxiesMessage.StartProxyAsyncTo(forceNoRelay:true)
          // 启动并监听 127.0.0.1:25565)承接白端占号登录 + 玩家端复用同一已认证会话（TryTakeOverWhiteSession），
          // 不依赖 MASS 子进程、不注入白端。与 use_mass_backend 互斥，两者都开时优先 use_mass_backend（MASS 子进程）。
          // 若 use_mass_backend 未启用、本开关开启，LaunchShadowClient 原生路径会先起 Q盒 自有 25565 代理，
          // 再拉起白端经 FindProxy 连上来占号；玩家端连同一端口即复用白端会话进服。
        ,
        new ConfigValue<bool>(true) {
            Name = "matrix_garlic_proxy_enabled"
        }, // GarlicProxy（SakuraTools）桥接模式总开关（默认开）——用户指定方案：白端由 GarlicProxy.dll 在其 Java 进程内
           // hook netty 并起 25565 BServer 当桥（拦截布吉岛协议），玩家连 127.0.0.1:25565 复用白端已认证会话，无需二次登录。
           // 此模式下 Q盒 不启动自有 25565 Interceptor（避免与 GarlicProxy 进程内 25565 桥抢端口），改由 LaunchShadowClient
           // 跳过自有代理 + 向白端注入 GarlicProxy.dll（TryInjectGarlicProxy）。
           // ⚠ 已知风险：heypixel 的反作弊钩子 MaxHook.dll 与 GarlicProxy.dll 在登录期 netty 握手时可能钩子链冲突
           //   （0xc0000409 栈缓冲溢出把白端进程强杀）。用户已知此风险并要求保留 heypixel 模组（模组不能删），
           //   同时要求启用本桥接方案；若实测仍崩，需从注入时机 / 钩子顺序侧解冲突，而非再关掉本开关退化成录制回放。
           // 关闭本项会退化：白端不注入、改走「自写 25565 Interceptor」(matrix_shadow_proxy_enabled)，或直接录制回放白端初始数据。
        new ConfigValue<string>(Path.Combine(PathUtil.CachePath, "ShadowWhite", ".minecraft")) {
            Name = "matrix_shadow_gamedir"
        }, // 预置白端（MASS 影子端）完整 .minecraft 实例路径（默认跟随安装目录下的 .game_cache/ShadowWhite/.minecraft）。
           // 仅当该目录不存在、且开发机遗留 E:\托盒\shadow\.minecraft 存在时回退；都不存在则 LauncherService 回退到 CDN 下载路径。
           // 如此部署到没有 E: 盘的机器也能自动下载准备实例，不再硬性要求 E: 盘。
        new ConfigValue<string>(Path.Combine(PathUtil.ResourcePath, "shadowmods")) {
            Name = "matrix_shadow_mods_src"
        } // GarlicProxy 模式下要拷入白端 mods 的源目录（默认跟随安装目录的 resources/shadowmods）。
          // 仅当该目录不存在、且开发机遗留 E:\托盒\mods 存在时回退；都不存在则跳过（模组由 CDN 下载路径的 InstallCoreMods 提供）。
    ];

    // 初始化
    public static void Initialization()
    {
        lock (PathUtil.ConfigPath) {
            var entity = Tools.GetValueOrDefault<JsonObject>("nirvanaAccount.json").Item1;
            if (entity == null) {
                return;
            }

            foreach (var configValue in entity) {
                try {
                    SetValue(configValue.Key, configValue.Value, false);
                } catch (KeyNotFoundException) {
                    AddFromJsonNode(configValue.Key, configValue.Value);
                } catch (Exception e) {
                    Log.Error("初始化配置 {0} 失败 : {1}", configValue.Key, e.Message);
                }
            }
        }
    }

    private static void AddFromJsonNode(string name, JsonNode? node)
    {
        if (node == null) {
            return;
        }

        if (node.GetValueKind() == JsonValueKind.String) {
            ConfigValues.Add(new ConfigValue<string> {
                Name = name,
                Value = node.ToString()
            });
        } else if (node.GetValueKind() == JsonValueKind.Number) {
            ConfigValues.Add(new ConfigValue<double> {
                Name = name,
                Value = node.GetValue<double>()
            });
        } else if (node.GetValueKind() == JsonValueKind.True) {
            ConfigValues.Add(new ConfigValue<bool> {
                Name = name,
                Value = true
            });
        } else if (node.GetValueKind() == JsonValueKind.False) {
            ConfigValues.Add(new ConfigValue<bool> {
                Name = name,
                Value = false
            });
        } else if (node.GetValueKind() == JsonValueKind.Object) {
            ConfigValues.Add(new ConfigValue<JsonNode> {
                Name = name,
                Value = node
            });
        }
    }

    private static IConfigValue? GetConfig(string name)
    {
        return ConfigValues.FirstOrDefault(obj => obj.EqualsName(name));
    }

    private static IConfigValue GetConfigTo(string name)
    {
        var configValue = GetConfig(name);
        return configValue ?? throw new KeyNotFoundException();
    }

    public static T GetValue<T>(string name, Func<T>? defaultValue = null)
    {
        var config = GetConfig(name);
        if (config == null) {
            // 键不存在：有默认值则直接注册默认值并返回，无默认值则记录错误并返回 default(T)，
            // 避免单个配置键缺失导致整个启动崩溃（原异常 "The given key was not present in the dictionary."）。
            // 注意：不能调用 SetValue，因为 SetValue 内部走 GetConfigTo 会因键仍不存在再次抛 KeyNotFoundException。
            if (defaultValue != null) {
                var defaultVal = defaultValue.Invoke();
                ConfigValues.Add(new ConfigValue<T>(defaultVal) { Name = name });
                return defaultVal;
            }
            Log.Error("配置键未注册且无默认值，已返回默认值（键名={0}）", name);
            return default(T);
        }

        var context = config.GetValueTo();
        if (context == null && defaultValue != null) {
            var defaultVal = defaultValue.Invoke();
            SetValue(name, defaultVal);
            return defaultVal;
        }

        ArgumentNullException.ThrowIfNull(context);

        if (context is JsonNode jsonObject) {
            return jsonObject.Deserialize<T>() ?? throw new InvalidOperationException();
        }

        return (T)Convert.ChangeType(context, typeof(T));
    }

    public static void SetValue(string name, object? value, bool save = true)
    {
        GetConfigTo(name).SetFrom(value);
        if (save) {
            SaveConfig();
        }
    }

    private static void AddOrUpdate<T>(string name, string? defaultValue, Func<string, T> parser)
    {
        var existing = GetConfig(name);
        if (existing != null) {
            if (defaultValue != null) {
                existing.SetDefaultFrom(parser(defaultValue));
            }
        } else {
            var configValue = new ConfigValue<T> {
                Name = name
            };
            if (defaultValue != null) {
                configValue.SetDefault(parser(defaultValue));
            }

            ConfigValues.Add(configValue);
        }
    }

    public static void AddByTypeName(string name, string? defaultValue, string? typeName)
    {
        switch (typeName?.ToLower()) {
            case "string":
                AddOrUpdate(name, defaultValue, s => s);
                break;
            case "bool":
                AddOrUpdate(name, defaultValue, bool.Parse);
                break;
            case "int":
                AddOrUpdate(name, defaultValue, int.Parse);
                break;
            case "float":
                AddOrUpdate(name, defaultValue, float.Parse);
                break;
            case "double":
                AddOrUpdate(name, defaultValue, double.Parse);
                break;
            case "json":
                AddOrUpdate(name, defaultValue, s => JsonNode.Parse(s));
                break;
        }
    }

    private static string ToString(bool showDefault = true)
    {
        return JsonSerializer.Serialize(GetJsonObject(showDefault));
    }

    public static JsonObject GetJsonObject(bool showDefault = true)
    {
        var jsonObj = new JsonObject();
        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var obj in ConfigValues) {
            if (showDefault || !obj.IsDefault()) {
                obj.ToAdd(jsonObj);
            }
        }

        return jsonObj;
    }

    // 保存账号
    private static void SaveConfig()
    {
        lock (PathUtil.ConfigPath) {
            File.WriteAllText(PathUtil.ConfigPath, ToString(false), Encoding.UTF8);
        }
    }

    // 退出登录
    public static void Logout()
    {
        SetValue("account", string.Empty);
        SetValue("token", string.Empty);
        SaveConfig();
    }

    // 登录检测
    public static void IsLogin()
    {
        var account = GetValue<string>("account");
        var token = GetValue<string>("token");
        if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(token)) {
            throw new ErrorCodeException(ErrorCode.LogInNot);
        }
    }

    public static void SetGameMemory(string? value)
    {
        if (string.IsNullOrEmpty(value)) {
            throw new ErrorCodeException(ErrorCode.MemoryError);
        }

        var gameMemory = int.Parse(value);
        if (gameMemory < 1024) {
            throw new ErrorCodeException(ErrorCode.MemoryError);
        }

        SetValue("gameMemory", gameMemory);
    }

    public static string GetLoginT()
    {
        var account = GetValue<string>("account");
        var token = GetValue<string>("token");
        return $"account={account}&online={token}";
    }
}