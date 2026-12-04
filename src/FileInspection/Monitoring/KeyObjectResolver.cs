using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FileInspection.Native;
using Microsoft.Win32.SafeHandles;

namespace FileInspection.Monitoring;

/// <summary>某一时刻系统中所有已打开的注册表项：项对象地址 → NT 路径。</summary>
/// <param name="TakenUtc">读取句柄表的时间。在此之前发生的关闭事件可能使其中的条目失效。</param>
public sealed record OpenKeySnapshot(DateTime TakenUtc, IReadOnlyDictionary<ulong, string> Names, TimeSpan Duration);

/// <summary>
/// 把 Kernel-Registry 事件中的 KeyObject（内核中注册表项对象的地址）解析为项的 NT 路径。
/// 用于监视开始前就已打开的项：这些项的 OpenKey 事件没有被看到，只能在系统句柄表中
/// 找到持有该对象的句柄，复制到本进程后用 NtQueryKey 查询名称。
///
/// 两种用法：
/// <list type="bullet">
/// <item><see cref="CaptureOpenKeys"/>：监视开始时一次性读取所有已打开项的名称（之后关闭的句柄也能解析）。</item>
/// <item><see cref="TryResolve"/>：遇到未知对象时现查句柄表（只能解析仍然打开着的句柄）。</item>
/// </list>
///
/// 需要管理员权限，并启用 SeDebugPrivilege（新版 Windows 只对有此权限的调用者返回对象地址；
/// 复制服务进程的句柄也需要它）。内核句柄（System 进程）和受保护进程的句柄无法复制，解析不了。
/// <see cref="TryResolve"/> / <see cref="Forget"/> 只在 ETW 回调线程上调用；
/// <see cref="CaptureOpenKeys"/> 使用独立的缓冲区和进程句柄，可以在其他线程上同时运行。
/// </summary>
public sealed class KeyObjectResolver : IKeyNameSource, IDisposable
{
    /// <summary>两次刷新句柄表快照之间的最短间隔：快照一次约几十毫秒，避免频繁刷新拖慢事件处理。</summary>
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(2);

    private const int MaxFailedEntries = 50_000;

    private const int SystemProcessId = 4;

    private readonly int _selfProcessId = Environment.ProcessId;
    private readonly HandleTable _table = new();
    private readonly DuplicatingProcesses _processes;
    private readonly Dictionary<ulong, HandleOwner> _keyHandles = new();
    private readonly HashSet<ulong> _failed = new();
    private readonly Stopwatch _sinceRefresh = new();
    private readonly bool _enteredDebugMode;
    private ushort _keyTypeIndex;

    private KeyObjectResolver(bool enteredDebugMode)
    {
        _enteredDebugMode = enteredDebugMode;
        _processes = new DuplicatingProcesses(_selfProcessId);
    }

    /// <summary>成功从句柄表解析出的对象数（不含 <see cref="CaptureOpenKeys"/>）。</summary>
    public int Resolved { get; private set; }

    /// <summary>刷新句柄表快照的次数（不含 <see cref="CaptureOpenKeys"/>）。</summary>
    public int Snapshots { get; private set; }

