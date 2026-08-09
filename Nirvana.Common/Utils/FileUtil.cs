using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace Nirvana.Common.Utils;

public static class FileUtil {
    public static string[] EnumerateFiles(string path, string? fileType = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) {
            return [];
        }

        var searchPattern = string.IsNullOrWhiteSpace(fileType) ? "*" : "*." + fileType.TrimStart('.').ToLowerInvariant();
        return Directory.EnumerateFiles(path, searchPattern, SearchOption.AllDirectories).ToArray();
    }

    /**
     * 计算文件的MD5哈希值
     * @param filePath 文件绝对路径
     * @return 文件的MD5哈希值（小写）
     */
    public static string ComputeMd5FromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
            return string.Empty;
        }

        try {
            using var inputStream = File.OpenRead(path);
            using var mD = MD5.Create();
            return Convert.ToHexString(mD.ComputeHash(inputStream)).ToUpperInvariant();
        } catch (IOException) {
            return string.Empty;
        } catch (UnauthorizedAccessException) {
            return string.Empty;
        }
    }

    public static bool EqualsMd5FromFile(string path, string md5)
    {
        return ComputeMd5FromFile(path).Equals(md5, StringComparison.OrdinalIgnoreCase);
    }

    public static void CleanDirectorySafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) {
            return;
        }

        DeleteDirectorySafe(path);
        Directory.CreateDirectory(path);
    }

    public static void DeleteDirectorySafe(string path)
    {
        if (!Directory.Exists(path)) {
            return;
        }

        // 先递归剥离只读属性：否则只读/被锁文件会导致 Directory.Delete 失败且被下方 catch 静默吞掉，
        // 残留文件在后续 CopyDirectory(overwrite:true) 覆盖时抛 UnauthorizedAccessException。
        try {
            StripReadOnlyRecursive(path);
        } catch { /* best effort */ }

        for (var i = 0; i < 3; i++) {
            try {
                Directory.Delete(path, true);
                return;
            } catch (IOException) {
                Thread.Sleep(200 * (i + 1));
            } catch (UnauthorizedAccessException) {
                Thread.Sleep(200 * (i + 1));
            }
        }
    }

    /// <summary>递归剥离目录及其内容的只读属性（best-effort）。</summary>
    private static void StripReadOnlyRecursive(string path)
    {
        var dir = new DirectoryInfo(path);
        try {
            dir.Attributes &= ~FileAttributes.ReadOnly;
        } catch { /* ignore */ }
        foreach (var file in dir.GetFiles()) {
            try {
                if ((file.Attributes & FileAttributes.ReadOnly) != 0) {
                    file.Attributes &= ~FileAttributes.ReadOnly;
                }
            } catch { /* ignore */ }
        }
        foreach (var sub in dir.GetDirectories()) {
            StripReadOnlyRecursive(sub.FullName);
        }
    }

    /// <summary>
    /// 获取目录下大于指定字节数的文件。
    /// 注意: <paramref name="fileType"/> 是"扩展名"(如 "jar"), 不是通配符。
    /// 传 "*.jar" 会被 <see cref="EnumerateFiles"/> 拼成 "*.*.jar", 导致永远匹配不到任何文件。
    /// </summary>
    public static string[] GetFilesByDirectoryByFileSize(string path, long fileSize, string? fileType = null)
    {
        var files = EnumerateFiles(path, fileType);
        return files.Where(filePath => new FileInfo(filePath).Length > fileSize).ToArray();
    }

    public static bool CopyFileSafe(string sourcePath, string destPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destPath)) {
            return false;
        }

        try {
            var directoryName = Path.GetDirectoryName(destPath);
            if (string.IsNullOrEmpty(directoryName)) {
                return false;
            }

            Directory.CreateDirectory(directoryName);
            File.Copy(sourcePath, destPath, true);
            return true;
        } catch (IOException) {
            return false;
        } catch (UnauthorizedAccessException) {
            return false;
        }
    }

    public static void CopyDirectory(string sourceDir, string destDir, bool overwrite = false)
    {
        // 创建目标目录
        Directory.CreateDirectory(sourceDir); // 防止源目录不存在导致异常
        Directory.CreateDirectory(destDir); // 防止目标目录不存在导致异常

        var dir = new DirectoryInfo(sourceDir);

        // 复制所有文件（带只读剥离 + 退避重试，规避 Defender/进程锁导致的 Access Denied）
        foreach (var file in dir.GetFiles()) {
            var targetFile = Path.Combine(destDir, file.Name);
            CopyFileWithRetry(file.FullName, targetFile, overwrite);
        }

        // 递归复制所有子目录
        foreach (var subDir in dir.GetDirectories()) {
            var targetSubDir = Path.Combine(destDir, subDir.Name);
            CopyDirectory(subDir.FullName, targetSubDir, overwrite);
        }
    }

    /// <summary>
    /// 带韧性的文件复制：复制前剥离目标只读属性，并在遇到 Access Denied / IO 锁时退避重试。
    /// 解决游戏模组 jar 被 Windows Defender 实时扫描锁定、或目标为只读残留文件时，
    /// <c>File.Copy(overwrite:true)</c> 抛出 UnauthorizedAccessException 导致启动失败的问题。
    /// </summary>
    private static void CopyFileWithRetry(string source, string dest, bool overwrite, int retries = 5)
    {
        Exception? last = null;
        for (var i = 0; i < retries; i++) {
            try {
                if (File.Exists(dest)) {
                    var attrs = File.GetAttributes(dest);
                    if ((attrs & FileAttributes.ReadOnly) != 0) {
                        File.SetAttributes(dest, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                File.Copy(source, dest, overwrite);
                return;
            } catch (UnauthorizedAccessException ex) {
                last = ex;
                Log.Warning("[FileUtil] 复制 {Dest} 被拒，第 {N} 次重试：{Msg}", dest, i + 1, ex.Message);
                TryDeleteStale(dest);
                Thread.Sleep(300 * (i + 1));
            } catch (IOException ex) {
                last = ex;
                Log.Warning("[FileUtil] 复制 {Dest} 遇 IO 异常，第 {N} 次重试：{Msg}", dest, i + 1, ex.Message);
                TryDeleteStale(dest);
                Thread.Sleep(300 * (i + 1));
            }
        }
        // 已尽力重试仍失败：剥掉只读后做最后一次尝试，让上层感知真实异常（保持原有崩溃语义）
        if (File.Exists(dest)) {
            try {
                var attrs = File.GetAttributes(dest);
                if ((attrs & FileAttributes.ReadOnly) != 0) {
                    File.SetAttributes(dest, attrs & ~FileAttributes.ReadOnly);
                }
            } catch { /* ignore */ }
        }
        if (last != null) {
            throw last;
        }
    }

    private static void TryDeleteStale(string path)
    {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch { /* ignore */ }
    }

    public static bool DeleteFileSafe(string path)
    {
        try {
            if (!File.Exists(path)) {
                return true;
            }

            File.Delete(path);
            return true;
        } catch (Exception) {
            return false;
        }
    }

    /**
     * 设置文件权限
     * @param filePath 文件路径
     * @param requiredPermissions 所需权限，默认所有权限
     */
    public static void SetUnixFilePermissions(string filePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            return;
        }

        try {
            var processStartInfo = new ProcessStartInfo("chmod", $"755 \"{filePath}\"");
            var process = Process.Start(processStartInfo);
            process?.WaitForExit();
        } catch (Exception e) {
            Log.Warning("警告：使用 chmod 设置 {0} 权限时出错: {1}", filePath, e.Message);
        }
    }

    public static bool IsFileReadable(string filePath)
    {
        try {
            using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fileStream.Length > 0;
        } catch {
            return false;
        }
    }

    public static async Task WriteFileSafelyAsync(string filePath, byte[] buffer)
    {
        var tempFile = filePath + ".tmp";
        try {
            await File.WriteAllBytesAsync(tempFile, buffer);
            if (File.Exists(tempFile) && new FileInfo(tempFile).Length > 0) {
                if (File.Exists(filePath)) {
                    File.Delete(filePath);
                }

                File.Move(tempFile, filePath);
            }
        } catch {
            if (File.Exists(tempFile)) {
                File.Delete(tempFile);
            }

            throw;
        }
    }
}