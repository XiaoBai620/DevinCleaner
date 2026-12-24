using Microsoft.Data.Sqlite;

namespace DevinCleaner.Engine;

// Only exact, reviewed layouts are writable. Never infer support from a version alone.
internal static class Catalog
{
    public const string Database = "sessions.db";
    public const string LockDirectory = "session_locks";
    public const string SchemaHash = "2168d9438a05c113401d95db48c4feb31231fea3b005fb7c8cfffccb6af150bf";
    public const string LegacySchemaHash = "06e148f7dc7ce3ca80187afe9e4a570108714584a98ffdd26efe5e0c3cf36fa3";

    public const string SessionTable = "sessions";
    public const string MigrationTable = "refinery_schema_history";

    internal sealed class Layout(int version, string[] childTables)
    {
        public int Version { get; } = version;
        public IReadOnlyList<string> ChildTables { get; } = childTables;
        public IReadOnlyList<string> SessionTables { get; } = [.. childTables, SessionTable];
        public IReadOnlyList<string> BackupTables { get; } = [MigrationTable, SessionTable, .. childTables];
    }

    private static readonly Layout Legacy = new(16, ["tool_call_state", "rendered_commits", "message_nodes", "prompt_history"]);
    // Devin's message_nodes triggers maintain the shared FTS5 index on delete and restore.
    private static readonly Layout Current = new(21, ["subagent_heads", "live_row_times", "session_window_tools", .. Legacy.ChildTables]);

    public static Layout? Identify(SqliteConnection db)
    {
        var layout = Db.SchemaHash(db) switch
        {
            SchemaHash => Current,
            LegacySchemaHash => Legacy,
            _ => null,
        };
        return layout is not null && Db.Scalar(db, "SELECT max(version) FROM refinery_schema_history") is long version
            && version == layout.Version ? layout : null;
    }

    public static readonly string[] SqliteSuffixes = ["", "-wal"];
    public static readonly TimeSpan PlanLifetime = TimeSpan.FromMinutes(15);

    public static string Describe(string table) => table switch
    {
        SessionTable => "会话元数据（标题、工作目录、模型）",
        "message_nodes" => "对话消息",
        "tool_call_state" => "工具调用记录",
        "prompt_history" => "输入历史",
        "rendered_commits" => "渲染缓存",
        "subagent_heads" => "子代理消息链位置",
        "live_row_times" => "实时行开始时间",
        "session_window_tools" => "会话窗口工具状态",
        _ => table,
    };
}
