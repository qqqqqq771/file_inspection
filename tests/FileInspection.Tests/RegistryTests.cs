using System.Text;
using FileInspection.Filtering;
using FileInspection.Models;
using FileInspection.Monitoring;
using FileInspection.Native;
using FileInspection.Paths;
using FileInspection.Processes;
using FileInspection.Verification;

namespace FileInspection.Tests;

/// <summary>注册表监视：事件解析、项名称跟踪、路径转换。</summary>
public class RegistryTests
{
    private const int SelfPid = 9999;
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private const string UserHive = @"\REGISTRY\USER\" + Sid;
    private static readonly DateTime Now = new(2026, 12, 3, 2, 0, 0, DateTimeKind.Utc);

    private readonly ProcessCache _processes = new(new DevicePathResolver(() => []));
    private readonly MonitorFilter _filter = new();
    private readonly FakeKeyNames _fallback = new();

    public RegistryTests()
    {
        _processes.Set(new ProcessIdentity(100, "reg.exe", @"C:\Windows\System32\reg.exe", Now.AddMinutes(-1)));
        _processes.Set(new ProcessIdentity(200, "app.exe", @"C:\Apps\app.exe", Now.AddHours(-1)));
    }

    private RegistryEventMapper CreateMapper() => new(_processes, _filter, SelfPid, Sid, _fallback);

