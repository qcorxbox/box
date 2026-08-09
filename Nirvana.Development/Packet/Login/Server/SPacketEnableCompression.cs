using System;
using DotNetty.Buffers;
using DotNetty.Transport.Channels;
using Nirvana.Development.Connection;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Extensions;
using Nirvana.DevPlugin.Packet;

namespace Nirvana.Development.Packet.Login.Server;

public class SPacketEnableCompression : DPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Login, EnumPacketDirection.ClientBound, 3);

    private int CompressionThreshold { get; set; }

    public override void ReadFromBuffer(BGameConnection connection, IByteBuffer buffer)
    {
        CompressionThreshold = buffer.ReadVarIntFromBuffer();
    }

    public override bool HandlePacket(BGameConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection.ServerChannel);
        GameConnection.EnableCompression(connection.ServerChannel, CompressionThreshold);
        // 影子端：同时给骑在白端上游上的玩家客户端通道启用压缩，
        // 否则玩家收到的（已由白端上游解压的）包不会被重新压缩，与服务器下发的压缩策略不一致会断连
        if (connection is GameConnection gc && gc.IsWhiteClient) {
            IChannel? player = null;
            lock (gc.Config.SessionLock) { player = gc.Config.PlayerClientChannel; }
            if (player != null) {
                GameConnection.EnableCompression(player, CompressionThreshold);
            }
        }
        return true;
    }
}