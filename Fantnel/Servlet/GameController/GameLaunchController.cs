using Microsoft.AspNetCore.Mvc;
using Nirvana.Common.Utils.CodeTools;
using Nirvana.Public.Manager;
using Nirvana.Public.Message;
using Nirvana.Game.Launcher.Matrix;

namespace Fantnel.Servlet.GameController;

// game-launch
[ApiController]
[Route("[controller]")]
public class GameLaunchController : ControllerBase {
    [HttpGet("/api/gamelaunch/launch")]
    public IActionResult LaunchGame([FromQuery] string id, [FromQuery] string name, [FromQuery] string mode = "net")
    {
        // 按 MASS 的逻辑实现（原生）：本地代理中转 + 影子端占号 + 原生 Hook 叠加，全部在 Q盒 自有进程内完成。
        var launcher = LaunchMessage.LaunchGame(id, name, mode).GetAwaiter().GetResult();
        return Ok(Code.ToJson(ErrorCode.Success, new { injected = launcher.MatrixInjected }));
    }

    [HttpGet("/api/gamelaunch/get")]
    public IActionResult GetLauncherService()
    {
        var list = ActiveGameAndProxies.GetAllLaunchers();
        return Ok(Code.ToJson(ErrorCode.Success, list));
    }

    [HttpGet("/api/gamelaunch/close")]
    public IActionResult CloseGame([FromQuery] int id)
    {
        ActiveGameAndProxies.CloseGame(id);
        return Ok(Code.ToJson(ErrorCode.Success));
    }

    // 白端影子端：真正启动带窗口的白端游戏进程，登录占号并生成白端机器码（对齐 MSS ShadowJavaGame）
    [HttpGet("/api/gamelaunch/shadow")]
    public IActionResult LaunchShadow([FromQuery] string id, [FromQuery] string name, [FromQuery] string mode = "net")
    {
        var result = LaunchMessage.LaunchShadowClient(id, name, mode).GetAwaiter().GetResult();
        return Ok(Code.ToJson(ErrorCode.Success, new {
            pid = result.Pid,
            machine_code = result.MachineCode,
            window_ready = result.WindowReady,
            role_name = result.RoleName,
            injected = result.Injected
        }));
    }

    // 自定义客户端：检测经布吉岛代理进服的用户客户端进程并注入（白端为影子端，仅登录占号）
    [HttpGet("/api/gamelaunch/custom")]
    public IActionResult LaunchCustom([FromQuery] string id, [FromQuery] string name, [FromQuery] string mode = "net")
    {
        var result = LaunchMessage.LaunchCustomClient(id, name, mode).GetAwaiter().GetResult();
        return Ok(Code.ToJson(ErrorCode.Success, new {
            injected = result.Injected,
            pid = result.Pid,
            machine_code = result.MachineCode,
            reason = result.Reason,
            process_name = result.ProcessName
        }));
    }

    // ---------------- 白端手动注入（等进布吉岛后由用户点按钮触发） ----------------

    /// <summary>轮询白端状态：是否开窗、是否已进布吉岛、是否可注入。前端弹窗每秒调用一次。</summary>
    [HttpGet("/api/gamelaunch/white/status")]
    public IActionResult WhiteInjectStatus([FromQuery] int pid = -1)
    {
        var s = WhiteClientInjector.GetStatus(pid);
        return Ok(Code.ToJson(ErrorCode.Success, new {
            pid = s.Pid,
            alive = s.ProcessAlive,
            window_ready = s.WindowReady,
            in_bujidao = s.InBujidao,
            has_connection = s.HasConnection,
            injected = s.Injected,
            can_inject = s.CanInject,
            window_title = s.WindowTitle,
            message = s.Message,
            dll = s.DllPath
        }));
    }

    /// <summary>用户点击「已进入布吉岛，立即注入」按钮时调用。force=true 可跳过时机校验强行注入。</summary>
    [HttpGet("/api/gamelaunch/white/inject")]
    public IActionResult WhiteInject([FromQuery] int pid = -1, [FromQuery] bool force = false)
    {
        var (ok, reason, dll) = WhiteClientInjector.InjectWhite(pid, force);
        return Ok(Code.ToJson(ok ? ErrorCode.Success : ErrorCode.Failure, new {
            ok,
            reason,
            dll,
            pid = pid > 0 ? pid : WhiteClientInjector.TrackedPid
        }));
    }
}