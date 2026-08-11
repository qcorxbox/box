using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Nirvana.Common;
using Serilog;

namespace Nirvana.Game.Launcher.Services;

/// <summary>
/// 提交额度(页面文件)守卫：白端崩溃的真实成因不是物理内存不够，而是【系统提交额度/页面文件耗尽】
/// ——崩溃时 hs_err 的 Memory 块里 AvailPageFile 极小（实测 2M~36M），而物理空闲往往还有 1G+。
/// 常见元凶是 Realtek DTS 音频服务（DtsApo4Service 等）泄漏数个 GB 的提交额度，且它是系统服务，
/// 用户关应用关不掉。本类在起白端前检测提交额度，不足时自动尝试重启该泄漏服务赎回余量，
/// 免去每次手动跑 fix_commit.ps1。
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

    /// <summary>JVM 实际提交占用相对 -Xmx 的倍率（含堆外 metaspace/CodeCache/GL 驱动）。取 1.9 留余量。</summary>
    private const double JvmFootprintRatio = 1.9;

    /// <summary>系统 + 启动器 + 本地代理等固定提交基线(MB)，计入"开一个白端实例所需提交额度"。</summary>
    private const int CommitBaselineMb = 1024;

    /// <summary>
    /// 已知会泄漏提交额度的 Realtek DTS 系列音频服务名（用户机器实测元凶为 DtsApo4Service）。
    /// 仅在「提交额度不足」时才逐个尝试重启，且只重启真实存在的服务，避免误伤/无谓弹 UAC。
    /// </summary>
    private static readonly string[] LeakyAudioServices = {
        "DtsApo4Service", "DtsApo3Service", "DTSAPO4Service", "DtsAudioService", "RealtekAudioService"
    };

    /// <summary>
    /// 起白端前调用：检测系统提交额度是否够白端所需；不足则尝试自动重启泄漏的音频服务赎回余量。
    /// 本方法【不阻断】启动流程——无论修复是否成功，白端都会照常启动（修复失败仅打印明确告警）。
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

        // 开这一个白端实例预计要新增的提交额度（堆 × 占用比 + 系统基线）
        var neededCommitMb = (long)(configured * JvmFootprintRatio) + CommitBaselineMb;
        if (!TryReadCommit(out var availCommitMb, out var availPhysMb)) return;

        if (availCommitMb >= neededCommitMb) {
            Log.Debug("[MemoryGuard] 提交额度充足（剩余 {0}M ≥ 需 {1}M），无需干预", availCommitMb, neededCommitMb);
            return;
        }

        var topHog = GetTopCommitHog();
        Log.Warning("[MemoryGuard] 系统提交额度(页面文件)不足（剩余 {0}M，开白端约需 {1}M）。物理内存仍空闲 {2}M——并非物理不够，而是提交额度被吃光。当前最大占用：{3}。尝试自动停止并禁用泄漏的音频服务赎回余量…",
            availCommitMb, neededCommitMb, availPhysMb, topHog);

        var attempted = TryRestartLeakyAudioServices();

        // 等服务回收提交（直接停止/禁用的同步完成；runas 提权可能稍慢，给足时间）
        Thread.Sleep(attempted ? 6000 : 2000);

        if (TryReadCommit(out var afterCommitMb, out _)) {
            if (afterCommitMb >= neededCommitMb) {
                Log.Information("[MemoryGuard] 提交额度已自动赎回（剩余 {0}M ≥ 需 {1}M），白端可正常启动", afterCommitMb, neededCommitMb);
            } else if (attempted) {
                Log.Warning("[MemoryGuard] 已尝试停止并禁用音频服务，但提交额度仍不足（剩余 {0}M < 需 {1}M）。若白端仍崩溃，请以管理员运行 fix_commit.ps1，或右键 Q盒 以管理员身份运行，或调大 Windows 页面文件。",
                    afterCommitMb, neededCommitMb);
            } else {
                Log.Warning("[MemoryGuard] 自动停止并禁用音频服务失败（需管理员权限）。请以管理员运行 fix_commit.ps1 停止并禁用 DtsApo4Service，或右键 Q盒 以管理员身份运行后再启动；否则白端大概率仍会因 arena.cpp OOM 崩溃。",
                    afterCommitMb, neededCommitMb);
            }
        }
    }

    /// <summary>
    /// 逐个尝试停止并禁用已知泄漏的音频服务。仅对真实存在的服务发起操作/提权，避免无谓 UAC。
    /// 返回是否有任何一次操作被发起（不代表一定成功）。
    /// </summary>
    private static bool TryRestartLeakyAudioServices()
    {
        bool anyAttempt = false;
        foreach (var svcName in LeakyAudioServices) {
            if (RunSc($"query {svcName}")) {
                anyAttempt |= TryRestartService(svcName);
            }
        }
        return anyAttempt;
    }

    /// <summary>
    /// 尝试停止并禁用单个服务：优先用 sc.exe 直接停止+禁用（需管理员，普通运行会失败），
    /// 失败则尝试 runas 提权停止+禁用（弹 UAC，用户同意即生效）。
    /// 注意：用「禁用」而非「重启」——泄漏的 DTS 服务重启后会立即再次泄漏。
    /// </summary>
    private static bool TryRestartService(string svcName)
    {
        // 白端是占号客户端、不需要音频；泄漏的 DTS 服务「重启」后会立即再次泄漏，
        // 必须「停止 + 禁用」才能彻底赎回提交额度。基础 Windows 音频不受影响。
        // 1) 直接停止并禁用（需管理员，普通运行 sc 控制服务会返回拒绝访问）
        try {
            if (RunSc($"stop {svcName}")) {
                Thread.Sleep(2000);
                if (RunSc($"config {svcName} start= disabled")) {
                    Log.Information("[MemoryGuard] 已停止并禁用音频服务 {0}（杜绝提交额度泄漏）", svcName);
                    return true;
                }
            }
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 直接停止/禁用 {0} 失败（可能无管理员权限），尝试提权", svcName);
        }

        // 2) 提权(runas)停止并禁用：弹 UAC，用户同意则以管理员运行 sc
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
            Log.Information("[MemoryGuard] 已发起提权停止并禁用音频服务 {0}（请同意 UAC 弹窗）", svcName);
            return true;
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 提权停止/禁用 {0} 失败", svcName);
        }

        return false;
    }

    /// <summary>以 UseShellExecute=false 运行 sc.exe，返回是否成功（ExitCode==0）。</summary>
    private static bool RunSc(string args)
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
            if (p == null) return false;
            using (p) {
                p.WaitForExit(15000);
                return p.ExitCode == 0;
            }
        } catch (Exception ex) {
            Log.Debug(ex, "[MemoryGuard] 运行 sc.exe {0} 失败", args);
            return false;
        }
    }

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
    /// 用于告警里点名"该关谁/谁在吃额度"。探测失败返回"（无法枚举）"，不影响主流程。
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
