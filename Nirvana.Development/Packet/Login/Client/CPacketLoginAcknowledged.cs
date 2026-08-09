using Nirvana.Development.Connection;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Login.Client;

public class CPacketLoginAcknowledged : DPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Login, EnumPacketDirection.ServerBound, 3, EnumProtocolVersion.V1210, EnumProtocolVersion.V1206);

    public override bool HandlePacket(BGameConnection connection)
    {
        // if (EventManager.TriggerEvent<IEventLoginSuccess>(success => success.OnLoginSuccess(), ProtocolVersion) != null) {
        //     return true;
        // }

        connection.State = EnumConnectionState.Configuration;
        Log.Information("Login Acknowledged.");

        if (connection is GameConnection { IsPlayerOnWhite: true } gc) {
            // 影子端：玩家进入配置阶段。上游白端早已过了这个阶段且不会重发注册表数据，
            // 因此由代理回放录制内容，并拦截本包（转发给已在 Play 的上游会被判协议错误踢线）
            gc.ReplayConfigurationPhase();
            return true;
        }

        return false;
    }
}