using DotNetty.Buffers;
using Nirvana.Development.Connection;
using Nirvana.Development.Manager;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Events.Event;
using Nirvana.DevPlugin.Extensions;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Handshake.Client;

public class CHandshake : BPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Handshake, EnumPacketDirection.ServerBound, 0);

    private int _nextState;

    private int _packetVersion;
    private string? _serverAddress;
    private ushort _serverPort;

    public override void ReadFromBuffer(BGameConnection connection, IByteBuffer buffer)
    {
        _packetVersion = buffer.ReadVarIntFromBuffer();
        _serverAddress = buffer.ReadStringFromBuffer();
        _serverPort = buffer.ReadUnsignedShort();
        _nextState = buffer.ReadVarIntFromBuffer();
    }

    public override void WriteToBuffer(IByteBuffer buffer)
    {
        if (_serverAddress == null) {
            return;
        }

        buffer.WriteVarInt(_packetVersion);
        buffer.WriteStringToBuffer(_serverAddress);
        buffer.WriteShort(_serverPort);
        buffer.WriteVarInt(_nextState);
    }

    public override bool HandlePacket(BGameConnection connection)
    {
        if (_serverAddress == null) {
            return false;
        }

        if (EventManager.TriggerEvent<IEventCHandshake>(handshake => handshake.OnCHandshake(_packetVersion, _serverAddress, _serverPort, _nextState), ProtocolVersion) != null) {
            return true;
        }

        connection.ProtocolVersion = (EnumProtocolVersion)_packetVersion;
        connection.State = (EnumConnectionState)_nextState;
        _serverPort = (ushort)connection.Config.ForwardPort;
        var serverAddress = connection.ProtocolVersion switch {
            > EnumProtocolVersion.V1180 and <= EnumProtocolVersion.V1206 => connection.Config.ForwardAddress + "\0FML3\0",
            > EnumProtocolVersion.V1180 => connection.Config.ForwardAddress + "\0FORGE",
            <= EnumProtocolVersion.V1122 => connection.Config.ForwardAddress + "\0FML\0",
            _ => connection.Config.ForwardAddress + "\0FML2\0"
        };
        Log.Information("Protocol {0}, Next state: {1}, Address: {2} > {3}", connection.ProtocolVersion, connection.State, _serverAddress, serverAddress.Replace("\0", "|"));
        _serverAddress = serverAddress;

        // 影子端：接管白端会话的判定已下移到 CPacketLoginStart。
        // 握手阶段只有 nextState，无从知道对面是谁：
        //   1) Status ping（多人列表每几秒一次）nextState=Status，在这里接管会抢占玩家槽位；
        //   2) 白端自己重连时 nextState 同样是 Login —— 若在这里接管，白端会把上一轮白端
        //      留下的上游会话当成"别人的"劫持过来，自己不再走 BecomeWhiteClient，
        //      于是录制缓存永远是空的，白端和玩家两边都进不去服。
        // 真正的判定依据是登录用户名（见 CPacketLoginStart.HandlePacket）。

        return false;
    }
}