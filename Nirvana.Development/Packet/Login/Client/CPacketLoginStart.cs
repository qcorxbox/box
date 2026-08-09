using System;
using DotNetty.Buffers;
using Nirvana.Development.Connection;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Extensions;
using Nirvana.DevPlugin.Packet;
using Serilog;

namespace Nirvana.Development.Packet.Login.Client;

public class CPacketLoginStart : BPacket {
    public static readonly RegisterPacket RegisterPacket = new(EnumConnectionState.Login, EnumPacketDirection.ServerBound, 0);
    private byte[]? _rawBytes;

    private string? _userName;

    public override void ReadFromBuffer(BGameConnection connection, IByteBuffer buffer)
    {
        _userName = buffer.ReadStringFromBuffer(16);
        _rawBytes = buffer.ReadBytes();
    }

    public override void WriteToBuffer(IByteBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(_userName);
        buffer.WriteStringToBuffer(_userName);
        buffer.WriteBytes(_rawBytes);
    }

    public override bool HandlePacket(BGameConnection connection)
    {
        Log.Information("Trying Login: {0} > {1}", _userName, connection.Config.NickName);
        if (connection is GameConnection gc) {
            // 影子端接管判定必须放在这里：只有读到 LoginStart 才知道对面报的是谁。
            // 白端是 Q盒 自己拉起的网易客户端，它用角色名本身登录（登录名 == NickName）；
            // 玩家自定义客户端用的是自己的离线名（如 qxbb2026），两者必然不同。
            //
            // 白端（含掉线后重连）绝不能接管：它要建立属于自己的、经过网易 native 认证的上游，
            // 再通过 BecomeWhiteClient 把这条上游登记为共享会话。若让它接管上一轮的旧会话，
            // 就会出现日志里那种「Trying Login: A > A」紧跟「玩家客户端已接管白端会话」的自我劫持，
            // 后果是配置帧回放 0 帧、Play 初始帧列表为空，白端和玩家双双卡在加载界面。
            var sameName = string.Equals(_userName, connection.Config.NickName, StringComparison.Ordinal);
            // 同名连接默认按白端处理。唯一的例外：现役白端两条链路都还活着——
            // 白端没掉线就不可能有第二个白端来重连，那这条同名连接只能是玩家
            // （部分启动器会直接拿角色名做离线登录名）。
            var whiteAlive = gc.IsWhiteClientAlive;
            if (!sameName || whiteAlive) {
                gc.TryTakeOverWhiteSession();
            } else if (gc.HasCachedWhiteSession) {
                Log.Information("[影子端] 白端以角色名重新登录（{0}），按白端处理，不接管旧会话", _userName);
            }

            if (gc.IsPlayerOnWhite) {
                // 玩家客户端骑在白端上游上，不与真实服务器做二次认证，
                // 由代理以服务端身份与玩家做本地加密握手（见 GameConnection.BeginLocalEncryptionHandshake）
                gc.BeginLocalEncryptionHandshake();
                return true; // 已处理，不转发到服务器
            }
        }
        _userName = connection.Config.NickName;
        return false;
    }
}