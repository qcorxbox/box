using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Buffers;
using DotNetty.Transport.Bootstrapping;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Sockets;
using Nirvana.Development.Analysis;
using Nirvana.Development.Handlers;
using Nirvana.Development.Manager;
using Nirvana.Development.Packet.Login.Server;
using Nirvana.DevPlugin;
using Nirvana.DevPlugin.Enums;
using Nirvana.DevPlugin.Events.Event;
using Nirvana.DevPlugin.Extensions;
using Nirvana.Common;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Encodings;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Serilog;

namespace Nirvana.Development.Connection;

public class GameConnection : BGameConnection {
    // 录制的是「白端进 Play 之后的全部服务端帧」，回放这些增量才能把玩家客户端的世界状态
    // 追平到接管那一刻。白端在大厅挂机时帧数涨得很快（Heypixel 的 Team 包每秒几十帧），
    // 4096 帧撑不过半分钟就会触顶，之后的更新被静默丢弃 → 玩家拿到的是过期快照。
    // 因此帧数上限放宽，真正的内存护栏交给字节上限。
    private const int MaxPlayInitFrames = 262144;
    private const int MaxPlayInitBytes = 48 * 1024 * 1024;

    private MultithreadEventLoopGroup? _workerGroup;

    // 影子端：本连接是白端（已认证、持有上游）还是骑在白端上游上的玩家客户端
    public bool IsWhiteClient { get; private set; }
    public bool IsPlayerOnWhite { get; private set; }
    private byte[]? _loginSuccessRaw;
    // 录制触顶只警告一次，避免刷屏
    private bool _playInitCapWarned;
    // 玩家本地加密握手用的代理 RSA 私钥 + 校验令牌
    private AsymmetricKeyParameter? _proxyPrivateKey;
    private byte[]? _proxyVerifyToken;
    // 日志标记：避免重复打印"开始实时转发"
    private bool _realtimeForwardLogged;
    // 玩家接管那一刻已录得的 Play 帧数。回放时用它算出「接管后又补录了多少帧」——
    // 这段增量正是旧版本会丢掉的那几秒数据，出日志便于确认窗口确实被堵上了。
    private int _playFramesAtTakeover = -1;
    // 诊断用：统计录制到的每个 packet id 频次，以及回放时被丢弃的网易自定义包首字节 id 集合。
    // 用于排查「玩家端看不到人/元素」时，匹配/房间填充数据究竟走标准包(id<128)还是自定义包(id>=128)。
    private readonly Dictionary<int, int> _recordedIdHist = new();
    private readonly HashSet<int> _replayDroppedCustom = new();
    // 玩家进服后是否已发送欢迎聊天（避免 EnterPlayFromReplay 被重复调用时重复发送）
    private bool _playerWelcomeSent;

    /// <summary>
    /// 【直通模式】是否禁用「录制白端会话 → 玩家端接管回放」这条链路。
    /// 条件：中继模式开启(matrix_relay_mode) 且 matrix_disable_replay_takeover 未被显式关闭。
    ///
    /// 直通模式下玩家端的数据来源改为「注入白端的 MinecraftProxy.dll 在 25565 实时下发」，
    /// 代理侧不再缓存任何帧、也不再做回放拼接——历史上崩玩家端的 transfer / set_entity_data /
    /// set_player_team 等问题绝大多数源自回放缓存与真实状态错位，直通后从根上消失。
    /// </summary>
    private static bool PassthroughOnly {
        get {
            try {
                // 【无影子端模式】整条「录制 → 回放 → 接管」链路直接停用，且不依赖任何注入状态。
                // 无影子端时压根没有白端会话可录，安全阀（matrix_passthrough_require_injection）
                // 那套「没注入就回退录制回放」的逻辑也失去意义——回退过去同样没有数据源，
                // 只会白白吃内存并在玩家进服时走进脆弱的拼接路径。
                if (NirvanaConfig.GetValue("matrix_no_shadow", () => true)) {
                    return true;
                }

                if (!NirvanaConfig.GetValue("matrix_relay_mode", () => true)
                    || !NirvanaConfig.GetValue("matrix_disable_replay_takeover", () => true)) {
                    return false;
                }

                // 关键前置条件：白端必须真的注入成功，直通才有数据源。
                // 否则掐掉录制回放 = 玩家端两头落空（既无 DLL 直供、也无回放数据），
                // 表现为「进服一片空白随即被踢回服务器列表」。此时自动回退到旧的回放链路，
                // 保证「没注入也能玩」；等注入成功后自然切到直通。
                if (!MatrixRuntimeState.WhiteClientInjected
                    && NirvanaConfig.GetValue("matrix_passthrough_require_injection", () => true)) {
                    return false;
                }

                return true;
            } catch {
                return false; // 配置缺失时保持旧行为，避免升级即变更语义
            }
        }
    }

    // 直通模式提示只打一次，避免刷屏
    private static bool _passthroughNoticeLogged;

    public void Prepare() {
        if (_workerGroup != null) {
            Shutdown();
        }

        // 注意：本方法在 ChannelActive（TCP 刚建立）时调用，此时握手包还没到，
        // 无从判断对方是「进服(Login)」还是「服务器列表刷新(Status)」。
        // 曾经在这里直接接管白端会话，结果 MC 多人列表每几秒一次的 Status ping
        // 都会抢占玩家槽位并被就地吞包，导致服务器条目一直显示不可用。
        // 现在一律先建自己的上游，等 CHandshake 读到 nextState==Login 再调
        // TryTakeOverWhiteSession() 切换到白端已认证的上游。
        _workerGroup = new MultithreadEventLoopGroup();
        var bootstrap = new Bootstrap();
        bootstrap.Group(_workerGroup);
        bootstrap.Channel<TcpSocketChannel>();
        bootstrap.Option(ChannelOption.TcpNodelay, true); // 禁用Nagle算法
        bootstrap.Option(ChannelOption.SoKeepalive, true); // 保持连接
        bootstrap.Option(ChannelOption.Allocator, PooledByteBufferAllocator.Default);
        bootstrap.Option(ChannelOption.SoSndbuf, 1048576); // 发送缓冲区大小
        bootstrap.Option(ChannelOption.SoRcvbuf, 1048576); // 接收缓冲区大小
        bootstrap.Option(ChannelOption.WriteBufferHighWaterMark, 1048576); // 发送缓冲区水水位
        bootstrap.Option(ChannelOption.ConnectTimeout, TimeSpan.FromSeconds(30.0)); // 连接超时时间
        bootstrap.Handler(new ActionChannelInitializer<IChannel>(channel => {
            channel.Pipeline.AddLast("splitter", new MessageDeserializer21Bit());
            channel.Pipeline.AddLast("handler", new ClientHandler(this));
            channel.Pipeline.AddLast("pre-encoder", new MessageSerializer21Bit());
            channel.Pipeline.AddLast("encoder", new MessageSerializer());
        }));
        var initialized = false;
        // Config.ForwardAddress = "localhost";
        // Config.ForwardPort = 25577;
        Task.Run(() => {
            EventManager.TriggerEvent<IEventParseAddress>(eventAddress => { eventAddress.OnParseAddress(Config); }, ProtocolVersion);
            var serverChannel = (IPAddress.TryParse(Config.ForwardAddress, out var address) ? bootstrap.ConnectAsync(address, Config.ForwardPort) : bootstrap.ConnectAsync(Config.ForwardAddress, Config.ForwardPort)).ContinueWith(channel => {
                if (!channel.IsFaulted) {
                    return channel.GetAwaiter().GetResult();
                }

                Log.Error(channel.Exception, "Failed to connect to remote server {0}:{1}", Config.ForwardAddress, Config.ForwardPort);
                return null;
            });
            ServerChannel = serverChannel.GetAwaiter().GetResult();
            initialized = true;
        });
        while (!initialized) {
            Thread.Sleep(100);
        }

        if (ServerChannel == null) {
            Shutdown();
        }
    }

