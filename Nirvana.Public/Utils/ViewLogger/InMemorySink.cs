using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Serilog.Core;
using Serilog.Events;

namespace Nirvana.Public.Utils.ViewLogger;

public class InMemorySink : ILogEventSink {
    public static readonly InMemorySink Instance = new();

    private readonly ConcurrentBag<string> _logs = [];

    public void Emit(LogEvent logEvent)
    {
        var message = logEvent.RenderMessage();
        _logs.Add($"[{logEvent.Level}] {message}");
    }

    public static IEnumerable<string> GetLogs()
    {
        return Instance._logs.Reverse(); // 倒序输出
    }

    public static void Clear()
    {
        Instance._logs.Clear();
        try {
            if (!Console.IsOutputRedirected) {
                Console.Clear();
            }
        } catch {
            // 无控制台句柄（如作为后台服务/桌面壳启动）时忽略
        }
    }
}