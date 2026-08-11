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

# --- 2) 调大页面文件(虚拟内存) ---
Write-Host ""
Write-Host "[2/2] 调大页面文件(虚拟内存)..." -ForegroundColor Yellow
$cDrive = Get-PSDrive -Name C -ErrorAction SilentlyContinue
$freeGB = if ($cDrive) { [math]::Round($cDrive.Free / 1GB) } else { 0 }
if ($freeGB -lt 20) {
    Write-Host "  [FAIL] C 盘可用空间仅 ${freeGB}GB，不足以安全扩容页面文件，跳过此步" -ForegroundColor Red
} else {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management"
    $cur = (Get-ItemProperty $key).PagingFiles
    $new = "C:\pagefile.sys 8192 16384"
    if ($cur -eq $new) {
        Write-Host "  - 页面文件已是 $new，无需修改" -ForegroundColor Gray
    } else {
        Set-ItemProperty -Path $key -Name PagingFiles -Value $new
        Write-Host "  [OK] 已设置页面文件为 $new（初始 8GB / 最大 16GB）" -ForegroundColor Green
        Write-Host "  [!] 此更改需【重启电脑】后生效" -ForegroundColor Yellow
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
