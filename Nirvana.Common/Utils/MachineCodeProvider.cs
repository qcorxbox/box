using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Nirvana.Common;

namespace Nirvana.Common.Utils;

/// <summary>
/// 机器码(设备指纹 / HWID)提供器。
/// 移植自 Mass.WinUI 的 Native 机器码采集机制：
///   - 卷序列号：kernel32!GetVolumeInformation（仿 Mass.Runtime 的 GetVolumeInformationA）
///   - 网卡 MAC：System.Net.NetworkInformation（仿 Mass.Common.GetMacAddress）
///   - MachineGuid：HKLM\SOFTWARE\Microsoft\Cryptography（仿 Mass 注册表读取）
/// 三者组合后做 SHA1 得到稳定的 Native 机器码。
///
/// 同时提供"机器码伪装"开关（仿 Mass 的 HwidSpoof / hwid-spoof）：
///   None   -> 保持原行为（每次随机 GUID，不绑定真实硬件）
///   Random -> 随机伪装（仿 Mass GenerateRandomDiskStoreInfo）
///   Custom -> 使用调用方指定的伪装机器码
/// </summary>
public enum MachineCodeSpoofMode {
    None = 0,
    Random = 1,
    Custom = 2
}

public static class MachineCodeProvider {
    // ---- Native：卷序列号（kernel32 GetVolumeInformation）----
    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        int nFileSystemNameSize);

    /// <summary>系统盘卷序列号（无符号 32 位）。采集失败返回 0。</summary>
    public static uint GetSystemDriveSerial() {
        var root = Path.GetPathRoot(Environment.SystemDirectory); // 例如 "C:\"
        if (string.IsNullOrEmpty(root)) {
            root = "C:\\";
        }

        if (GetVolumeInformation(root, null, 0, out uint serial, out _, out _, null, 0)) {
            return serial;
        }

        return 0;
    }

    /// <summary>首选物理网卡 MAC（去除连字符的十六进制）。无可用网卡返回空串。</summary>
    public static string GetMacAddress() {
        string? fallback = null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
            if (nic.OperationalStatus != OperationalStatus.Up) {
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) {
                continue;
            }

            var mac = nic.GetPhysicalAddress();
            if (mac == null || mac.GetAddressBytes().Length == 0) {
                continue;
            }

            var hex = string.Concat(mac.GetAddressBytes().Select(b => b.ToString("x2")));
            if (string.IsNullOrEmpty(hex)) {
                continue;
            }

            // 优先返回非虚拟网卡；虚拟网卡作为兜底
            if (nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)) {
                fallback ??= hex;
                continue;
            }

            return hex;
        }

        return fallback ?? string.Empty;
    }

    /// <summary>机器 GUID（注册表 HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid）。</summary>
    public static string GetMachineGuid() {
        try {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            var value = key?.GetValue("MachineGuid")?.ToString();
            return value ?? string.Empty;
        }
        catch {
            return string.Empty;
        }
    }

    /// <summary>机器码长度（十六进制字符数）：8 位大写 hex = 32 bit，例如 "CA336EB0"。</summary>
    public const int MachineCodeHexLength = 8;

    /// <summary>
    /// 计算真实 Native 机器码：<b>系统盘卷序列号的 8 位大写十六进制</b>，例如 "16C02A1B"。
    ///
    /// ⚠️ 格式铁律：网易 / 布吉岛的机器码是 <b>8 位大写 hex（32 bit）</b>，形如 "CA336EB0"，
    ///   本质就是 Windows 卷序列号（<c>GetVolumeInformation</c> 返回的 DWORD，即资源管理器 / dir 命令
    ///   显示的 "XXXX-XXXX" 去掉连字符）。历史实现曾错写成 SHA1(40 位) 和 MD5(32 位)，
    ///   长度都非法 —— device_code.json / SAuth(DeviceId/Udid/ClientLoginSn) 里字段长度对不上，
    ///   服务端会直接判为无效设备，占号会话与玩家端复用全部失效。
    ///
    /// 卷序列号采集失败（返回 0）时，退回到 MD5(MAC|MachineGuid) 取前 4 字节 -> 同样 8 位大写 hex，
    /// 保证既绑定真实硬件（稳定、跨次启动不变）又长度合法。
    /// </summary>
    public static string ComputeNativeMachineCode() {
        var serial = GetSystemDriveSerial();
        if (serial != 0) {
            return serial.ToString("X8"); // 8 位大写 hex，如 16C02A1B
        }

        // 兜底：卷序列号拿不到时，用其余硬件指纹派生一个稳定的 32 bit 值
        var raw = $"{GetMacAddress()}|{GetMachineGuid()}";
        if (string.IsNullOrEmpty(GetMacAddress()) && string.IsNullOrEmpty(GetMachineGuid())) {
            return string.Empty; // 完全采集不到，交由调用方走随机兜底
        }

        var hash = MD5.HashData(Encoding.UTF8.GetBytes(raw));
        var v = (uint)((hash[0] << 24) | (hash[1] << 16) | (hash[2] << 8) | hash[3]);
        return v.ToString("X8");
    }

    /// <summary>生成随机伪装机器码：4 字节 -> 8 位大写 hex（与真实卷序列号形态一致）。</summary>
    public static string GenerateRandomDiskStoreInfo() {
        var bytes = RandomNumberGenerator.GetBytes(4);
        var v = (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
        return v.ToString("X8");
    }

    /// <summary>
    /// 校验字符串是否是合法机器码（严格 8 位十六进制）。
    /// 用于识别并丢弃历史遗留的非法值（32 位 MD5 / 40 位 SHA1 / 32 位随机 GUID）。
    /// </summary>
    public static bool IsValidMachineCode(string? value) {
        if (string.IsNullOrEmpty(value) || value!.Length != MachineCodeHexLength) {
            return false;
        }

        foreach (var c in value) {
            var ok = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!ok) {
                return false;
            }
        }

        return true;
    }

    // ---- 全局开关：持久化到 NirvanaConfig ----
    private const string CfgMode = "bukkit_native_mc_spoof_mode";
    private const string CfgCustom = "bukkit_native_mc_spoof_value";

    /// <summary>当前生效的伪装模式（默认 None，即不改变原行为）。以字符串形式存于 NirvanaConfig。</summary>
    public static MachineCodeSpoofMode ActiveMode {
        get {
            var s = NirvanaConfig.GetValue(CfgMode, () => nameof(MachineCodeSpoofMode.None));
            return Enum.TryParse<MachineCodeSpoofMode>(s, true, out var m) ? m : MachineCodeSpoofMode.None;
        }
        set => NirvanaConfig.SetValue(CfgMode, value.ToString());
    }

    /// <summary>Custom 模式下的伪装机器码（可为空）。</summary>
    public static string CustomValue {
        get => NirvanaConfig.GetValue(CfgCustom, () => string.Empty);
        set => NirvanaConfig.SetValue(CfgCustom, value ?? string.Empty);
    }

    /// <summary>全局开关生效后的机器码：默认(None)返回随机 GUID，与原 GenerateSAuth 行为一致。</summary>
    public static string GetActiveMachineCode() {
        return Resolve(ActiveMode, CustomValue);
    }

    /// <summary>
    /// 按 Bukkit 启动项(实体)的开关解析机器码。
    /// 用于启动流程中持有 EntityLaunchGame 的位置：
    ///   MachineCodeProvider.GetMachineCode(entity.BukkitNativeMachineCodeSpoof, entity.BukkitMachineCodeSpoofValue)
    /// </summary>
    public static string GetMachineCode(bool spoof, string? customValue) {
        var mode = !spoof
            ? MachineCodeSpoofMode.None
            : string.IsNullOrEmpty(customValue) ? MachineCodeSpoofMode.Random : MachineCodeSpoofMode.Custom;
        return Resolve(mode, customValue);
    }

    private static string Resolve(MachineCodeSpoofMode mode, string? custom) {
        // ⚠️ 所有分支都必须返回 8 位大写 hex。历史实现的 None 分支返回 Guid("N")(32 位)，
        //    与网易机器码格式不符（服务端判为无效设备），已改为返回真实机器码（不伪装 = 用真机码）。
        //    Custom 值也必须校验格式，避免历史遗留的 32/40 位脏值被继续沿用。
        return mode switch {
            MachineCodeSpoofMode.Custom when IsValidMachineCode(custom) => custom!.ToUpperInvariant(),
            MachineCodeSpoofMode.Random => GenerateRandomDiskStoreInfo(),
            MachineCodeSpoofMode.Custom => GenerateRandomDiskStoreInfo(),
            _ => FallbackNative()
        };
    }

    /// <summary>真机码，采集不到时退随机（两者均为 8 位大写 hex）。</summary>
    private static string FallbackNative() {
        var native = ComputeNativeMachineCode();
        return IsValidMachineCode(native) ? native : GenerateRandomDiskStoreInfo();
    }

    // ---- 白端影子端 ↔ 自定义客户端 机器码共享 ----
    // 布吉岛单号限制下，白端以"影子端"形式只登录、不进服；真正进服的是自定义客户端，
    // 且需"完全复用白端机器码"。这里缓存白端影子端生成的固定机器码，供自定义客户端启动时读取复用。
    private static string? _shadowMachineCode;

    /// <summary>
    /// 白端影子端调用：生成并缓存本次会话使用的固定机器码值（"白端机器码"）。
    /// 若已配置 Custom 固定值（<see cref="CustomValue"/> 非空）则直接复用，否则生成随机固定值。
    /// 返回应作为"白端机器码"使用的字符串。
    /// </summary>
    /// <summary>上一次 <see cref="GenerateShadowMachineCode"/> 的取值来源，便于日志自证（custom / native / random）。</summary>
    public static string LastShadowSource { get; private set; } = "none";

    public static string GenerateShadowMachineCode() {
        // 白端机器码必须是白端(网易官方客户端)自己算出来的真实 HWID，不能随机臆造：
        // 否则 device_code.json / SAuth / session.cookie 中写的值与白端实际上报服务器的机器码对不上，
        // 占号会话、玩家端复用都会失效。网易机器码 = 系统盘卷序列号的 8 位大写 hex（如 CA336EB0）。
        //
        // ⚠️ 这里必须校验 CustomValue 的格式，不能无条件信任：
        //    LaunchMessage 启动影子端时会把本次机器码写回 CustomValue 做持久化（好让后续 SAuth 复用同一值），
        //    于是「第一次生成的值」会被永久固化到配置里。历史版本第一次写入的是 32 位随机 GUID
        //    （如 fcd381eff71c31cc6ce725331cf643fa），导致后来无论怎么修算法，这里都因 custom 非空而直接返回旧脏值，
        //    表现为「机器码永远是那串随机数」。加上 IsValidMachineCode 校验后，非法长度的历史值会被自动丢弃并用真机码覆盖。
        var custom = CustomValue;
        var native = ComputeNativeMachineCode();
        if (IsValidMachineCode(custom)) {
            _shadowMachineCode = custom.ToUpperInvariant();
            LastShadowSource = "custom(配置固定值)";
        } else if (IsValidMachineCode(native)) {
            if (!string.IsNullOrEmpty(custom)) {
                // 历史脏值（长度非法）——就地清除，避免下次又被读出来
                CustomValue = string.Empty;
            }

            _shadowMachineCode = native;
            LastShadowSource = "native(卷序列号真机码)";
        } else {
            _shadowMachineCode = GenerateRandomDiskStoreInfo();
            LastShadowSource = "random(硬件采集失败兜底)";
        }

        return _shadowMachineCode;
    }

    /// <summary>
    /// 读取白端影子端已生成的固定机器码；未生成则返回 null（调用方应回退到不使用伪装）。
    /// </summary>
    public static string? GetShadowMachineCode() => _shadowMachineCode;

    /// <summary>清除已缓存的白端机器码（如关闭影子端时）。</summary>
    public static void ClearShadowMachineCode() => _shadowMachineCode = null;

    /// <summary>
    /// 双保险交付②：把机器码/序列号写成 on-disk JSON，供布吉岛客户端读取。
    /// 路径/文件名经 NirvanaConfig 配置；默认落在游戏工作目录下的 device_code.json。
    /// 字段对齐 SAuth 的 deviceid/udid/machine_code；serial 取系统盘卷序列号（GetVolumeInformationA 同款值）。
    /// 返回写入完整路径；未启用/失败返回 null（调用方记日志，不抛异常）。
    ///
    /// ⚠️ 路径/字段名是「占位可配置」：MASS 原生运行时(DNGuard 加壳)静态分析拿不到它实际写入的位置，
    /// 因此这里只产出一份结构正确的 JSON，具体落盘路径需由调用方按布吉岛客户端真实读取位置配置
    /// （matrix_mc_json_dir / matrix_mc_json_filename）。机器码/序列号本身已正确计算。
    /// </summary>
    public static string? WriteShadowDeliveryJson(string? gameWorkDir = null)
    {
        try {
            var enabled = NirvanaConfig.GetValue("matrix_mc_json_enabled", () => true);
            if (!enabled) {
                return null;
            }

            var mc = GetShadowMachineCode() ?? GetActiveMachineCode();
            if (string.IsNullOrEmpty(mc)) {
                return null;
            }

            var dir = NirvanaConfig.GetValue("matrix_mc_json_dir", () => string.Empty);
            var fileName = NirvanaConfig.GetValue("matrix_mc_json_filename", () => "device_code.json");
            var includeSerial = NirvanaConfig.GetValue("matrix_mc_json_include_serial", () => true);
            var baseDir = string.IsNullOrEmpty(gameWorkDir) ? AppContext.BaseDirectory : gameWorkDir!;
            var targetDir = string.IsNullOrWhiteSpace(dir)
                ? baseDir
                : (Path.IsPathRooted(dir) ? dir : Path.Combine(baseDir, dir));
            Directory.CreateDirectory(targetDir);

            var obj = new Dictionary<string, string> {
                ["machine_code"] = mc,
                ["deviceid"] = mc,
                ["udid"] = mc
            };
            if (includeSerial) {
                obj["serial"] = GetSystemDriveSerial().ToString();
            }

            var json = JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
            var full = Path.Combine(targetDir, fileName);
            File.WriteAllText(full, json);
            return full;
        } catch {
            return null;
        }
    }
}
