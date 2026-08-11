using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Nirvana.Common;
using Nirvana.Common.Utils;
using Nirvana.Game.Launcher.Entities;
using Nirvana.Game.Launcher.Matrix;
using Nirvana.Game.Launcher.Utils;
using Nirvana.WPFLauncher.Entities.WPFLauncher.Launch;
using Nirvana.WPFLauncher.Entities.WPFLauncher.NetGame.GameLaunch.Texture;
using Nirvana.WPFLauncher.Http;
using Nirvana.WPFLauncher.Utils;
using Nirvana.WPFLauncher.Utils.Cipher;
using Serilog;
using TokenUtil = Nirvana.WPFLauncher.Utils.Cipher.TokenUtil;

namespace Nirvana.Game.Launcher.Services.Java;

public class CommandService {
    private static readonly JsonSerializerOptions Options = new() {
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions Options1 = new() {
        // 关键设置：使用不转义的编码器
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private List<EntityJavaFile> _minecraft = []; // path, url
    private string _version = string.Empty;
    private string _versionPath = string.Empty;

    private string _cmd = string.Empty;
    private string _nativesPath = string.Empty;
    public required EnumGameVersion GameVersion;
    public required EntityLaunchGame LauncherGame;
    public required string ProtocolVersion;
    public required int RpcPort = 11413;
    public required int SocketPort;
    public required string Uuid;
    public required string WorkPath;

    // 当前游戏使用的客户端基础目录：默认共享 Base，布吉岛影子端命中网易官方客户端时切换为 BaseNetease。
    private string _mcBasePath = PathUtil.GameBaseMcPath;

    public CommandService Init()
    {
        // 预置白端（MASS 影子端）模式：直接用搬进来的完整 Forge 1.20.1 实例，照 MASS 真实启动命令拼启动参数。
        // 该实例的 versions/1.20/1.20.json 是「原版」JSON（无 minecraftArguments/arguments.Forge 变换），
        // 标准 BuildCommand 会取空 mainClass/无启动参数而抛异常；真正的 Forge 启动变换（module-path + BootstrapLauncher
        // + --launchTarget forgeclient）由 MASS 启动器运行时套上去，已完整记录在崩溃日志并可复现。这里直接复用那串
        // 已验证可用的命令结构（仅替换工作目录/账号令牌/控制端口），绕开老式 BuildCommand。
        if (LauncherGame.UsePrebuiltGameDir) {
            _mcBasePath = WorkPath;                 // 一切资源都在预置目录内
            _version = "1.20";
            _versionPath = Path.Combine(_mcBasePath, "versions", _version);
            BuildCommandForPrebuiltForge();
            InstallNativeDll();
            var prebuiltScriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "command" + PathUtil.ScriptSuffix);
            Tools.SaveShellScript(prebuiltScriptPath, GetJavaCommand()).GetAwaiter().GetResult();
            var prebuiltOptionsPath = Path.Combine(WorkPath, "options.txt");
            if (!File.Exists(prebuiltOptionsPath)) {
                File.WriteAllText(prebuiltOptionsPath, "guiScale:2\nlang:zh_cn\nmaxFps:120\n");
            }
            return this;
        }

        _version = GameVersionUtil.GetGameVersionFromEnum(GameVersion);
        // 布吉岛影子端命中网易官方客户端时，客户端路径切到独立的 BaseNetease，否则用共享 Base。
        _mcBasePath = InstallerService.UseNeteaseOfficialClient(LauncherGame.GameId)
            ? PathUtil.GameBaseNeteaseMcPath
            : PathUtil.GameBaseMcPath;
        // 网易官方客户端版本包内部以 "1.20" 命名版本目录/JSON（非 "1.20.6"），
        // 且其 classpath 硬编码 versions\1.20\1.20.jar，不能改名；故回退到 "1.20"。
        if (InstallerService.UseNeteaseOfficialClient(LauncherGame.GameId)
            && Directory.Exists(Path.Combine(_mcBasePath, "versions", "1.20"))) {
            _version = "1.20";
        }
        _versionPath = Path.Combine(_mcBasePath, "versions", _version);

        // windows 不需要修复 lwjgl
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            // 获取原版信息
            var minecraft = X19Extensions.Bmcl.Api<Dictionary<string, JsonElement>>($"/version/{_version}/json");
            if (minecraft != null) {
                _minecraft = BuildJarListBase(minecraft);
            } else {
                Log.Error("BmclApi returned null, version: {0}", _version);
            }
        }
        
        var versionJson = Path.Combine(_versionPath, _version + ".json");
        if (!File.Exists(versionJson)) {
            throw new Exception("Game version JSON not found, please go to Setting to fix the game file and try again.");
        }

        var cfg = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(options: Options, json: File.ReadAllText(versionJson));

        if (cfg == null) {
            throw new Exception("Game version JSON deserialize failed.");
        }

        BuildCommand(cfg, _version, SocketPort);
        // 修复 natives
        InstallNatives().GetAwaiter().GetResult();
        // 安装 验证库
        InstallNativeDll();

        // 保存到文件，方便调试
        var scriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "command" + PathUtil.ScriptSuffix);
        Tools.SaveShellScript(scriptPath, GetJavaCommand()).GetAwaiter().GetResult();

        var optionsPath = Path.Combine(WorkPath, "options.txt");
        if (!File.Exists(optionsPath)) {
            File.WriteAllText(optionsPath, "guiScale:2\nlang:zh_cn\nmaxFps:120\n");
        }

