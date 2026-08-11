using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Nirvana.Cipher.Cipher.Nirvana.Connection;
using Nirvana.Cipher.Entities.Yggdrasil;
using Nirvana.Common.Utils;
using Nirvana.Common.Utils.CodeTools;
using Nirvana.Public.Manager;
using Nirvana.Public.Message;

namespace Fantnel.Servlet.GameController;

[ApiController]
[Route("[controller]")]
public class GameProxiesController : ControllerBase {
    [HttpGet("/api/gameserver/launch")]
    public IActionResult LaunchGame([FromQuery] string id, [FromQuery] string name, [FromQuery] string mode = "net")
    {
        var proxy = ProxiesMessage.StartProxyAsync(id, name, mode).GetAwaiter().GetResult();
        // GarlicProxy 模式：StartProxyAsyncTo 返回 null（Q盒 不建代理），玩家端应连白端进程内
        // GarlicProxy.dll 起的 127.0.0.1:25565 桥。返回该端点供前端告知玩家端连接目标。
        if (proxy == null) {
            return Ok(Code.ToJson(ErrorCode.Success, new { local_address = "127.0.0.1", local_port = 25565, is_garlic = true }));
        }
        return Ok(Code.ToJson(ErrorCode.Success, proxy));
    }

    [HttpGet("/api/server/get")]
    public IActionResult GetLaunchHttp()
    {
        var ip = Tools.GetLocalIpAddress(false);
        var proxies = ActiveGameAndProxies.GetAllProxies();
        var data = new JsonObject {
            ["ip"] = ip,
            ["proxies"] = JsonSerializer.SerializeToNode(proxies)
        };
        return Ok(Code.ToJson(ErrorCode.Success, data));
    }

    [HttpGet("/api/server/close")]
    public IActionResult CloseGame([FromQuery] int id)
    {
        ActiveGameAndProxies.CloseProxy(id);
        return Ok(Code.ToJson(ErrorCode.Success));
    }

    [HttpPost("/api/gameproxie/authenticator")]
    public IActionResult LaunchGameProxy([FromQuery] string id, [FromBody] GameProfile gameProfile)
    {
        NetEaseConnection.CreateAuthenticator(gameProfile, id);
        return Ok(Code.ToJson(ErrorCode.Success));
    }
}