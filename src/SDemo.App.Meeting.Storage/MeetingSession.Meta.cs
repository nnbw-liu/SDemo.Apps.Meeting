using Microsoft.Data.Sqlite;

namespace SDemo.App.Meeting.Storage;

/// <summary>键值元数据（kB 引用同步快照等进程级小状态）。</summary>
public sealed partial class MeetingSession
{
    public string? GetMeta(string key)
    {
        using var conn = _db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT v FROM mtg_meta WHERE k = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        using var conn = _db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO mtg_meta (k, v) VALUES ($k, $v)
            ON CONFLICT(k) DO UPDATE SET v = excluded.v;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }
}