    /// <summary>
    /// 创建解析器；当前环境不支持（未提权、拿不到对象地址等）时返回 null，
    /// 此时监视仍然可用，只是监视开始前已打开的项无法解析名称。
    /// </summary>
    public static KeyObjectResolver? TryCreate()
    {
        bool debug = TryEnterDebugMode();
        var resolver = new KeyObjectResolver(debug);
        try
        {
            if (resolver.DetectKeyTypeIndex())
            {
                return resolver;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or OutOfMemoryException or InvalidOperationException)
        {
            // 无法使用句柄表：降级
        }

        resolver.Dispose();
        return null;
    }

    /// <summary>
    /// 读取当前所有已打开的注册表项的名称（通常有几万个，用时零点几秒）。
    /// 读取名称期间句柄可能被关闭、句柄值被复用于别的项，因此最后再取一次句柄表，
    /// 只保留句柄仍指向同一对象的条目。
    /// </summary>
    public OpenKeySnapshot? CaptureOpenKeys()
    {
        var stopwatch = Stopwatch.StartNew();
        using var table = new HandleTable();
        using var processes = new DuplicatingProcesses(_selfProcessId);
        try
        {
            DateTime takenUtc = DateTime.UtcNow;
            var owners = new Dictionary<ulong, HandleOwner>();
            CollectKeyHandles(table, owners);

            var names = new Dictionary<ulong, string>(owners.Count);
            foreach (var (keyObject, owner) in owners)
            {
                if (owner.ProcessId != SystemProcessId && processes.QueryName(owner.ProcessId, owner.Handle) is { } name)
                {
                    names[keyObject] = name;
                }
            }

            var stillOpen = new HashSet<(ulong Object, int ProcessId, ulong Handle)>();
            foreach (var entry in table.Enumerate())
            {
                if (entry.TypeIndex == _keyTypeIndex)
                {
                    stillOpen.Add((entry.Object, entry.ProcessId, entry.Handle));
                }
            }

            foreach (var (keyObject, owner) in owners)
            {
                if (!stillOpen.Contains((keyObject, owner.ProcessId, owner.Handle)))
                {
                    names.Remove(keyObject);
                }
            }

            return new OpenKeySnapshot(takenUtc, names, stopwatch.Elapsed);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>解析对象地址对应的项名称（NT 路径）；找不到或无法查询时返回 null。</summary>
    public string? TryResolve(ulong keyObject)
    {
        if (keyObject == 0 || _failed.Contains(keyObject))
        {
            return null;
        }

        // 快照可能已过期（句柄关闭后句柄值被复用）：超过最短间隔就重新拍一次，保证用于解析的快照足够新
        if (!_sinceRefresh.IsRunning || _sinceRefresh.Elapsed >= MinRefreshInterval)
        {
            Refresh();
        }

        string? name = _keyHandles.TryGetValue(keyObject, out var owner) ? _processes.QueryName(owner.ProcessId, owner.Handle) : null;
        if (name is null)
        {
            if (_failed.Count >= MaxFailedEntries)
            {
                _failed.Clear();
            }

            _failed.Add(keyObject);
            return null;
        }

        Resolved++;
        return name;
    }

    /// <summary>对象地址已被新打开的项复用（看到了 OpenKey/CreateKey 事件），之前的解析失败记录不再适用。</summary>
    public void Forget(ulong keyObject) => _failed.Remove(keyObject);

    public void Dispose()
    {
        _processes.Dispose();
        _table.Dispose();
        if (_enteredDebugMode)
        {
            try
            {
                Process.LeaveDebugMode();
            }
            catch (Exception)
            {
                // 忽略
            }
        }
    }

    private static bool TryEnterDebugMode()
    {
        try
        {
            Process.EnterDebugMode();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>在本进程打开一个已知的项，从快照中找到它，得到"注册表项"对象类型的编号。</summary>
    private bool DetectKeyTypeIndex()
    {
        int error = NativeMethods.RegOpenKeyEx(NativeMethods.HKEY_LOCAL_MACHINE, "SOFTWARE", 0, NativeMethods.KEY_QUERY_VALUE, out var key);
        using (key)
        {
            if (error != NativeMethods.ERROR_SUCCESS)
            {
                return false;
            }

            ulong handle = (ulong)key.DangerousGetHandle();
            foreach (var entry in _table.Enumerate())
            {
                if (entry.ProcessId == _selfProcessId && entry.Handle == handle)
                {
                    // 对象地址为 0：系统不向本进程公开内核地址（缺少 SeDebugPrivilege），无法使用
                    if (entry.Object == 0)
                    {
                        return false;
                    }

                    _keyTypeIndex = entry.TypeIndex;
                    return true;
                }
            }
        }

        return false;
    }

    private void Refresh()
    {
        _keyHandles.Clear();
        _processes.Clear();
        _sinceRefresh.Restart();
        try
        {
            CollectKeyHandles(_table, _keyHandles);
            Snapshots++;
        }
        catch (InvalidOperationException)
        {
            // 查询句柄表失败：本轮无法解析，等下一次刷新
        }
    }

    /// <summary>句柄表中所有注册表项对象及持有它的一个句柄。</summary>
    private void CollectKeyHandles(HandleTable table, Dictionary<ulong, HandleOwner> owners)
    {
        foreach (var entry in table.Enumerate())
        {
            if (entry.TypeIndex != _keyTypeIndex || entry.Object == 0)
            {
                continue;
            }

            // 同一对象可能被多个句柄引用：优先用普通进程的句柄，System 进程中的内核句柄无法复制
            if (!owners.TryGetValue(entry.Object, out var existing) || existing.ProcessId == SystemProcessId)
            {
                owners[entry.Object] = new HandleOwner(entry.ProcessId, entry.Handle);
            }
        }
    }

    private readonly record struct HandleOwner(int ProcessId, ulong Handle);

    private readonly record struct HandleEntry(ulong Object, int ProcessId, ulong Handle, ushort TypeIndex);

    /// <summary>系统句柄表（SystemExtendedHandleInformation）的读取缓冲区。</summary>
    private sealed class HandleTable : IDisposable
    {
        private IntPtr _buffer;
        private int _bufferSize;

        /// <summary>头部 2 个指针（条目数、保留），每个条目 3 个指针 + 16 字节。</summary>
        public IEnumerable<HandleEntry> Enumerate()
        {
            if (_bufferSize == 0)
            {
                Grow(4 << 20);
            }

            while (true)
            {
                int status = NativeMethods.NtQuerySystemInformation(NativeMethods.SystemExtendedHandleInformation, _buffer, _bufferSize, out int needed);
                if (status == NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
                {
                    Grow(Math.Max(_bufferSize * 2, needed + (1 << 20)));
                    continue;
                }

                if (status < 0)
                {
                    throw new InvalidOperationException($"NtQuerySystemInformation 失败：0x{status:X8}");
                }

                int ptr = IntPtr.Size;
                long count = ptr == 8 ? Marshal.ReadInt64(_buffer) : Marshal.ReadInt32(_buffer);
                int entrySize = (3 * ptr) + 16;
                count = Math.Min(count, (_bufferSize - (2 * ptr)) / entrySize);
                for (long i = 0; i < count; i++)
                {
                    IntPtr entry = _buffer + (2 * ptr) + (nint)(i * entrySize);
                    ulong obj = ReadPointer(entry, 0, ptr);
                    ulong pid = ReadPointer(entry, ptr, ptr);
                    ulong handle = ReadPointer(entry, 2 * ptr, ptr);
                    ushort typeIndex = unchecked((ushort)Marshal.ReadInt16(entry, (3 * ptr) + 6));
                    yield return new HandleEntry(obj, (int)pid, handle, typeIndex);
                }

                yield break;
            }
        }

        public void Dispose()
        {
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
                _bufferSize = 0;
            }
        }

        private static ulong ReadPointer(IntPtr baseAddress, int offset, int size) =>
            size == 8 ? unchecked((ulong)Marshal.ReadInt64(baseAddress, offset)) : unchecked((uint)Marshal.ReadInt32(baseAddress, offset));

        private void Grow(int size)
        {
            Dispose();
            _buffer = Marshal.AllocHGlobal(size);
            _bufferSize = size;
        }
    }

    /// <summary>以 PROCESS_DUP_HANDLE 打开的进程（缓存），用于把它们的句柄复制到本进程查询名称。</summary>
    private sealed class DuplicatingProcesses(int selfProcessId) : IDisposable
    {
        private readonly Dictionary<int, SafeProcessHandle?> _handles = new();

        public string? QueryName(int processId, ulong handle)
        {
            if (processId == selfProcessId)
            {
                return QueryKeyName((IntPtr)(long)handle);
            }

            if (!_handles.TryGetValue(processId, out var process))
            {
                var opened = NativeMethods.OpenProcess(NativeMethods.PROCESS_DUP_HANDLE, false, (uint)processId);
                if (opened.IsInvalid)
                {
                    opened.Dispose();
                    opened = null;
                }

                process = opened;
                _handles[processId] = process;
            }

            if (process is null
                || !NativeMethods.DuplicateHandle(process, (IntPtr)(long)handle, NativeMethods.GetCurrentProcess(), out IntPtr duplicate, 0, false, NativeMethods.DUPLICATE_SAME_ACCESS))
            {
                return null;
            }

            try
            {
                return QueryKeyName(duplicate);
            }
            finally
            {
                NativeMethods.CloseHandle(duplicate);
            }
        }

        /// <summary>进程 ID 可能被复用：每次刷新句柄表时清空。</summary>
        public void Clear()
        {
            foreach (var handle in _handles.Values)
            {
                handle?.Dispose();
            }

            _handles.Clear();
        }

        public void Dispose() => Clear();
    }

    /// <summary>NtQueryKey(KeyNameInformation)：ULONG NameLength + WCHAR Name[]，返回完整的 NT 路径。</summary>
    internal static string? QueryKeyName(IntPtr key)
    {
        int size = 1024;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int status = NativeMethods.NtQueryKey(key, NativeMethods.KeyNameInformation, buffer, size, out int needed);
                if (status is NativeMethods.STATUS_BUFFER_OVERFLOW or NativeMethods.STATUS_BUFFER_TOO_SMALL)
                {
                    size = Math.Max(needed, size * 2);
                    continue;
                }

                if (status < 0)
                {
                    return null;
                }

                int length = Marshal.ReadInt32(buffer);
                return Marshal.PtrToStringUni(buffer + 4, length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }
}
