using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Game.Launcher.Services;

/// <summary>
/// 提交额度(页面文件)守卫：白端崩溃/秒退(退出码 -1、无窗口)的真实成因不是物理内存不够，而是
/// 【系统提交额度(commit limit)耗尽】——崩溃时 hs_err 的 Memory 块里 AvailPageFile 极小（实测 2M~36M），
/// 而物理空闲往往还有 1G+。JVM 一开始分配堆就被 OS 拒绝，于是进程在窗口出现前就退出。
///
/// 历史元凶有两类，本类都覆盖：
///  ① Realtek DTS 音频服务（DtsApo4Service 等）泄漏数 GB 提交额度。它是系统服务，用户关应用关不掉，
///     且「重启」后会立即再次泄漏 → 必须「停止 + 禁用」。
///  ② 【2026-08-12 实测新元凶】页面文件所在盘被写满 → Windows 无法再扩大系统托管页面文件 →
///     提交上限被硬顶住。实测：C: 129GB 盘仅剩 388MB，pagefile.sys 卡在 6286MB 涨不上去，
///     提交上限 22365MB 被吃到只剩 499MB，而白端按 -Xmx3072 约需 5171MB → 必然秒退。
///     此时 ① 已无东西可赎回（DTS 早已停用），旧版守卫只会空转告警。
///     解法：在「剩余空间最大的其它固定磁盘」上追加一个页面文件，抬高提交上限（须重启生效）。
///
/// 本类【不阻断】启动流程：修复成功与否都会照常启动白端；本次启动的额度缺口由
/// CommandService.GetSafeMaxMemoryMb 自适应压低 -Xmx 兜底。
/// </summary>
public static class MemoryCommitGuard
{
    // 与 CommandService 同款 P/Invoke（复制一份，避免改动其 private 可见性产生连锁风险）
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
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
    /// JVM 实际提交占用相对 -Xmx 的倍率（含堆外 metaspace/CodeCache/GL 驱动）。
    /// 与 CommandService.JvmFootprintRatio 保持一致，取实测值 1.6（-Xmx1500M 实测提交约 2381M）。
    /// 不要再虚高到 1.9——那会把需求算多近 1GB，把"压低 -Xmx 就能起"的场景误判成"救不了"。
    /// </summary>
    private const double JvmFootprintRatio = 1.6;

    /// <summary>为启动器自身后续动作（注入、代理、7z 解包）预留的提交余量(MB)。</summary>
    private const int CommitSlackMb = 256;

    /// <summary>页面文件宿主盘可用空间低于此值(MB) ⇒ 认定 Windows 已无法再扩大该页面文件。</summary>
    private const long PagefileVolumeLowFreeMb = 2048;

    /// <summary>目标盘至少要有这么多可用空间(MB)，才允许在其上追加页面文件。</summary>
    private const long TargetVolumeMinFreeMb = 12L * 1024;

    /// <summary>在目标盘上给用户保留的空间(MB)：页面文件上限不会吃进这条线以内。</summary>
    private const long TargetVolumeReserveMb = 4L * 1024;

    private const string MemoryManagementKeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    private const string MemoryManagementKeyPs = @"HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

    /// <summary>
    /// 已知会泄漏提交额度的 Realtek DTS 系列音频服务名（用户机器实测元凶为 DtsApo4Service）。
    /// 仅在「提交额度不足」且服务确实处于 RUNNING 时才动它，避免对已停用的服务空转、无谓弹 UAC。
    /// </summary>
    private static readonly string[] LeakyAudioServices = {
        "DtsApo4Service", "DtsApo3Service", "DTSAPO4Service", "DtsAudioService", "RealtekAudioService"
    };

    /// <summary>
    /// 起白端前调用：检测系统提交额度是否够白端所需；不足则依次尝试
    /// ① 停止并禁用泄漏提交的音频服务；② 在有空间的磁盘上追加页面文件抬高提交上限。
    /// 本方法【不阻断】启动流程——无论修复是否成功，白端都会照常启动。
    /// </summary>
    public static void EnsureHeadroomBeforeLaunch()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

        int configured;
        try {
            configured = NirvanaConfig.GetValue<int>("gameMemory");
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 读取 gameMemory 失败，跳过提交额度检测");
            return;
        }

        // 开这一个白端实例预计要新增的提交额度（只算 JVM 新增提交 + 少量启动器余量，
        // 不重复计入"系统/启动器已占用"——那部分早已在 commit charge 里）
        var neededCommitMb = (long)(configured * JvmFootprintRatio) + CommitSlackMb;
        if (!TryReadCommit(out var availCommitMb, out var availPhysMb)) return;

        if (availCommitMb >= neededCommitMb) {
            Log.Debug("[MemoryGuard] 提交额度充足（剩余 {0}M ≥ 需 {1}M），无需干预", availCommitMb, neededCommitMb);
            return;
        }

