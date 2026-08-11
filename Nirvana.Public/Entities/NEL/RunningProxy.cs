using System.Text.Json.Serialization;
using Nirvana.Development;

namespace Nirvana.Public.Entities.NEL;

public class RunningProxy : EntityProxyBase {
    public readonly Interceptor? Interceptor;

    public RunningProxy(Interceptor? interceptor = null)
    {
        Interceptor = interceptor;
        IsRental = interceptor?.CurrentConfig.IsRental ?? false;
        NickName = interceptor?.CurrentConfig.NickName ?? string.Empty;
        LocalPort = interceptor?.CurrentConfig.LocalPort ?? 25565;
        ServerName = interceptor?.CurrentConfig.ServerName ?? string.Empty;
        LocalAddress = interceptor?.CurrentConfig.LocalAddress ?? "127.0.0.1";
    }

    [JsonPropertyName("is_rental")]
    [JsonInclude]
    public bool IsRental { get; init; }

    [JsonPropertyName("local_address")]
    [JsonInclude]
    public string LocalAddress { get; init; }

    [JsonPropertyName("local_port")]
    [JsonInclude]
    public int LocalPort { get; init; }

    [JsonPropertyName("nick_name")]
    [JsonInclude]
    internal string NickName { get; init; }

    [JsonPropertyName("server_name")]
    [JsonInclude]
    public string ServerName { get; init; }

    [JsonPropertyName("server_id")]
    public string ServerIdValue => ServerId ?? string.Empty;

    [JsonPropertyName("is_garlic")]
    [JsonInclude]
    public bool IsGarlic { get; init; }

    /**
     * 关闭服务
     */
    public void Shutdown()
    {
        Interceptor?.ShutdownAsync();
    }

    /**
     * 获取游戏昵称
     */
    public override string GetNickName()
    {
        return NickName;
    }
}