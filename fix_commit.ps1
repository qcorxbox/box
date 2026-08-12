#Requires -RunAsAdministrator
<#
  fix_commit.ps1 — 修复「白端因系统提交额度(页面文件)耗尽而崩溃」
  用法：资源管理器里右键本文件 → 以管理员身份运行 PowerShell
  作用：
    1) 重启泄漏提交额度的 Realtek DTS 音频服务（DtsApo4Service），立即赎回约 2.5GB 提交，无需重启
    2) 将页面文件(虚拟内存)调大，抬高系统提交上限（需重启电脑后生效，更持久）
#>

$ErrorActionPreference = "SilentlyContinue"

function Ensure-Admin {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Host "请求管理员权限..." -ForegroundColor Yellow
        Start-Process PowerShell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
        exit
    }
}

Ensure-Admin

function MB($bytes) { [math]::Round($bytes / 1MB) }

$os = Get-CimInstance Win32_OperatingSystem
$limitBefore = MB($os.TotalVirtualMemorySize * 1KB)
$commBefore  = MB((Get-Counter '\Memory\Committed Bytes').CounterSamples[0].CookedValue)

Write-Host ""
Write-Host "[修复前] 提交上限=$limitBefore MB  已提交=$commBefore MB  可用=$( $limitBefore - $commBefore ) MB" -ForegroundColor Cyan

# --- 1) 停止并禁用 DTS 音频服务（已知提交额度泄漏源）---
# ⚠️ 仅「重启」不够——DTS 重启后会立即再次泄漏约 2.5GB 提交额度，
#    所以必须「停止 + 禁用」，彻底杜绝泄漏。白端是占号客户端、不需要音频，
#    禁用 DtsApo4Service 不影响占号；你本机基础声音（Windows 音频）照常，
#    仅少了 DTS 环绕音效增强。日后若想恢复音效：sc config DtsApo4Service start= demand
Write-Host ""
Write-Host "[1/2] 停止并禁用 DTS 音频服务（DtsApo4Service）..." -ForegroundColor Yellow
$svc = Get-Service -Name "DtsApo4Service" -ErrorAction SilentlyContinue
if ($svc) {
    try {
        Stop-Service $svc -Force -ErrorAction Stop
        Start-Sleep -Seconds 2
        # 禁用，防止被其他进程拉起后再次泄漏
        Set-Service $svc -StartupType Disabled -ErrorAction Stop
        $p = Get-Process -Name "DtsApo4Service" -ErrorAction SilentlyContinue
        if ($p) {
            Write-Host ("  [WARN] 进程仍在（占用 " + (MB $p.PrivateMemorySize64) + " MB），请手动结束该进程或重启电脑") -ForegroundColor Yellow
        } else {
            Write-Host "  [OK] 已停止并禁用 DtsApo4Service，泄漏的提交额度已释放" -ForegroundColor Green
        }
    } catch {
        Write-Host "  [FAIL] 操作失败：$($_.Exception.Message)" -ForegroundColor Red
    }
} else {
    Write-Host "  - 未找到 DtsApo4Service（本机可能未装 Realtek DTS），跳过" -ForegroundColor Gray
}

# --- 2) 把页面文件放到「剩余空间最大的盘」，抬高系统提交上限 ---
# ⚠️ 旧版这里写死操作 C 盘、且 C 盘 <20GB 就整步跳过 —— 而真实故障恰恰是【C 盘被写满】：
#    C: 129GB 盘仅剩 388MB 时，系统托管的 pagefile.sys 卡在 6286MB 涨不上去，
#    提交上限被硬顶住 → 白端 JVM 一分堆就被 OS 拒绝 → 退出码 -1、无窗口。
#    旧逻辑在这种情况下直接跳过，等于对真凶完全无效。
#    现改为：自动挑「剩余空间最大、且当前未承载页面文件」的固定磁盘追加页面文件。
Write-Host ""
Write-Host "[2/2] 在剩余空间最大的磁盘上配置页面文件..." -ForegroundColor Yellow

