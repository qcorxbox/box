using Nirvana.Development.Connection;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Configuration.Server;

public class SStartConfiguration : DPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Play, EnumPacketDirection.ClientBound, 105, EnumProtocolVersion.V1206, EnumProtocolVersion.V1210);

    public override bool HandlePacket(BGameConnection connection)
    {
        connection.State = EnumConnectionState.Configuration;
        Log.Information("Starting Configuration.");

        // 影子端：服务端把白端拉回配置阶段意味着要重发整套注册表，
        // 上一轮录制的配置/游戏帧就此作废，必须清空重录（详见 OnEnterConfigurationPhase 注释）
        if (connection is GameConnection gameConnection) {
            gameConnection.OnEnterConfigurationPhase();
        }

        return false;
    }
}