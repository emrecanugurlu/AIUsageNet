using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AIUsageNet;

/// <summary>
/// Reads usage from Google Antigravity (Gemini-based editor).
/// Each conversation is an SQLite file in ~/.gemini/antigravity/conversations/*.db;
/// each model call is stored as protobuf in the gen_metadata table.
/// Fields (reverse engineered): 1.19 = model name, 1.4 = usage
/// (2 input, 3 output, 4 cache write, 5 cache read), 1.20 = key/value pairs
/// (last_step_index → field 1.1 of that step in the steps table = Unix time).
/// </summary>
public static class AntigravityLoader
{
    static readonly Regex EffortSuffix = new(@"^(claude-.+?)-(low|medium|high|xhigh|max)$", RegexOptions.Compiled);

    // Conversations that haven't changed since the last refresh aren't copied and read again.
    static readonly Dictionary<string, FileCache> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static List<UsageRecord> Load() => Load(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "conversations"), []);

    internal static List<UsageRecord> Load(string home, List<string> errors)
    {
        var list = new List<UsageRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dir = home;
        if (!Directory.Exists(dir)) { Cache.Clear(); return list; }

        foreach (var db in Directory.EnumerateFiles(dir, "*.db"))
        {
            seen.Add(db);
            var stamp = FileCache.StampOf(db) + "/" + FileCache.StampOf(db + "-wal");
            if (!Cache.TryGetValue(db, out var fc) || fc.Stamp != stamp)
            {
                var next = new FileCache { Stamp = stamp, Session = Path.GetFileNameWithoutExtension(db) };
                try
                {
                    ReadCopy(db, next);
                    Cache[db] = fc = next;
                }
                catch (Exception e)
                {
                    errors.Add($"{Path.GetFileName(db)}: {e.Message}");
                    if (fc == null) continue;
                }
            }
            if (fc.Invalid > 0) errors.Add($"{Path.GetFileName(db)}: {L.T("status.badRecords", fc.Invalid)}");
            list.AddRange(fc.Records);
        }
        FileCache.Prune(Cache, seen);
        return list;
    }

    static void ReadCopy(string db, FileCache cache)
    {
        // The file may be locked while Antigravity is running: read from a temporary copy.
        // The process id keeps two running copies of this app from using the same file.
        var tmp = Path.Combine(Path.GetTempPath(), $"aiusage_{Environment.ProcessId}_{Path.GetFileName(db)}");
        try
        {
            CopyShared(db, tmp);
            if (File.Exists(db + "-wal")) CopyShared(db + "-wal", tmp + "-wal");
            ReadDb(tmp, cache);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(tmp); TryDelete(tmp + "-wal"); TryDelete(tmp + "-shm");
        }
    }

    static void ReadDb(string path, FileCache cache)
    {
        using var con = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        con.Open();

        // Step index → time
        var stepTime = new Dictionary<long, long>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT idx, metadata FROM steps";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(1)) continue;
                var meta = (byte[])r[1];
                if (Proto.Find(meta, 1) is { } created && Proto.Varint(created, 1) is { } secs)
                {
                    if (secs <= (ulong)DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                        stepTime[r.GetInt64(0)] = (long)secs;
                    else cache.Invalid++;
                }
            }
        }

        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT data FROM gen_metadata";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                var root = Proto.Find((byte[])r[0], 1);
                if (root == null) continue;
                var model = Proto.String(root, 19);
                var usage = Proto.Find(root, 4);
                if (string.IsNullOrEmpty(model) || usage == null) continue;

                DateTime? time = null;
                foreach (var kv in Proto.All(root, 20))
                {
                    if (Proto.String(kv, 1) == "last_step_index"
                        && long.TryParse(Proto.String(kv, 2), out var step)
                        && stepTime.TryGetValue(step, out var secs))
                        time = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime;
                }

                var m = EffortSuffix.Match(model);
                cache.Records.Add(new UsageRecord
                {
                    Source = "Antigravity",
                    Model = m.Success ? m.Groups[1].Value : model,
                    Session = cache.Session, Time = time, Day = time is { } dt ? DateOnly.FromDateTime(dt) : null,
                    Input = (long)(Proto.Varint(usage, 2) ?? 0),
                    Output = (long)(Proto.Varint(usage, 3) ?? 0),
                    CacheWrite = (long)(Proto.Varint(usage, 4) ?? 0),
                    CacheRead = (long)(Proto.Varint(usage, 5) ?? 0),
                });
            }
        }
    }

    static void CopyShared(string src, string dst)
    {
        using var i = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var o = new FileStream(dst, FileMode.Create, FileAccess.Write);
        i.CopyTo(o);
    }

    static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
}

/// <summary>Minimal schema-less protobuf reader.</summary>
static class Proto
{
    static bool ReadVarint(byte[] b, ref int i, out ulong v)
    {
        v = 0; int shift = 0;
        while (i < b.Length && shift < 64)
        {
            byte x = b[i++];
            v |= (ulong)(x & 0x7F) << shift;
            if (x < 0x80) return true;
            shift += 7;
        }
        return false;
    }

    /// <summary>Returns the message's fields in order (field number, wire type, varint value, length-delimited bytes).</summary>
    static IEnumerable<(int Field, int Type, ulong Value, byte[]? Bytes)> Fields(byte[] b)
    {
        int i = 0;
        while (i < b.Length)
        {
            if (!ReadVarint(b, ref i, out var key)) yield break;
            int field = (int)(key >> 3), type = (int)(key & 7);
            if (field == 0) yield break;
            switch (type)
            {
                case 0:
                    if (!ReadVarint(b, ref i, out var v)) yield break;
                    yield return (field, 0, v, null);
                    break;
                case 1: if (i + 8 > b.Length) yield break; i += 8; break;
                case 5: if (i + 4 > b.Length) yield break; i += 4; break;
                case 2:
                    if (!ReadVarint(b, ref i, out var len) || len > (ulong)(b.Length - i)) yield break;
                    var bytes = b.AsSpan(i, (int)len).ToArray();
                    i += (int)len;
                    yield return (field, 2, 0, bytes);
                    break;
                default: yield break;
            }
        }
    }

    public static byte[]? Find(byte[] b, int field) =>
        Fields(b).Where(f => f.Field == field && f.Type == 2).Select(f => f.Bytes).FirstOrDefault();

    public static IEnumerable<byte[]> All(byte[] b, int field) =>
        Fields(b).Where(f => f.Field == field && f.Type == 2).Select(f => f.Bytes!);

    public static ulong? Varint(byte[] b, int field)
    {
        foreach (var f in Fields(b)) if (f.Field == field && f.Type == 0) return f.Value;
        return null;
    }

    public static string? String(byte[] b, int field)
    {
        var bytes = Find(b, field);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }
}
