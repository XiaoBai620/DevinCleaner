using System.Text.Json;
using DevinCleaner.Engine;
using Microsoft.Data.Sqlite;

namespace DevinCleaner.Tests;

// Synthetic data only. Never point this fixture at a real Devin data directory.
public sealed class Fixture : IDisposable
{
    public static readonly string[] Ids = ["alpha-session", "beta-session", "gamma-session"];
    private const string Prefix = "devin-cleaner-test-";

    // Same chat_message shape Devin writes: system prompt, user turn, assistant reply.
    public static readonly string[] Messages =
    [
        """{"message_id":"m0","role":"system","content":"invented system prompt","metadata":null}""",
        """{"message_id":"m1","role":"user","content":"invented question","metadata":null}""",
        """{"message_id":"m2","role":"assistant","content":"invented answer","metadata":null}""",
    ];

    private static List<SchemaObject> ReadSchema(string file) =>
        JsonSerializer.Deserialize<List<SchemaObject>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file)), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static readonly List<SchemaObject> Schema = ReadSchema("fixture-schema.json");
    private static readonly List<SchemaObject> LegacySchema = ReadSchema("fixture-schema-v16.json");

    public string Base { get; }
    public string DataRoot { get; }
    public string BackupRoot { get; }
    public bool Running { get; set; }
    public Cleaner Cleaner { get; }

    public Fixture(bool legacy = false)
    {
        SessionTables = legacy ? LegacyTables : [.. LegacyTables, "subagent_heads", "live_row_times", "session_window_tools"];
        Base = Directory.CreateTempSubdirectory(Prefix).FullName;
        DataRoot = Path.Combine(Base, "synthetic-devin");
        BackupRoot = Path.Combine(Base, "backups");
        try
        {
            Populate(legacy);
            Cleaner = new Cleaner(DataRoot, BackupRoot, () => new ProcessState(Running, Running ? ["devin (42)"] : []));
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        var full = Path.GetFullPath(Base);
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\'), Path.GetDirectoryName(full));
        Assert.StartsWith(Prefix, Path.GetFileName(full));
        if (Directory.Exists(full)) Directory.Delete(full, true);
    }

    private void Populate(bool legacy)
    {
        Directory.CreateDirectory(Path.Combine(DataRoot, "session_locks"));
        using var db = Open();
        Exec(db, "PRAGMA journal_mode=WAL");
        // The virtual table creates its own FTS5 shadow tables. Install triggers before inserting messages.
        foreach (var o in legacy ? LegacySchema : Schema) Exec(db, o.Sql);
        for (var v = 1; v <= (legacy ? 16 : 21); v++) Exec(db, "INSERT INTO refinery_schema_history VALUES ($p0,$p1,'2026-01-01','0')", v, $"migration_{v}");
        for (var i = 0; i < Ids.Length; i++)
        {
            Exec(db, "INSERT INTO sessions (id,working_directory,backend_type,model,agent_mode,created_at,last_activity_at,title,hidden,main_chain_id) VALUES ($p0,$p1,'local','synthetic-model','normal',$p2,$p3,$p4,$p5,2)",
                Ids[i], $@"C:\synthetic\project-{i}", 1780000000L + i, 1780001000L + i, $"Synthetic chat {i + 1}", i == 2 ? 1 : 0);
            for (var n = 0; n < 3; n++)
                Exec(db, "INSERT INTO message_nodes (session_id,node_id,parent_node_id,chat_message,created_at) VALUES ($p0,$p1,$p2,$p3,1)", Ids[i], n, n == 0 ? null : n - 1, Messages[n]);
            Exec(db, "INSERT INTO tool_call_state (session_id,tool_call_id,tool_call_json,tool_call_update_json) VALUES ($p0,'call-1','{}','{}')", Ids[i]);
            if (!legacy)
            {
                Exec(db, "UPDATE tool_call_state SET source_node_ids='[1,2]' WHERE session_id=$p0", Ids[i]);
                Exec(db, "INSERT INTO subagent_heads VALUES ($p0,'agent-1',2,1)", Ids[i]);
                Exec(db, "INSERT INTO live_row_times VALUES ($p0,'row-1','2026-12-24T00:00:00Z')", Ids[i]);
                Exec(db, "INSERT INTO session_window_tools VALUES ($p0,'[]')", Ids[i]);
            }
            Exec(db, "INSERT INTO prompt_history (content,timestamp,session_id) VALUES ('invented prompt',1,$p0)", Ids[i]);
            Exec(db, "INSERT INTO rendered_commits (session_id,sequence_number,rendered_html,created_at) VALUES ($p0,1,'<p>invented</p>',1)", Ids[i]);
            File.WriteAllText(LockPath(Ids[i]), "1\n");
        }
        Exec(db, "INSERT INTO app_state VALUES ('schema_compat_version','0')");
        File.WriteAllText(LockPath("orphan-one"), "999999\n");
        File.WriteAllText(LockPath("orphan-two"), "999999\n");
    }

    public string LockPath(string id) => Path.Combine(DataRoot, "session_locks", id + ".lock");

    // Mirrors Devin: an active session keeps its lock file open.
    public FileStream HoldLock(string id) => new(LockPath(id), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

    public SqliteConnection Open()
    {
        var db = new SqliteConnection($"Data Source={Path.Combine(DataRoot, "sessions.db")};Pooling=False");
        db.Open();
        return db;
    }

    public static void Exec(SqliteConnection db, string sql, params object?[] args)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++) command.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public long Count(string table, string id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {(table == "sessions" ? "id" : "session_id")}=$p0";
        command.Parameters.AddWithValue("$p0", id);
        return (long)command.ExecuteScalar()!;
    }

    private static readonly string[] LegacyTables = ["sessions", "message_nodes", "tool_call_state", "prompt_history", "rendered_commits"];
    public IReadOnlyList<string> SessionTables { get; }
    public const int RowsPerSession = 10;

    public long Total(string id) => SessionTables.Sum(t => Count(t, id));

    private sealed record SchemaObject(string Name, string Type, string Sql);
}