    public void OnServerReceived(IByteBuffer buffer) {
        IChannel? target;
        IChannel? mirrorToWhite = null;
        if (IsWhiteClient) {
            // 「录制」与「实时转发」是同一帧的两条互斥去路，必须在同一个临界区内原子决定：
            // 玩家真正进入 Play 之前，下行帧一律录进缓存等待回放；此后不再录制，改走实时转发。
            // 旧代码把两者拆成先后两段各自加锁，于是在两把锁的缝隙里出现两种致命竞态：
            //   1) 玩家接管后、EnterPlayFromReplay（全程持锁）回放完成前到达的帧，
            //      既不满足录制条件也不满足转发条件 —— 直接蒸发；
            //   2) 反过来也可能被录制一次又转发一次 —— 同一帧收到两遍。
            // 丢帧和重帧都会让客户端的计分板/实体状态与服务端错位，典型表现是进服玩几分钟后
            // 收到 set_player_team 的 REMOVE_PLAYER，客户端因为没见过对应的 ADD_PLAYER 而
            // 抛 IllegalStateException("Cannot remove from team ...") 崩溃。
            // 注：Monitor 可重入，CaptureWhiteSessionFrame 内部自带的 lock 不会死锁。
            lock (Config.SessionLock) {
                // 录制白端的会话建立序列（LoginSuccess / Configuration 帧 / Play 初始帧），供玩家客户端接管时回放
                CaptureWhiteSessionFrame(buffer);
                // 玩家只有真正进入 Play 阶段后才接收实时包；在那之前它还在跟代理做本地握手/配置，
                // 这些包已经进了录制缓存，会在玩家阶段就位时按序回放，此处不能提前塞过去
                target = Config.PlayerConnection is { State: EnumConnectionState.Play } ? Config.PlayerClientChannel : null;
                if (target != null && !_realtimeForwardLogged) {
                    Log.Information("[影子端] 白端开始实时转发游戏数据到玩家客户端（同时向白端镜像保活）");
                    _realtimeForwardLogged = true;
                }
            }
            if (target != null) {
                // 关键：同一份下行必须镜像回白端自己。
                // 白端 java 进程若连续约 30 秒收不到任何服务端包，会判定连接超时主动断线重连
                // ——日志里白端反复出现 "Trying Login: 角色名 > 角色名" 正是这么来的。
                // 白端一断，它持有的共享上游随之关闭，骑在上面的玩家立刻跟着掉线。
                mirrorToWhite = ClientChannel;
            } else {
                target = ClientChannel;
            }
        } else {
            // 非白端连接（玩家自己的连接 / 普通代理连接）：内部会按身份直接返回，不参与录制
            CaptureWhiteSessionFrame(buffer);
            target = ClientChannel;
        }
        HandlePacketReceived(buffer, EnumPacketDirection.ClientBound, data => {
            if (mirrorToWhite != null && data is IByteBuffer source) {
                // 必须深拷贝：白端与玩家两条链路的加密密钥不同，共享底层内存会被加密器就地改写，
                // 后写的一方拿到的是已被对方密钥加密过的脏数据。
                mirrorToWhite.WriteAndFlushAsync(source.Copy());
            }
            // 统一收口：仅当目标是玩家客户端时，经 ForwardToPlayer 过滤网易自定义包(id>=128)。
            // 这些包 26.2+VFP 翻译不了，会误当成其它包解码失败并触发 "Too many suspicious packets" 断线。
            // 白端（官方 1.20.6）自己需要它们，上面镜像回白端的那一份照常保留。
            if (target != null && ReferenceEquals(target, Config.PlayerClientChannel)) {
                ForwardToPlayer(data as IByteBuffer, target);
            } else {
                target?.WriteAndFlushAsync(data);
            }
        });
    }

    public void OnClientReceived(IByteBuffer buffer) {
        if (IsPlayerOnWhite && State != EnumConnectionState.Play) {
            // 玩家仍在与代理做本地加密握手 / 配置阶段协商，这些包属于代理与玩家之间的私有会话。
            // 上游白端早已进入 Play，把 LoginStart / LoginAcknowledged / ClientInformation 之类
            // 转发过去会被服务端判定协议错误而直接踢线，因此就地消化、不转发。
            HandlePacketReceived(buffer, EnumPacketDirection.ServerBound, _ => { });
            return;
        }
        if (IsWhiteClient) {
            bool playerOwnsUpstream;
            lock (Config.SessionLock) {
                playerOwnsUpstream = Config.PlayerConnection is { State: EnumConnectionState.Play };
            }
            if (playerOwnsUpstream) {
                // 玩家已接管上游后，白端只是个「被镜像喂包的观众」：
                // 若放它继续上行，服务端会对同一个 KeepAlive 收到两份响应而判协议异常踢线，
                // 白端的移动/视角/聊天也会和玩家互相打架（同一个角色被两个客户端操控）。
                HandlePacketReceived(buffer, EnumPacketDirection.ServerBound, _ => { });
                return;
            }
        }
        HandlePacketReceived(buffer, EnumPacketDirection.ServerBound, data => { ServerChannel?.WriteAndFlushAsync(data); });
    }

    /// <summary>
    /// 当前是否已有一份可复用的白端会话缓存（仅用于日志判读）。
    /// </summary>
    public bool HasCachedWhiteSession {
        get {
            lock (Config.SessionLock) {
                return Config.WhiteUpstreamChannel != null && Config.CachedLoginSuccess != null;
            }
        }
    }

