using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nirvana.WPFLauncher.Entities.MPay;
using Nirvana.WPFLauncher.Entities.Pc4399;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// 归一化后的账号凭据（曲奇）。由各类登录产物转换而来，供 Native 协议 / 游戏鉴权使用。
/// </summary>
public class MatrixCookie {
    public string Uid { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    /// <summary>登录渠道：4399 / 4399com / netease / phone</summary>
    public string Channel { get; set; } = string.Empty;
    /// <summary>
    /// 机器码（设备指纹种子）：供 QBoxHook 的 HWID 伪造按"每账号唯一且稳定"派生伪造值
    /// （磁盘序列号 / 计算机名 / 用户名）。序列化为小写 <c>machine_code</c> 以精确匹配
    /// QBoxHook 的解析（其 <c>my_strstr(line1,"machine_code")</c> 大小写敏感）。
    /// 取值在 <c>FromXxx</c> 中从账号稳定标识（SAuth 的 deviceid/udid 或账号 uid）派生。
    /// </summary>
    [JsonPropertyName("machine_code")]
    public string MachineCode { get; set; } = string.Empty;
    /// <summary>其余透传字段（sdkuid、udid、ext_access_token 等）</summary>
    public Dictionary<string, string> Extra { get; set; } = new();

    /// <summary>生成 Cookie 头字符串（key=value; 形式，值做 URL 转义）。</summary>
    public string ToCookieHeader() {
        var parts = new List<string>();
        if (Uid.Length > 0) {
            parts.Add("uid=" + Uri.EscapeDataString(Uid));
        }

        if (Token.Length > 0) {
            parts.Add("token=" + Uri.EscapeDataString(Token));
        }

        if (SessionId.Length > 0) {
            parts.Add("sessionid=" + Uri.EscapeDataString(SessionId));
        }

        if (DeviceId.Length > 0) {
            parts.Add("deviceid=" + Uri.EscapeDataString(DeviceId));
        }

        if (Nickname.Length > 0) {
            parts.Add("nickname=" + Uri.EscapeDataString(Nickname));
        }

        foreach (var kv in Extra) {
            if (kv.Value.Length > 0) {
                parts.Add(kv.Key + "=" + Uri.EscapeDataString(kv.Value));
            }
        }

        return string.Join("; ", parts);
    }
}

/// <summary>
/// 曲奇转换：把 4399 / 4399com / 网易邮箱 / 手机 等登录方式的凭据统一转换为 <see cref="MatrixCookie"/>。
/// 复用现有 N4399 / NCom4399 / MPay 的登录产物，不改变原登录逻辑。
/// </summary>
public static class CookieConverter {
    /// <summary>4399 / 4399com：登录产物是 MgbSdk.GenerateSAuth 产出的 SAuth JSON 字符串。</summary>
    public static MatrixCookie From4399(string sAuthJson, string channel = "4399") {
        var c = new MatrixCookie { Channel = channel };
        var sauth = JsonSerializer.Deserialize<EntityMgbSdkSAuthJson>(sAuthJson);
        if (sauth == null) {
            return c;
        }

        c.DeviceId = sauth.DeviceId;
        c.Uid = string.IsNullOrEmpty(sauth.UserId) ? sauth.SdkUid : sauth.UserId;
        c.SessionId = sauth.SessionId;
        c.Extra["sdkuid"] = sauth.SdkUid;
        c.Extra["client_login_sn"] = sauth.ClientLoginSn;
        c.Extra["udid"] = sauth.Udid;
        c.Extra["login_channel"] = sauth.LoginChannel;
        // 机器码：优先 deviceid，其次 udid，再 sdkuid，最后 userid——保证每账号唯一且稳定，供 QBoxHook HWID 伪造派生
        c.MachineCode = !string.IsNullOrEmpty(sauth.DeviceId) ? sauth.DeviceId
            : !string.IsNullOrEmpty(sauth.Udid) ? sauth.Udid
            : !string.IsNullOrEmpty(sauth.SdkUid) ? sauth.SdkUid
            : sauth.UserId;
        return c;
    }

    /// <summary>网易邮箱：登录产物是 MPay.LoginWithEmail 返回的 EntityMPayUserResponse。</summary>
    public static MatrixCookie FromNetEase(EntityMPayUserResponse resp, string channel = "netease") {
        var c = new MatrixCookie { Channel = channel };
        if (resp?.User == null) {
            return c;
        }

        var u = resp.User;
        c.Uid = u.Id;
        c.Token = u.Token;
        c.Nickname = u.Nickname;
        c.Extra["login_type"] = u.LoginType.ToString();
        c.Extra["display_username"] = u.DisplayUsername;
        c.Extra["ext_access_token"] = u.ExtAccessToken;
        // 机器码：网易 / 手机渠道以账号 uid 作为稳定种子（供 QBoxHook HWID 伪造按账号唯一派生）
        c.MachineCode = u.Id;
        return c;
    }

    /// <summary>手机登录：产物同为 EntityMPayUserResponse（MPay.FinishSmsCodeAsync）。</summary>
    public static MatrixCookie FromPhone(EntityMPayUserResponse resp) {
        return FromNetEase(resp, "phone");
    }
}
