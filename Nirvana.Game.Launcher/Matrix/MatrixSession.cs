using System;
using System.IO;
using System.Text.Json;

namespace Nirvana.Game.Launcher.Matrix;

/// <summary>
/// 曲奇会话：保存最近一次登录归一化后的 <see cref="MatrixCookie"/>，供进程注入 / Native 协议透传使用。
/// 登录流程（<c>AccountMessage.Login</c>）在 4399 / 4399com / 网易邮箱 登录成功后调用 <see cref="SetCurrentCookie"/>，
/// 归一化后的曲奇会被持久化为 Hook DLL 可读取的文件，使"曲奇转换"真正成为可用功能而非孤立工具。
/// </summary>
public static class MatrixSession {
    private static MatrixCookie? _current;
    private static string? _sauthJson; // 最近一次 4399/4399com 登录得到的原始 SAuth JSON（供 MASS 后端编排复制账号）
    private static readonly object _lock = new();

    private const string DataFolder = "QBox";
    private const string MatrixFolder = "matrix";
    private const string CookieFile = "session.cookie";

    /// <summary>最近一次登录归一化的曲奇（null 表示尚未登录或未启用）。</summary>
    public static MatrixCookie? Current {
        get {
            lock (_lock) {
                return _current;
            }
        }
    }

    /// <summary>
    /// 最近一次 4399 / 4399com 登录得到的"原始 SAuth JSON 字符串"（未归一化的那一份）。
    /// 供 <see cref="MassOrchestrator"/> 复制账号进 MASS 的 <c>data/settings.json</c> 使用；
    /// 网易 / 手机登录不走 SAuth 直通，此项为 null（此时 MASS 沿用自身缓存登录）。
    /// </summary>
    public static string? SauthJson {
        get {
            lock (_lock) {
                return _sauthJson;
            }
        }
        set {
            lock (_lock) {
                _sauthJson = value;
            }
        }
    }

    /// <summary>设置当前曲奇会话并持久化为 Hook DLL 可读取的 Cookie 文件（JSON + Cookie 头）。</summary>
    public static void SetCurrentCookie(MatrixCookie cookie) {
        lock (_lock) {
            _current = cookie;
            try {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    DataFolder, MatrixFolder);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, CookieFile);
                var content = JsonSerializer.Serialize(cookie, new JsonSerializerOptions { WriteIndented = false })
                              + "\n"
                              + cookie.ToCookieHeader();
                File.WriteAllText(path, content);
            } catch {
                // 持久化失败不应影响登录主流程
            }
        }
    }

    /// <summary>清空当前曲奇会话。</summary>
    public static void Clear() {
        lock (_lock) {
            _current = null;
            _sauthJson = null;
        }
    }

    /// <summary>读取最近一次持久化的 Cookie 头（供 Hook DLL / 注入桥接读取，无则 null）。</summary>
    public static string? ReadCookieHeader() {
        try {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                DataFolder, MatrixFolder, CookieFile);
            if (!File.Exists(path)) {
                return null;
            }

            var lines = File.ReadAllLines(path);
            return lines.Length >= 2 ? lines[1] : null;
        } catch {
            return null;
        }
    }

    /// <summary>读取最近一次持久化的归一化曲奇 JSON（供调试 / Hook DLL 读取，无则 null）。</summary>
    public static string? ReadCookieJson() {
        try {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                DataFolder, MatrixFolder, CookieFile);
            if (!File.Exists(path)) {
                return null;
            }

            var lines = File.ReadAllLines(path);
            return lines.Length >= 1 ? lines[0] : null;
        } catch {
            return null;
        }
    }
}