    /// <summary>
    /// 现役白端是否还活着（上游与下游两条链路都在）。
    /// 用于消解「白端掉线重连」与「玩家客户端恰好也用角色名做离线登录」的歧义：
    /// 白端还活着时不可能有第二个白端来重连，那条同名连接必定是玩家。
    /// </summary>
    public bool IsWhiteClientAlive {
        get {
            lock (Config.SessionLock) {
                return Config.WhiteUpstreamChannel is { Active: true }
                       && Config.WhiteClientChannel is { Active: true }
                       && !ReferenceEquals(Config.WhiteClientChannel, ClientChannel);
            }
        }
    }

    /// <summary>
    /// 玩家客户端接管白端已认证的上游会话。只由 CPacketLoginStart 在确认「登录名 != 角色名」
    /// （即对面确实是玩家自定义客户端，而不是 Status ping、也不是白端自己重连）后调用。
    /// 接管后本连接自己刚建立的那条上游会被关闭——它没经过网易 native 认证，留着也进不去。
    /// </summary>
    public bool TryTakeOverWhiteSession() {
        // 【直通模式】拒绝录制回放接管：玩家端的数据应由注入白端的 MinecraftProxy.dll 从 25565 直供。
        // 走到这里说明玩家端连错了端口（连到了 Q盒 自带代理），若放行就会触发
        // 「回放白端游戏初始数据」那条脆弱链路。这里直接拒绝并把正确端口打进日志。
        if (PassthroughOnly) {
            if (!_passthroughNoticeLogged) {
                _passthroughNoticeLogged = true;
                var bridge = 25567;
                try {
                    bridge = NirvanaConfig.GetValue("matrix_relay_bridge_port", () => 25567);
                } catch {
                    // 用默认值
                }
                Log.Warning("[直通] 已启用直通模式（不录制、不回放）。检测到玩家客户端连到了 Q盒 代理端口，" +
                            "此路已禁用；请让玩家端改连 127.0.0.1:{0}（防崩桥，上游为注入白端的 MinecraftProxy.dll 25565）。" +
                            "如需退回旧录制回放链路，把 matrix_disable_replay_takeover 设为 false", bridge);
            }
            return false;
        }

        IChannel? whiteUpstream;
        lock (Config.SessionLock) {
            if (IsWhiteClient || IsPlayerOnWhite) {
                return false; // 白端自己、或已接管过，都不重复处理
            }
            if (Config.WhiteUpstreamChannel == null || Config.CachedLoginSuccess == null) {
                return false; // 白端还没就位，本连接按普通代理连接处理
            }
            // 上游若已断开（白端被踢/掉线/进程退出），缓存下来的是一具尸体：
            // 接管过去玩家会在回放刚结束时立刻断线，而且真正的新白端上线时会因为
            // 「已存在白端会话」而登记不上。这里直接把整份缓存作废，让白端重新建立。
            if (!Config.WhiteUpstreamChannel.Active) {
                Log.Warning("[影子端] 白端上游连接已失效，丢弃缓存会话，等待白端重新就位");
                ResetWhiteSessionLocked();
                return false;
            }
            whiteUpstream = Config.WhiteUpstreamChannel;
            Config.PlayerClientChannel = ClientChannel;
            Config.PlayerConnection = this;
            _playFramesAtTakeover = Config.CachedPlayInitFrames.Count;
        }

        // 换上白端上游前，先把 Prepare() 里为本连接新建的那条独立上游拆掉
        var ownUpstream = ServerChannel;
        ServerChannel = whiteUpstream;
        IsPlayerOnWhite = true;
        if (ownUpstream != null && !ReferenceEquals(ownUpstream, whiteUpstream)) {
            ownUpstream.CloseAsync();
        }
        var ownGroup = _workerGroup;
        _workerGroup = null;
        ownGroup?.ShutdownGracefullyAsync();

        Log.Information("[影子端] 玩家客户端已接管白端已认证上游会话（协议 {0}）", ProtocolVersion);
        return true;
    }

    /// <summary>
    /// 白端被服务端拉回配置阶段（大厅服切小游戏时会反复发生）。服务端会重发整套注册表，
    /// 旧缓存里的上一轮配置帧就此作废——必须清空重录，否则回放时多轮数据首尾相接，
    /// 客户端在 Play 态收到配置阶段的 PluginMessage(id=1)，会按 ADD_ENTITY 解析而崩溃。
    /// </summary>
    public void OnEnterConfigurationPhase() {
        if (IsPlayerOnWhite) {
            return; // 玩家自己的连接不参与录制
        }
        lock (Config.SessionLock) {
            // 玩家正骑在白端上游并用着这份快照时，不要打扰它（否则回放/实时转发中途缓存被改会解析错乱）。
            // 这里只认 PlayerConnection，不再附加 PlayInitSealed 条件：玩家接管后、回放尚未完成
            // （sealed 还是 false）的那几秒里如果白端恰好被拉回配置阶段，旧条件会把玩家正在回放的
            // 缓存整个清空，玩家只能拿到半截数据。等玩家退出后，下一轮 SStartConfiguration 再重录。
            if (Config.PlayerConnection != null) {
                return;
            }
            // 首轮配置且尚未录制任何内容，无需清理
            if (Config.CachedConfigurationFrames.Count == 0 && Config.CachedPlayInitFrames.Count == 0) {
                return;
            }
            Log.Information("[影子端] 白端重新进入配置阶段，丢弃上一轮录制（配置 {0} 帧 / 游戏 {1} 帧）并重新录制",
                Config.CachedConfigurationFrames.Count, Config.CachedPlayInitFrames.Count);
            Config.CachedConfigurationFrames.Clear();
            Config.CachedPlayInitFrames.Clear();
            Config.CachedPlayInitBytes = 0;
            Config.PlayInitSealed = false; // 解除封存，允许重新录制本轮配置/初始帧
            _playInitCapWarned = false;
        }
    }

