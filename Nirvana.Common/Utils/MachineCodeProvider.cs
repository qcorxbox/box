using System;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>计算真实 Native 机器码（卷序列号 + MAC + MachineGuid -> SHA1 十六进制）。</summary>
    public static string ComputeNativeMachineCode() {
        var raw = $"{GetSystemDriveSerial()}|{GetMacAddress()}|{GetMachineGuid()}";
        using var sha1 = SHA1.Create();
        var hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(raw));
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }

    /// <summary>生成随机伪装机器码（仿 Mass GenerateRandomDiskStoreInfo：16 字节 -> 32 位 hex）。</summary>
    public static string GenerateRandomDiskStoreInfo() {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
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
        return mode switch {
            MachineCodeSpoofMode.Custom when !string.IsNullOrEmpty(custom) => custom!,
            MachineCodeSpoofMode.Random => GenerateRandomDiskStoreInfo(),
            MachineCodeSpoofMode.Custom => GenerateRandomDiskStoreInfo(),
            _ => Guid.NewGuid().ToString("N") // 与原 MgbSdk.GenerateSAuth 行为完全一致
        };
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
    public static string GenerateShadowMachineCode() {
        var custom = CustomValue;
        _shadowMachineCode = string.IsNullOrEmpty(custom) ? GenerateRandomDiskStoreInfo() : custom;
        return _shadowMachineCode;
    }

    /// <summary>
    /// 读取白端影子端已生成的固定机器码；未生成则返回 null（调用方应回退到不使用伪装）。
    /// </summary>
    public static string? GetShadowMachineCode() => _shadowMachineCode;

    /// <summary>清除已缓存的白端机器码（如关闭影子端时）。</summary>
    public static void ClearShadowMachineCode() => _shadowMachineCode = null;
}
