using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Microsoft.Data.Sqlite;
using BotAgent.Services;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// 全局唯一的 SQLite 数据库：<c>{RuntimeRoot}/data/botagent.db</c>；
/// 若同目录只有旧 <c>qqchat.db</c>，则继续使用旧文件（N1 只做回退，不自动复制）。
///
/// 为什么从“一堆 JSON 文件”换成数据库（2026-09-13 管理员要求）：
///   • **一致性**：会话/消息/档案分散在 conversations.json + member_profiles/*.json + archive/*.jsonl 里，
///     一次崩溃可能只写了一半（会话写了、档案没写），跨文件没法用事务；
///   • **规模**：消息是追加型数据，JSON 每次全量重写（几千条就明显卡）；
///     档案按人一个文件，人一多就是几百个小文件；
///   • **查询**：面板要“某会话说过的最近 N 条 / 某人在某群的画像 / 归档里翻旧账”，
///     在 JSON 上只能全量读进内存再过滤；数据库一句 SQL 就能干，还能加索引。
///
/// 用法约定：
///   • 每个操作自己开关连接（Microsoft.Data.Sqlite 有连接池，开销很小）；
///   • 写操作走 <see cref="Write"/> / <see cref="WriteAsync"/>，自带事务；
///   • WAL + busy_timeout：读不阻塞写，偶发并发也只等几秒而不是直接抛。
/// 数据迁移：老版本留下的 JSON 由 <see cref="LegacyJsonImporter"/> 一次性导入（导入后旧文件改名留档）。
/// </summary>
public static class AppDatabase
{
    private static readonly object InitGate = new();
    private static readonly object WriteGate = new();
    private static readonly AsyncLocal<int> WriteDepth = new();
    private static bool _ready;
    private static string _filePath = string.Empty;
    private static string _connectionString = string.Empty;
    private static IDisposable? _processOwnership;
    /// <summary>meta 表里的键：宿主进程累计启动次数（#121 水位：容器重启次数 = 次数 - 1）。</summary>
    public const string StartupCountMetaKey = "startup_count";

    private const string ReadMetaSql = "SELECT value FROM meta WHERE key = $k";
    private const string SaveMetaSql = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";

    /// <summary>库文件路径（未初始化时按 AppPaths 推导）。</summary>
    public static string FilePath
    {
        get
        {
            if (!string.IsNullOrEmpty(_filePath))
            {
                return _filePath;
            }

            return StoragePaths.DatabasePath;
        }
    }