    // 白端就位：缓存上游 + LoginSuccess，供玩家客户端复用。
    // 白端掉线重连时会再次走到这里，此时必须「换代」——把旧的死上游连同它录下来的
    // 配置帧/初始帧一起丢掉，改登记本连接的新上游，否则玩家接管到的是上一轮的残骸。
    public void BecomeWhiteClient() {
        lock (Config.SessionLock) {
            if (_loginSuccessRaw == null) {
                return;
            }
            if (IsPlayerOnWhite) {
                return; // 玩家连接不会登记成白端（理论上到不了这里，防御性判断）
            }

            var existing = Config.WhiteUpstreamChannel;
            if (existing != null && !ReferenceEquals(existing, ServerChannel)) {
                if (existing.Active && Config.PlayerConnection != null) {
                    // 已有活跃白端正在为在线玩家供数据，本连接不夺权（同一角色多开时才会出现）
                    Log.Warning("[影子端] 已存在活跃白端会话且玩家在线，本连接不登记为白端");
                    return;
                }
                Log.Information("[影子端] 白端换代：丢弃上一轮白端上游与录制缓存（配置 {0} 帧 / 游戏 {1} 帧）",
                    Config.CachedConfigurationFrames.Count, Config.CachedPlayInitFrames.Count);
                if (existing.Active) {
                    existing.CloseAsync();
                }
                ResetWhiteSessionLocked();
            }

            Config.WhiteUpstreamChannel = ServerChannel;
            Config.WhiteClientChannel = ClientChannel;
            Config.CachedLoginSuccess = _loginSuccessRaw;
            IsWhiteClient = true;
            _playInitCapWarned = false;
            Log.Information("[影子端] 白端已就位，上游会话已缓存，等待玩家客户端注入");
        }
    }

    // 作废整份白端会话缓存。调用方必须已持有 Config.SessionLock。
    private void ResetWhiteSessionLocked() {
        Config.WhiteUpstreamChannel = null;
        Config.WhiteClientChannel = null;
        Config.CachedLoginSuccess = null;
        Config.CachedConfigurationFrames.Clear();
        Config.CachedPlayInitFrames.Clear();
        Config.CachedPlayInitBytes = 0;
        Config.PlayInitSealed = false;
        _playInitCapWarned = false;
    }

    // 玩家本地加密握手：代理以服务端身份与玩家协商密钥（玩家仍走标准 MC 加密，
    // 但密钥由代理本地生成，之后玩家流量用白端上游密钥重加密后转发）
    public void BeginLocalEncryptionHandshake() {
        var gen = new RsaKeyPairGenerator();
        gen.Init(new KeyGenerationParameters(new SecureRandom(), 1024));
        var kp = gen.GenerateKeyPair();
        _proxyPrivateKey = kp.Private;
        _proxyVerifyToken = new byte[4];
        new SecureRandom().NextBytes(_proxyVerifyToken);
        var publicKeyDer = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo((RsaKeyParameters)kp.Public).GetDerEncoded();
        var req = new SPacketEncryptionRequest {
            ServerId = "",
            PublicKey = publicKeyDer,
            VerifyToken = _proxyVerifyToken,
            // 代理自己就是"服务端"，玩家不需要再去 Mojang 会话服务器验证
            ShouldAuthenticate = false
        };
        req.PacketId = SPacketEncryptionRequest.RegisterPacket.PacketId;
        // 必须显式带上协议版本：1.20.5+ 的 EncryptionRequest 末尾多一个 shouldAuthenticate 布尔，
        // 不设版本会按默认值写成旧格式，客户端侧 ViaVersion 回译时会在第 4 个字段处解析崩溃
        req.ProtocolVersion = ProtocolVersion;
        ClientChannel?.WriteAndFlushAsync(req);
        Log.Information("[影子端] 已向玩家客户端发起本地加密握手（协议 {0}）", ProtocolVersion);
    }

    // 玩家 EncryptionResponse：用代理私钥解密共享密钥，启用玩家侧加密，回放白端 LoginSuccess
    public void CompleteLocalEncryptionHandshake(byte[] secretEnc, byte[] tokenEnc) {
        if (_proxyPrivateKey == null || ClientChannel == null) {
            return;
        }
        try {
            var pkcs1 = new Pkcs1Encoding(new RsaEngine());
            pkcs1.Init(false, _proxyPrivateKey);
            var secret = pkcs1.ProcessBlock(secretEnc, 0, secretEnc.Length);
            EnableEncryption(ClientChannel, secret);
            Log.Information("[影子端] 玩家本地加密已启用");
            byte[]? login = null;
            lock (Config.SessionLock) { login = Config.CachedLoginSuccess; }
            if (login != null) {
                ClientChannel?.WriteAndFlushAsync(Unpooled.WrappedBuffer(login));
                if (ProtocolVersion > EnumProtocolVersion.V1200) {
                    // 1.20.2+ 在 LoginSuccess 之后新增了 Configuration 阶段：必须停在 Login 态，
                    // 等玩家回 LoginAcknowledged 再回放配置数据，直接跳 Play 客户端会永远卡住
                    Log.Information("[影子端] 已回放白端 LoginSuccess，等待玩家 LoginAcknowledged 进入配置阶段");
                } else {
                    State = EnumConnectionState.Play;
                    Log.Information("[影子端] 已回放白端 LoginSuccess，玩家直接进入游戏（1.20.1 及以下无配置阶段）");
                }
            }
        } catch (Exception ex) {
            Log.Error(ex, "[影子端] 玩家本地加密握手失败");
        }
    }

    // 玩家发来 LoginAcknowledged 后调用：把白端在 Configuration 阶段收到的服务端帧原样回放。
    // 这些帧包含注册表数据（维度/生物群系/聊天类型）与标签，服务端不会为第二个连接重发。
    public void ReplayConfigurationPhase() {
        byte[][] frames;
        lock (Config.SessionLock) { frames = Config.CachedConfigurationFrames.ToArray(); }
        var hasFinish = frames.Length > 0 && frames[^1].Length >= 1 && frames[^1][0] == 3;
        Log.Information("[影子端] 准备向玩家回放白端配置阶段数据，已录制 {0} 帧，末帧 id={1}",
            frames.Length, frames.Length > 0 ? frames[^1][0] : -1);
        if (frames.Length > 0) {
            Log.Information("[影子端] 配置帧 id 序列：{0}", DescribeFrameIds(frames, 48));
        }
        foreach (var frame in frames) {
            // 统一收口：配置阶段回放原先未过滤自定义包，会导致匹配局进服即崩。此处一并按白名单过滤。
            ForwardToPlayerFrame(frame, ClientChannel);
        }

        // 兜底：录制里若没有 FinishConfiguration（id=3），玩家会一直停在配置阶段，这里补一帧收尾
        if (!hasFinish) {
            ClientChannel?.WriteAndFlushAsync(Unpooled.WrappedBuffer(new byte[] { 3 }));
            Log.Warning("[影子端] 白端配置帧中未见 FinishConfiguration，已补发收尾帧（共回放 {0} 帧）", frames.Length);
        } else {
            Log.Information("[影子端] 已向玩家回放白端配置阶段数据，共 {0} 帧", frames.Length);
        }
    }

