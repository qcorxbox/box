using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Downloader;
using Nirvana.Common.Utils.Progress;
using Serilog;

namespace Nirvana.Game.Launcher.Utils;

public static class DownloadUtil {
    /// <summary>
    /// 按目标文件路径做信号量锁，防止多线程/重试风暴并发下载同一文件导致
    /// <c>.download</c> 临时文件句柄冲突（<c>IOException: being used by another process</c>）。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new();

    /// <summary>
    /// 清理上次下载失败遗留的 <c>.download</c> 临时文件。
    /// Downloader 库在 <see cref="DownloadService.ProvideDownloadOnFile"/> 中会尝试
    /// <c>DeleteFile(.download)</c>，若文件仍被前一实例持有则抛 IOException。
    /// 这里在获取信号量后、启动新下载前先尝试清理，最多重试 3 次。
    /// </summary>
    private static async Task CleanupDownloadTempFile(string destinationPath)
    {
        var tempFile = destinationPath + ".download";
        for (var i = 0; i < 3; i++) {
            if (!File.Exists(tempFile)) {
                return;
            }

            try {
                File.Delete(tempFile);
                return;
            } catch (IOException) {
                // 文件仍被占用，等待后重试
                await Task.Delay(500 * (i + 1));
            } catch (UnauthorizedAccessException) {
                await Task.Delay(500 * (i + 1));
            }
        }

        Log.Warning("Failed to clean up download temp file after retries: {0}", tempFile);
    }

    public static async Task<bool> DownloadAsync(string url, string destinationPath, Action<double>? downloadProgress = null)
    {
        // 按文件路径加锁：同一文件的下载请求串行执行，避免并发 .download 句柄冲突
        var semaphore = _fileLocks.GetOrAdd(destinationPath, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();
        try {
            // 清理上次失败遗留的 .download 临时文件
            await CleanupDownloadTempFile(destinationPath);

            if (url.Contains("netease.com")) {
                Log.Information("Downloading \"{0}\" from {1}", destinationPath, url);
            }

            var tcs = new TaskCompletionSource<bool>();

            var downloadOpt = new DownloadConfiguration {
                EnableAutoResumeDownload = true
            };

            var downloader = new DownloadService(downloadOpt);

            var lastPercentage = -1.0;

            // 注册进度更新事件
            downloader.DownloadProgressChanged += (_, e) => {
                if (Math.Abs(e.ProgressPercentage - lastPercentage) < 0.1) {
                    return;
                }

                lastPercentage = e.ProgressPercentage;
                downloadProgress?.Invoke(e.ProgressPercentage);
            };

            downloader.DownloadFileCompleted += (_, e) => {
                if (e.Error != null) {
                    Log.Error("Download failed for {0}\n{1}", url, e.Error);
                    tcs.TrySetException(e.Error);
                } else if (e.Cancelled) {
                    Log.Information("Download canceled: {0}", url);
                    tcs.TrySetCanceled();
                } else {
                    tcs.TrySetResult(true);
                }
            };

            try {
                await downloader.DownloadFileTaskAsync(url, destinationPath);
                return await tcs.Task;
            } finally {
                // 确保 DownloadService 完全释放文件句柄后再放行下一个等待者
                try {
                    await downloader.DisposeAsync();
                } catch {
                    // 忽略释放异常
                }

                await Task.Delay(300);
            }
        } catch (TaskCanceledException) {
            Log.Information("Download canceled: {0}", url);
            throw;
        } catch (Exception ex) {
            Log.Error("Download failed for {0}\n{1}", url, ex);
            throw;
        } finally {
            semaphore.Release();
        }
    }

    /**
     * 更新文件
     * @param url 下载地址
     * @param path 保存路径
     * @param name 下载名称
     */
    public static async Task DownloadAsync(string url, string path, string name, SyncCallback<SyncProgressBarUtil.ProgressReport>? progress = null)
    {
        var uiProgress = SyncCallback.Create(progress);
        await DownloadAsync(url, path, dp => {
            uiProgress.Report(new SyncProgressBarUtil.ProgressReport {
                Percent = dp,
                Message = $"Downloading {name}"
            });
        });
    }
}