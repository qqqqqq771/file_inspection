using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FileInspection.Native;
using FileInspection.Paths;

namespace FileInspection.Processes;

public sealed record ProcessIdentity(int ProcessId, string Name, string? ImagePath, DateTime? StartTimeUtc);

/// <summary>
/// PID → 进程信息缓存。
/// 启动时枚举现有进程；监视期间根据 Kernel-Process 的 ProcessStart/ProcessStop 事件维护，
/// 这样即使进程创建文件后立即退出，也能得到它的名称。
/// </summary>
public sealed class ProcessCache
{
    public const string UnknownProcessName = "<未知进程>";

    private static readonly TimeSpan ExitedRetention = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<int, Entry> _entries = new();
    private readonly DevicePathResolver _resolver;
    private int _stopsSinceCleanup;

    public ProcessCache(DevicePathResolver resolver) => _resolver = resolver;

    public int Count => _entries.Count;

    public void SeedFromRunningProcesses()
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? fallbackName = null;
                try
                {
                    fallbackName = process.ProcessName;
                }
                catch (InvalidOperationException)
                {
                    // 进程已退出
                }

                var identity = QueryLive(process.Id, fallbackName);
                if (identity is not null)
                {
                    // TryAdd：不覆盖并发收到的 ProcessStart 信息
                    _entries.TryAdd(process.Id, new Entry(identity));
                }
            }
        }
    }

    public void OnProcessStart(int pid, string? ntImagePath, DateTime? createTimeUtc)
    {
        if (string.IsNullOrEmpty(ntImagePath))
        {
            // 事件中没有映像路径：趁进程可能还在运行时直接查询
            var live = QueryLive(pid, fallbackName: null);
            _entries[pid] = new Entry(live is { ImagePath: not null }
                ? live with { StartTimeUtc = createTimeUtc ?? live.StartTimeUtc }
                : new ProcessIdentity(pid, $"pid{pid}", null, createTimeUtc));
            return;
        }

        string imagePath = _resolver.TryToDosPath(ntImagePath) ?? ntImagePath;
        _entries[pid] = new Entry(new ProcessIdentity(pid, Path.GetFileName(imagePath), imagePath, createTimeUtc));
    }

    public void OnProcessStop(int pid, DateTime timeUtc)
    {
        if (_entries.TryGetValue(pid, out var entry))
        {
            entry.ExitedUtc = timeUtc;
        }

        if (Interlocked.Increment(ref _stopsSinceCleanup) >= 200)
        {
            Interlocked.Exchange(ref _stopsSinceCleanup, 0);
            RemoveExitedBefore(timeUtc - ExitedRetention);
        }
    }

    public ProcessIdentity Get(int pid, DateTime eventTimeUtc)
    {
        if (_entries.TryGetValue(pid, out var entry))
        {
            return entry.Identity;
        }

        // 缓存中没有（例如事件丢失）：尝试直接查询，并确认不是 PID 复用后的新进程
        var live = QueryLive(pid, fallbackName: null);
        if (live is not null && (live.StartTimeUtc is null || live.StartTimeUtc <= eventTimeUtc.AddSeconds(1)))
        {
            _entries[pid] = new Entry(live);
            return live;
        }

        var unknown = new ProcessIdentity(pid, UnknownProcessName, null, null);
        _entries[pid] = new Entry(unknown) { ExitedUtc = eventTimeUtc };
        return unknown;
    }

    /// <summary>供测试使用：直接放入一个进程信息。</summary>
    internal void Set(ProcessIdentity identity) => _entries[identity.ProcessId] = new Entry(identity);

    private void RemoveExitedBefore(DateTime thresholdUtc)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value.ExitedUtc is { } exited && exited < thresholdUtc)
            {
                _entries.TryRemove(pair);
            }
        }
    }

    internal static ProcessIdentity? QueryLive(int pid, string? fallbackName)
    {
        switch (pid)
        {
            case 0:
                return new ProcessIdentity(0, "Idle", null, null);
            case 4:
                return new ProcessIdentity(4, "System", null, null);
        }

        using var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle.IsInvalid)
        {
            return fallbackName is null ? null : new ProcessIdentity(pid, fallbackName, null, null);
        }

        string? imagePath = QueryImagePath(handle);
        DateTime? start = null;
        if (NativeMethods.GetProcessTimes(handle, out long creation, out _, out _, out _) && creation > 0)
        {
            start = DateTime.FromFileTimeUtc(creation);
        }

        string name = imagePath is not null ? Path.GetFileName(imagePath) : fallbackName ?? $"pid{pid}";
        return new ProcessIdentity(pid, name, imagePath, start);
    }

    private static string? QueryImagePath(Microsoft.Win32.SafeHandles.SafeProcessHandle handle)
    {
        foreach (int capacity in new[] { 1024, 32768 })
        {
            var buffer = new char[capacity];
            uint size = (uint)buffer.Length;
            if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size))
            {
                return new string(buffer, 0, (int)size);
            }

            if (Marshal.GetLastWin32Error() != NativeMethods.ERROR_INSUFFICIENT_BUFFER)
            {
                return null;
            }
        }

        return null;
    }

    private sealed class Entry(ProcessIdentity identity)
    {
        public ProcessIdentity Identity { get; } = identity;

        public DateTime? ExitedUtc { get; set; }
    }
}