    // 玩家确认配置完成后调用：回放白端进入 Play 后的初始帧（JoinGame、区块、位置同步等），
    // 全部写出后才把状态切到 Play，避免回放帧与上游实时帧交错导致客户端解析错乱。
    public void EnterPlayFromReplay() {
        lock (Config.SessionLock) {
            var frames = Config.CachedPlayInitFrames;
            if (frames.Count > 0) {
                var firstId = frames[0].Length > 0 ? frames[0][0] : -1;
                var lastId = frames[^1].Length > 0 ? frames[^1][0] : -1;
                Log.Information("[影子端] 准备向玩家回放白端游戏初始数据，已录制 {0} 帧 / {1:F1} MB，首帧 id={2}，末帧 id={3}",
                    frames.Count, Config.CachedPlayInitBytes / 1048576.0, firstId, lastId);
                Log.Information("[影子端] 游戏初始帧 id 序列（前 48 帧）：{0}", DescribeFrameIds(frames, 48));
            } else {
                Log.Warning("[影子端] 白端游戏初始数据帧列表为空，玩家将直接进入实时转发阶段");
            }
            var customDropped = 0;
            foreach (var frame in frames) {
                // 统一收口：网易自定义 clientbound 包（packet id >= 128）白端（官方 1.20.6）需要，
                // 但玩家的 26.2+VFP 无法翻译、会误当其它包解码失败断线。回放给玩家时按白名单过滤放行。
                int id = ReadFrameId(frame);
                bool drop = ShouldDropForPlayer(id);
                RecordPlayerForward(id, drop);
                if (drop) {
                    int ch = id >= 128 && frame.Length > 0 ? frame[0] : id;
                    _replayDroppedCustom.Add(ch);
                    customDropped++;
                    continue;
                }
                ClientChannel?.WriteAndFlushAsync(Unpooled.WrappedBuffer(frame));
            }
            if (customDropped > 0) {
                var ids = new List<int>(_replayDroppedCustom);
                ids.Sort();
                Log.Information("[影子端] 回放时跳过 {0} 个网易自定义包（玩家端 VFP 无法翻译，已按白端逻辑保留）。被丢弃包首字节id集合: {1}",
                    customDropped, string.Join(",", ids));
            }
            // 诊断：回放帧中各 packet id 频次（Top 25），用于判断「匹配/房间填充」数据走标准包(id<128)还是被丢弃的自定义包(id>=128)
            var entries = new List<KeyValuePair<int, int>>(_recordedIdHist);
            entries.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < Math.Min(entries.Count, 25); i++) {
                sb.Append(" id=").Append(entries[i].Key).Append(":").Append(entries[i].Value);
            }
            Log.Information("[影子端] 回放帧 packet id 频次 Top25: {0}", sb.ToString());
            Log.Information("[影子端] 已向玩家回放白端游戏初始数据，共 {0} 帧 / {1:F1} MB", frames.Count, Config.CachedPlayInitBytes / 1048576.0);
            if (_playFramesAtTakeover >= 0) {
                // 这批增量就是玩家「接管后 → 回放前」这段时间白端收到的帧。旧版本在这里停录，
                // 导致它们既不回放也不转发而永久丢失，玩家世界状态从一开始就缺一截。
                Log.Information("[影子端] 其中接管后补录 {0} 帧（旧版本会在此丢失，导致计分板/实体状态错位）",
                    frames.Count - _playFramesAtTakeover);
            }
            Config.PlayInitSealed = true;
            // 在同一把锁内切状态：此后白端的 OnServerReceived 会改走实时转发而不再录制，无缝衔接
            State = EnumConnectionState.Play;
        }