$key = "HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management"
$cur = @((Get-ItemProperty $key).PagingFiles | Where-Object { $_ })
$sysRoot = ([System.IO.Path]::GetPathRoot($env:SystemRoot))

# 解析当前页面文件所在的盘（"?:" 表示系统盘）
$hostRoots = @()
foreach ($e in $cur) {
    $p = ($e -split '\s+')[0]
    $r = if ($p.StartsWith('?:')) { $sysRoot } else { [System.IO.Path]::GetPathRoot($p) }
    if ($r -and ($hostRoots -notcontains $r)) { $hostRoots += $r }
}
Write-Host ("  当前配置：" + (if ($cur.Count) { $cur -join ' | ' } else { '（未配置）' })) -ForegroundColor Gray
foreach ($r in $hostRoots) {
    $d = Get-PSDrive -Name $r.Substring(0,1) -ErrorAction SilentlyContinue
    if ($d) { Write-Host ("  宿主盘 $r 可用 " + [math]::Round($d.Free/1GB,1) + "GB") -ForegroundColor Gray }
}

# 挑「未承载页面文件、剩余空间最大」的固定磁盘
$cand = Get-CimInstance Win32_LogicalDisk -Filter "DriveType=3" | ForEach-Object {
    [pscustomobject]@{ Root = ($_.DeviceID + '\'); Letter = $_.DeviceID; FreeGB = [math]::Round($_.FreeSpace/1GB,1) }
} | Where-Object { $hostRoots -notcontains $_.Root } | Sort-Object FreeGB -Descending | Select-Object -First 1

if (-not $cand -or $cand.FreeGB -lt 12) {
    $best = if ($cand) { "$($cand.Letter) 仅 $($cand.FreeGB)GB" } else { "无可用候选盘" }
    Write-Host "  [FAIL] 找不到可追加页面文件的磁盘（需 ≥12GB 可用；$best）。请先清理磁盘空间。" -ForegroundColor Red
} else {
    # 上限 ≤16GB，且给目标盘留 4GB 不动；初始 4GB
    $maxMb = [math]::Min(16384, [math]::Max(2048, [int](($cand.FreeGB - 4) * 1024)))
    $initMb = [math]::Min(4096, $maxMb)
    $newEntry = "$($cand.Letter)\pagefile.sys $initMb $maxMb"

    if ($cur -contains $newEntry) {
        Write-Host "  - 页面文件已是 $newEntry，无需修改" -ForegroundColor Gray
    } else {
        # 系统托管模式下 Windows 会忽略手工条目，必须先关掉自动托管
        $cs = Get-CimInstance Win32_ComputerSystem
        if ($cs.AutomaticManagedPagefile) {
            $cs.AutomaticManagedPagefile = $false
            Set-CimInstance -InputObject $cs
            Write-Host "  - 已关闭「自动管理页面文件」（否则手工条目会被忽略）" -ForegroundColor Gray
        }
        Set-ItemProperty -Path $key -Name PagingFiles -Value ($cur + $newEntry)
        Write-Host "  [OK] 已在 $($cand.Letter) 追加页面文件：$newEntry（该盘可用 $($cand.FreeGB)GB）" -ForegroundColor Green
        Write-Host "  [!] 新增页面文件需【重启电脑】后生效，重启后提交上限将提升约 ${maxMb}MB" -ForegroundColor Yellow
    }
}

Start-Sleep -Seconds 2
$os2 = Get-CimInstance Win32_OperatingSystem
$limitAfter = MB($os2.TotalVirtualMemorySize * 1KB)
$commAfter  = MB((Get-Counter '\Memory\Committed Bytes').CounterSamples[0].CookedValue)
Write-Host ""
Write-Host "[修复后] 提交上限=$limitAfter MB  已提交=$commAfter MB  可用=$( $limitAfter - $commAfter ) MB" -ForegroundColor Cyan
Write-Host ""
Write-Host "完成。若只做了第 1 步，现在直接重开 Q盒 起白端即可；若做了第 2 步，请重启电脑后再试。" -ForegroundColor White
Read-Host "按回车退出"
