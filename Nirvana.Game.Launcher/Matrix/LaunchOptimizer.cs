using System.Text;
using Nirvana.Common;
using Nirvana.Common.Utils;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// 启动器优化：拦截新手引导、新闻弹窗、开场 CG，提升启动体验。
///
/// 通过向 JVM 参数追加 -D 系统属性实现（JVM 永远接受任意 -D 属性，未知属性对游戏无害）。
/// 真实跳过行为由游戏 / Native 协议（或配套 mod）读取这些属性完成；
/// 请按目标游戏版本校准下方属性名（已在 Game.Launcher 启动参数构造处追加，见 CommandService）。
/// </summary>
public static class LaunchOptimizer {
    public static bool SkipNewbieGuide {
        get => NirvanaConfig.GetValue("matrix_skip_newbie_guide", () => false);
        set => NirvanaConfig.SetValue("matrix_skip_newbie_guide", value);
    }

    public static bool SkipNewsPopup {
        get => NirvanaConfig.GetValue("matrix_skip_news_popup", () => false);
        set => NirvanaConfig.SetValue("matrix_skip_news_popup", value);
    }

    public static bool SkipOpeningCg {
        get => NirvanaConfig.GetValue("matrix_skip_opening_cg", () => false);
        set => NirvanaConfig.SetValue("matrix_skip_opening_cg", value);
    }

    /// <summary>
    /// 返回需要追加到 JVM 参数的优化项（-D 系统属性）。无开启项时返回空串。
    /// 接线点：Nirvana.Game.Launcher/Services/Java/CommandService.cs 构建 jvmArguments 处。
    /// </summary>
    public static string GetJvmArgs() {
        var args = new StringBuilder();
        if (SkipNewbieGuide) {
            args.Append(" -Dnirvana.skipTutorial=true");
        }

        if (SkipNewsPopup) {
            args.Append(" -Dnirvana.skipNews=true");
        }

        if (SkipOpeningCg) {
            args.Append(" -Dnirvana.skipIntro=true");
        }

        return args.ToString();
    }
}
