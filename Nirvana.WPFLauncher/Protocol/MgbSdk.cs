using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Nirvana.Common.Utils;
using Nirvana.WPFLauncher.Entities.Pc4399;
using Nirvana.WPFLauncher.Http;

namespace Nirvana.WPFLauncher.Protocol;

public class MgbSdk(string gameId) : IDisposable {
    private readonly HttpWrapper _sdk = new("https://mgbsdk.matrix.netease.com");

    public void Dispose()
    {
        _sdk.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 生成 SAuth 令牌。机器码(DeviceId/Udid/ClientLoginSn)来源：
    ///   1. 传入 machineCode 时直接使用（Bukkit 启动项按开关解析的值）；
    ///   2. 否则走全局开关 MachineCodeProvider.GetActiveMachineCode()；
    ///   3. 全局未开启伪装时返回随机 GUID，与原行为完全一致。
    /// </summary>
    public static string GenerateSAuth(string sdkUid, string sessionId, string channel, string platform, string userId = "", string timestamp = "", string? machineCode = null)
    {
        var str = machineCode ?? MachineCodeProvider.GetActiveMachineCode();
        return JsonSerializer.Serialize(new EntityMgbSdkSAuthJson {
            AppChannel = channel,
            ClientLoginSn = str,
            DeviceId = str,
            GameId = "x19",
            LoginChannel = channel,
            SdkUid = sdkUid,
            SessionId = sessionId,
            Timestamp = timestamp,
            Platform = platform,
            SourcePlatform = platform,
            Udid = str,
            UserId = userId
        });
    }

    public async Task AuthSession(string cookie)
    {
        var httpResponseMessage = await _sdk.PostAsync($"/{gameId}/sdk/uni_sauth", cookie);
        var responseText = await httpResponseMessage.Content.ReadAsStringAsync();
        var dictionary = JsonSerializer.Deserialize<Dictionary<string, object>>(responseText);
        if (dictionary == null) {
            throw new HttpRequestException("Response is empty");
        }

        if ("200".Equals(dictionary["code"].ToString())) {
            return;
        }

        if (dictionary.TryGetValue("msg", out var msg)) {
            throw new HttpRequestException(msg.ToString());
        }

        throw new HttpRequestException(dictionary["status"].ToString());
    }
}