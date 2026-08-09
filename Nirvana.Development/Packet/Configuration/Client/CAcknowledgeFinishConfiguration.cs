using Nirvana.Development.Connection;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Configuration.Client;

public class CAcknowledgeFinishConfiguration : DPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Configuration, EnumPacketDirection.ServerBound, 3, EnumProtocolVersion.V1206, EnumProtocolVersion.V1210);

    public override bool HandlePacket(BGameConnection connection)
    {
        if (connection is GameConnection { IsPlayerOnWhite: true } gc) {
            // 影子端：回放白端的游戏初始数据，并在同一把锁内切到 Play，之后转为实时转发
            gc.EnterPlayFromReplay();
            Log.Information("Finished Configuration.");
            return true;
        }

        connection.State = EnumConnectionState.Play;
        Log.Information("Finished Configuration.");
        return false;
    }
}