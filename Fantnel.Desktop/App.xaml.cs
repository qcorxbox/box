using System;
using System.IO;
using System.Windows;
using Serilog;
using Fantnel.Desktop;

namespace Fantnel.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 若从 cmd 启动，附加到父进程控制台，使日志输出到 cmd 窗口。
        if (NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS))
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .CreateLogger();

        Log.Information("Q盒 启动 | PID={Pid} | OS={Os} | Win11={Win11}",
            Environment.ProcessId,
            Environment.OSVersion.VersionString,
            NativeMethods.IsWindows11());
    }
}