    internal static byte[] KeyOpenPayload(ulong baseObject, ulong keyObject, uint status, uint disposition, string baseName, string relativeName, int pointerSize = 8)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WritePointer(writer, baseObject, pointerSize);
        WritePointer(writer, keyObject, pointerSize);
        writer.Write(status);
        writer.Write(disposition);
        WriteString(writer, baseName);
        WriteString(writer, relativeName);
        writer.Flush();
        return stream.ToArray();
    }

    internal static byte[] ValueSetPayload(ulong keyObject, uint status, uint type, string keyName, string valueName, int pointerSize = 8)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WritePointer(writer, keyObject, pointerSize);
        writer.Write(status);
        writer.Write(type);
        writer.Write(12u); // DataSize
        WriteString(writer, keyName);
        WriteString(writer, valueName);
        writer.Write((ushort)0); // CapturedDataSize
        writer.Write(0u);        // PreviousDataType
        writer.Write(0u);        // PreviousDataSize
        writer.Write((ushort)0); // PreviousDataCapturedSize
        writer.Flush();
        return stream.ToArray();
    }

    private static void WritePointer(BinaryWriter writer, ulong value, int pointerSize)
    {
        if (pointerSize == 8)
        {
            writer.Write(value);
        }
        else
        {
            writer.Write((uint)value);
        }
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        writer.Write(Encoding.Unicode.GetBytes(value));
        writer.Write((ushort)0);
    }

    private static KeyOpenPayload Open(ulong baseObject, ulong keyObject, string relativeName, uint disposition = 2, uint status = 0, string baseName = "")
    {
        Assert.True(RegistryEventPayload.TryParseKeyOpen(KeyOpenPayload(baseObject, keyObject, status, disposition, baseName, relativeName), 8, out var payload));
        return payload;
    }

    private static ValueSetPayload Set(ulong keyObject, string valueName, uint status = 0)
    {
        Assert.True(RegistryEventPayload.TryParseValueSet(ValueSetPayload(keyObject, status, 1, "", valueName), 8, out var payload));
        return payload;
    }

    // ───────────── 事件解析 ─────────────

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public void ParsesKeyOpenPayload(int pointerSize)
    {
        byte[] data = KeyOpenPayload(0x1234, 0xFFFF_E08B_D8F8_F590 & (pointerSize == 8 ? ulong.MaxValue : uint.MaxValue), 0, 1, "", @"Software\FiTest", pointerSize);

        Assert.True(RegistryEventPayload.TryParseKeyOpen(data, pointerSize, out var payload));
        Assert.Equal(0x1234ul, payload.BaseObject);
        Assert.NotEqual(0ul, payload.KeyObject);
        Assert.True(payload.Succeeded);
        Assert.Equal(1u, payload.Disposition);
        Assert.Equal("", payload.BaseName);
        Assert.Equal(@"Software\FiTest", payload.RelativeName);
    }

    [Fact]
    public void ParsesValueSetPayload()
    {
        Assert.True(RegistryEventPayload.TryParseValueSet(ValueSetPayload(0x55, 0, 4, "", "Num"), 8, out var payload));
        Assert.Equal(0x55ul, payload.KeyObject);
        Assert.Equal(4u, payload.Type);
        Assert.Equal("", payload.KeyName);
        Assert.Equal("Num", payload.ValueName);
        Assert.True(RegistryEventPayload.TryReadKeyObject(ValueSetPayload(0x55, 0, 4, "", "Num"), 8, out ulong keyObject));
        Assert.Equal(0x55ul, keyObject);
    }

    [Fact]
    public void ToleratesFailedTruncatedAndUnterminatedPayloads()
    {
        // STATUS_OBJECT_NAME_NOT_FOUND：不解析字符串
        Assert.True(RegistryEventPayload.TryParseKeyOpen(KeyOpenPayload(1, 0, 0xC0000034, 0, "", "x"), 8, out var failed));
        Assert.False(failed.Succeeded);
        Assert.Equal("", failed.RelativeName);

        Assert.False(RegistryEventPayload.TryParseKeyOpen(new byte[10], 8, out _));
        Assert.False(RegistryEventPayload.TryParseValueSet(new byte[4], 8, out _));
        Assert.False(RegistryEventPayload.TryParseKeyOpen(new byte[64], 6, out _));

        // 最后一个字符串没有结尾 NUL：读到数据末尾
        byte[] data = KeyOpenPayload(1, 2, 0, 2, "", "abc");
        Assert.True(RegistryEventPayload.TryParseKeyOpen(data.AsSpan(0, data.Length - 2), 8, out var unterminated));
        Assert.Equal("abc", unterminated.RelativeName);

        // 奇数长度的尾部字节被忽略
        Assert.True(RegistryEventPayload.TryParseKeyOpen(data.AsSpan(0, data.Length - 3), 8, out var odd));
        Assert.Equal("ab", odd.RelativeName);
    }

    // ───────────── 路径转换 ─────────────

    [Theory]
    [InlineData(@"\REGISTRY\MACHINE\SOFTWARE\Foo", @"HKLM\SOFTWARE\Foo")]
    [InlineData(@"\Registry\Machine", "HKLM")]
    [InlineData(UserHive + @"\Software\Foo", @"HKCU\Software\Foo")]
    [InlineData(UserHive, "HKCU")]
    [InlineData(UserHive + @"_Classes\.txt", @"HKCU\Software\Classes\.txt")]
    [InlineData(@"\REGISTRY\USER\S-1-5-18\Software", @"HKU\S-1-5-18\Software")]
    [InlineData(@"\REGISTRY\USER\" + Sid + @"0\Software", @"HKU\" + Sid + @"0\Software")]
    [InlineData(@"\REGISTRY\USER", "HKU")]
    [InlineData(@"\REGISTRY\A\{guid}\x", @"\REGISTRY\A\{guid}\x")]
    public void ConvertsNativePathsToFriendly(string native, string expected) =>
        Assert.Equal(expected, RegistryPath.ToFriendly(native, Sid));

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\X", @"HKLM\SOFTWARE\X")]
    [InlineData(@"Computer\HKEY_CURRENT_USER\Software", @"HKCU\Software")]
    [InlineData(@"计算机\HKEY_USERS\" + Sid + @"\Software", @"HKCU\Software")]
    [InlineData(@"HKCU:\Software\*", @"HKCU\Software\*")]
    [InlineData(@"hkcu\software\classes\x", @"HKCU\Software\Classes\x")]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM", @"HKLM\SYSTEM")]
    [InlineData(@"HKU\*\Software", @"HKU\*\Software")]
    [InlineData(@"HKLM", "HKLM")]
    [InlineData(@"D:\work", @"D:\work")]
    [InlineData(@"*\Temp\*", @"*\Temp\*")]
    [InlineData(@"HK*", "HK*")]
    [InlineData(@"C:\HKEY_files", @"C:\HKEY_files")]
    public void NormalizesUserInput(string input, string expected) =>
        Assert.Equal(expected, RegistryPath.NormalizeUserInput(input, Sid));

    [Fact]
    public void ConvertsBetweenForms()
    {
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\X", RegistryPath.ToLongForm(@"HKLM\SOFTWARE\X"));
        Assert.Equal("HKEY_CURRENT_USER", RegistryPath.ToLongForm("HKCU"));
        Assert.Equal(@"HKEY_USERS\S-1-5-18", RegistryPath.ToLongForm(@"HKU\S-1-5-18"));
        Assert.Null(RegistryPath.ToLongForm(@"\REGISTRY\A\x"));
        Assert.Equal(UserHive + @"\Software", RegistryPath.ToNative(@"HKCU\Software", Sid));
        Assert.Null(RegistryPath.ToNative(@"D:\work", Sid));

        Assert.Equal(@"HKLM\SOFTWARE", RegistryPath.Parent(@"HKLM\SOFTWARE\X"));
        Assert.Null(RegistryPath.Parent("HKLM"));
        Assert.Equal(@"\REGISTRY\MACHINE\A\b", RegistryPath.Combine(@"\REGISTRY\MACHINE\A", @"\b\"));
        Assert.Equal(@"\REGISTRY\MACHINE\A", RegistryPath.Combine(@"\REGISTRY\MACHINE\A", ""));
        Assert.Equal(@"\REGISTRY\MACHINE\Software", RegistryPath.NormalizeNative(@"\Registry\Machine\Software\"));
        Assert.True(RegistryPath.IsRegistryPath(@"HKCU\x"));
        Assert.False(RegistryPath.IsRegistryPath(@"HKCUx\y"));
    }

    [Fact]
    public void FindsKeyPathOfValueRecords()
    {
        var value = new CreationRecord { Kind = RecordKind.RegistryValue, Path = @"HKCU\Software\A\B\Name", ValueName = @"B\Name" };
        Assert.Equal(@"HKCU\Software\A", RegistryPath.KeyPathOf(value)); // 值名称中含 \ 时按值名称截取

        var defaultValue = new CreationRecord { Kind = RecordKind.RegistryValue, Path = @"HKCU\Software\A\(默认)", ValueName = "" };
        Assert.Equal(@"HKCU\Software\A", RegistryPath.KeyPathOf(defaultValue));

        var key = new CreationRecord { Kind = RecordKind.RegistryKey, Path = @"HKCU\Software\A" };
        Assert.Equal(@"HKCU\Software\A", RegistryPath.KeyPathOf(key));
    }

    // ───────────── 项名称跟踪与映射 ─────────────

    [Fact]
    public void TracksRelativeOpensFromPreopenedRoot()
    {
        _fallback.Names[0x10] = UserHive; // HKCU 根：监视开始前就已打开
        var mapper = CreateMapper();

        Assert.Equal(UserHive + @"\Software", mapper.OnKeyOpened(100, Open(0x10, 0x20, "Software")));
        string? created = mapper.OnKeyOpened(100, Open(0x20, 0x30, "FiTest", disposition: 1));
        var key = mapper.MapCreatedKey(100, Now, created, out var reason);

        Assert.Equal(SkipReason.None, reason);
        Assert.NotNull(key);
        Assert.Equal(RecordKind.RegistryKey, key.Kind);
        Assert.Equal(@"HKCU\Software\FiTest", key.Path);
        Assert.Equal(UserHive + @"\Software\FiTest", key.DevicePath);
        Assert.Null(key.ValueName);
        Assert.Equal("reg.exe", key.ProcessName);
        Assert.Equal(Now.AddMinutes(-1), key.ProcessStartUtc);

        var value = mapper.MapValueSet(100, Now, Set(0x30, "Val"), out reason);
        Assert.Equal(SkipReason.None, reason);
        Assert.NotNull(value);
        Assert.Equal(RecordKind.RegistryValue, value.Kind);
        Assert.Equal(@"HKCU\Software\FiTest\Val", value.Path);
        Assert.Equal(UserHive + @"\Software\FiTest", value.DevicePath);
        Assert.Equal("Val", value.ValueName);

        var defaultValue = mapper.MapValueSet(100, Now, Set(0x30, ""), out _);
        Assert.Equal(@"HKCU\Software\FiTest\(默认)", defaultValue!.Path);
        Assert.Equal("", defaultValue.ValueName);

        Assert.Equal(new[] { 0x10ul }, _fallback.Queried); // 根只从句柄表解析一次，之后用缓存
        Assert.Contains(0x30ul, _fallback.Forgotten);
    }

    [Fact]
    public void UsesAbsoluteNamesWithoutLookingUpTheBase()
    {
        var mapper = CreateMapper();
        string? name = mapper.OnKeyOpened(100, Open(0x99, 0x40, @"\REGISTRY\MACHINE\SOFTWARE\WOW6432Node\FiTest32", disposition: 1));
        var record = mapper.MapCreatedKey(100, Now, name, out _);

        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\FiTest32", record!.Path);
        Assert.Empty(_fallback.Queried);

        // BaseName 是完整路径时也直接使用
        Assert.Equal(@"\REGISTRY\MACHINE\SYSTEM\X", mapper.OnKeyOpened(100, Open(0x98, 0x41, "X", baseName: @"\REGISTRY\MACHINE\SYSTEM")));
        Assert.Empty(_fallback.Queried);
    }

    [Fact]
    public void SkipsUnknownKeysAndForgetsClosedHandles()
    {
        var mapper = CreateMapper();

        // 基项未知、句柄表中也找不到
        Assert.Null(mapper.OnKeyOpened(100, Open(0x10, 0x20, "Software")));
        Assert.Null(mapper.MapCreatedKey(100, Now, null, out var reason));
        Assert.Equal(SkipReason.UnknownKey, reason);
        Assert.Null(mapper.MapValueSet(100, Now, Set(0x77, "x"), out reason));
        Assert.Equal(SkipReason.UnknownKey, reason);

        // 失败的打开不跟踪
        Assert.Null(mapper.OnKeyOpened(100, Open(0, 0x50, @"\REGISTRY\MACHINE\X", status: 0xC0000022)));

        // 关闭后地址失效
        Assert.NotNull(mapper.OnKeyOpened(100, Open(0, 0x60, @"\REGISTRY\MACHINE\SOFTWARE\A")));
        Assert.Equal(1, mapper.TrackedKeyCount);
        mapper.OnKeyClosed(SelfPid, 0x60); // 本进程关闭复制出的句柄：不影响
        Assert.Equal(1, mapper.TrackedKeyCount);
        mapper.OnKeyClosed(200, 0x60);
        Assert.Equal(0, mapper.TrackedKeyCount);
        Assert.Null(mapper.MapValueSet(100, Now, Set(0x60, "x"), out reason));
        Assert.Equal(SkipReason.UnknownKey, reason);
    }

    [Fact]
    public void RecordsEachValueOncePerProcessInstance()
    {
        var mapper = CreateMapper();
        mapper.OnKeyOpened(100, Open(0, 0x60, @"\REGISTRY\MACHINE\SOFTWARE\A"));
        mapper.OnKeyOpened(200, Open(0, 0x61, @"\REGISTRY\MACHINE\SOFTWARE\A"));

        Assert.NotNull(mapper.MapValueSet(100, Now, Set(0x60, "x"), out _));
        Assert.Null(mapper.MapValueSet(100, Now.AddSeconds(5), Set(0x60, "X"), out var reason)); // 值名称不区分大小写
        Assert.Equal(SkipReason.DuplicateWrite, reason);
        Assert.NotNull(mapper.MapValueSet(100, Now, Set(0x60, "y"), out _));
        Assert.NotNull(mapper.MapValueSet(200, Now, Set(0x61, "x"), out _)); // 另一个进程
    }

    [Fact]
    public void AppliesFiltersAndSkipsSelf()
    {
        _filter.IncludePaths.Add(WildcardPattern.ForPath(@"HKEY_LOCAL_MACHINE\SOFTWARE"));
        _filter.ExcludeProcesses.Add(ProcessPattern.Parse("app"));
        var mapper = CreateMapper();
        mapper.OnKeyOpened(100, Open(0, 0x60, @"\REGISTRY\MACHINE\SOFTWARE\A"));
        mapper.OnKeyOpened(100, Open(0, 0x61, UserHive + @"\Software\A"));
        mapper.OnKeyOpened(200, Open(0, 0x62, @"\REGISTRY\MACHINE\SOFTWARE\B"));

        Assert.NotNull(mapper.MapValueSet(100, Now, Set(0x60, "x"), out _));
        Assert.Null(mapper.MapValueSet(100, Now, Set(0x61, "x"), out var reason));
        Assert.Equal(SkipReason.PathFiltered, reason);
        Assert.Null(mapper.MapValueSet(200, Now, Set(0x62, "x"), out reason));
        Assert.Equal(SkipReason.ProcessFiltered, reason);

        Assert.Null(mapper.OnKeyOpened(SelfPid, Open(0, 0x63, @"\REGISTRY\MACHINE\SOFTWARE\Self")));
        Assert.Null(mapper.MapValueSet(SelfPid, Now, Set(0x60, "x"), out reason));
        Assert.Equal(SkipReason.SelfProcess, reason);
        Assert.Null(mapper.MapCreatedKey(SelfPid, Now, @"\REGISTRY\MACHINE\SOFTWARE\Self", out reason));
        Assert.Equal(SkipReason.SelfProcess, reason);
    }

    [Fact]
    public void QueriesKeyNameOfOwnHandle()
    {
        int error = NativeMethods.RegOpenKeyEx(NativeMethods.HKEY_LOCAL_MACHINE, "SOFTWARE", 0, NativeMethods.KEY_QUERY_VALUE, out var key);
        using (key)
        {
            Assert.Equal(0, error);
            Assert.Equal(@"\REGISTRY\MACHINE\SOFTWARE", KeyObjectResolver.QueryKeyName(key.DangerousGetHandle()), ignoreCase: true);
        }
    }

    [Fact]
    public void MergesSnapshotOfPreopenedKeysAfterCatchingUp()
    {
        var taken = Now.AddSeconds(1);
        _fallback.Snapshot = new OpenKeySnapshot(
            taken,
            new Dictionary<ulong, string>
            {
                [0xA] = @"\REGISTRY\MACHINE\SOFTWARE\ClosedBeforeSnapshot",
                [0xB] = @"\REGISTRY\MACHINE\SOFTWARE\Stale",
                [0xC] = UserHive + @"\Software\Pre\",
            },
            TimeSpan.FromMilliseconds(300));
        var mapper = CreateMapper();
        mapper.StartPreload();

        // 读取快照期间：0xA 被关闭（地址可能被复用），0xB 被重新打开为另一个项
        Assert.False(mapper.Advance(Now));
        mapper.OnKeyClosed(200, 0xA);
        mapper.OnKeyClosed(SelfPid, 0xC); // 本进程关闭复制出的句柄：不算
        mapper.OnKeyOpened(100, Open(0, 0xB, @"\REGISTRY\MACHINE\SOFTWARE\New"));
        _fallback.Release.Set();

        // 快照已读完，但事件还没处理到快照时刻：先不合并
        Assert.True(SpinWait.SpinUntil(() => _fallback.Captured, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => !mapper.Advance(Now) && mapper.PreloadedKeyCount is null, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => mapper.Advance(taken), TimeSpan.FromSeconds(5)));
        Assert.Equal(1, mapper.PreloadedKeyCount);
        Assert.Equal(TimeSpan.FromMilliseconds(300), mapper.PreloadDuration);
        Assert.False(mapper.Advance(taken.AddSeconds(1))); // 只合并一次

        // 写入后立刻关闭：名称已在快照中，不需要句柄仍然打开
        var value = mapper.MapValueSet(100, taken, Set(0xC, "Late"), out _);
        Assert.Equal(@"HKCU\Software\Pre\Late", value!.Path);
        mapper.OnKeyClosed(100, 0xC);
        Assert.Null(mapper.MapValueSet(100, taken, Set(0xC, "Again"), out _));

        Assert.Equal(@"HKLM\SOFTWARE\New\x", mapper.MapValueSet(100, taken, Set(0xB, "x"), out _)!.Path);
        Assert.Null(mapper.MapValueSet(100, taken, Set(0xA, "x"), out var reason));
        Assert.Equal(SkipReason.UnknownKey, reason);
    }

    [Fact]
    public void FallsBackWhenSnapshotFails()
    {
        _fallback.Fail = true;
        _fallback.Release.Set();
        _fallback.Names[0x10] = UserHive;
        var mapper = CreateMapper();
        mapper.StartPreload();

        Assert.True(SpinWait.SpinUntil(() => mapper.Advance(Now), TimeSpan.FromSeconds(5)));
        Assert.Equal(0, mapper.PreloadedKeyCount);
        Assert.Null(mapper.PreloadDuration);
        Assert.Equal(@"HKCU\x", mapper.MapValueSet(100, Now, Set(0x10, "x"), out _)!.Path);

        // 没有句柄表时不读取快照
        var plain = new RegistryEventMapper(_processes, _filter, SelfPid, Sid, fallback: null);
        plain.StartPreload();
        Assert.False(plain.Advance(Now.AddDays(1)));
        Assert.Null(plain.PreloadedKeyCount);
    }

    private sealed class FakeKeyNames : IKeyNameSource
    {
        private volatile bool _captured;

        public Dictionary<ulong, string> Names { get; } = new();

        public OpenKeySnapshot? Snapshot { get; set; }

        public bool Fail { get; set; }

        public ManualResetEventSlim Release { get; } = new();

        public bool Captured => _captured;

        public OpenKeySnapshot? CaptureOpenKeys()
        {
            Release.Wait(TimeSpan.FromSeconds(10));
            _captured = true;
            return Fail ? throw new InvalidOperationException("模拟失败") : Snapshot;
        }

        public List<ulong> Queried { get; } = [];

        public List<ulong> Forgotten { get; } = [];

        public string? TryResolve(ulong keyObject)
        {
            Queried.Add(keyObject);
            return Names.GetValueOrDefault(keyObject);
        }

        public void Forget(ulong keyObject) => Forgotten.Add(keyObject);
    }
}

/// <summary>用真实注册表（HKCU 下的临时项）验证存在性检查。</summary>
public sealed class RegistryProbeTests : IDisposable
{
    private readonly string _keyName = @"Software\FileInspectionTests-" + Guid.NewGuid().ToString("N");
    private readonly string _native;

    public RegistryProbeTests()
    {
        _native = RegistryPath.UserRoot + "\\" + RegistryPath.CurrentUserSid + "\\" + _keyName;
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_keyName + @"\Child");
        key.SetValue("Name", "x");
    }

    public void Dispose() => Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_keyName, throwOnMissingSubKey: false);

    [Fact]
    public void ProbesKeysAndValues()
    {
        Assert.Equal(ProbeKind.Found, RegistryProbe.Probe(_native, null).Kind);
        Assert.Equal(ProbeKind.Found, RegistryProbe.Probe(_native + @"\Child", "Name").Kind);
        Assert.Equal(ProbeKind.NotFound, RegistryProbe.Probe(_native + @"\Child", "Other").Kind);
        Assert.Equal(ProbeKind.NotFound, RegistryProbe.Probe(_native + @"\Child", "").Kind); // 默认值未设置
        Assert.Equal(ProbeKind.NotFound, RegistryProbe.Probe(_native + @"\Missing", null).Kind);
        Assert.Equal(ProbeKind.NotFound, RegistryProbe.Probe(_native + @"\Missing\Deeper", "x").Kind);

        // 用户配置单元未加载、私有配置单元：无法确认
        Assert.Equal(ProbeKind.Inaccessible, RegistryProbe.Probe(@"\REGISTRY\USER\S-1-5-21-0-0-0-9999\Software", null).Kind);
        Assert.Equal(ProbeKind.Inaccessible, RegistryProbe.Probe(@"\REGISTRY\A\{00000000-0000-0000-0000-000000000000}", null).Kind);

        // 只授予了少量权限的项（HKLM\SECURITY）也能判断存在
        Assert.Equal(ProbeKind.Found, RegistryProbe.Probe(@"\REGISTRY\MACHINE\SECURITY", null).Kind);
    }

    [Fact]
    public void VerifiesRegistryRecords()
    {
        CreationRecord Value(string keyPath, string name) => new()
        {
            Kind = RecordKind.RegistryValue,
            Path = RegistryPath.CombineValue(RegistryPath.ToFriendly(keyPath), name),
            DevicePath = keyPath,
            ValueName = name,
        };

        var verifier = new ExistenceVerifier();
        var key = new CreationRecord { Kind = RecordKind.RegistryKey, Path = RegistryPath.ToFriendly(_native), DevicePath = _native };
        Assert.Equal(ExistenceStatus.Exists, verifier.Verify(key));
        Assert.Equal(ExistenceStatus.Exists, verifier.Verify(Value(_native + @"\Child", "Name")));
        Assert.Equal(ExistenceStatus.Missing, verifier.Verify(Value(_native + @"\Child", "Gone")));
        Assert.Equal(ExistenceStatus.Inaccessible, verifier.Verify(new CreationRecord { Kind = RecordKind.RegistryKey, Path = "x", DevicePath = "x" }));
        Assert.Equal(3, verifier.ProbedPathCount); // 项 + 两个值；"x" 不是 NT 路径，不检查

        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_keyName);
        var fresh = new ExistenceVerifier();
        Assert.Equal(ExistenceStatus.Missing, fresh.Verify(key));
        Assert.Equal(ExistenceStatus.Missing, fresh.Verify(Value(_native + @"\Child", "Name")));
    }
}
