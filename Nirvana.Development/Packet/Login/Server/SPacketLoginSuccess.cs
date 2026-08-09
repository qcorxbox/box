using System;
using DotNetty.Buffers;
using Nirvana.Development.Connection;
using Nirvana.Development.Manager;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Events.Event;
using Nirvana.DevPlugin.Extensions;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Login.Server;

public class SPacketLoginSuccess : FPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Login, EnumPacketDirection.ClientBound, 2);

    private readonly byte[] _guid = new byte[16];
    private string? _username;
    private string? _uuid;

    public override void ReadFromBuffer(BGameConnection connection, IByteBuffer buffer)
    {
        base.ReadFromBuffer(buffer);
        if (ProtocolVersion > EnumProtocolVersion.V1180) {
            buffer.ReadBytes(_guid);
        } else {
            _uuid = buffer.ReadStringFromBuffer(36);
        }

        _username = buffer.ReadStringFromBuffer(16);
    }

    public override bool HandlePacket(BGameConnection connection)
    {
        if (ProtocolVersion > EnumProtocolVersion.V1180) {
            Log.Information("Joined: {0}[{1}]", _username, new Guid(_guid, true));
        } else {
            Log.Information("Joined: {0}[{1}]", _username, _uuid);
        }

        // 影子端：登录成功的连接即白端，缓存其上游 + LoginSuccess 供玩家客户端复用。
        // 必须在协议版本 early-return 之前执行，否则 V1200+（如实际使用的 V1206）永不缓存会话。
        if (connection is GameConnection gc) {
            gc.BecomeWhiteClient();
        }

        if (ProtocolVersion > EnumProtocolVersion.V1200) {
            // 1.20.2+ 在 LoginSuccess 之后插入了 Configuration 阶段，这里必须停在 Login 态：
            // 由客户端回复的 LoginAcknowledged 推进到 Configuration，再由 AcknowledgeFinishConfiguration 进入 Play。
            // 若在此直接跳 Play，代理会把配置阶段的注册表帧误当作游戏帧，影子端回放时顺序必然错乱。
            return false;
        }

        connection.State = EnumConnectionState.Play;
        return EventManager.TriggerEvent<IEventLoginSuccess>(success => success.OnLoginSuccess(connection), ProtocolVersion) != null;
    }
}