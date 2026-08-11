namespace Nirvana.Common;

/// <summary>
/// Matrix / 中继链路的进程内运行时状态。
///
/// 存在的理由：注入器住在 <c>Nirvana.Game.Launcher</c>，而判断「玩家端该走直通还是走录制回放」
/// 的代码住在 <c>Nirvana.Development</c>，两者互不引用。直接互引会形成循环依赖，
/// 因此把这几个跨模块共享的开关抬到两边都引用的 <c>Nirvana.Common</c> 里。
///
/// 全部为进程内状态，不落盘 —— 重启 Q盒 即复位，符合「注入本来就得重做一次」的语义。
/// </summary>
public static class MatrixRuntimeState {
    /// <summary>
    /// 白端是否已成功注入 MinecraftProxy.dll。
    ///
    /// 只有它为 true 时，直通模式才真正生效（玩家端数据由白端内的 DLL 从 25565 直供）。
    /// 若白端还没注入就把录制回放链路掐掉，玩家端会既没有直通数据、也没有回放数据，
    /// 表现为「进服后一片空白然后被踢回服务器列表」—— 这正是 installer15 实测踩到的坑。
    /// </summary>
    public static volatile bool WhiteClientInjected;

    /// <summary>已成功注入的白端 PID（-1 表示尚未注入）。</summary>
    public static volatile int InjectedWhitePid = -1;

    /// <summary>自定义客户端是否已成功注入（仅用于状态展示与日志，不参与链路判定）。</summary>
    public static volatile bool CustomClientInjected;

    /// <summary>标记白端注入成功。</summary>
    public static void MarkWhiteInjected(int pid) {
        InjectedWhitePid = pid;
        WhiteClientInjected = true;
    }

    /// <summary>复位（白端退出时调用）。</summary>
    public static void ResetWhite() {
        WhiteClientInjected = false;
        InjectedWhitePid = -1;
    }
}