        var pf = ReadPagefileState();
        Log.Warning("[MemoryGuard] 系统提交额度不足（剩余 {0}M，按 -Xmx{1}M 开白端约需 {2}M）。物理内存仍空闲 {3}M——真凶是提交上限触顶，不是物理不够。页面文件：{4}；提交大户：{5}。开始尝试自动修复…",
            availCommitMb, configured, neededCommitMb, availPhysMb, pf.Describe(), GetTopCommitHog());

        var acted = false;

        // 修复①：停止并禁用泄漏提交额度的音频服务（仅当确实在运行）
        acted |= TryStopLeakyAudioServices();

        // 修复②：页面文件宿主盘已满 ⇒ Windows 扩不动页面文件，这是提交上限抬不上去的根因。
        //         在剩余空间最大的其它固定磁盘上追加一个页面文件。
        if (pf.IsHostVolumeLowOnSpace(PagefileVolumeLowFreeMb)) {
            if (NirvanaConfig.GetValue("matrix_auto_fix_pagefile", () => true)) {
                Log.Warning("[MemoryGuard] 页面文件宿主盘 {0} 仅剩 {1}M ⇒ Windows 已无法再扩大页面文件，这就是提交上限触顶的根因。尝试在空闲磁盘上追加页面文件…",
                    pf.HostVolume, pf.HostVolumeFreeMb);
                acted |= TryAddPagefileOnSpaciousDrive(pf);
            } else {
                Log.Warning("[MemoryGuard] 页面文件宿主盘 {0} 仅剩 {1}M（Windows 扩不动页面文件），但 matrix_auto_fix_pagefile=false 已禁用自动修复。请手动清理该盘，或在空闲盘上添加页面文件。",
                    pf.HostVolume, pf.HostVolumeFreeMb);
            }
        }

        // 等服务/系统回收提交额度（停服务是同步的；提权操作可能稍慢，给足时间）
        Thread.Sleep(acted ? 5000 : 1500);

        if (!TryReadCommit(out var afterCommitMb, out _)) return;

