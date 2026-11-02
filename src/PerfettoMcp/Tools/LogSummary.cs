using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PerfettoMcp.Perfetto;

namespace PerfettoMcp.Tools;

// Repeated W / E / F log lines grouped by tag and message pattern: numbers, hex and hashes become placeholders and
// the message is cut at its first clause, so per-call ids, tids and item names fold into one row.
internal static partial class LogSummary
{
    private const int KeyLength = 40;

    public static string Pattern(string msg)
    {
        string s = Hex().Replace(msg, "0x#");
        s = Hash().Replace(s, "#");
        s = Number().Replace(s, "N");
        s = Space().Replace(s, " ").Trim();
        int colon = s.Length > 16 ? s.IndexOf(':', 16) : -1;
        int cut = colon >= 0 ? Math.Min(colon, KeyLength) : Math.Min(s.Length, KeyLength);
        return s[..cut].TrimEnd();
    }

    public static bool LooksLikeFailure(string level, string sample) =>
        level is "E" or "F" || Failure().IsMatch(sample);

    public static bool IsGoogle(string? process) =>
        process is not null && (process.StartsWith("com.google.", StringComparison.Ordinal)
            || process.StartsWith("com.android.vending", StringComparison.Ordinal));

    // `filter`: predicate on android_logs `l` (and `p` = its process). Returns (others, google) tables.
    public static async Task<(JsonObject Others, JsonObject Google)> RepeatedAsync(Func<string, Task<QueryTable>> run, string filter,
        int minCount, int limit, int maxSampleLen = 200)
    {
        QueryTable t = await run($"""
            SELECT l.tag, l.msg, MAX(l.prio) AS prio, COUNT(*) AS n, GROUP_CONCAT(DISTINCT l.utid) AS utids,
                   MAX(p.name) AS process, MIN(l.ts) AS first_ts
            FROM android_logs l LEFT JOIN thread t USING (utid) LEFT JOIN process p USING (upid)
            WHERE l.prio >= 5 AND {filter}
            GROUP BY l.tag, l.msg ORDER BY n DESC LIMIT 20000
            """).ConfigureAwait(false);
        List<Group> groups = t.Rows
            .Select(r => (Tag: r[0] as string ?? string.Empty, Msg: r[1] as string ?? string.Empty, Prio: Convert.ToInt64(r[2] ?? 0L),
                N: Convert.ToInt64(r[3] ?? 0L), Utids: (r[4] as string ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries),
                Process: r[5] as string, FirstTs: Convert.ToInt64(r[6] ?? 0L)))
            .GroupBy(r => (r.Tag, Pattern(r.Msg)))
            .Select(g => new Group(
                "??VDIWEF"[(int)Math.Clamp(g.Max(x => x.Prio), 0, 7)].ToString(),
                g.Key.Tag,
                g.Sum(x => x.N),
                g.Count(),
                g.SelectMany(x => x.Utids).Distinct().Count(),
                g.GroupBy(x => x.Process).OrderByDescending(p => p.Sum(x => x.N)).First().Key,
                g.Min(x => x.FirstTs),
                g.OrderByDescending(x => x.N).First().Msg.Trim()))
            .Where(g => g.N >= minCount)
            .OrderByDescending(g => g.N)
            .ToList();
        JsonObject Table(IEnumerable<Group> rows)
        {
            JsonArray arr = new();
            foreach (Group g in rows.Take(limit))
            {
                arr.Add(new JsonArray(g.Level, g.Tag, g.Process, g.N, g.Variants, g.Threads, g.FirstTs,
                    g.Sample.Length > maxSampleLen ? g.Sample[..maxSampleLen] + "..." : g.Sample));
            }
            return new JsonObject
            {
                ["columns"] = new JsonArray("level", "tag", "process", "lines", "variants", "threads", "first_ts", "sample"),
                ["rows"] = arr
            };
        }
        return (Table(groups.Where(g => !IsGoogle(g.Process))), Table(groups.Where(g => IsGoogle(g.Process))));
    }

    private sealed record Group(string Level, string Tag, long N, int Variants, int Threads, string? Process, long FirstTs, string Sample);

    [GeneratedRegex(@"0x[0-9a-fA-F]+")]
    private static partial Regex Hex();

    // Hex-looking tokens of 6+ characters mixing digits and letters (hashes, object ids such as `gzqt@d8d4db3e`).
    [GeneratedRegex(@"(?<![0-9A-Za-z])(?=[0-9a-fA-F]*[a-fA-F])(?=[0-9a-fA-F]*[0-9])[0-9a-fA-F]{6,}(?![0-9A-Za-z])")]
    private static partial Regex Hash();

    [GeneratedRegex(@"fail|error|denied|cannot|can't|unable|not found|no such|exception|invalid", RegexOptions.IgnoreCase)]
    private static partial Regex Failure();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
