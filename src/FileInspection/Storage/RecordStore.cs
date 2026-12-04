using FileInspection.Models;
using Microsoft.Data.Sqlite;

namespace FileInspection.Storage;

/// <summary>
/// SQLite 记录库。使用 WAL 模式，monitor 写入的同时可以在另一个终端运行 list / verify。
/// 时间以 UTC Ticks 存储。
/// </summary>
public sealed class RecordStore : IDisposable
{
    /// <summary>1：初版（文件/文件夹）；2：增加 kind、value_name，支持注册表记录。</summary>
    private const int SchemaVersion = 2;

    private const string Columns =
        "id, time_utc, pid, process_name, process_path, process_start_utc, is_directory, path, device_path, create_options, status, verified_utc, kind, value_name";

    private readonly SqliteConnection _connection;

    public RecordStore(string databasePath)
    {
        DatabasePath = System.IO.Path.GetFullPath(databasePath);
        string? directory = System.IO.Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
            Pooling = false,
        };

        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=NORMAL;");
        EnsureSchema();
    }

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileInspection", "records.db");

    public string DatabasePath { get; }

    public void Dispose() => _connection.Dispose();

    public void Insert(IReadOnlyCollection<CreationRecord> records)
    {
        if (records.Count == 0)
        {
            return;
        }

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO records (time_utc, pid, process_name, process_path, process_start_utc, is_directory,
                                 path, device_path, create_options, status, verified_utc, kind, value_name)
            VALUES ($time, $pid, $name, $ppath, $pstart, $dir, $path, $dpath, $opts, $status, $verified, $kind, $vname)
            RETURNING id;
            """;

        var time = command.Parameters.Add("$time", SqliteType.Integer);
        var pid = command.Parameters.Add("$pid", SqliteType.Integer);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var processPath = command.Parameters.Add("$ppath", SqliteType.Text);
        var processStart = command.Parameters.Add("$pstart", SqliteType.Integer);
        var isDirectory = command.Parameters.Add("$dir", SqliteType.Integer);
        var path = command.Parameters.Add("$path", SqliteType.Text);
        var devicePath = command.Parameters.Add("$dpath", SqliteType.Text);
        var options = command.Parameters.Add("$opts", SqliteType.Integer);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var verified = command.Parameters.Add("$verified", SqliteType.Integer);
        var kind = command.Parameters.Add("$kind", SqliteType.Text);
        var valueName = command.Parameters.Add("$vname", SqliteType.Text);

        foreach (var record in records)
        {
            time.Value = record.TimeUtc.Ticks;
            pid.Value = record.ProcessId;
            name.Value = record.ProcessName;
            processPath.Value = record.ProcessPath;
            processStart.Value = record.ProcessStartUtc is { } ps ? (object)ps.Ticks : DBNull.Value;
            isDirectory.Value = record.IsDirectory ? 1 : 0;
            path.Value = record.Path;
            devicePath.Value = record.DevicePath;
            options.Value = (long)record.CreateOptions;
            status.Value = record.Status.ToDbValue();
            verified.Value = record.VerifiedUtc is { } v ? (object)v.Ticks : DBNull.Value;
            kind.Value = record.Kind.ToDbValue();
            valueName.Value = record.ValueName is { } vn ? vn : DBNull.Value;
            record.Id = (long)command.ExecuteScalar()!;
        }

        transaction.Commit();
    }

    public long Count(RecordFilter filter)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM records" + BuildWhere(filter, command, group: null);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>按时间顺序流式读取全部符合条件的记录。</summary>
    public IEnumerable<CreationRecord> Query(RecordFilter filter, bool newestFirst = false)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM records{BuildWhere(filter, command, group: null)} "
            + (newestFirst ? "ORDER BY time_utc DESC, id DESC" : "ORDER BY time_utc, id");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return ReadRecord(reader);
        }
    }

    /// <summary>按 id 分页读取（用于大批量验证）。</summary>
    public List<CreationRecord> GetPage(RecordFilter filter, long afterId, int pageSize)
    {
        using var command = _connection.CreateCommand();
        string where = BuildWhere(filter, command, group: null);
        where += (where.Length == 0 ? " WHERE " : " AND ") + "id > $afterId";
        command.Parameters.AddWithValue("$afterId", afterId);
        command.Parameters.AddWithValue("$pageSize", pageSize);
        command.CommandText = $"SELECT {Columns} FROM records{where} ORDER BY id LIMIT $pageSize";
        return ReadAll(command);
    }

    /// <summary>读取某个进程分组内的记录（最新的在前）。</summary>
    public List<CreationRecord> GetGroupRecords(RecordFilter filter, GroupKey group, GroupMode mode, int? limit)
    {
        using var command = _connection.CreateCommand();
        string sql = $"SELECT {Columns} FROM records{BuildWhere(filter, command, (group, mode))} ORDER BY time_utc DESC, id DESC";
        if (limit is int n)
        {
            sql += " LIMIT $limit";
            command.Parameters.AddWithValue("$limit", n);
        }

        command.CommandText = sql;
        return ReadAll(command);
    }

    /// <summary>按进程分组统计，记录多的分组在前。</summary>
    public List<ProcessGroupSummary> GetGroupSummaries(RecordFilter filter, GroupMode mode)
    {
        string instanceColumns = mode == GroupMode.Instance ? "pid, process_start_utc" : "NULL, NULL";
        string instanceGroup = mode == GroupMode.Instance ? ", pid, process_start_utc" : "";

        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT process_name, process_path, {instanceColumns},
                   COUNT(*), SUM(kind = 'dir'),
                   SUM(status = 'exists'), SUM(status = 'missing'), SUM(status = 'replaced'),
                   SUM(status = 'inaccessible'), SUM(status = 'unverified'),
                   MIN(time_utc), MAX(time_utc), COUNT(DISTINCT pid),
                   SUM(kind = 'file'), SUM(kind = 'key'), SUM(kind = 'value')
            FROM records{BuildWhere(filter, command, group: null)}
            GROUP BY process_name, process_path{instanceGroup}
            ORDER BY COUNT(*) DESC, process_name
            """;

        var result = new List<ProcessGroupSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new ProcessGroupSummary
            {
                Key = new GroupKey(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : new DateTime(reader.GetInt64(3), DateTimeKind.Utc)),
                Total = reader.GetInt64(4),
                Directories = reader.GetInt64(5),
                Exists = reader.GetInt64(6),
                Missing = reader.GetInt64(7),
                Replaced = reader.GetInt64(8),
                Inaccessible = reader.GetInt64(9),
                Unverified = reader.GetInt64(10),
                FirstUtc = new DateTime(reader.GetInt64(11), DateTimeKind.Utc),
                LastUtc = new DateTime(reader.GetInt64(12), DateTimeKind.Utc),
                DistinctProcessIds = reader.GetInt64(13),
                Files = reader.GetInt64(14),
                RegistryKeys = reader.GetInt64(15),
                RegistryValues = reader.GetInt64(16),
            });
        }

        return result;
    }

    public void UpdateStatuses(IReadOnlyCollection<(long Id, ExistenceStatus Status)> updates, DateTime verifiedUtc)
    {
        if (updates.Count == 0)
        {
            return;
        }

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE records SET status = $status, verified_utc = $verified WHERE id = $id";
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        command.Parameters.AddWithValue("$verified", verifiedUtc.Ticks);

        foreach (var update in updates)
        {
            status.Value = update.Status.ToDbValue();
            id.Value = update.Id;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public int Delete(RecordFilter filter)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM records" + BuildWhere(filter, command, group: null);
        return command.ExecuteNonQuery();
    }

    /// <summary>按 id 删除指定记录。</summary>
    public int Delete(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM records WHERE id = $id";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        int deleted = 0;
        foreach (long value in ids)
        {
            id.Value = value;
            deleted += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return deleted;
    }

    private void EnsureSchema()
    {
        long version = ReadUserVersion();
        if (version == SchemaVersion)
        {
            return;
        }

        CheckNotNewer(version);

        // BEGIN IMMEDIATE：两个进程同时打开旧数据库时，后一个等前一个升级完成后再读版本号，不会重复升级
        using var transaction = _connection.BeginTransaction(deferred: false);
        version = ReadUserVersion();
        CheckNotNewer(version);
        if (version == 0)
        {
            Execute("""
                CREATE TABLE IF NOT EXISTS records (
                    id                INTEGER PRIMARY KEY AUTOINCREMENT,
                    time_utc          INTEGER NOT NULL,
                    pid               INTEGER NOT NULL,
                    process_name      TEXT    NOT NULL,
                    process_path      TEXT    NOT NULL DEFAULT '',
                    process_start_utc INTEGER,
                    is_directory      INTEGER NOT NULL,
                    path              TEXT    NOT NULL,
                    device_path       TEXT    NOT NULL,
                    create_options    INTEGER NOT NULL,
                    status            TEXT    NOT NULL DEFAULT 'unverified',
                    verified_utc      INTEGER,
                    kind              TEXT    NOT NULL DEFAULT 'file',
                    value_name        TEXT
                );
                """, transaction);
        }
        else if (version == 1)
        {
            // 结构版本 1 → 2：增加记录类型和注册表值名称，原有记录按 is_directory 区分文件/文件夹
            Execute("""
                ALTER TABLE records ADD COLUMN kind TEXT NOT NULL DEFAULT 'file';
                ALTER TABLE records ADD COLUMN value_name TEXT;
                UPDATE records SET kind = 'dir' WHERE is_directory = 1;
                """, transaction);
        }

        if (version < SchemaVersion)
        {
            Execute($"""
                CREATE INDEX IF NOT EXISTS ix_records_time    ON records(time_utc);
                CREATE INDEX IF NOT EXISTS ix_records_process ON records(process_name, process_path);
                CREATE INDEX IF NOT EXISTS ix_records_path    ON records(path);
                CREATE INDEX IF NOT EXISTS ix_records_status  ON records(status);
                CREATE INDEX IF NOT EXISTS ix_records_kind    ON records(kind);
                PRAGMA user_version = {SchemaVersion};
                """, transaction);
        }

        transaction.Commit();
    }

    private long ReadUserVersion()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)command.ExecuteScalar()!;
    }

    private void CheckNotNewer(long version)
    {
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException($"数据库 {DatabasePath} 由更新版本的程序创建（结构版本 {version}），无法打开。");
        }
    }

    private void Execute(string sql, SqliteTransaction? transaction = null)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<CreationRecord> ReadAll(SqliteCommand command)
    {
        var result = new List<CreationRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(ReadRecord(reader));
        }

        return result;
    }

    private static CreationRecord ReadRecord(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        TimeUtc = new DateTime(reader.GetInt64(1), DateTimeKind.Utc),
        ProcessId = reader.GetInt32(2),
        ProcessName = reader.GetString(3),
        ProcessPath = reader.GetString(4),
        ProcessStartUtc = reader.IsDBNull(5) ? null : new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
        Path = reader.GetString(7),
        DevicePath = reader.GetString(8),
        CreateOptions = unchecked((uint)reader.GetInt64(9)),
        Status = ExistenceStatusExtensions.FromDbValue(reader.GetString(10)),
        VerifiedUtc = reader.IsDBNull(11) ? null : new DateTime(reader.GetInt64(11), DateTimeKind.Utc),
        Kind = RecordKindExtensions.FromDbValue(reader.GetString(12)),
        ValueName = reader.IsDBNull(13) ? null : reader.GetString(13),
    };

    /// <summary>把筛选条件转换为 WHERE 子句（参数化）。通配符模式转换为 LIKE ... ESCAPE '^'。</summary>
    private static string BuildWhere(RecordFilter filter, SqliteCommand command, (GroupKey Key, GroupMode Mode)? group)
    {
        var clauses = new List<string>();
        int index = 0;

        string Param(object value)
        {
            string name = "$f" + index++;
            command.Parameters.AddWithValue(name, value);
            return name;
        }

        if (filter.Processes.Count > 0)
        {
            var any = filter.Processes.Select(p => p.MatchesPath
                ? $"process_path LIKE {Param(p.Pattern.ToSqlLike())} ESCAPE '^'"
                : $"(process_name LIKE {Param(p.Pattern.ToSqlLike())} ESCAPE '^' OR process_name LIKE {Param(p.WithExe!.ToSqlLike())} ESCAPE '^')");
            clauses.Add("(" + string.Join(" OR ", any) + ")");
        }

        if (filter.Paths.Count > 0)
        {
            var any = filter.Paths.Select(p => p.IsPrefix
                ? $"(path LIKE {Param(p.ToSqlLike())} ESCAPE '^' OR path LIKE {Param(p.ToSqlLike() + @"\%")} ESCAPE '^')"
                : $"path LIKE {Param(p.ToSqlLike())} ESCAPE '^'");
            clauses.Add("(" + string.Join(" OR ", any) + ")");
        }

        if (filter.Kinds.Count > 0)
        {
            clauses.Add($"kind IN ({string.Join(", ", filter.Kinds.Order().Select(k => Param(k.ToDbValue())))})");
        }

        if (filter.Statuses.Count > 0)
        {
            clauses.Add($"status IN ({string.Join(", ", filter.Statuses.Select(s => Param(s.ToDbValue())))})");
        }

        if (filter.SinceUtc is { } since)
        {
            clauses.Add($"time_utc >= {Param(since.Ticks)}");
        }

        if (filter.UntilUtc is { } until)
        {
            clauses.Add($"time_utc <= {Param(until.Ticks)}");
        }

        if (filter.ProcessId is int pid)
        {
            clauses.Add($"pid = {Param(pid)}");
        }

        if ((group ?? filter.Group) is { } g)
        {
            var key = g.Key;
            clauses.Add($"process_name = {Param(key.ProcessName)}");
            clauses.Add($"process_path = {Param(key.ProcessPath)}");
            if (g.Mode == GroupMode.Instance)
            {
                clauses.Add($"pid = {Param(key.ProcessId ?? -1)}");
                clauses.Add(key.ProcessStartUtc is { } start
                    ? $"process_start_utc = {Param(start.Ticks)}"
                    : "process_start_utc IS NULL");
            }
        }

        return clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
    }
}