        if (afterCommitMb >= neededCommitMb) {
            Log.Information("[MemoryGuard] 提交额度已赎回（剩余 {0}M ≥ 需 {1}M），白端可按满配 -Xmx{2}M 启动", afterCommitMb, neededCommitMb, configured);
        } else {
            Log.Warning("[MemoryGuard] 提交额度仍不足（剩余 {0}M < 需 {1}M）。本次启动将由 -Xmx 自适应压低兜底；若刚刚追加了页面文件，请【重启电脑】后即可恢复满配并彻底消除此故障。",
                afterCommitMb, neededCommitMb);
        }
    }

    // ───────────────────────── 页面文件状态 ─────────────────────────

    /// <summary>注册表 PagingFiles 解析结果 + 宿主盘可用空间。</summary>
    private sealed class PagefileState
    {
        /// <summary>PagingFiles 原始条目，如 "?:\pagefile.sys" 或 "C:\pagefile.sys 8192 16384"。</summary>
        public string[] Entries = Array.Empty<string>();

        /// <summary>承载页面文件的盘根目录集合，如 ["C:\"]。</summary>
        public List<string> HostRoots { get; } = new();

        /// <summary>可用空间最紧张的那个宿主盘（判定"扩不动"用它）。</summary>
        public string HostVolume = string.Empty;

        /// <summary>该宿主盘可用空间(MB)；-1 表示探测失败。</summary>
        public long HostVolumeFreeMb = -1;

        public bool IsHostVolumeLowOnSpace(long thresholdMb)
            => HostVolumeFreeMb >= 0 && HostVolumeFreeMb < thresholdMb;

        public string Describe()
        {
            var list = Entries.Length > 0 ? string.Join(" | ", Entries) : "（未配置）";
            var free = HostVolumeFreeMb >= 0 ? $"{HostVolumeFreeMb}M 可用" : "可用空间未知";
            return $"{list}；宿主盘 {HostVolume} {free}";
        }
    }

    private static PagefileState ReadPagefileState()
    {
        var st = new PagefileState();

        try {
            using var key = Registry.LocalMachine.OpenSubKey(MemoryManagementKeyPath);
            st.Entries = key?.GetValue("PagingFiles") switch {
                string[] arr => arr.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray(),
                string one when !string.IsNullOrWhiteSpace(one) => new[] { one },
                _ => Array.Empty<string>()
            };
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 读取注册表 PagingFiles 失败");
        }

        // "?:" 代表系统盘（系统托管页面文件的默认写法）
        var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System));
        if (string.IsNullOrEmpty(systemRoot)) systemRoot = "C:\\";

        foreach (var entry in st.Entries) {
            var filePath = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrEmpty(filePath)) continue;
            var root = filePath.StartsWith("?:", StringComparison.Ordinal)
                ? systemRoot
                : Path.GetPathRoot(filePath) ?? systemRoot;
            if (!st.HostRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) st.HostRoots.Add(root);
        }
        if (st.HostRoots.Count == 0) st.HostRoots.Add(systemRoot);

        // 取最紧张的宿主盘作为主判据（任一宿主盘满了，页面文件就扩不动）
        var tightest = long.MaxValue;
        foreach (var root in st.HostRoots) {
            var free = GetFreeMb(root);
            if (free < 0 || free >= tightest) continue;
            tightest = free;
            st.HostVolume = root;
        }
        if (tightest == long.MaxValue) {
            st.HostVolume = systemRoot;
            st.HostVolumeFreeMb = -1;
        } else {
            st.HostVolumeFreeMb = tightest;
        }
        return st;
    }

    private static long GetFreeMb(string root)
    {
        try {
            var di = new DriveInfo(root);
            return di.IsReady ? di.AvailableFreeSpace / 1024 / 1024 : -1;
        } catch (Exception) {
            return -1;
        }
    }

    /// <summary>
    /// 在「剩余空间最大、且尚未承载页面文件」的固定磁盘上追加一个页面文件，抬高系统提交上限。
    /// 需管理员权限（非管理员会弹一次 UAC）；【新增页面文件须重启电脑后生效】。
    /// </summary>
    private static bool TryAddPagefileOnSpaciousDrive(PagefileState pf)
    {
        string? target = null;
        long targetFreeMb = 0;
        try {
            foreach (var d in DriveInfo.GetDrives()) {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                if (pf.HostRoots.Contains(d.RootDirectory.FullName, StringComparer.OrdinalIgnoreCase)) continue;
                var freeMb = d.AvailableFreeSpace / 1024 / 1024;
                if (freeMb <= targetFreeMb) continue;
                targetFreeMb = freeMb;
                target = d.RootDirectory.FullName;
            }
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 枚举磁盘失败");
        }

        if (target == null || targetFreeMb < TargetVolumeMinFreeMb) {
            Log.Warning("[MemoryGuard] 找不到可追加页面文件的磁盘（需 ≥{0}M 可用；当前最佳候选 {1} 仅 {2}M）。请先清理磁盘空间——尤其是页面文件宿主盘 {3}。",
                TargetVolumeMinFreeMb, target ?? "（无）", targetFreeMb, pf.HostVolume);
            return false;
        }

        // 尺寸：初始 4G / 上限 ≤16G，且给目标盘留出 TargetVolumeReserveMb 不动
        var maxMb = Math.Min(16384L, Math.Max(2048L, targetFreeMb - TargetVolumeReserveMb));
        var initialMb = Math.Min(4096L, maxMb);
        var driveLetter = target.Substring(0, 2); // 形如 "D:"

        var entries = pf.Entries.ToList();
        if (entries.Any(e => e.StartsWith(driveLetter, StringComparison.OrdinalIgnoreCase))) {
            Log.Information("[MemoryGuard] {0} 上已配置页面文件，跳过追加", driveLetter);
            return false;
        }
        entries.Add($@"{driveLetter}\pagefile.sys {initialMb} {maxMb}");

        if (!TryApplyPagingFiles(entries)) {
            Log.Warning("[MemoryGuard] 追加页面文件失败（需管理员权限）。可右键以管理员身份运行 Q盒，或手动执行：系统属性 → 高级 → 性能设置 → 高级 → 虚拟内存，在 {0} 上添加 {1}M~{2}M 页面文件。",
                driveLetter, initialMb, maxMb);
            return false;
        }

        Log.Warning("[MemoryGuard] 已在 {0} 追加页面文件（{1}M~{2}M，该盘剩余 {3}M）。系统提交上限将提升约 {2}M，【需重启电脑生效】；重启后白端即可按满配启动，不再因提交额度触顶秒退。",
            driveLetter, initialMb, maxMb, targetFreeMb);
        return true;
    }

    /// <summary>
    /// 写入 PagingFiles。系统托管模式(AutomaticManagedPagefile=True)下 Windows 会忽略手工条目，
    /// 因此必须先关掉自动托管再写。两步合成一条 PowerShell 一次性提权执行（已是管理员则不弹 UAC）。
    /// </summary>
    private static bool TryApplyPagingFiles(List<string> entries)
    {
        var arrayLiteral = string.Join(",", entries.Select(e => "'" + e.Replace("'", "''") + "'"));
        var script =
            "$ErrorActionPreference='Stop'; try { " +
            "$cs = Get-CimInstance Win32_ComputerSystem; " +
            "if ($cs.AutomaticManagedPagefile) { $cs.AutomaticManagedPagefile = $false; Set-CimInstance -InputObject $cs }; " +
            $"Set-ItemProperty -Path '{MemoryManagementKeyPs}' -Name PagingFiles -Value @({arrayLiteral}); " +
            "exit 0 } catch { exit 1 }";

        try {
            var psi = new ProcessStartInfo {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                Verb = "runas", // 已是管理员则直接执行不弹窗；否则弹一次 UAC
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            if (!p.WaitForExit(60000)) {
                Log.Debug("[MemoryGuard] 写入 PagingFiles 超时未返回");
                return false;
            }
            if (p.ExitCode == 0) return true;
            Log.Debug("[MemoryGuard] 写入 PagingFiles 退出码 {0}（可能被拒绝 UAC）", p.ExitCode);
            return false;
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 提权写入 PagingFiles 失败（IsAdmin={0}）", IsAdministrator());
            return false;
        }
    }

    private static bool IsAdministrator()
    {
        try {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        } catch (Exception) {
            return false;
        }
    }

    // ───────────────────────── 泄漏提交的音频服务 ─────────────────────────

    /// <summary>
    /// 逐个尝试停止并禁用已知泄漏提交额度的音频服务。仅对【确实在运行】的服务发起操作，
    /// 避免对早已停用的服务空转、无谓弹 UAC。返回是否有任何一次操作被发起。
    /// </summary>
    private static bool TryStopLeakyAudioServices()
    {
        var anyAttempt = false;
        foreach (var svcName in LeakyAudioServices) {
            if (!IsServiceRunning(svcName)) continue;
            anyAttempt |= TryStopAndDisableService(svcName);
        }
        return anyAttempt;
    }

    /// <summary>服务是否存在且处于 RUNNING（用 sc query 输出判断，不依赖 ServiceController 权限）。</summary>
    private static bool IsServiceRunning(string svcName)
    {
        var (ok, stdout) = RunScCapture($"query {svcName}");
        return ok && stdout.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 停止并禁用单个服务：先直接 sc（已是管理员即可成功），失败再提权执行。
    /// 用「禁用」而非「重启」——泄漏的 DTS 服务重启后会立即再次泄漏。白端是占号客户端不需要音频，
    /// 禁用 DtsApo4Service 不影响 Windows 基础声音，仅少了 DTS 音效增强。
    /// 恢复方式：sc config DtsApo4Service start= demand
    /// </summary>
    private static bool TryStopAndDisableService(string svcName)
    {
        try {
            if (RunScCapture($"stop {svcName}").ok) {
                Thread.Sleep(2000);
                if (RunScCapture($"config {svcName} start= disabled").ok) {
                    Log.Information("[MemoryGuard] 已停止并禁用音频服务 {0}（杜绝提交额度泄漏）", svcName);
                    return true;
                }
            }
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 直接停止/禁用 {0} 失败（可能无管理员权限），尝试提权", svcName);
        }

        try {
            var psi = new ProcessStartInfo {
                FileName = "cmd.exe",
                Arguments = $"/c sc stop {svcName} && sc config {svcName} start= disabled",
                Verb = "runas",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            Log.Information("[MemoryGuard] 已发起提权停止并禁用音频服务 {0}（如弹 UAC 请同意）", svcName);
            return p != null;
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 提权停止/禁用 {0} 失败", svcName);
        }

        return false;
    }

    /// <summary>运行 sc.exe 并捕获输出，返回 (是否 ExitCode==0, 标准输出)。</summary>
    private static (bool ok, string stdout) RunScCapture(string args)
    {
        try {
            var psi = new ProcessStartInfo {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var p = Process.Start(psi);
            if (p == null) return (false, string.Empty);
            using (p) {
                var stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);
                return (p.ExitCode == 0, stdout);
            }
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 运行 sc.exe {0} 失败", args);
            return (false, string.Empty);
        }
    }

    // ───────────────────────── 提交额度探测 ─────────────────────────

    private static bool TryReadCommit(out long availCommitMb, out long availPhysMb)
    {
        availCommitMb = 0;
        availPhysMb = 0;
        try {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return false;
            availCommitMb = (long)(status.ullAvailPageFile / 1024 / 1024);
            availPhysMb = (long)(status.ullAvailPhys / 1024 / 1024);
            return true;
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 读取提交额度失败");
            return false;
        }
    }

    /// <summary>
    /// 枚举当前占用【私有提交(commit)】最多的进程，返回形如 "DtsApo4Service(2513MB)、QQ(1400MB)" 的字符串，
    /// 用于告警里点名"谁在吃额度"。探测失败返回"（无法枚举）"，不影响主流程。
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
        } catch (Exception) {
            return "（无法枚举）";
        }
    }
}
