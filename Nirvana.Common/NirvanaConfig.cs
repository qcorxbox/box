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
        new ConfigValue<int>(4096) {
            Name = "gameMemory"
        }, // 游戏内存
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
        new ConfigValue<bool>(true) {
            Name = "matrix_inject_enabled"
        }, // Matrix：A 端启动后自动检测 JVM 并注入 Native/JVMTI 协议代理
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
        new ConfigValue<bool>(true) {
            Name = "matrix_jvm_bserver_enabled"
        }, // JVM BServer 模式：代理启动时为 JVM BServer 预留 25565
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
        new ConfigValue<string> {
            Name = "custom_client_path"
        }, // 自定义客户端 exe 完整路径（白端影子端 + 自定义客户端进服流程使用）
        new ConfigValue<string> {
            Name = "custom_client_args"
        } // 自定义客户端启动参数模板（占位符：{proxy_host}{proxy_port}{server_ip}{server_port}{token}{machinecode}{server_id}{role}）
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
            throw new KeyNotFoundException();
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