        return this;
    }

    private async Task InstallNatives()
    {
        if (_minecraft.Count == 0) {
            return;
        }

        // 删除 linux/mac 下的 natives[win库]
        if (Directory.Exists(_nativesPath)) {
            Directory.Delete(_nativesPath, true);
        }

        // 解压 natives 库
        foreach (var item in _minecraft.Where(item => item.IsNative())) {
            Log.Warning("Fix Native Extract {0}", item.GetPath1());
            if (item.DownloadAuto()) {
                await CompressionUtil.ExtractAsync(item.GetPath(), _nativesPath);
            }
        }
    }

    private void InstallNativeDll()
    {
        try {
            var path = Path.Combine(PathUtil.ResourcePath, "api-ms-win-crt-utility-l1-1-1.dll");
            var runtimePath = Path.Combine(_nativesPath, "runtime");
            FileUtil.CopyFileSafe(path, Path.Combine(runtimePath, "api-ms-win-crt-utility-l1-1-1.dll"));
        } catch (Exception ex) {
            Log.Error("Failed to install native dll: {0}", ex);
        }
    }

    // 生成启动参数 【独立运行】
    private string GetJavaCommand()
    {
        return "cd \"" + WorkPath + "\"" + "\n" + GetJavaPath(GameVersion) + _cmd;
    }

    public Process? StartGame()
    {
        var javaPath = GetJavaPath(GameVersion);
        FileUtil.SetUnixFilePermissions(javaPath); // 添加 Java 权限
        var psi = new ProcessStartInfo(javaPath, _cmd) {
            UseShellExecute = false,
            WorkingDirectory = WorkPath,
            // 白端 JVM 极早期 fatal（OOM/地址空间不足/参数错误）只写 stderr，
            // 而 Q盒 是 GUI 进程无控制台，不重定向就会丢进黑洞 → 表现为「无日志、无 hs_err、退出码 -1」黑盒。
            // 这里把 stdout/stderr 落盘到 logs/whiteclient_jvm.log，便于定位 -1 真因。
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var proc = Process.Start(psi);
        if (proc != null) {
            CaptureJvmOutput(proc);
        }
        return proc;
    }

    /// <summary>
    /// 异步把白端 JVM 的 stdout/stderr 落盘（logs/whiteclient_jvm.log），避免极早期 fatal 被吞。
    /// Process 由调用方（LauncherService.GameProcess）长期持有，事件处理器与 StreamWriter 不会被 GC 回收。
    /// </summary>
    private void CaptureJvmOutput(Process proc)
    {
        try {
            var logDir = Path.Combine(WorkPath, "logs");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "whiteclient_jvm.log");
            var sw = new StreamWriter(logPath, append: true) { AutoFlush = true };
            sw.WriteLine($"===== JVM start {DateTime.Now:yyyy-MM-dd HH:mm:ss} (pid={proc.Id}) =====");
            sw.WriteLine($"[cmd] {GetJavaPath(GameVersion)} {_cmd}");
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) sw.WriteLine(e.Data); };
            proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) sw.WriteLine("[STDERR] " + e.Data); };
            proc.Exited += (_, _) => { try { sw.Flush(); sw.Dispose(); } catch { /* ignore */ } };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        } catch (Exception ex) {
            Log.Warning(ex, "[白端] 无法把 JVM 输出捕获到日志");
        }
    }

    private static string GetJavaPath(EnumGameVersion gameVersion)
    {
        var javaPath = gameVersion switch {
            >= EnumGameVersion.V_1_20_6 => PathUtil.Jre21Path,
            >= EnumGameVersion.V_1_16 => PathUtil.Jre17Path,
            _ => PathUtil.Jre8Path
        };
        return Path.Combine(javaPath, "bin", PathUtil.JavaExePath);
    }


    private static bool CheckRules(JsonElement item)
    {
        // rules
        if (item.TryGetProperty("rules", out var rulesElement)) {
            foreach (var ruleItem in rulesElement.EnumerateArray()) {
                if (!ruleItem.TryGetProperty("action", out var actionElement)) {
                    continue;
                }

                if (!ruleItem.TryGetProperty("os", out var osElement)) {
                    continue;
                }

                if (!osElement.TryGetProperty("name", out var nameElement)) {
                    continue;
                }

                var action = actionElement.GetString();
                var name = nameElement.GetString(); // 系统名称

                switch (action) {
                    case "allow":
                        return GetRunOs().Any(name1 => name1.Equals(name));
                    case "disallow":
                        return !GetRunOs().Any(name1 => name1.Equals(name));
                }
            }
        }

        return true;
    }

    private static List<EntityJavaFile> BuildJarListBase(Dictionary<string, JsonElement> cfg)
    {
        // path, url
        var jarList = new List<EntityJavaFile>();

        if (!cfg.TryGetValue("libraries", out var libElement)) {
            throw new Exception("libraries not found");
        }

        foreach (var item in libElement.EnumerateArray().Where(CheckRules)) {
            // downloads
            if (!item.TryGetProperty("downloads", out var downElement)) {
                continue;
            }

            var name = string.Empty;
            if (item.TryGetProperty("name", out var nameElement)) {
                name = nameElement.GetString();
            }

            // artifact
            if (downElement.TryGetProperty("artifact", out var artiElement)) {
                if (artiElement.TryGetProperty("path", out var pathElement)) {
                    var path = pathElement.GetString();
                    if (path != null) {
                        path = Path.Combine("libraries", path);
                        jarList = AddJarList(jarList, path, artiElement.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : string.Empty, name);
                    }
                }
            }

            // classifiers
            if (downElement.TryGetProperty("classifiers", out var classElement)) {
                if (item.TryGetProperty("natives", out var natives)) {
                    foreach (var osName1 in GetRunOs()) {
                        if (natives.TryGetProperty(osName1, out var nativeElement)) {
                            // "windows": "natives-windows"
                            var osName = nativeElement.GetString(); // natives-windows
                            if (string.IsNullOrEmpty(osName)) {
                                continue;
                            }

                            var runArch = GetRunArch();
                            foreach (var archName in runArch) {
                                var osNameArch = osName.Replace("${arch}", archName);
                                if (classElement.TryGetProperty(osNameArch, out var nativesElement)) {
                                    if (nativesElement.TryGetProperty("path", out var path1Element)) {
                                        var path = path1Element.GetString();
                                        if (path != null) {
                                            path = Path.Combine("libraries", path);
                                            jarList = AddJarList(jarList, path, nativesElement.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : string.Empty, name, true);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        return jarList;
    }

    private static string[] GetRunArch()
    {
        return RuntimeInformation.ProcessArchitecture switch {
            // Architecture.Arm64 => ["aarch_64"],
            // Architecture.Arm => ["aarch_64"],
            // Architecture.Armv6 => ["aarch_64"],
            Architecture.X86 => ["32"],
            Architecture.X64 => ["64"],
            _ => ["aarch_64"]
        };
    }

    private static List<EntityJavaFile> AddJarList(List<EntityJavaFile> jarList, string path, string? url, string? name, bool isNative = false)
    {
        // 优先采用已存在url的jar
        foreach (var jar in jarList.Where(jar => jar.Equals(path)).ToList()) {
            // 已存在的值为空，移除
            if (string.IsNullOrEmpty(jar.Url)) {
                jarList.Remove(jar);
            } else {
                // 已存在的值不为空，跳过
                return jarList;
            }
        }

        jarList.Add(new EntityJavaFile(path, url, name, isNative));
        return jarList;
    }

    private static List<string> BuildJarListsByName(Dictionary<string, JsonElement> cfg)
    {
        var jarList = new List<string>();
        if (cfg.TryGetValue("libraries", out var value)) {
            foreach (var item in value.EnumerateArray()) {
                // 获取名称
                if (!item.TryGetProperty("name", out var value2)) {
                    continue;
                }

                // 解析名称
                var name = value2.GetString();
                if (string.IsNullOrEmpty(name)) {
                    continue;
                }

                // org.lwjgl:lwjgl-openal:3.3.1 > org/lwjgl/lwjgl-openal/3.3.1/lwjgl-openal-3.3.1.jar
                // org.lwjgl:lwjgl-glfw:3.3.1:natives-windows-x86 > org/lwjgl/lwjgl-glfw/3.3.1/natives-windows-x86

                var parts = name.Split(':');
                if (parts.Length is < 3 or > 4) {
                    Log.Warning("Invalid name format: {0}", name);
                    continue;
                }

                var groupId = parts[0];
                var artifactId = parts[1];
                var version = parts[2];
                var classifier = parts.Length == 4 ? parts[3] : null;

                var groupPath = groupId.Replace('.', '/');

                // artifactId-version[-classifier].jar
                var fileName = classifier != null ? $"{artifactId}-{version}-{classifier}.jar" : $"{artifactId}-{version}.jar";

                jarList.Add(Path.Combine("libraries", groupPath, artifactId, version, fileName));
            }
        }

        return jarList;
    }

    private static List<EntityJavaFile> BuildJarLists(Dictionary<string, JsonElement> cfg, string version)
    {
        // path, url
        var jarList = BuildJarListBase(cfg);

        // 修复 1.8.9 奇葩 libraries
        foreach (var jar in BuildJarListsByName(cfg).Where(jar => jarList.All(item => !item.Equals(jar)))) {
            jarList.Add(new EntityJavaFile(jar));
        }

        // \versions\1.8.9\1.8.9.jar
        var verValue = Path.Combine("versions", version, version + ".jar");
        jarList.Add(new EntityJavaFile(verValue));

        // 自动处理所需库
        return jarList.Where(item => item.DownloadAuto()).ToList();
    }

    public static string[] GetRunOs()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            return ["windows"];
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
            return ["osx", "macos"];
        }

        return ["linux"];
    }

    private void BuildCommand(Dictionary<string, JsonElement> cfg, string version, int socketPort)
    {
        var jvmArguments = "";
        if (cfg.TryGetValue("jvm_arguments", out var jvmArguments1)) {
            jvmArguments = jvmArguments1.GetString();
        }

        var classPaths = BuildJarLists(cfg, _version);

        var nativesPath = Path.Combine("versions", _version, "natives");

        if (!string.IsNullOrEmpty(jvmArguments)) {
            // 修复 linux/mac 冲突
            nativesPath = GameArgumentsUtil.GetArguments("java.library.path", jvmArguments, false, CommandMode.Mode5, CommandMode.Mode6);
            jvmArguments = GameArgumentsUtil.DeleteArguments("java.library.path", jvmArguments, CommandMode.Mode5, CommandMode.Mode6);
            // 修复 模块路径 错误
            jvmArguments = ReplaceLib("p", jvmArguments);
            // // 修复 linux/mac 冲突
            // if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)){
            //     // 避免 linux 使用 win 库
            //     genClassPath = true;
            //     jvmArguments = DeleteArguments("cp", jvmArguments);
            // }
            jvmArguments = ReplaceLib("cp", jvmArguments);

            // 而外 lib 路径
            var classPath1 = GameArgumentsUtil.GetArguments("cp", jvmArguments, false, CommandMode.Mode12, CommandMode.Mode13);
            var classPathList = classPath1.Split(PathUtil.PathSeparator);

            // 过滤 重复路径
            foreach (var path in classPathList) {
                if (string.IsNullOrEmpty(path)) {
                    continue;
                }

                var isAdd = classPaths.All(classPath => !classPath.Contains(path));
                if (isAdd) {
                    classPaths.Add(new EntityJavaFile(path));
                }
            }

            classPaths = FilterFile(classPaths);
            jvmArguments = GameArgumentsUtil.UpdateArguments("cp", string.Join(PathUtil.PathSeparator, EntityJavaFile.ToList(classPaths)), jvmArguments, CommandMode.Mode12, CommandMode.Mode13);
        }

        if (string.IsNullOrEmpty(jvmArguments)) {
            jvmArguments ??= "";
            jvmArguments = GameArgumentsUtil.UpdateArguments("cp", string.Join(PathUtil.PathSeparator, EntityJavaFile.ToList(classPaths)), jvmArguments, CommandMode.Mode12, CommandMode.Mode13);
        }

        if (cfg.TryGetValue("mainClass", out var mainClassElement)) {
            var mainClass = mainClassElement.GetString();
            // mainClass 不是空的 | 参数没有包含 mainClass
            if (!string.IsNullOrEmpty(mainClass) && !jvmArguments.Contains(mainClass)) {
                jvmArguments = GameArgumentsUtil.AddArguments(jvmArguments, mainClass); // 添加 修复参数
            }
        }

        jvmArguments = jvmArguments.Replace("${library_directory}", Path.Combine(_mcBasePath, "libraries"));
        jvmArguments = GameArgumentsUtil.UpdateArguments("libraryDirectory", Path.Combine(_mcBasePath, "libraries"), jvmArguments, CommandMode.Mode5, CommandMode.Mode6);
        jvmArguments = GameArgumentsUtil.DeleteArguments("Xmx", jvmArguments, CommandMode.Mode14);

        // 添加 验证信息
        var stringBuilder = new StringBuilder().Append(" -Xmx").Append(GetSafeMaxMemoryMb()).Append("M ").Append(NirvanaConfig.GetValue<string>("jvmArgs")).Append(LaunchOptimizer.GetJvmArgs()).Append($" -DlauncherControlPort={socketPort}").Append($" -DlauncherGameId={LauncherGame.GameId}").Append($" -DuserId={LauncherGame.Account.GetUserId()}").Append($" -DToken={TokenUtil.GenerateEncryptToken(LauncherGame.Account.GetToken())}").Append(" -DServer=RELEASE").Append(AddNativePath(nativesPath));

        jvmArguments = GameArgumentsUtil.AddArguments(stringBuilder.ToString(), jvmArguments); // 添加 修复参数

        // 启动参数
        var minecraftArguments = "";
        if (cfg.TryGetValue("parameter_arguments", out var minecraftArguments1)) {
            minecraftArguments = minecraftArguments1.GetString();
        }

        if (string.IsNullOrEmpty(minecraftArguments)) {
            minecraftArguments = cfg.GetValueOrDefault("minecraftArguments").GetString();
        }

        // 没有启动参数
        ArgumentException.ThrowIfNullOrEmpty(minecraftArguments);

        jvmArguments = GameArgumentsUtil.AddArguments(jvmArguments, BuildCommandExFix()); // 添加 修复参数

        minecraftArguments = GameArgumentsUtil.UpdateArguments("gameDir", "${game_directory}", minecraftArguments, CommandMode.Mode2, CommandMode.Mode3); // 修复错误内置
        minecraftArguments = GameArgumentsUtil.UpdateArguments("assetsDir", "${assets_root}", minecraftArguments, CommandMode.Mode2, CommandMode.Mode3); // 修复错误内置

        minecraftArguments = minecraftArguments.Replace("${game_directory}", WorkPath);
        minecraftArguments = minecraftArguments.Replace("--userType ${user_type}", string.Empty);
        minecraftArguments = minecraftArguments.Replace("${version_name}", version);
        minecraftArguments = minecraftArguments.Replace("${auth_player_name}", LauncherGame.RoleName);
        minecraftArguments = minecraftArguments.Replace("${auth_uuid}", Uuid);
        minecraftArguments = minecraftArguments.Replace("--versionType ${version_type}", string.Empty);
        minecraftArguments = minecraftArguments.Replace("${assets_root}", Path.Combine(_mcBasePath, "assets"));
        minecraftArguments = minecraftArguments.Replace("${assets_index_name}", version);

        minecraftArguments = minecraftArguments.Replace("${auth_access_token}", GameVersion >= EnumGameVersion.V_1_18 ? "0" : RandomUtil.GetRandomString(32, "ABCDEF0123456789"));

        minecraftArguments = GameArgumentsUtil.UpdateArguments("server", LauncherGame.ServerIp, minecraftArguments, CommandMode.Mode3, CommandMode.Mode13);
        minecraftArguments = GameArgumentsUtil.UpdateArguments("port", LauncherGame.ServerPort.ToString(), minecraftArguments, CommandMode.Mode3, CommandMode.Mode13);

        minecraftArguments = GameArgumentsUtil.UpdateArguments("userProperties", GetUserProperties(version), minecraftArguments, CommandMode.Mode3, CommandMode.Mode13);
        minecraftArguments = GameArgumentsUtil.UpdateArguments("userPropertiesEx", GetUserPropertiesEx(), minecraftArguments, CommandMode.Mode3, CommandMode.Mode13);

        _cmd = GameArgumentsUtil.AddArguments(jvmArguments, minecraftArguments);
    }

    /// <summary>
    /// 预置白端（MASS 影子端）专用启动命令构造：照 MASS 真实运行过的 Forge 1.20.1 启动命令拼，
    /// 仅把工作目录/账号令牌/控制端口替换为当前运行值。白端直连 --server pc.bjdmc.net --port 25565，
    /// 由 GarlicProxy.dll（已注入白端 Java 进程）在进程内 hook netty 并起 127.0.0.1:25565 桥，
    /// 玩家端连此端口复用白端布吉岛会话。结构与 E:\托盒\_mass_whiteclient_cmd.txt 一致。
    /// </summary>
    private void BuildCommandForPrebuiltForge()
    {
        var work = WorkPath;                                  // 预置 .minecraft
        var libraries = Path.Combine(work, "libraries");
        // natives 在 bin 下那个 Forge 生成的哈希子目录；不存在则回退到 versions/1.20/natives
        var nativesBin = Path.Combine(work, "bin", "d4abd45eda44d8516fe1c7a0c4f47a1dd04ab0d1");
        if (!Directory.Exists(nativesBin)) {
            nativesBin = Path.Combine(work, "versions", "1.20", "natives");
        }
        _nativesPath = nativesBin;

        var xmx = GetSafeMaxMemoryMb();
        var userProps = GetUserProperties("1.20");
        var userPropsEx = GetUserPropertiesEx();
        var gameId = LauncherGame.GameId;
        var userId = LauncherGame.Account.GetUserId();
        var token = TokenUtil.GenerateEncryptToken(LauncherGame.Account.GetToken());
        var controlPort = SocketPort;
        var roleName = LauncherGame.RoleName;
        var uuid = Uuid;

        var jvm = new StringBuilder();
        jvm.Append($" -Djava.library.path=\"{Path.Combine(work, "versions", "1.20", "natives")}\"");
        jvm.Append($" -Druntime_path=\"{Path.Combine(work, "versions", "1.20", "natives", "runtime")}\"");
        jvm.Append($" -DlauncherControlPort={controlPort}");
        jvm.Append($" -DlauncherGameId={gameId}");
        jvm.Append($" -DuserId={userId}");
        jvm.Append($" -DToken={token}");
        jvm.Append(" -DServer=RELEASE");
        jvm.Append($" -Xmx{xmx}M");
        jvm.Append(" -Xmn128M");
        jvm.Append(" -XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump");
        jvm.Append(" -Xss1M");
        jvm.Append($" -Djava.library.path=\"{nativesBin}\"");
        jvm.Append($" -Djna.tmpdir=\"{nativesBin}\"");
        jvm.Append($" -Dorg.lwjgl.system.SharedLibraryExtractPath=\"{nativesBin}\"");
        jvm.Append($" -Dio.netty.native.workdir=\"{nativesBin}\"");
        jvm.Append(" -Dminecraft.launcher.brand=minecraft-launcher");
        jvm.Append(" -Dminecraft.launcher.version=2.25.4");
        // ★ 关键：类路径。BootstrapLauncher 会读 java.class.path 并对每个条目做
        //   fileName.substring(0, len-4) 解析；缺 -cp 时 java.class.path 默认是 "."（长度 1），
        //   直接抛 StringIndexOutOfBoundsException: begin 0, end -3, length 1 → 进程退出码 -1。
        //   （历史 bug：installer28~42 全部漏了这一段，白端一直起不来。）
        var prebuiltCp = BuildPrebuiltClassPath(work);
        jvm.Append($" -cp \"{prebuiltCp}\"");
        jvm.Append(" -Djava.net.preferIPv6Addresses=system");
        jvm.Append(" -DignoreList=bootstraplauncher,securejarhandler,asm-commons,asm-util,asm-analysis,asm-tree,asm,JarJarFileSystems,client-extra,fmlcore,javafmllanguage,lowcodelanguage,mclanguage,forge-,1.20.jar");
        jvm.Append(" -DmergeModules=jna-5.10.0.jar,jna-platform-5.10.0.jar");
        jvm.Append($" -DlibraryDirectory=\"{libraries}\"");
        // Forge 启动变换的 8 个 bootstrap jar（module-path），路径随工作目录走
        var moduleJars = new[] {
            "cpw/mods/bootstraplauncher/1.1.2/bootstraplauncher-1.1.2.jar",
            "cpw/mods/securejarhandler/2.1.10/securejarhandler-2.1.10.jar",
            "org/ow2/asm/asm-commons/9.7/asm-commons-9.7.jar",
            "org/ow2/asm/asm-util/9.7/asm-util-9.7.jar",
            "org/ow2/asm/asm-analysis/9.7/asm-analysis-9.7.jar",
            "org/ow2/asm/asm-tree/9.7/asm-tree-9.7.jar",
            "org/ow2/asm/asm/9.7/asm-9.7.jar",
            "net/minecraftforge/JarJarFileSystems/0.3.19/JarJarFileSystems-0.3.19.jar"
        };
        var modulePath = string.Join(";", moduleJars.Select(p => Path.Combine(libraries, p.Replace('/', Path.DirectorySeparatorChar))));
        jvm.Append($" --module-path=\"{modulePath}\"");
        jvm.Append(" --add-modules=ALL-MODULE-PATH");
        jvm.Append(" --add-opens=java.base/java.util.jar=cpw.mods.securejarhandler");
        jvm.Append(" --add-opens=java.base/java.lang.invoke=cpw.mods.securejarhandler");
        jvm.Append(" --add-exports=java.base/sun.security.util=cpw.mods.securejarhandler");
        jvm.Append(" --add-exports=jdk.naming.dns/com.sun.jndi.dns=java.naming");
        jvm.Append(" -XX:+UnlockExperimentalVMOptions");
        jvm.Append(" -XX:+UseG1GC");
        jvm.Append(" -XX:G1NewSizePercent=20");
        jvm.Append(" -XX:G1ReservePercent=20");
        jvm.Append(" -XX:MaxGCPauseMillis=50");
        jvm.Append(" -XX:G1HeapRegionSize=32M");
        jvm.Append(" cpw.mods.bootstraplauncher.BootstrapLauncher");

        var game = new StringBuilder();
        // 网易私有网络层导出（Forge 模块 → ALL-UNNAMED/heypixel），必须出现在 mainClass 之后（MASS 原样）
        game.Append(" --add-exports=cpw.mods.modlauncher/com.netease.mc.mod.network.socket=ALL-UNNAMED,heypixel");
        game.Append(" --add-exports=cpw.mods.modlauncher/com.netease.mc.mod.network.message.reply=ALL-UNNAMED,heypixel");
        // ★ 游戏参数一律双横线：Minecraft/FML 用 jopt-simple 解析，单横线会被当成
        //   短选项逐字符拆开（"-version" → -v -e -r ...），抛 OptionException 后进程直接退出。
        //   MASS 真实命令（_mass_whiteclient_cmd.txt）也全是双横线。
        game.Append($" --username {roleName}");
        game.Append(" --version 1.20");
        game.Append($" --gameDir \"{work}\"");
        game.Append($" --assetsDir \"{Path.Combine(work, "assets")}\"");
        game.Append(" --assetIndex 5");
        game.Append($" --uuid {uuid}");
        game.Append(" --accessToken 0");
        // 网易启动器身份参数（对齐实跑基准 _mass_whiteclient_cmd.txt）。
        // 缺失不影响 JVM 启动，但 NetEase 反作弊/身份层更稳。从账号 userId 稳定派生（非随机）。
        game.Append($" --clientId {DeriveClientId(userId)}");
        game.Append($" --xuid {DeriveXuid(userId)}");
        game.Append(" --userType msa");
        game.Append(" --versionType release");
        // quickPlay 可选：影子端通常无 quickPlay 文件，存在才带
        var quickPlay = FindQuickPlayPath(work);
        if (quickPlay != null) {
            game.Append($" --quickPlayPath \"{quickPlay}\"");
        }
        game.Append(" --launchTarget forgeclient");
        game.Append(" --fml.forgeVersion 47.3.0");
        game.Append(" --fml.mcVersion 1.20.1");
        game.Append(" --fml.forgeGroup net.minecraftforge");
        game.Append(" --fml.mcpVersion 20230612.114412");
        game.Append($" --userProperties {userProps}");
        game.Append($" --userPropertiesEx {userPropsEx}");
        game.Append($" --server {LauncherGame.ServerIp}");
        game.Append($" --port {LauncherGame.ServerPort}");

        _cmd = GameArgumentsUtil.AddArguments(jvm.ToString(), game.ToString());
        Log.Information("[预置白端] 已按 MASS Forge 1.20.1 命令构造启动参数（直连 {0}:{1}），长度 {2} 字符",
            LauncherGame.ServerIp, LauncherGame.ServerPort, _cmd.Length);
    }

    /// <summary>
    /// 预置白端（网易官方客户端）的类路径。
    /// 首选：网易 1.20.json 里 jvm_arguments 硬编码的 -cp（94 个条目，顺序有意义），
    ///       条目是相对 .minecraft 根的路径，这里逐个拼成绝对路径并校验存在。
    /// 回退：libraries 下全部 jar + versions/1.20/1.20.jar。
    /// </summary>
    private string BuildPrebuiltClassPath(string work)
    {
        var entries = new List<string>();
        var versionJson = Path.Combine(work, "versions", "1.20", "1.20.json");
        try {
            if (File.Exists(versionJson)) {
                using var doc = JsonDocument.Parse(File.ReadAllText(versionJson),
                    new JsonDocumentOptions { AllowTrailingCommas = true });
                if (doc.RootElement.TryGetProperty("jvm_arguments", out var jaEl) &&
                    jaEl.ValueKind == JsonValueKind.String) {
                    var toks = (jaEl.GetString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var idx = Array.IndexOf(toks, "-cp");
                    if (idx >= 0 && idx + 1 < toks.Length) {
                        var missing = 0;
                        foreach (var raw in toks[idx + 1].Split(';', StringSplitOptions.RemoveEmptyEntries)) {
                            var rel = raw.Trim().Trim('"');
                            if (rel.Length == 0) {
                                continue;
                            }

                            var abs = Path.IsPathRooted(rel)
                                ? rel
                                : Path.Combine(work, rel.Replace('/', Path.DirectorySeparatorChar));
                            if (File.Exists(abs)) {
                                entries.Add(abs);
                            } else {
                                missing++;
                                Log.Warning("[预置白端] classpath 条目缺失已跳过：{0}", rel);
                            }
                        }

                        if (missing > 0) {
                            Log.Warning("[预置白端] classpath 共缺失 {0} 个条目，可能影响启动", missing);
                        }
                    }
                }
            }
        } catch (Exception e) {
            Log.Warning(e, "[预置白端] 解析版本 JSON 的 jvm_arguments -cp 失败，改用回退扫描");
        }

        if (entries.Count == 0) {
            var libDir = Path.Combine(work, "libraries");
            if (Directory.Exists(libDir)) {
                entries.AddRange(Directory.GetFiles(libDir, "*.jar", SearchOption.AllDirectories)
                    .Where(p => p.IndexOf("-natives-", StringComparison.OrdinalIgnoreCase) < 0));
            }

            var clientJar = Path.Combine(work, "versions", "1.20", "1.20.jar");
            if (File.Exists(clientJar)) {
                entries.Add(clientJar);
            }

            Log.Warning("[预置白端] 未能从版本 JSON 取到 -cp，回退扫描得到 {0} 个条目", entries.Count);
        } else {
            Log.Information("[预置白端] classpath 取自版本 JSON，共 {0} 个条目", entries.Count);
        }

        return string.Join(";", entries);
    }

    private List<EntityJavaFile> FilterFile(List<EntityJavaFile> classPaths)
    {
        // 是 natives 文件，不用添加
        return _minecraft.Count <= 0 ? classPaths : classPaths.Where(classPath => !classPath.Contains("-natives-")).ToList();
    }

    // 修复 -cp 路径
    private string ReplaceLib(string name, string text)
    {
        var sourceText = GameArgumentsUtil.GetArguments1(name, text, CommandMode.Mode12, CommandMode.Mode13);
        if (string.IsNullOrEmpty(sourceText.Item1)) {
            return text;
        }

        var source = sourceText.Item2.Split(';');
        var combinedPaths = new StringBuilder();
        foreach (var pathSegment in source) {
            var fullPath = pathSegment.Replace(";", "");
            // fullPath = fullPath.Replace(":", "");
            fullPath = EntityJavaFile.FixPath(fullPath); // 有分割符

            var filePath = fullPath; // 不完整路径

            var fullPath1 = filePath; // 无分割符
            fullPath1 = Path.Combine(_mcBasePath, fullPath1);

            fullPath = fullPath1 + PathUtil.PathSeparator; // 修复 linux/mac 引用出错

            if (!File.Exists(fullPath1)) {
                Log.Error("File not found: {0}", fullPath1);
                continue;
            }

            // 是 native/lwjgl 文件，不用添加
            if (_minecraft.Count > 0) {
                if (EntityJavaFile.Contains("-natives", filePath)) {
                    Log.Warning("Fix Native Continue {0}", filePath);
                    continue;
                }

                if (EntityJavaFile.Contains("org/lwjgl/", filePath)) {
                    Log.Warning("Fix Lwjgl Continue {0}", filePath);
                    continue;
                }
            }

            combinedPaths.Append(fullPath);
        }

        if (_minecraft.Count == 0) {
            return text.Replace(sourceText.Item1, " -" + name + " \"" + combinedPaths + "\"");
        }

        // 修复 lwjgl
        foreach (var item in _minecraft.Where(item => item.StartsWith("org/lwjgl/"))) {
            Log.Warning("Fix Lwjgl Auto {0}", item.GetPath1());
            if (item.DownloadAuto()) {
                combinedPaths.Append(item.GetPathSeparator());
            }
        }

        return text.Replace(sourceText.Item1, " -" + name + " \"" + combinedPaths + "\"");
    }

    // 修复不同版本在不同系统出现问题
    private string BuildCommandExFix()
    {
        var stringBuilder = new StringBuilder();
        if (GameVersion > EnumGameVersion.V_1_12_2) {
            // Mac 高版本修复
            stringBuilder.Append("-XstartOnFirstThread ");
        }

        return stringBuilder.ToString();
    }

    /// <summary>
    /// 从账号 userId 稳定派生网易 --clientId（base64 GUID 形态，与实跑基准一致）。
    /// 仅用于白端身份上报，缺它不影响 JVM 启动。
    /// </summary>
    private static string DeriveClientId(string userId)
    {
        using var sha = System.Security.Cryptography.SHA1.Create();
        var h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("qbox-client:" + (userId ?? "")));
        return Convert.ToBase64String(h, 0, 16).TrimEnd('=');
    }

    /// <summary>
    /// 从账号 userId 稳定派生网易 --xuid（数字型）。格式对齐实跑基准，非随机。
    /// </summary>
    private static string DeriveXuid(string userId)
    {
        using var sha = System.Security.Cryptography.SHA1.Create();
        var h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("qbox-xuid:" + (userId ?? "")));
        ulong v = 0;
        for (var i = 0; i < 8; i++) {
            v = (v << 8) | h[i];
        }
        return v.ToString();
    }

    /// <summary>
    /// 查找 quickPlay/java 下的 json（若存在则返回相对 gameDir 的路径），否则返回 null。
    /// </summary>
    private static string? FindQuickPlayPath(string work)
    {
        try {
            var dir = Path.Combine(work, "quickPlay", "java");
            if (Directory.Exists(dir)) {
                var f = Directory.GetFiles(dir, "*.json").FirstOrDefault();
                if (f != null) {
                    return Path.Combine("quickPlay", "java", Path.GetFileName(f));
                }
            }
        } catch {
            // ignore
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    /// <summary>
    /// JVM 实际提交占用相对 -Xmx 的倍率。实测 1.20 官方端(Forge + 十余个模组 + LWJGL):
    /// -Xmx1500M 时进程提交约 2381M，即约 1.6 倍(metaspace/CodeCache/GC/DirectBuffer/GL 驱动均在堆外)。
    /// 取 1.9 留一点余量，用于预估"开一个实例要占多少提交额度"。
    /// </summary>
    private const double JvmFootprintRatio = 1.9;

    /// <summary>系统 + 启动器 + 本地代理等固定提交基线(MB)，计入"开一个实例所需提交额度"</summary>
    private const int CommitBaselineMb = 1024;

    /// <summary>
    /// 计算安全的最大堆内存(MB)。
    /// arena.cpp OOM（"Native memory allocation (malloc) failed"）的真正成因是
    /// 【系统提交额度/页面文件耗尽】，而非物理内存不够——崩溃时 hs_err 的 Memory 块里
    /// AvailPageFile 极小（如 36M），而物理空闲可能仍有 1G+。因此这里以 ullAvailPageFile
    /// （= 还能再提交的内存量 = 空闲物理 + 空闲页面文件）作为唯一硬指标，不再看空闲物理内存。
    /// 该实例预计新增提交 ≈ 堆 × 占用比(堆外 metaspace/CodeCache/GL驱动均在堆外) + 系统基线。
    /// 不足时只告警、不强行压低 -Xmx（installer33 已证：压到 1024M 会让 Forge 客户端初始化期 native OOM，更糟）。
    /// </summary>
    private static int GetSafeMaxMemoryMb()
    {
        var configured = NirvanaConfig.GetValue<int>("gameMemory");

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            return configured;
        }

        try {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) {
                return configured;
            }

            // 关键：用【提交额度余量】而非【空闲物理内存】。arena.cpp 的 malloc 失败 = 提交上限耗尽。
            var availPhysMb = (long)(status.ullAvailPhys / 1024 / 1024);
            var availCommitMb = (long)(status.ullAvailPageFile / 1024 / 1024);

            // 开这一个实例预计要新增的提交额度
            var neededCommitMb = (long)(configured * JvmFootprintRatio) + CommitBaselineMb;

            if (availCommitMb < neededCommitMb) {
                // 真凶是提交额度/页面文件，不是物理内存。强行压低 -Xmx 反而会让 JVM 初始化期 native OOM，
                // 故保留配置值并给出准确告警：请释放【提交额度】（关其他占提交的程序 / 调大页面文件）。
                // 额外点名当前占用提交最多的进程，让用户一眼知道该关谁（实测常见元凶是 DtsApo4Service 音频服务泄漏）。
                var topHog = GetTopCommitHog();
                Log.Warning("[Memory] 系统提交额度(页面文件)不足（剩余 {0}M，开此实例约需 {1}M）。这才是 arena.cpp OOM 的真凶——物理内存仍空闲 {2}M，并非物理不够。请关闭/重启占用提交最多的进程（当前最大占用：{3}），或调大 Windows 页面文件；否则本实例大概率仍会崩。",
                    availCommitMb, neededCommitMb, availPhysMb, topHog);
                return configured;
            }

            return configured;
        } catch (Exception ex) {
            Log.Warning(ex, "[Memory] 查询内存失败，回退到配置值 {0}M", configured);
            return configured;
        }
    }

    /// <summary>
    /// 枚举当前占用【私有提交(commit)】最多的进程，返回形如 "DtsApo4Service(2513MB)、QQ(1400MB)" 的字符串，
    /// 用于内存不足告警里点名"该关谁"。白端崩溃常因别的服务/程序把提交额度吃光（如 Realtek DTS 音频服务泄漏）。
    /// 该探测失败（权限/异常）时返回"（无法枚举）"，不影响主流程。
    /// </summary>
    private static string GetTopCommitHog()
    {
        try {
            var top = Process.GetProcesses()
                .Where(p => !string.IsNullOrEmpty(p.ProcessName)
                            && !p.ProcessName.Equals("Idle", StringComparison.OrdinalIgnoreCase)
                            && !p.ProcessName.Equals("System", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.PrivateMemorySize64)
                .Take(2)
                .Select(p => $"{p.ProcessName}({p.PrivateMemorySize64 / 1024 / 1024}MB)")
                .ToArray();
            return top.Length > 0 ? string.Join("、", top) : "（无）";
        } catch (Exception ex) {
            Log.Debug(ex, "[Memory] 枚举占用进程失败");
            return "（无法枚举）";
        }
    }

    private string AddNativePath(string nativesPath)
    {
        var natives = Path.Combine(_mcBasePath, nativesPath);
        _nativesPath = natives;

        // 避免 linux 出现权限问题
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            var linkPath = "/tmp/fantnel-natives-" + _version;
            // 创建 natives 目录符号链。
            Tools.CreateLinkDirectory(linkPath, natives);
            natives = linkPath;
        }

        var runtime = Path.Combine(natives, "runtime");
        return $" -Djava.library.path=\"{natives}\" -Druntime_path=\"{runtime}\" ";
    }

    private string GetUserPropertiesEx(EnumGType t = EnumGType.NetGame)
    {
        var jsonContent = JsonSerializer.Serialize(new EntityUserPropertiesEx {
            GameType = (int)t,
            Channel = "netease",
            TimeDelta = 0,
            IsFilter = true,
            LauncherVersion = ProtocolVersion
        });

        // 引号 转换成 \"
        return JsonSerializer.Serialize(jsonContent, Options1);
    }

    private string GetUserProperties(string version)
    {
        if (LauncherGame == null) {
            throw new Exception("No Launcher Game Found");
        }

        var format = version == "1.7.10" ? "\"uid\":[{0}],\"gameid\":[{1}],\"launcherport\":[{2}],\\\"filterkey\\\":[\\\"{3}\\\",\\\"0\\\"],\\\"filterpath\\\":[\\\"\\\",\\\"0\\\"],\\\"timedelta\\\":[0,0],\\\"launchversion\\\":[\\\"{3}\\\",\\\"0\\\"]" : "\\\"uid\\\":[{0},0],\\\"gameid\\\":[{1},0],\\\"launcherport\\\":[{2},0],\\\"filterkey\\\":[\\\"{3}\\\",\\\"0\\\"],\\\"filterpath\\\":[\\\"\\\",\\\"0\\\"],\\\"timedelta\\\":[0,0],\\\"launchversion\\\":[\\\"{4}\\\",\\\"0\\\"]";
        var args = new List<object> {
            LauncherGame.Account.GetUserId(), 0, RpcPort, RandomUtil.GetRandomString(32, "abcdefghijklmnopqrstuvwxyz"),
            ProtocolVersion
        };
        var text = string.Format(format, args.ToArray());
        return "\"{" + text + "}\"";
    }
}