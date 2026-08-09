using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using DotNetty.Transport.Channels;

namespace Nirvana.DevPlugin.Entities;

public class InterceptorConfig {
    [JsonIgnore]
    public Action<InterceptorConfig, string>? OnJoinServer;

    // 影子端会话共享：首个到达 Play 态的连接=白端，其已认证的上游被后续玩家客户端复用，
    // 并向玩家回放白端的 LoginSuccess（UUID/档案）。三个字段由 GameConnection 在握手期间填入/清空。
    [JsonIgnore]
    public IChannel? WhiteUpstreamChannel { get; set; }
    [JsonIgnore]
    public byte[]? CachedLoginSuccess { get; set; }
    [JsonIgnore]
    public IChannel? PlayerClientChannel { get; set; }
    // 白端与代理之间那条下游连接。用来判断白端是否还活着：
    // 白端「掉线重连」和「玩家用角色名做离线登录」在协议上长得一模一样，
    // 唯一的区别就是前者发生时旧白端连接必定已经断了。
    [JsonIgnore]
    public IChannel? WhiteClientChannel { get; set; }
    [JsonIgnore]
    public object SessionLock { get; } = new();

    // 影子端会话录制：白端走完 Login -> Configuration -> Play 后，这段"会话建立序列"不会被服务端
    // 重发。玩家客户端接管时必须由代理原样回放，否则客户端拿不到注册表/世界数据会永远卡在加载界面。
    // CachedConfigurationFrames：白端 Configuration 阶段收到的全部服务端帧（含 FinishConfiguration）。
    // CachedPlayInitFrames：白端进入 Play 后的初始帧（JoinGame、区块、位置同步等），有容量上限。
    [JsonIgnore]
    public List<byte[]> CachedConfigurationFrames { get; } = new();
    [JsonIgnore]
    public List<byte[]> CachedPlayInitFrames { get; } = new();
    [JsonIgnore]
    public int CachedPlayInitBytes { get; set; }
    // 首次向玩家回放后封存这份初始快照：既防止白端长期挂机时缓存无限增长，
    // 也让玩家断线重连时仍能拿到完整的进服序列
    [JsonIgnore]
    public bool PlayInitSealed { get; set; }
    // 玩家客户端连接对象：用于判断玩家当前处于哪个协议阶段，决定实时包该转发还是继续录制
    [JsonIgnore]
    public BGameConnection? PlayerConnection { get; set; }

    [JsonPropertyName("is_rental")]
    public required bool IsRental { get; init; }

    [JsonPropertyName("local_address")]
    public string LocalAddress { get; init; } = "127.0.0.1";

    [JsonPropertyName("local_port")]
    public required int LocalPort { get; init; }

    [JsonPropertyName("nickname")]
    public required string NickName { get; init; }

    [JsonPropertyName("forward_address")]
    public required string ForwardAddress { get; set; }

    [JsonPropertyName("forward_port")]
    public required int ForwardPort { get; set; }

    [JsonPropertyName("server_name")]
    public required string ServerName { get; init; }

    [JsonPropertyName("server_version")]
    public required string ServerVersion { get; init; }

    [JsonPropertyName("mod_info")]
    public required string ModInfo { get; init; }

    [JsonPropertyName("game_id")]
    public required string GameId { get; init; }
}