        // 玩家进服欢迎：不再向玩家端注入（注入会被网易反作弊判定为外挂秒封），
        // 改为由代理侧直接下发一条 ClientboundSystemChatPacket 显示在聊天栏（1.20.6 协议，id 0x73）。
        if (IsPlayerOnWhite && !_playerWelcomeSent) {
            _playerWelcomeSent = true;
            SendPlayerWelcomeChat("欢迎使用Q盒");
        }
    }

    /// <summary>
    /// 向玩家客户端下发 1.20.6 ClientboundSystemChatPacket（play 态 clientbound id = 0x73 = 115）。
    /// 内容为 NBT 组件 {text: message}，overlay=false（普通聊天栏显示）。
    /// 注意：不能用 Nirvana.Chat.PacketTools.SendGameMessage——它在 >= V1200 分支写死的是 1.20.1 的
    /// id 108 + JSON 字符串格式，对 1.20.6 连接是错误包（玩家端 VFP 会当未知包丢弃/报错）。
    /// 且 Nirvana.Chat 已依赖 Nirvana.Development，反向引用会形成循环依赖，故在此手写。
    /// </summary>
    private void SendPlayerWelcomeChat(string message) {
        var channel = ClientChannel;
        if (channel == null) {
            return;
        }
        try {
            var buf = Unpooled.Buffer();
            buf.WriteVarInt(115);          // ClientboundSystemChatPacket id (1.20.6)
            buf.WriteByte(0x0A);           // TAG_Compound
            WriteNbtUtf(buf, "");          // 根标签名（空）
            buf.WriteByte(0x08);           // TAG_String
            WriteNbtUtf(buf, "text");      // 字段名
            WriteNbtUtf(buf, message);     // 字段值
            buf.WriteByte(0x00);           // TAG_End
            buf.WriteBoolean(false);       // overlay = false（普通聊天栏）
            channel.WriteAndFlushAsync(buf);
            Log.Information("[影子端] 已向玩家客户端发送欢迎聊天：{0}", message);
        } catch (Exception ex) {
            Log.Warning("[影子端] 发送玩家欢迎聊天失败（已忽略）：{0}", ex.Message);
        }
    }

    // Minecraft NBT TAG_String 写入：2 字节大端长度 + UTF-8 字节（BMP 字符下与 modified UTF-8 等价）。
    private static void WriteNbtUtf(IByteBuffer buf, string s) {
        var bytes = Encoding.UTF8.GetBytes(s);
        buf.WriteShort(bytes.Length);
        buf.WriteBytes(bytes);
    }

    public void Shutdown() {
        if (IsWhiteClient) {
            lock (Config.SessionLock) {
                // 只有「本连接就是当前登记在册的白端」才有资格清理会话。
                // 白端换代时旧连接随后也会 Shutdown，若不做这层校验，它会把新白端
                // 刚登记好的上游与缓存一并抹掉，玩家再进来就永远等不到白端就位。
                if (ReferenceEquals(Config.WhiteUpstreamChannel, ServerChannel)) {
                    // 若有玩家骑在白端上游上，保留会话交由玩家继续持有；否则连同录制缓存一起清空
                    if (Config.PlayerClientChannel == null) {
                        ResetWhiteSessionLocked();
                    }
                } else {
                    Log.Debug("[影子端] 旧白端连接关闭，当前会话已由新白端接手，跳过缓存清理");
                }
            }
        }

        if (IsPlayerOnWhite) {
            // 玩家退出：把会话交还给白端，注销自己的引用。
            // 关键：这里【不要】清空录制缓存，PlayInitSealed 保持 true。
            // 因为白端进入 Play 后，录制在首次封存时就停止了（之后全是实时转发，
            // 不再写入缓存），所以缓存里存的是「白端刚进服那一刻的初始世界状态」，
            // 它不会随时间变大、也不会过期。下一个玩家连进来应当直接复用这份快照回放，
            // 而不是拿到空缓存。旧逻辑在玩家断开时解封清空，导致紧接着的玩家只拿到 0 帧
            // 配置数据，客户端因收不到注册表而 Failed to load registries 崩溃。
            // 真正需要作废缓存的唯一时机是白端自己重新进入配置阶段（SStartConfiguration，
            // 即大厅服换小游戏），那由 OnEnterConfigurationPhase 负责处理。
            lock (Config.SessionLock) {
                if (ReferenceEquals(Config.PlayerConnection, this)) {
                    Config.PlayerConnection = null;
                    Config.PlayerClientChannel = null;
                }
            }
        }

        EventManager.TriggerEvent<IEventConnectionClosed>(eventClosed => { eventClosed.OnConnectionClosed(); }, ProtocolVersion);
        Log.Debug("Shutting down connection...");
        ClientChannel?.CloseAsync();
        // 上游是白端与玩家共用的同一条连接：本连接是玩家、或白端断开但玩家仍在线时，都不能关闭它
        if (!IsPlayerOnWhite && !(IsWhiteClient && Config.PlayerClientChannel != null)) {
            ServerChannel?.CloseAsync();
        }
        _workerGroup?.ShutdownGracefullyAsync();
    }

    // 录制白端的会话建立序列。玩家客户端接管时服务端不会重发这些数据，必须由代理原样回放。
    private void CaptureWhiteSessionFrame(IByteBuffer buffer) {
        // 【直通模式】不录制：玩家端数据由注入白端的 DLL 在 25565 实时直供，缓存这些帧毫无用处，
        // 反而在长时间挂机时吃掉几百 MB 内存（Play 初始帧缓存上限很大），且触顶后还会打警告刷屏。
        if (PassthroughOnly) {
            return;
        }
        if (IsPlayerOnWhite) {
            return; // 玩家自己的连接不参与录制
        }
        switch (State) {
            case EnumConnectionState.Login:
                // LoginSuccess 只存进本连接的私有字段，此时还不知道自己会不会成为白端
                CaptureLoginSuccess(buffer);
                break;
            case EnumConnectionState.Configuration:
                if (!IsWhiteClient) {
                    return; // 未登记为白端的连接不得污染共享缓存（白端换代期间会同时存在两条）
                }
                // 同 CapturePlayInitFrame：停录信号只认 PlayInitSealed。玩家已接管但还没回放完时
                // （白端刚进服、尚在配置阶段就被注入），配置帧仍必须继续录，否则玩家回放到一半
                // 就断供，客户端收不全注册表直接 Failed to load registries。
                if (Config.PlayInitSealed) {
                    return; // 玩家已在实时转发，白端换小游戏重新配置时不要污染已封存的快照
                }
                lock (Config.SessionLock) {
                    Config.CachedConfigurationFrames.Add(SnapshotFrame(buffer));
                }
                break;
            case EnumConnectionState.Play:
                if (!IsWhiteClient) {
                    return;
                }
                CapturePlayInitFrame(buffer);
                break;
        }
    }

    private void CaptureLoginSuccess(IByteBuffer buffer) {
        if (_loginSuccessRaw != null) {
            return;
        }
        buffer.MarkReaderIndex();
        try {
            var id = buffer.ReadVarIntFromBuffer();
            if (id == 2) { // LoginSuccess clientbound id，1.20.x 全系均为 2
                buffer.ResetReaderIndex();
                var len = buffer.ReadableBytes;
                _loginSuccessRaw = new byte[len];
                buffer.ReadBytes(_loginSuccessRaw);
            }
        } catch {
            // 解析失败时忽略，不影响转发
        } finally {
            buffer.ResetReaderIndex();
        }
    }

    private void CapturePlayInitFrame(IByteBuffer buffer) {
        lock (Config.SessionLock) {
            // 唯一的停录信号是 PlayInitSealed —— 玩家已完成回放并切到实时转发，此后由实时链路供数据。
            // 【切勿】在这里加 "PlayerConnection != null" 停录：玩家从 LoginStart 接管（PlayerConnection
            // 被赋值）到 EnterPlayFromReplay 回放完毕（State 才翻 Play）之间有好几秒，这期间白端仍在
            // 源源不断收服务端下行帧，而玩家尚未进 Play 拿不到实时转发。一旦此时停录，这几秒的帧
            // 就凭空蒸发：玩家的世界从进服第一刻起就缺了一截。大厅服这几秒里通常正好夹着若干
            // set_player_team 的 ADD_PLAYER，缺了它们，之后服务端一发 REMOVE_PLAYER，客户端就会
            // 抛 IllegalStateException("Cannot remove from team ...") 当场崩溃。
            if (Config.PlayInitSealed) {
                return;
            }
            if (Config.CachedPlayInitFrames.Count >= MaxPlayInitFrames || Config.CachedPlayInitBytes >= MaxPlayInitBytes) {
                // 触顶后所有增量都会被丢弃，玩家接管时拿到的是过期世界状态。
                // 这里必须出日志，否则表现为「进服了但实体/计分板全是错的」且无从排查。
                if (!_playInitCapWarned) {
                    _playInitCapWarned = true;
                    Log.Warning("[影子端] 白端游戏初始数据录制已触顶（{0} 帧 / {1:F1} MB），后续更新将被丢弃，玩家接管后世界状态可能过期。建议白端进服后尽快注入。",
                        Config.CachedPlayInitFrames.Count, Config.CachedPlayInitBytes / 1048576.0);
                }
                return;
            }
            var frame = SnapshotFrame(buffer);
            // 诊断：统计录制到的每个 packet id 频次
            int head = frame.Length > 0 ? frame[0] : -1;
            if (_recordedIdHist.TryGetValue(head, out var hc)) _recordedIdHist[head] = hc + 1;
            else _recordedIdHist[head] = 1;
            // collideRule_* 队伍包在实时下行路径被 SaClientboundSetPlayerTeamPacket 拦截丢弃（return true），
            // 玩家端收不到。若原样录进回放帧，玩家就会在「从未被 ADD_PLAYER 加进队伍」的情况下收到
            // REMOVE_PLAYER，抛 IllegalStateException("Cannot remove from team ...") 崩溃。
            // 这里一并过滤，让玩家在「回放」与「实时」两条路径上对 collideRule_* 的处理保持一致（都不可见）。
            // 这些队伍是网易反作弊的碰撞规则，客户端不可见、不影响玩法；白端也一直在实时路径被丢弃且未崩。
            if (IsCollideRuleTeamPacket(frame)) {
                return;
            }
            if (Config.CachedPlayInitFrames.Count == 0) {
                Log.Information("[影子端] 开始录制白端游戏初始数据，首帧 id={0}，长度 {1}", frame.Length > 0 ? frame[0] : -1, frame.Length);
            }
            Config.CachedPlayInitFrames.Add(frame);
            Config.CachedPlayInitBytes += frame.Length;
        }
    }

    // 复制整帧但不移动读指针，避免干扰后续的解析与转发
    private static byte[] SnapshotFrame(IByteBuffer buffer) {
        var bytes = new byte[buffer.ReadableBytes];
        buffer.GetBytes(buffer.ReaderIndex, bytes);
        return bytes;
    }

    // 判断一帧是否为 collideRule_* 计分板队伍包（1.20.6 ClientboundSetPlayerTeamPacket，packet id = 96）。
    // 这些包在实时下行被 SaClientboundSetPlayerTeamPacket 拦截，不能进回放帧，否则玩家会因缺 ADD
    // 而收到孤立 REMOVE 崩溃。仅按队伍名前缀过滤，不影响其它正常队伍。解析失败一律当作非目标包放行。
    private static bool IsCollideRuleTeamPacket(byte[] frame) {
        try {
            var idx = 0;
            int id = 0, shift = 0;
            while (idx < frame.Length) {
                int b = frame[idx++];
                id |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 35) return false;
            }
            if (id != 96) return false; // 非 set_player_team
            int len = 0; shift = 0;
            while (idx < frame.Length) {
                int b = frame[idx++];
                len |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 35) return false;
            }
            if (len <= 0 || len > 64 || idx + len > frame.Length) return false;
            var name = System.Text.Encoding.UTF8.GetString(frame, idx, len);
            return name.StartsWith("collideRule_");
        } catch {
            return false;
        }
    }

    // 判断一帧是否为「网易自定义 clientbound 包」：1.20.6 标准 play 阶段的包 id 都是单字节 VarInt（< 0x80）。
    // packet id 的 VarInt 首字节 >= 0x80 即 id >= 128，属于网易魔改/自定义包，标准 1.20.6 协议根本不含。
    // 这些包白端（官方 1.20.6 客户端）自己需要，但骑在上面的玩家端是 26.2 + ViaFabricPlus 降协议，
    // VFP 只认标准 1.20.6 包，遇到它们会误当成其它标准包（如 animate）去解码，字节对不上就
    // Failed to decode + 累积 "Too many suspicious packets" 断线。白端能正常解析所以不崩。
    // 因此转发/回放给玩家时应当丢弃这些包（镜像回白端的那一份保留），与 collideRule_* 同理。
    private static bool IsCustomNeteasePlayPacket(byte[] frame) {
        var id = ReadFrameId(frame);
        return id >= 128;
    }

    // ===== 玩家端自定义包统一过滤（方案A：可配置白名单） =====
    // 网易自定义 clientbound 包（packet id >= 128）玩家端 26.2+VFP 无法翻译，会误当其它包解码失败断线。
    // 所有「写向玩家客户端」的出口（实时转发 / Play 回放 / 配置回放）都必须经此收口，杜绝任何路径泄漏。
    // 默认空白名单 = 全部丢弃（与历史行为一致：房间为空但稳定不崩）；把携带房间/玩家数据的少数 id 加入
    // nirvanaAccount.json 的 matrix_custom_packet_whitelist（逗号分隔，如 "130,131"）即可放行。
    private static readonly HashSet<int> CustomWhitelist = new();
    private static bool _whitelistLoaded;
    private static readonly object WhitelistLock = new();
    private static void EnsureWhitelistLoaded() {
        if (_whitelistLoaded) return;
        lock (WhitelistLock) {
            if (_whitelistLoaded) return;
            try {
                var raw = NirvanaConfig.GetValue<string>("matrix_custom_packet_whitelist");
                if (!string.IsNullOrWhiteSpace(raw)) {
                    foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                        if (int.TryParse(part.Trim(), out var id) && id >= 128) CustomWhitelist.Add(id);
                    }
                }
            } catch {
                // 配置缺失/解析失败时视为空白名单，保持「默认全部丢弃」的稳定行为
            }
            _whitelistLoaded = true;
        }
    }
    // 该帧是否应当丢弃（发给玩家端时）：标准包(id<128)一律放行；自定义包(id>=128)仅白名单内放行；
    // matrix_custom_packet_forward_all=true 或 matrix_relay_mode=true 时全量放行（中继模式 + 原生玩家端）。
    private static bool ShouldDropForPlayer(int id) {
        if (NirvanaConfig.GetValue("matrix_custom_packet_forward_all", () => false)
            || NirvanaConfig.GetValue("matrix_relay_mode", () => true)) {
            return false; // 全量转发：中继模式下原生玩家端能解码自定义包，不再丢弃任何包
        }
        if (id < 128) return false;
        EnsureWhitelistLoaded();
        return !CustomWhitelist.Contains(id);
    }
    // 从 IByteBuffer 当前读指针处解析 VarInt packet id（不移动读指针）
    private static int ReadVarIntId(IByteBuffer buf) {
        var idx = buf.ReaderIndex;
        var end = buf.WriterIndex;
        int value = 0, shift = 0;
        for (int i = 0; i < 5 && idx + i < end; i++) {
            int b = buf.GetByte(idx + i);
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return value;
    }

    // ===== 玩家端下行诊断：捕获泄漏的自定义包 id / 统计转发频次，供定位白名单 =====
    private static readonly Dictionary<int, int> PlayerFwdHist = new();
    private static readonly HashSet<int> PlayerDroppedCustom = new();
    private static long _playerPacketCount;
    private static readonly object PlayerDiagLock = new();
    private static void RecordPlayerForward(int id, bool dropped) {
        lock (PlayerDiagLock) {
            if (dropped) PlayerDroppedCustom.Add(id);
            else {
                PlayerFwdHist.TryGetValue(id, out var c);
                PlayerFwdHist[id] = c + 1;
            }
            _playerPacketCount++;
            if (_playerPacketCount % 2000 == 0) DumpPlayerDiag();
        }
    }
    private static void DumpPlayerDiag() {
        List<KeyValuePair<int, int>> hist;
        List<int> dropped;
        lock (PlayerDiagLock) {
            hist = new List<KeyValuePair<int, int>>(PlayerFwdHist);
            dropped = new List<int>(PlayerDroppedCustom);
        }
        hist.Sort((a, b) => b.Value.CompareTo(a.Value));
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Min(hist.Count, 25); i++)
            sb.Append(" id=").Append(hist[i].Key).Append(":").Append(hist[i].Value);
        dropped.Sort();
        Log.Information("[影子端][玩家下行诊断] 转发 packet id 频次 Top25:{0} | 被丢弃自定义包id集合:{1}",
            sb.ToString(), string.Join(",", dropped));
    }
    // 统一收口：写向玩家客户端的单帧（IByteBuffer，来自实时转发）。自定义包按白名单过滤。
    private static void ForwardToPlayer(IByteBuffer data, IChannel? player) {
        if (player == null || data is not IByteBuffer buf || buf.ReadableBytes == 0) return;
        int id = ReadVarIntId(buf);
        bool drop = ShouldDropForPlayer(id);
        RecordPlayerForward(id, drop);
        if (drop) return;
        player.WriteAndFlushAsync(data);
    }
    // 统一收口：写向玩家客户端的整帧（byte[]，来自回放）。自定义包按白名单过滤。
    private static void ForwardToPlayerFrame(byte[] frame, IChannel? player) {
        if (player == null || frame.Length == 0) return;
        int id = ReadFrameId(frame);
        bool drop = ShouldDropForPlayer(id);
        RecordPlayerForward(id, drop);
        if (drop) return;
        player.WriteAndFlushAsync(Unpooled.WrappedBuffer(frame));
    }

    // 把回放帧列表压成 "id×重复次数" 的紧凑串写进日志。排查时一眼就能看出
    // JoinGame(0x2B) 在不在、有没有把配置阶段的包混进 Play 列表，而不必去抓包。
    private static string DescribeFrameIds(IReadOnlyList<byte[]> frames, int limit) {
        var builder = new StringBuilder();
        var count = Math.Min(frames.Count, limit);
        var lastId = int.MinValue;
        var repeat = 0;
        for (var i = 0; i < count; i++) {
            var id = ReadFrameId(frames[i]);
            if (id == lastId) {
                repeat++;
                continue;
            }
            AppendRun(builder, lastId, repeat);
            lastId = id;
            repeat = 1;
        }
        AppendRun(builder, lastId, repeat);
        if (frames.Count > count) {
            builder.Append(" …(共 ").Append(frames.Count).Append(" 帧)");
        }
        return builder.ToString();

        static void AppendRun(StringBuilder builder, int id, int repeat) {
            if (repeat <= 0) {
                return;
            }
            if (builder.Length > 0) {
                builder.Append(", ");
            }
            builder.Append("0x").Append(id.ToString("X2"));
            if (repeat > 1) {
                builder.Append('x').Append(repeat);
            }
        }
    }

    // 帧首部是 VarInt 形式的 packet id，不能简单取 frame[0]（id >= 128 时会读错）
    private static int ReadFrameId(byte[] frame) {
        var value = 0;
        var shift = 0;
        foreach (var b in frame) {
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) {
                return value;
            }
            shift += 7;
            if (shift >= 32) {
                break;
            }
        }
        return -1;
    }

    private void HandlePacketReceived(IByteBuffer buffer, EnumPacketDirection direction, Action<object> onRedirect) {
        buffer.MarkReaderIndex();
        var id = buffer.ReadVarIntFromBuffer();

        var packet = PacketManager.TriggerEvent(iPacket => {
            try {
                // Log.Information("Handle[{0}.{1}]: {2}[{3}]", direction, State, iPacket.GetType().Name, id);
                iPacket.PacketId = id;
                iPacket.ProtocolVersion = ProtocolVersion;
                iPacket.ReadFromBuffer(this, buffer);
            } catch (Exception exception) {
                Log.Error(exception, "Cannot read packet from buffer, direction: {0}, Id: {1}, ProtocolVersion: {2}", direction, id, ProtocolVersion);
                throw;
            }

            try {
                if (iPacket.HandlePacket(this)) {
                    return true;
                }
            } catch (Exception exception) {
                Log.Error(exception, "Cannot handle packet, direction: {0}, Id: {1}, ProtocolVersion: {2}", direction, id, ProtocolVersion);
                throw;
            }

            try {
                buffer.Clear();
                buffer.WriteVarInt(id);
                iPacket.WriteToBuffer(buffer);
                // 关键：重新序列化后必须保持 readerIndex = 0。
                // 下游 MessageSerializer21Bit 按 (writerIndex - readerIndex) 计算长度并从 readerIndex 拷贝字节，
                // 若 readerIndex 被推进到包体首字节（旧代码末尾有个 ReadVarIntFromBuffer 把它推到 1），
                // 首字节的 packet id 会被丢掉，玩家端按错位边界解码 → 后续任意包（如 animate）报
                // IndexOutOfBounds 崩溃。Clear() 后 readerIndex 本就是 0，切勿再 ReadVarIntFromBuffer 推进它。
            } catch (Exception exception) {
                Log.Error(exception, "Cannot write packet to buffer, direction: {0}, Id: {1}, ProtocolVersion: {2}", direction, id, ProtocolVersion);
                throw;
            }

            return false;
        }, State, direction, id, ProtocolVersion, Config.GameId);

        if (packet == null) {
            // Log.Information("Handle[{0}.{1}]: {2}", direction, State, id);
            buffer.ResetReaderIndex();
            onRedirect(buffer);
        }
    }

    public static void EnableCompression(IChannel channel, int threshold) {
        if (threshold < 0) {
            if (channel.Pipeline.Get("decompress") is NettyCompressionDecoder) {
                channel.Pipeline.Remove("decompress");
            }

            if (channel.Pipeline.Get("compress") is NettyCompressionEncoder) {
                channel.Pipeline.Remove("compress");
            }
        } else {
            if (channel.Pipeline.Get("decompress") is NettyCompressionDecoder nettyCompressionDecoder) {
                nettyCompressionDecoder.Threshold = threshold;
            } else {
                channel.Pipeline.AddAfter("splitter", "decompress", new NettyCompressionDecoder(threshold));
            }

            if (channel.Pipeline.Get("compress") is NettyCompressionEncoder nettyCompressionEncoder) {
                nettyCompressionEncoder.Threshold = threshold;
            } else {
                channel.Pipeline.AddBefore("encoder", "compress", new NettyCompressionEncoder(threshold));
            }
        }
    }

    public static void EnableEncryption(IChannel channel, byte[] secretKey) {
        channel.Pipeline.AddBefore("splitter", "decrypt", new NettyEncryptionDecoder(secretKey));
        channel.Pipeline.AddBefore("pre-encoder", "encrypt", new NettyEncryptionEncoder(secretKey));
    }
}