    /// <summary>Canonical botagent.db wins; an existing qqchat.db is used only when canonical is absent.</summary>
    public static string ResolveDatabasePath(string runtimeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeRoot);
        var dataDir = Path.Combine(Path.GetFullPath(runtimeRoot), "data");
        var canonical = Path.Combine(dataDir, StoragePaths.CanonicalDatabaseFileName);
        if (File.Exists(canonical)) return canonical;
        var legacy = Path.Combine(dataDir, StoragePaths.LegacyDatabaseFileName);
        return File.Exists(legacy) ? legacy : canonical;
    }

    /// <summary>是否已经初始化过（面板/日志用来提示“数据在库里”）。</summary>
    public static bool IsReady => Volatile.Read(ref _ready);

    /// <summary>
    /// 建库建表（幂等）。进程启动时调用一次；重复调用直接返回。
    /// </summary>
    public static void Initialize() => Initialize(FilePath);

    /// <summary>Bind the sole database to the host-resolved path; another path requires another process.</summary>
    public static void Initialize(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = ResolvePhysicalPath(databasePath);
        RejectNestedWrite();
        lock (InitGate)
        lock (WriteGate)
        {
            if (_ready)
            {
                if (!string.Equals(_filePath, fullPath, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("database_path_already_initialized");
                return;
            }

            try
            {
                _filePath = fullPath;
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                _processOwnership = TextSnapshotFile.AcquireSharedReader(fullPath);
                _connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = fullPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = true,
                    DefaultTimeout = 30
                }.ToString();
                using var conn = Open();
                if (SchemaVersion() > 19) throw new InvalidOperationException("database_schema_newer");
                ValidateConfigurationModule(conn);
                Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
                Migrate(conn);
                Write(EnsureConfigurationModule);
                RestrictFilePermissions(fullPath, "库文件");
                Volatile.Write(ref _ready, true);
            }
            catch
            {
                _processOwnership?.Dispose();
                _processOwnership = null;
                _connectionString = string.Empty;
                _filePath = string.Empty;
                throw;
            }
        }
    }

    /// <summary>开一个连接（用 from 调用方 using 释放；池化，开销极小）。</summary>
    public static SqliteConnection Open() => Open(isolated: false);

    internal static SqliteConnection OpenIsolated() => Open(isolated: true);

    private static SqliteConnection Open(bool isolated)
    {
        if (string.IsNullOrEmpty(_connectionString)) throw new InvalidOperationException("database_not_initialized");
        // A separate pool contains only guarded package sessions. Explicit Cache=Private keeps its
        // connection-string key distinct from the legacy pool without changing SQLite cache behavior.
        var connectionString = !isolated ? _connectionString
            : new SqliteConnectionStringBuilder(_connectionString) { Cache = SqliteCacheMode.Private }.ToString();
        var conn = new SqliteConnection(connectionString);
        conn.Open();
        Exec(conn, "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON; PRAGMA journal_size_limit=16777216;");
        return conn;
    }

    /// <summary>Offline inverse of schema 15. No host initialization or unrelated-table restore.</summary>
    public static void RecoverTokenUsageToSchema14(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var path = ResolvePhysicalPath(databasePath);
        IDisposable ownership;
        try { ownership = TextSnapshotFile.AcquireExclusiveWriter(path); }
        catch (IOException error) { throw new InvalidOperationException("database_in_use", error); }
        using (ownership)
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString()))
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();
            try
            {
                TokenUsageMigration.Revert(connection);
                transaction.Commit();
            }
            catch
            {
                try { transaction.Rollback(); } catch { /* Preserve the recovery failure. */ }
                throw;
            }
        }
    }

    internal static string ResolvePhysicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) return ResolveWindowsPhysicalPath(full);
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var current = Path.GetPathRoot(full)!;
            var parts = full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < parts.Length; index++)
            {
                var next = Path.Combine(current, parts[index]);
                var dirInfo = new DirectoryInfo(next);
                FileSystemInfo entry = index == parts.Length - 1 && !dirInfo.Exists
                    ? new FileInfo(next) : dirInfo;
                var resolved = entry.LinkTarget is null ? null : entry.ResolveLinkTarget(returnFinalTarget: true);
                current = resolved is null ? next : resolved.FullName;
            }
            if (string.Equals(full, current, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return current;
            full = current;
        }
        throw new IOException("database_path_link_cycle");
    }

    private static string ResolveWindowsPhysicalPath(string path)
    {
        var suffix = new Stack<string>();
        while (true)
        {
            // Metadata-only handle; backup semantics permits directories. Resolve through the OS,
            // including volume aliases that FileSystemInfo.LinkTarget does not report.
            using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var buffer = new StringBuilder(1024);
                var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length >= buffer.Capacity)
                {
                    buffer = new StringBuilder(checked((int)length + 1));
                    length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                }
                if (length == 0 || length >= buffer.Capacity)
                    throw new IOException("database_path_resolution_failed", new Win32Exception(Marshal.GetLastWin32Error()));
                var resolved = buffer.ToString();
                if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) resolved = @"\\" + resolved[8..];
                else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal) && resolved.Length > 5 && resolved[5] == ':') resolved = resolved[4..];
                while (suffix.TryPop(out var part)) resolved = Path.Combine(resolved, part);
                return resolved;
            }
            var error = Marshal.GetLastWin32Error();
            // Initialization may name a database or data directory that does not exist yet.
            if (error is not (2 or 3) || Path.GetDirectoryName(path) is not { Length: > 0 } parent)
                throw new IOException("database_path_resolution_failed", new Win32Exception(error));
            suffix.Push(Path.GetFileName(path));
            path = parent;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    /// <summary>执行一条无返回的 SQL。</summary>
    public static void Exec(SqliteConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    /// <summary>执行写入 SQL，返回受影响的行数。</summary>
    public static int ExecCount(SqliteConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd.ExecuteNonQuery();
    }

    public static bool TryRegisterFeishuWebhook(string eventKey, DateTimeOffset seenAt, TimeSpan ttl)
        => TryRegisterFeishuWebhooks(new[] { eventKey }, seenAt, ttl);

    /// <summary>Commit one webhook's keys together; duplicates never consume other keys.</summary>
    public static bool TryRegisterFeishuWebhooks(IReadOnlyList<string> eventKeys, DateTimeOffset seenAt, TimeSpan ttl)
    {
        ArgumentNullException.ThrowIfNull(eventKeys);
        if (eventKeys.Count == 0 || eventKeys.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Webhook keys must be nonempty.", nameof(eventKeys));
        var keys = eventKeys.Distinct(StringComparer.Ordinal).ToArray();
        var cutoff = seenAt.ToUnixTimeSeconds() - Math.Max(1, (long)ttl.TotalSeconds);
        try
        {
            Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DELETE FROM feishu_webhook_dedup WHERE seen_unix < $cutoff;
                    INSERT OR IGNORE INTO feishu_webhook_dedup(event_key, seen_unix)
                    VALUES($key, $seen)
                    RETURNING event_key;
                    """;
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                var insertKey = cmd.Parameters.AddWithValue("$key", string.Empty);
                cmd.Parameters.AddWithValue("$seen", seenAt.ToUnixTimeSeconds());
                foreach (var key in keys)
                {
                    insertKey.Value = key;
                    // The existing primary key is the authority; roll back earlier keys too.
                    if (cmd.ExecuteScalar() is null) throw new DuplicateWebhookException();
                }
            });
            return true;
        }
        catch (DuplicateWebhookException)
        {
            return false;
        }
    }

    private sealed class DuplicateWebhookException : Exception { }

    /// <summary>写事务（同步）：回调里做若干条写操作，异常整体回滚。</summary>
    public static void Write(Action<SqliteConnection> action) => WriteCore(action, isolated: false);

    internal static void WriteIsolated(Action<SqliteConnection> action) => WriteCore(action, isolated: true);

    private static void WriteCore(Action<SqliteConnection> action, bool isolated)
    {
        ArgumentNullException.ThrowIfNull(action);
        RejectNestedWrite();
        lock (WriteGate)
        {
            WriteDepth.Value = 1;
            try
            {
                using var conn = Open(isolated);
                using var tx = conn.BeginTransaction();
                try
                {
                    action(conn);
                    tx.Commit();
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* Preserve the original failure. */ }
                    throw;
                }
            }
            finally
            {
                WriteDepth.Value = 0;
            }
        }
    }

    internal static void RejectNestedWrite()
    {
        if (WriteDepth.Value != 0) throw new InvalidOperationException("database_nested_write");
    }

    /// <summary>Configuration uses an additive module revision, not a silent physical-schema upgrade.</summary>
    private static void ValidateConfigurationModule(SqliteConnection conn)
    {
        if (!HasLegacyTable(conn, "meta")) return;
        var value = GetMetaInTransaction(conn, "configuration_schema");
        if (value is null) return;
        if (!int.TryParse(value.ToString(), out var revision) || revision < 1)
            throw new InvalidOperationException("configuration_schema_invalid");
        if (revision > 1) throw new InvalidOperationException("configuration_schema_newer");
    }

    internal static void EnsureConfigurationModule(SqliteConnection conn)
    {
        ValidateConfigurationModule(conn);
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS configuration_state(
              id INTEGER PRIMARY KEY CHECK(id=1),
              version INTEGER NOT NULL CHECK(version>=0),
              floor INTEGER NOT NULL CHECK(floor>=0)
            );
            INSERT OR IGNORE INTO configuration_state(id,version,floor) VALUES(1,0,0);
            CREATE TABLE IF NOT EXISTS configuration_generations(
              generation TEXT PRIMARY KEY,
              hmac_key BLOB NOT NULL CHECK(length(hmac_key)=32),
              codec_revision TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS configuration_field_modes(
              field_id INTEGER PRIMARY KEY CHECK(field_id BETWEEN 1 AND 152),
              user_mode INTEGER NOT NULL CHECK(user_mode BETWEEN 0 AND 2)
            );
            CREATE TABLE IF NOT EXISTS configuration_operations(
              authority TEXT NOT NULL, subject TEXT NOT NULL, resource TEXT NOT NULL,
              operation_key TEXT NOT NULL, namespace TEXT NOT NULL,
              generation TEXT NOT NULL REFERENCES configuration_generations(generation),
              expires_unix INTEGER NOT NULL CHECK(expires_unix>=0),
              fingerprint BLOB NOT NULL CHECK(length(fingerprint)=32),
              receipt TEXT NOT NULL CHECK(length(CAST(receipt AS BLOB))<=8192),
              terminal INTEGER NOT NULL CHECK(terminal IN (0,1)),
              PRIMARY KEY(authority,subject,resource,operation_key)
            );
            CREATE INDEX IF NOT EXISTS configuration_expiry ON configuration_operations(expires_unix,terminal);
            CREATE TABLE IF NOT EXISTS configuration_devices(
              device_key TEXT PRIMARY KEY, active_name TEXT NOT NULL, desired_name TEXT NOT NULL,
              desired_enabled INTEGER NOT NULL CHECK(desired_enabled IN (0,1)),
              deleted INTEGER NOT NULL CHECK(deleted IN (0,1)),
              rename_pending INTEGER NOT NULL CHECK(rename_pending IN (0,1))
            );
            CREATE TABLE IF NOT EXISTS configuration_revoked_names(
              name TEXT COLLATE NOCASE PRIMARY KEY,
              device_key TEXT NOT NULL REFERENCES configuration_devices(device_key)
            );
            INSERT OR IGNORE INTO meta(key,value) VALUES('configuration_schema','1');
            """);
    }

    /// <summary>写事务（异步）：给 async 调用链用（SQLite 本身是同步 IO，这里只是不阻塞调用方太久）。</summary>
    public static Task WriteAsync(Action<SqliteConnection> action) => Task.Run(() => Write(action));

    /// <summary>查询并映射每一行。</summary>
    public static List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        var list = new List<T>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(map(reader));
        }

        return list;
    }

    /// <summary>查询单个值（无行时返回 default）。</summary>
    public static T? Scalar<T>(string sql, params (string Name, object? Value)[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        var result = cmd.ExecuteScalar();
        if (result is null || result is DBNull)
        {
            return default;
        }

        // 可空类型要转到它底下的真实类型：Convert.ChangeType 不认 Nullable<T>
        //（踩过：Scalar<long?> 直接抛 Invalid cast from 'System.Int64' to 'System.Nullable`1[System.Int64]'）
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target);
    }

    /// <summary>元数据读写（迁移标记、架构版本说明等都放这）。</summary>
    public static string? GetMeta(string key)
        => Scalar<string>(ReadMetaSql, ("$k", key));

    public static void SetMeta(string key, string value)
        => Write(conn => SetMetaInTransaction(conn, key, value));

    public static Dictionary<string, string?> GetMetaBatch(IEnumerable<string> keys)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var conn = Open();
        foreach (var key in keys) result[key] = GetMetaInTransaction(conn, key);
        return result;
    }

    public static void SetMetaBatch(IEnumerable<(string Key, string Value)> pairs)
        => Write(conn =>
        {
            foreach (var (key, value) in pairs) SetMetaInTransaction(conn, key, value);
        });

    internal static string? GetMetaInTransaction(SqliteConnection conn, string key)
    {
        using var command = conn.CreateCommand();
        command.CommandText = ReadMetaSql;
        command.Parameters.AddWithValue("$k", key);
        return command.ExecuteScalar() as string;
    }
    internal static void SetMetaInTransaction(SqliteConnection conn, string key, string value)
        => Exec(conn, SaveMetaSql, ("$k", key), ("$v", value));

    public static bool HasMeta(string key)
        => GetMeta(key) is not null;

    /// <summary>读取可空字符串/长整形的工具（各处读表都会用到）。</summary>
    public static string? Str(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }

    public static long? LongOrNull(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetInt64(i);
    }

    public static long Long(SqliteDataReader r, string name, long fallback = 0)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? fallback : r.GetInt64(i);
    }

    public static int Int(SqliteDataReader r, string name, int fallback = 0)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? fallback : (int)r.GetInt64(i);
    }

    public static bool Bool(SqliteDataReader r, string name, bool fallback = false)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? fallback : r.GetInt64(i) != 0;
    }

    public static double Double(SqliteDataReader r, string name, double fallback = 0)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? fallback : r.GetDouble(i);
    }

    /// <summary>
    /// 建表 / 升级。用 <c>PRAGMA user_version</c> 记版本：
    /// 老版本只认自己认识的那几列，加列用 ALTER 逐版补（这里一次性建全，后续版本追加）。
    /// </summary>
    private static void Migrate(SqliteConnection conn)
    {
        var version = SchemaVersion();
        // 建表整块在 CreateSchema、「跑过中间版本」的逐版补列在 ApplyMigrations ——
        // 这一层只剩"先建表、再按 user_version 补齐"这两句顺序话（顺序是语义：补列要在建表之后）。
        CreateSchema(conn);
        // 任务台账（v12 起）与轨迹归档（v13 起带缓存三列）：新库在这里建好，老库由 ApplyMigrations 补 —— DDL 只有一份。
        CreateAgentTaskLedger(conn);
        CreateTraceArchive(conn);
        ApplyMigrations(conn, version);
        EnsureMessageSegmentsColumn(conn);
        if (version < 15) Write(TokenUsageMigration.Apply);
        if (version < 16) Write(AgentSchemaMigration.Apply);
        if (version < 17) Write(AgentSchemaMigration.ApplyV17);
        if (version < 18) Write(AgentSchemaMigration.ApplyV18);
        if (version < 19) Write(AgentSchemaMigration.ApplyV19);
    }

    private static void EnsureMessageSegmentsColumn(SqliteConnection conn)
    {
        if (!HasLegacyColumn(conn, "messages", "segments_json", false))
            Write(conn2 => Exec(conn2, "ALTER TABLE messages ADD COLUMN segments_json TEXT;"));
    }

    private static long SchemaVersion() => Scalar<long>("PRAGMA user_version");

    /// <summary>
    /// 建表（幂等：全部 IF NOT EXISTS）。新库一次建全，老库由 <see cref="ApplyMigrations" /> 逐版补列。
    /// </summary>
    private static void CreateSchema(SqliteConnection conn)
    {
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS meta(
              key   TEXT PRIMARY KEY,
              value TEXT NOT NULL
            );

            -- 行为配置：整份 JSON 存一行。
            -- 为什么不做成几十个列：它永远是“整份读、整份写”（面板一次提交整张表单），
            -- 列化只会带来一版一版的 ALTER 与字段映射漂移；数据仍然在库里（要查可以 json_extract）。
            CREATE TABLE IF NOT EXISTS settings(
              id           INTEGER PRIMARY KEY CHECK (id = 1),
              json         TEXT NOT NULL,
              updated_unix INTEGER NOT NULL
            );

            -- 密钥（面板里填过的模型 API Key 等）。单独一张表：它不进 settings 那份给人看的 JSON。
            CREATE TABLE IF NOT EXISTS secrets(
              name         TEXT PRIMARY KEY,
              value        TEXT NOT NULL,
              updated_unix INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS conversations(
              id             TEXT PRIMARY KEY,
              source_key     TEXT UNIQUE,
              kind           TEXT NOT NULL,
              name           TEXT NOT NULL,
              avatar_text    TEXT,
              avatar_url     TEXT,
              avatar_index   INTEGER NOT NULL DEFAULT 0,
              last_time_unix INTEGER NOT NULL DEFAULT 0,
              unread_count   INTEGER NOT NULL DEFAULT 0,
              history_loaded INTEGER NOT NULL DEFAULT 0,
              max_messages   INTEGER NOT NULL DEFAULT 500,
              -- 下一个待分配的会话内序号。
              -- 为什么必须存它：序号是“档案/画像判据”（through_seq 比大小），
              -- 若重启后从 0 重新开始，新消息的序号会小于画像已折叠的边界 → 记忆静默冻结；
              -- 而且 (source_key, seq) 是消息主键，重号会把老消息覆盖掉（踩过）。
              next_seq       INTEGER NOT NULL DEFAULT 0,
              updated_unix   INTEGER NOT NULL DEFAULT 0
            );

            -- 消息：主键 (source_key, seq)。
            -- seq 是会话内单调序号（群历史补录会是负数），撤回/归档都只改标记不删行。
            CREATE TABLE IF NOT EXISTS messages(
              source_key    TEXT NOT NULL,
              seq           INTEGER NOT NULL,
              role          TEXT NOT NULL,
              text          TEXT NOT NULL,
              time_unix     INTEGER NOT NULL,
              sender_name   TEXT,
              sender_id     INTEGER,
              qq_message_id INTEGER,
              recalled      INTEGER NOT NULL DEFAULT 0,
              images        TEXT,
              segments_json TEXT,
              archived      INTEGER NOT NULL DEFAULT 0,
              PRIMARY KEY (source_key, seq)
            );
            CREATE INDEX IF NOT EXISTS ix_messages_live ON messages(source_key, archived, seq);
            CREATE INDEX IF NOT EXISTS ix_messages_mid ON messages(qq_message_id);

            CREATE TABLE IF NOT EXISTS members(
              uid          TEXT PRIMARY KEY,
              name         TEXT NOT NULL DEFAULT '',
              updated_unix INTEGER NOT NULL DEFAULT 0
            );

            -- 群成员身份：群主 / 管理员 / 成员 + 群头衔。
            -- 为什么单独一张表：身份是“每条消息都可能变”的小事实（刚升了管理、改了头衔），不值当去动人物档案
            -- （那份是长期画像）；也不能只放内存 —— 重启后还得知道谁是群主。
            -- 主键 (uid, group_id)：同一个人在 A 群是管理员、在 B 群只是群友。
            CREATE TABLE IF NOT EXISTS member_roles(
              uid           TEXT NOT NULL,
              group_id      INTEGER NOT NULL,
              role          TEXT NOT NULL DEFAULT '',
              title         TEXT NOT NULL DEFAULT '',
              name          TEXT NOT NULL DEFAULT '',
              -- 头衔想不想过（0 = 只知道 role，还没问过协议端；1 = 问过了）
              title_checked INTEGER NOT NULL DEFAULT 0,
              updated_unix  INTEGER NOT NULL DEFAULT 0,
              PRIMARY KEY (uid, group_id)
            );

            -- 某个人的发言（按 uid + 群号 + seq）。
            -- ⚠ 主键必须带 group_id：seq 是**会话内**序号，A 群和 B 群的序号会重叠（都是 1、2、3…），
            -- 不带群号就会把另一个群的发言当成冲突丢掉（踩过：S8 里 B 群的档案全是空的）。
            CREATE TABLE IF NOT EXISTS member_messages(
              uid        TEXT NOT NULL,
              group_id   INTEGER NOT NULL DEFAULT 0,
              seq        INTEGER NOT NULL,
              group_name TEXT,
              text       TEXT NOT NULL,
              time_unix  INTEGER NOT NULL,
              PRIMARY KEY (uid, group_id, seq)
            );
            CREATE INDEX IF NOT EXISTS ix_member_messages_time ON member_messages(uid, time_unix);

            -- 长期画像：一个人在一个会话范围（群/私聊）里一份
            CREATE TABLE IF NOT EXISTS member_summaries(
              uid           TEXT NOT NULL,
              scope         TEXT NOT NULL,
              text          TEXT NOT NULL,
              through_seq   INTEGER NOT NULL DEFAULT 0,
              updated_unix  INTEGER NOT NULL DEFAULT 0,
              folded_count  INTEGER NOT NULL DEFAULT 0,
              override_text TEXT NOT NULL DEFAULT '',
              evidence_json TEXT NOT NULL DEFAULT '',
              PRIMARY KEY (uid, scope)
            );

            CREATE TABLE IF NOT EXISTS mood(
              id           INTEGER PRIMARY KEY CHECK (id = 1),
              text         TEXT,
              updated_unix INTEGER
            );

            -- 心情的客观来源：最近被戳的时刻（窗口外的会被清掉）
            CREATE TABLE IF NOT EXISTS mood_pokes(
              at_unix INTEGER PRIMARY KEY
            );

            CREATE TABLE IF NOT EXISTS heard_songs(
              key              TEXT PRIMARY KEY,
              platform         TEXT NOT NULL DEFAULT '',
              song_id          TEXT NOT NULL DEFAULT '',
              title            TEXT NOT NULL DEFAULT '',
              artist           TEXT NOT NULL DEFAULT '',
              album            TEXT NOT NULL DEFAULT '',
              duration_seconds REAL NOT NULL DEFAULT 0,
              features         TEXT NOT NULL DEFAULT '',
              lyric_excerpt    TEXT NOT NULL DEFAULT '',
              first_heard_unix INTEGER NOT NULL DEFAULT 0,
              last_heard_unix  INTEGER NOT NULL DEFAULT 0,
              heard_count      INTEGER NOT NULL DEFAULT 0
            );

            -- 表情包索引（图片本体仍放 stickers/ 目录，库里只存元数据）
            CREATE TABLE IF NOT EXISTS stickers(
              id                TEXT PRIMARY KEY,
              hash              TEXT NOT NULL DEFAULT '',
              file              TEXT NOT NULL DEFAULT '',
              ext               TEXT NOT NULL DEFAULT 'png',
              bytes             INTEGER NOT NULL DEFAULT 0,
              added_unix        INTEGER NOT NULL DEFAULT 0,
              last_used_unix    INTEGER NOT NULL DEFAULT 0,
              uses              INTEGER NOT NULL DEFAULT 0,
              from_uid          TEXT,
              from_group        INTEGER NOT NULL DEFAULT 0,
              description       TEXT,
              tags              TEXT,
              is_sticker        INTEGER,
              described         INTEGER NOT NULL DEFAULT 0,
              describe_attempts INTEGER NOT NULL DEFAULT 0,
              scope_tenant_id   TEXT NOT NULL DEFAULT 'global_approved'
            );

            -- Retained legacy own-message data (including imported JSON): never infer scope from a bare id.
            CREATE TABLE IF NOT EXISTS own_messages(message_id INTEGER PRIMARY KEY, text TEXT NOT NULL, at_unix INTEGER NOT NULL);
            -- Legacy rows stay untouched: a bare id has no provable platform/account/conversation scope.
            CREATE TABLE IF NOT EXISTS own_messages_scoped(
              conversation_key TEXT NOT NULL, native_message_id TEXT NOT NULL, text TEXT NOT NULL,
              at_unix INTEGER NOT NULL, PRIMARY KEY (conversation_key, native_message_id));
            CREATE TABLE IF NOT EXISTS feishu_webhook_dedup(event_key TEXT PRIMARY KEY, seen_unix INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS security_audit_log(
              id             INTEGER PRIMARY KEY AUTOINCREMENT,
              event_type     TEXT NOT NULL,
              actor_id       TEXT NOT NULL,
              tenant_id      TEXT NOT NULL,
              action_detail  TEXT NOT NULL,
              policy_version TEXT NOT NULL,
              prev_hash      TEXT NOT NULL,
              curr_hash      TEXT NOT NULL,
              created_at     TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_security_audit_log_time
              ON security_audit_log(created_at, id);
            """);
        CreateModelProviderTable(conn);
        CreateAuxiliaryTables(conn);
    }

    private static void CreateAuxiliaryTables(SqliteConnection conn)
        => Exec(conn, """
            CREATE TABLE IF NOT EXISTS jargons(
              id           INTEGER PRIMARY KEY AUTOINCREMENT,
              scope        TEXT NOT NULL,
              phrase       TEXT NOT NULL,
              meaning      TEXT NOT NULL,
              status       INTEGER NOT NULL DEFAULT 0,
              hit_count    INTEGER NOT NULL DEFAULT 1,
              created_unix INTEGER NOT NULL DEFAULT 0,
              updated_unix INTEGER NOT NULL DEFAULT 0,
              UNIQUE(scope, phrase)
            );
            CREATE INDEX IF NOT EXISTS ix_jargons_scope_status ON jargons(scope, status);

            CREATE TABLE IF NOT EXISTS episodes(
              id            INTEGER PRIMARY KEY AUTOINCREMENT,
              scope         TEXT NOT NULL,
              title         TEXT NOT NULL,
              summary       TEXT NOT NULL,
              participants  TEXT NOT NULL,
              tags          TEXT NOT NULL,
              importance    INTEGER NOT NULL DEFAULT 1,
              occurred_unix INTEGER NOT NULL DEFAULT 0,
              created_unix  INTEGER NOT NULL DEFAULT 0,
              updated_unix  INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_episodes_scope_time ON episodes(scope, occurred_unix);

            CREATE TABLE IF NOT EXISTS prompt_templates(
              id           INTEGER PRIMARY KEY AUTOINCREMENT,
              key          TEXT NOT NULL,
              version_id   TEXT NOT NULL,
              content      TEXT NOT NULL,
              label        TEXT,
              is_active    INTEGER NOT NULL DEFAULT 0,
              created_unix INTEGER NOT NULL DEFAULT 0,
              UNIQUE(key, version_id)
            );
            CREATE INDEX IF NOT EXISTS ix_prompt_templates_key ON prompt_templates(key, is_active);
            """);

    private static void CreateModelProviderTable(SqliteConnection conn)
        => Exec(conn, """
            CREATE TABLE IF NOT EXISTS model_providers(
              id                         TEXT PRIMARY KEY,
              priority                   INTEGER NOT NULL,
              name                       TEXT NOT NULL,
              base_url                   TEXT NOT NULL,
              model_name                 TEXT NOT NULL,
              secret_key_ref             TEXT NOT NULL,
              protocol                   INTEGER NOT NULL DEFAULT 0,
              options                    TEXT,
              is_enabled                 INTEGER NOT NULL DEFAULT 1,
              circuit_state              TEXT NOT NULL DEFAULT 'closed',
              consecutive_hard_failures  INTEGER NOT NULL DEFAULT 0,
              cooldown_until             TEXT,
              updated_at                 TEXT NOT NULL DEFAULT (datetime('now'))
            );
            """);

    /// <summary>
    /// 任务台账（#116）：一份任务一行，只存形状与计数 —— 提示词、回答正文、工具参数都不进这张表。
    /// 单独成方法是为了让"新库建表"和"老库迁移"共用同一份 DDL，避免两处各抄一遍后漂移。
    /// </summary>
    /// <summary>
    /// 慢/异常轨迹归档（v13 起带缓存用量三列）。单独一个方法而不是塞进 CreateSchema：
    /// 那段 DDL 已经是全 src 最长的方法，再加字段会顶破 ArchitectureProbe 的方法长度线。
    /// </summary>
    private static void CreateTraceArchive(SqliteConnection conn)
    {
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS trace_archive(
              trace_id TEXT PRIMARY KEY,
              tenant_id TEXT NOT NULL,
              status_code TEXT NOT NULL,
              reason_code TEXT,
              total_ms INTEGER NOT NULL,
              stage_timings_json TEXT NOT NULL,
              prompt_tokens INTEGER NOT NULL DEFAULT 0,
              completion_tokens INTEGER NOT NULL DEFAULT 0,
              fallback_hops INTEGER NOT NULL DEFAULT 0,
              -- v13（#135）：输入缓存用量三态。可空 = 上游没提供（未知），0 = 明确没命中。
              cached_prompt_tokens INTEGER,
              cache_write_tokens INTEGER,
              cache_usage_unknown INTEGER NOT NULL DEFAULT 0,
              created_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_trace_archive_time
              ON trace_archive(created_at, status_code);
            """);
    }

    private static void CreateAgentTaskLedger(SqliteConnection conn)
    {
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS agent_tasks(
              id               TEXT PRIMARY KEY,
              state            INTEGER NOT NULL,
              error_code       TEXT NOT NULL DEFAULT '',
              source_key       TEXT NOT NULL DEFAULT '',
              session_id       TEXT NOT NULL DEFAULT '',
              target           TEXT NOT NULL DEFAULT '',
              created_at       TEXT NOT NULL DEFAULT '',
              updated_at       TEXT NOT NULL DEFAULT '',
              duration_ms      INTEGER NOT NULL DEFAULT 0,
              tool_calls       INTEGER NOT NULL DEFAULT 0,
              cancel_requested INTEGER NOT NULL DEFAULT 0,
              result_chars     INTEGER NOT NULL DEFAULT 0,
              result_truncated INTEGER NOT NULL DEFAULT 0,
              boot_seq         INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_agent_tasks_updated ON agent_tasks(updated_at);
            """);
    }

    /// <summary>
    /// 按 <c>PRAGMA user_version</c> 逐版补列：v1 基线、v2 会话 next_seq、v3 成员消息主键补 group_id、
    /// v4 成员身份补 title_checked。每一步都自带"是不是已经有了"的内省，重复执行只是空转。
    /// ⚠ 这里动的是**迁移语义**：改任何一步都要单独一次带库快照的改动（别顺手优化）。
    /// </summary>
    // SQLite CHECK changes require rebuilding the table while retaining every user mode.
    private static void WidenConfigurationFieldModes(SqliteConnection connection, int maximumFieldId)
    {
        // Schema-owned integers only; called inside the migration write transaction.
        Exec(connection, $"""
            CREATE TABLE configuration_field_modes_upgrade(
              field_id INTEGER PRIMARY KEY CHECK(field_id BETWEEN 1 AND {maximumFieldId}),
              user_mode INTEGER NOT NULL CHECK(user_mode BETWEEN 0 AND 2)
            );
            INSERT INTO configuration_field_modes_upgrade(field_id,user_mode)
              SELECT field_id,user_mode FROM configuration_field_modes;
            DROP TABLE configuration_field_modes;
            ALTER TABLE configuration_field_modes_upgrade RENAME TO configuration_field_modes;
            """);
    }

    internal static void SetSchemaVersion(SqliteConnection connection, int version)
    {
        if (version is not (1 or 2 or 3 or 4 or 6 or 7 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 or 17 or 18 or 19)) throw new ArgumentException("invalid_legacy_schema");
        Exec(connection, $"PRAGMA user_version = {version};");
    }

    private static bool HasLegacyColumn(SqliteConnection connection, string table, string column, bool primaryKeyOnly)
    {
        // v10 加入 model_providers：列内省复用这一条语句，别再复制一份 SELECT pragma_table_info。
        if (table is not ("conversations" or "messages" or "member_messages" or "member_roles" or "stickers" or "member_summaries" or "model_providers" or "trace_archive"))
            throw new ArgumentException("invalid_legacy_table");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM pragma_table_info($table) WHERE name=$column AND ($pk=0 OR pk>0)";
        command.Parameters.AddWithValue("$table", table); command.Parameters.AddWithValue("$column", column);
        command.Parameters.AddWithValue("$pk", primaryKeyOnly ? 1 : 0);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static bool HasLegacyTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name=$table";
        command.Parameters.AddWithValue("$table", table);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static void ApplyMigrations(SqliteConnection conn, long version)
    {
        if (version < 1)
        {
            Write(conn2 => SetSchemaVersion(conn2, 1));
        }

        // v2：会话行补 next_seq（老库升级用；新库建表时已经有了）
        if (version < 2)
        {
            var hasColumn = HasLegacyColumn(conn, "conversations", "next_seq", false);
            if (!hasColumn)
            {
                Write(conn2 => Exec(conn2, "ALTER TABLE conversations ADD COLUMN next_seq INTEGER NOT NULL DEFAULT 0;"));
            }

            Write(conn2 => SetSchemaVersion(conn2, 2));
        }

        // v3：member_messages 的主键补上 group_id（旧版 A/B 群序号重叠会互相覆盖）
        if (version < 3)
        {
            var pkHasGroup = HasLegacyColumn(conn, "member_messages", "group_id", true);
            if (!pkHasGroup)
            {
                // 这张表是“发言原文缓存”（长期画像在 member_summaries 里，不受影响），
                // 重建一次比写一个数据搬迁脚本简单得多；旧的 JSON 导入会在新库上重跑。
                Write(conn2 =>
                {
                    Exec(conn2, "DROP TABLE IF EXISTS member_messages;");
                    Exec(conn2, """
                        CREATE TABLE member_messages(
                          uid        TEXT NOT NULL,
                          group_id   INTEGER NOT NULL DEFAULT 0,
                          seq        INTEGER NOT NULL,
                          group_name TEXT,
                          text       TEXT NOT NULL,
                          time_unix  INTEGER NOT NULL,
                          PRIMARY KEY (uid, group_id, seq)
                        );
                        CREATE INDEX IF NOT EXISTS ix_member_messages_time ON member_messages(uid, time_unix);
                        """);
                });
            }

            Write(conn2 => SetSchemaVersion(conn2, 3));
        }

        // v4：member_roles 补 title_checked（区分“只知道 role”与“头衔问过了”）。
        // 新库建表时就有这一列；这里只是兼容“跑过中间版本”的库。
        if (version < 4)
        {
            var hasColumn = HasLegacyColumn(conn, "member_roles", "title_checked", false);
            if (!hasColumn)
            {
                Write(conn2 => Exec(conn2,
                    "ALTER TABLE member_roles ADD COLUMN title_checked INTEGER NOT NULL DEFAULT 0;"));
            }

            Write(conn2 => SetSchemaVersion(conn2, 4));
        }

        // v6：Provider 注册表与熔断状态持久化；新库建表已完成，旧库在这里补齐版本标记。
        if (version < 6)
        {
            Write(CreateModelProviderTable);
            Write(conn2 => SetSchemaVersion(conn2, 6));
        }

        // v7：stickers 补 scope_tenant_id；tenant_quotas 的创建并入 v15 原子用量迁移。
        if (version < 7)
        {
            var hasScopeTenant = HasLegacyColumn(conn, "stickers", "scope_tenant_id", false);
            if (!hasScopeTenant)
            {
                Write(conn2 => Exec(conn2,
                    "-- add scope_tenant_id\nALTER TABLE stickers ADD COLUMN scope_tenant_id TEXT NOT NULL DEFAULT 'global_approved';"));
            }

            Write(conn2 => SetSchemaVersion(conn2, 7));
        }

        // v8：飞书 Webhook event_id / nonce 去重持久化。

        // v9：画像双层模型（补齐 override_text 与 evidence_json）
        if (version < 9)
        {
            var hasOverride = HasLegacyColumn(conn, "member_summaries", "override_text", false);
            if (!hasOverride)
            {
                Write(conn2 => Exec(conn2,
                    "ALTER TABLE member_summaries ADD COLUMN override_text TEXT NOT NULL DEFAULT '';\nALTER TABLE member_summaries ADD COLUMN evidence_json TEXT NOT NULL DEFAULT '';"));
            }

            Write(conn2 => SetSchemaVersion(conn2, 9));
        }

        // v10：Provider 协议（protocol）与协议附加项（options）。
        // 新库建表时两列已经在；跑过 v6~v9 的库在这里补，逐列内省，重复执行只是空转。
        if (version < 10)
        {
            if (!HasLegacyColumn(conn, "model_providers", "protocol", false))
                Write(conn2 => Exec(conn2, "ALTER TABLE model_providers ADD COLUMN protocol INTEGER NOT NULL DEFAULT 0;"));
            if (!HasLegacyColumn(conn, "model_providers", "options", false))
                Write(conn2 => Exec(conn2, "ALTER TABLE model_providers ADD COLUMN options TEXT;"));
            Write(conn2 => SetSchemaVersion(conn2, 10));
        }

        // v11：飞书私聊名单成为独立配置字段（#133，字段号 147），configuration_field_modes 的
        // field_id 上限从 142 放宽到 147。SQLite 改不了 CHECK，只能整表重建（旧库才有这张表）。
        if (version < 11)
        {
            if (HasLegacyTable(conn, "configuration_field_modes"))
            {
                Write(conn2 => WidenConfigurationFieldModes(conn2, 147));
            }
            Write(conn2 => SetSchemaVersion(conn2, 11));
        }

        // v12：任务台账 agent_tasks（#116）。只加表，不动既有列 —— 迁移是**只前向**的：
        // 新库一建就有这张表，跑过旧版的库在这里补建并打版本号。
        if (version < 12)
        {
            Write(CreateAgentTaskLedger);
            Write(conn2 => SetSchemaVersion(conn2, 12));
        }

        // v13：慢轨迹归档补三列缓存用量（#135）。旧行留在原处，两列缓存用量读出来就是 null（未知），
        // 不会把「不知道」写成 0。ALTER 只加列，不动既有行的既有值。
        if (version < 13)
        {
            Write(conn2 =>
            {
                if (!HasLegacyColumn(conn2, "trace_archive", "cached_prompt_tokens", primaryKeyOnly: false))
                {
                    Exec(conn2, "ALTER TABLE trace_archive ADD COLUMN cached_prompt_tokens INTEGER;");
                }

                if (!HasLegacyColumn(conn2, "trace_archive", "cache_write_tokens", primaryKeyOnly: false))
                {
                    Exec(conn2, "ALTER TABLE trace_archive ADD COLUMN cache_write_tokens INTEGER;");
                }

                if (!HasLegacyColumn(conn2, "trace_archive", "cache_usage_unknown", primaryKeyOnly: false))
                {
                    Exec(conn2, "ALTER TABLE trace_archive ADD COLUMN cache_usage_unknown INTEGER NOT NULL DEFAULT 0;");
                }
            });
            Write(conn2 => SetSchemaVersion(conn2, 13));
        }

        // v14: reply pacing adds configuration field IDs 148–152 (#151).
        if (version < 14)
            Write(conn2 =>
            {
                if (HasLegacyTable(conn2, "configuration_field_modes"))
                    WidenConfigurationFieldModes(conn2, 152);
                SetSchemaVersion(conn2, 14);
            });
    }

    /// <summary>
    /// 把库文件 / 备份文件收紧到 600（Unix 才有效；Windows 上没有这个权限位，直接跳过）。
    ///
    /// 为什么不是只在 <c>SecretsStore</c> 里做：那个调用点只覆盖“存过密钥”的那次写入，
    /// 而库从第一次启动起就可能含敏感数据，备份产物更是完全绕开了它。
    /// 失败只告警不抛：权限设不上（只读挂载、非 root 的奇怪 umask）不该让服务起不来。
    /// </summary>
    private static void RestrictFilePermissions(string path, string label)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception)
        {
            FileLog.Warn("Database", $"{label}权限设置失败（仍可用，但请手工 chmod 600）：{exception.Message}");
        }
    }

    /// <summary>执行 SQLite WAL checkpoint（默认 PASSIVE；停机收口传 truncate: true）。</summary>
    public static void CheckpointWal(bool truncate = false)
    {
        RejectNestedWrite();
        lock (WriteGate)
        {
            if (!IsReady) return;
            using var conn = Open();
            CheckpointWalCore(conn, truncate);
        }
    }

    private static void CheckpointWalCore(SqliteConnection conn, bool truncate)
    {
        var mode = truncate ? "TRUNCATE" : "PASSIVE";
        Exec(conn, $"PRAGMA wal_checkpoint({mode});");
    }

    /// <summary>
    /// 在线备份 SQLite 数据库（VACUUM INTO），默认保留最近 3 份。
    /// </summary>
    public static string VacuumIntoBackup(string? backupDir = null, int maxRetained = 3)
    {
        RejectNestedWrite();
        lock (WriteGate)
        {
            if (!IsReady) throw new InvalidOperationException("database_not_initialized");
            return VacuumIntoBackupCore(backupDir, maxRetained);
        }
    }

    private static string VacuumIntoBackupCore(string? backupDir, int maxRetained)
    {
        var targetDir = backupDir ?? Path.Combine(Path.GetDirectoryName(FilePath)!, "backups");
        var dirInfo = new DirectoryInfo(targetDir);
        if (!dirInfo.Exists)
        {
            dirInfo.Create();
        }

        var timestamp = Clock.UtcNow.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..6];
        var backupPath = Path.Combine(targetDir, $"qqchat_daily_{timestamp}.db");
        var escapedPath = backupPath.Replace("'", "''");

        using (var conn = Open())
        {
            Exec(conn, $"VACUUM INTO '{escapedPath}';");
            CheckpointWalCore(conn, truncate: false);
        }

        // 备份里同样装着明文 secrets（secrets 表的 value 是明文）：产物一落地就收紧权限。
        RestrictFilePermissions(backupPath, "备份文件");

        try
        {
            var files = dirInfo.GetFiles("qqchat_daily_*.db")
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();
            if (files.Count > maxRetained)
            {
                foreach (var old in files.Skip(maxRetained))
                {
                    try { old.Delete(); } catch { }
                }
            }
        }
        catch
        {
            // 清理旧备份失败不阻碍本次备份成果
        }

        return backupPath;
    }
}
