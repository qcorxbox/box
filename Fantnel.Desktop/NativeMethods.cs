using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Fantnel.Desktop;

/// <summary>
/// 原生 API 封装：控制台附加（cmd 日志）+ DWM 云母(Mica)背景。
/// </summary>
internal static class NativeMethods
{
    public const int ATTACH_PARENT_PROCESS = -1;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;

    // DWM 窗口属性 id
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;     // 设置系统背景材质（Mica/Acrylic/Tabbed）
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20; // 标题栏文字明暗

    // DWM_SYSTEMBACKDROP_TYPE 取值
    public const int DWMSBT_NONE = 1;
    public const int DWMSBT_MAINWINDOW = 2;  // Mica
    public const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic
    public const int DWMSBT_TABBEDWINDOW = 4;  // Tabbed（类 Mica）

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeConsole();

    [DllImport("dwmapi.dll", SetLastError = true)]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    /// <summary>
    /// Windows 11 起始内部版本号为 22000；Mica 仅 Win11 可用。
    /// </summary>
    public static bool IsWindows11()
    {
        try
        {
            return Environment.OSVersion.Version.Build >= 22000;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 读取系统「应用」主题：0 = 深色，1 = 浅色。用于让标题栏文字与系统一致。
    /// </summary>
    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
            {
                return v == 0;
            }
        }
        catch
        {
            // 忽略，默认浅色标题栏文字
        }

        return false;
    }
}
