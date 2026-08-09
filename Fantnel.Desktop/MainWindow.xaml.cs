using System;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Serilog;

namespace Fantnel.Desktop;

public partial class MainWindow : Window
{
    private const string BackendUrl = "http://localhost:13521";
    private const string BackendProjectRelative = @"Fantnel\Fantnel.csproj";

    /// <summary>
    /// 后端启动参数：禁用启动时从远端拉取并覆盖前端静态资源。
    /// 不带这三个参数时，后端启动约 5 秒后会下载官网旧版前端包解压覆盖 resources/static/，
    /// 把随安装包分发的 Q盒 界面冲掉，导致用户看到的是旧界面。
    /// </summary>
    private static readonly string[] BackendStartupArgs =
    {
        "--update_ui_false",
        "--update_static_false",
        "--update_static_system_false"
    };

    private Process? _backendProcess;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    // drag state, in physical (screen) pixels
    private double _grabOffsetX;
    private double _grabOffsetY;
    private bool _dragging;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        SourceInitialized += MainWindow_SourceInitialized;
        Closing += MainWindow_Closing;
    }

    // ------------------------------------------------------------------
    // 启动流程：确保后端可用 -> 初始化 WebView2 -> 注入桥接脚本 -> 导航
    // ------------------------------------------------------------------
    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 关键：先初始化 WebView2 并立即显示加载页，避免后端未就绪时窗口长时间是纯色底（黑屏观感）。
        Log.Information("[启动] 初始化 WebView2");
        await WebView.EnsureCoreWebView2Async();
        var core = WebView.CoreWebView2!;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(InjectionScript);
        core.WebMessageReceived += OnWebMessageReceived;

        await ConnectAndNavigateAsync();
    }

    /// <summary>
    /// 显示加载页 -> 确保后端就绪 -> 导航到后端（失败则显示错误页，可点重试）。
    /// </summary>
    private async Task ConnectAndNavigateAsync()
    {
        var core = WebView.CoreWebView2;
        if (core == null) return;

        core.NavigateToString(LoadingHtml);
        Log.Information("[启动] 已显示加载页，开始连接后端 {Url}", BackendUrl);

        bool up = await EnsureBackendAsync();
        if (up)
        {
            Log.Information("[启动] 后端就绪，导航到 {Url}", BackendUrl);
            core.Navigate(BackendUrl);
        }
        else
        {
            Log.Error("[启动] 后端不可用，显示错误页");
            core.NavigateToString(ErrorHtml);
        }
    }

    // ------------------------------------------------------------------
    // 云母(Mica)背景：仅 Windows 11 生效；Windows 10 回退为纯色背景
    // ------------------------------------------------------------------
    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (!NativeMethods.IsWindows11())
        {
            Log.Information("[外观] 当前系统非 Windows 11，跳过云母背景");
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;

        // 注意：不能把 Window.Background 设成 Transparent —— WPF 在未开启 AllowsTransparency
        // 时透明背景会把客户区渲染成黑色，而 WebView2 恰好挂在该区域，会导致整窗黑屏。
        // 因此保持原有实色背景，Mica 由 DWM 绘制在标题栏及窗口背后，客户区由网页内容覆盖。

        int backdrop = NativeMethods.DWMSBT_MAINWINDOW; // Mica
        var hr = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
        Log.Information("[外观] 应用云母背景 DWMWA_SYSTEMBACKDROP_TYPE, hr={Hr}", hr);

        // 标题栏文字颜色跟随系统主题
        int dark = NativeMethods.IsSystemDarkTheme() ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try { _backendProcess?.Kill(); } catch { /* ignore */ }
    }

    // ------------------------------------------------------------------
    // 后端连接 / 自启
    // ------------------------------------------------------------------
    private async Task<bool> EnsureBackendAsync()
    {
        if (await IsBackendUpAsync())
        {
            Log.Information("[后端] 已检测到后端可用 {Url}", BackendUrl);
            return true;
        }

        Log.Warning("[后端] 后端不可用，尝试自启 Q盒 后端");
        StartBackend();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!cts.IsCancellationRequested)
        {
            if (await IsBackendUpAsync())
            {
                Log.Information("[后端] 自启成功，后端已就绪 (PID={Pid})", _backendProcess?.Id);
                return true;
            }
            try { await Task.Delay(500, cts.Token); }
            catch { break; }
        }

        Log.Error("[后端] 45s 内未能连上后端 {Url}", BackendUrl);
        return false;
    }

    private async Task<bool> IsBackendUpAsync()
    {
        try
        {
            using var resp = await _http.GetAsync(BackendUrl);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void StartBackend()
    {
        try
        {
            // 优先：直接启动已编译的后端产物。只依赖共享运行时，机器上没有 .NET SDK 也能跑。
            var exe = FindBackendExecutable();
            if (exe != null)
            {
                Log.Information("[后端] 以已编译产物启动: {Exe}", exe);
                // 不隐藏后端控制台窗口，使其作为实时日志（CMD）显示给用户。
                var startInfo = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Normal,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(exe)!
                };
                foreach (var arg in BackendStartupArgs) startInfo.ArgumentList.Add(arg);
                _backendProcess = Process.Start(startInfo);
                return;
            }

            // 回退：开发机用 dotnet run（该路径需要 .NET SDK，仅有运行时时会失败）
            var proj = FindFantnelProject();
            if (proj == null)
            {
                Log.Error("[后端] 未找到后端可执行文件，也未找到项目 {Proj}", BackendProjectRelative);
                return;
            }

            Log.Information("[后端] 未找到已编译产物，回退 dotnet run: {Proj}", proj);
            // 不隐藏后端控制台窗口，使其作为实时日志（CMD）显示给用户。
            var psi = new ProcessStartInfo("dotnet",
                $"run --project \"{proj}\" --no-launch-profile -- {string.Join(' ', BackendStartupArgs)}")
            {
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Normal
            };
            _backendProcess = Process.Start(psi);
        }
        catch (Exception ex)
        {
            // 自启失败不致命：用户可手动运行后端，窗口仍能通过「重试」连上
            Log.Error(ex, "[后端] 自启后端失败");
        }
    }

    /// <summary>
    /// 查找已编译的后端可执行文件：先看与桌面壳同目录（发布布局），
    /// 再向上逐级查找 Fantnel/bin/{Release,Debug}/net10.0/Fantnel.exe（开发布局）。
    /// </summary>
    private static string? FindBackendExecutable()
    {
        const string exeName = "Fantnel.exe";

        var sideBySide = System.IO.Path.Combine(AppContext.BaseDirectory, exeName);
        if (System.IO.File.Exists(sideBySide)) return sideBySide;

        string[] configs = { "Release", "Debug" };
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            foreach (var cfg in configs)
            {
                var candidate = System.IO.Path.Combine(dir, "Fantnel", "bin", cfg, "net10.0", exeName);
                if (System.IO.File.Exists(candidate)) return candidate;
            }
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>
    /// 从程序基目录向上查找 Fantnel/Fantnel.csproj（开发环境下定位后端项目）。
    /// </summary>
    private static string? FindFantnelProject()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = System.IO.Path.Combine(dir, BackendProjectRelative);
            if (System.IO.File.Exists(candidate)) return candidate;
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        return null;
    }

    // ------------------------------------------------------------------
    // 内置加载页 / 错误页：保证窗口任何时刻都有内容，不再出现纯黑客户区
    // ------------------------------------------------------------------
    private const string LoadingHtml = @"<!DOCTYPE html>
<html lang='zh-CN'><head><meta charset='utf-8'>
<style>
  html,body{height:100%;margin:0}
  body{background:#1a1a1a;color:#eaeaea;font-family:'Microsoft YaHei',system-ui,sans-serif;
       display:flex;flex-direction:column;align-items:center;justify-content:center;user-select:none}
  .ring{width:44px;height:44px;border:3px solid #2e2e2e;border-top-color:#4da3ff;
        border-radius:50%;animation:spin .8s linear infinite}
  @keyframes spin{to{transform:rotate(360deg)}}
  .brand{margin-top:22px;font-size:20px;font-weight:600;letter-spacing:3px}
  .tip{margin-top:8px;font-size:13px;color:#8c8c8c}
</style></head>
<body>
  <div class='ring'></div>
  <div class='brand'>Q盒</div>
  <div class='tip'>正在连接后端服务…</div>
</body></html>";

    private const string ErrorHtml = @"<!DOCTYPE html>
<html lang='zh-CN'><head><meta charset='utf-8'>
<style>
  html,body{height:100%;margin:0}
  body{background:#1a1a1a;color:#eaeaea;font-family:'Microsoft YaHei',system-ui,sans-serif;
       display:flex;flex-direction:column;align-items:center;justify-content:center;user-select:none}
  .brand{font-size:20px;font-weight:600;letter-spacing:3px;margin-bottom:14px}
  .msg{font-size:14px;color:#ff8f8f;margin-bottom:10px}
  .hint{font-size:12.5px;color:#8c8c8c;line-height:1.9;text-align:center}
  code{background:#262626;padding:2px 6px;border-radius:4px;color:#9ecbff}
  button{margin-top:22px;padding:9px 26px;font-size:14px;color:#fff;cursor:pointer;
         background:#2f6fed;border:none;border-radius:6px;font-family:inherit}
  button:hover{background:#4180ff}
</style></head>
<body>
  <div class='brand'>Q盒</div>
  <div class='msg'>无法连接到后端服务（http://localhost:13521）</div>
  <div class='hint'>后端未启动，或自启后 45 秒内未就绪。<br>
    请先启动 Q盒 后端（默认随桌面壳自动启动），再点击下方按钮重试。</div>
  <button onclick=""window.chrome.webview.postMessage(JSON.stringify({action:'app:retry'}))"">重 试</button>
</body></html>";

    // ------------------------------------------------------------------
    // 原生消息桥接：window.external.sendMessage / receiveMessage
    // ------------------------------------------------------------------
    private const string InjectionScript = @"
(function(){
  if (window.external && window.external.__fantnel) return;
  var _handler = null;
  var ext = {
    __fantnel: true,
    sendMessage: function(msg){
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(msg);
      }
    },
    receiveMessage: function(cb){ _handler = cb; }
  };
  try { Object.defineProperty(window, 'external', { value: ext, configurable: true }); }
  catch(e) { window.external = ext; }
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function(ev){
      if (_handler) { try { _handler(ev.data); } catch(err){ console.error(err); } }
    });
  }
})();";

    private void OnWebMessageReceived(object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        // net10.0-windows 走 WebView2 的 WinRT 投影：事件参数提供 WebMessageAsJson 属性
        // （无 WebMessageAsString 属性）。网页通过 window.chrome.webview.postMessage(string)
        // 发送的是 JSON 字符串，因此 WebMessageAsJson 返回的是「带外层引号的 JSON 字符串」，
        // 这里按情况解包为真正的 JSON 文本再解析。
        var asJson = e.WebMessageAsJson;
        if (string.IsNullOrWhiteSpace(asJson)) return;
        string raw;
        using (var doc = JsonDocument.Parse(asJson))
        {
            raw = doc.RootElement.ValueKind == JsonValueKind.String
                ? (doc.RootElement.GetString() ?? string.Empty)
                : asJson;
        }
        if (string.IsNullOrWhiteSpace(raw)) return;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("action", out var actionEl)) return;
            var action = actionEl.GetString();
            if (action == null) return;

            switch (action)
            {
                case "fantnel:init":
                    // 前端在 onMounted 发来 init；原生回 code=5 触发网页 initWindow（显示窗口控制按钮）
                    Log.Debug("[桥接] 收到 init，回 code=5");
                    PostToWeb("{\"code\":5,\"msg\":\"初始化窗口\"}");
                    break;

                case "window:minimize":
                    Log.Debug("[桥接] 最小化窗口");
                    Dispatcher.Invoke(() => WindowState = WindowState.Minimized);
                    break;

                case "window:close":
                    Log.Debug("[桥接] 关闭窗口");
                    Dispatcher.Invoke(() => Close());
                    break;

                case "window:drag-start":
                    Log.Debug("[桥接] 开始拖拽");
                    BeginDrag();
                    break;

                case "window:drag-move":
                    if (doc.RootElement.TryGetProperty("data", out var data) &&
                        data.TryGetProperty("sx", out var sx) &&
                        data.TryGetProperty("sy", out var sy))
                    {
                        MoveWithDrag(sx.GetDouble(), sy.GetDouble());
                    }
                    break;

                case "app:retry":
                    Log.Information("[桥接] 用户点击重试，重新连接后端");
                    _ = ConnectAndNavigateAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[桥接] 处理原生消息失败");
        }
    }

    private void PostToWeb(string json) =>
        WebView.CoreWebView2?.PostWebMessageAsString(json);

    // ------------------------------------------------------------------
    // 拖拽：前端给出绝对屏幕坐标，原生按 grabOffset 移动窗口（含 DPI 换算）
    // ------------------------------------------------------------------
    private void BeginDrag()
    {
        Dispatcher.Invoke(() =>
        {
            GetCursorPos(out var p);
            var (dpiX, dpiY) = GetDpi();
            double physLeft = Left * dpiX;
            double physTop = Top * dpiY;
            _grabOffsetX = physLeft - p.X;
            _grabOffsetY = physTop - p.Y;
            _dragging = true;
        });
    }

    private void MoveWithDrag(double sx, double sy)
    {
        if (!_dragging) return;
        Dispatcher.Invoke(() =>
        {
            var (dpiX, dpiY) = GetDpi();
            Left = (sx + _grabOffsetX) / dpiX;
            Top = (sy + _grabOffsetY) / dpiY;
        });
    }

    private (double, double) GetDpi()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
            return (source.CompositionTarget.TransformToDevice.M11,
                    source.CompositionTarget.TransformToDevice.M22);
        return (1.0, 1.0);
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
