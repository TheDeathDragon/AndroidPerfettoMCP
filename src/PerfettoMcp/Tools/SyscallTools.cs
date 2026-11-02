using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PerfettoMcp.Mcp;
using PerfettoMcp.Perfetto;

namespace PerfettoMcp.Tools;

internal sealed class SyscallStatsTool : TraceToolBase
{
    public SyscallStatsTool(TraceManager traces) : base(traces) { }

    public override ToolDescriptor Descriptor { get; } = Describe("syscall_stats",
        """
        System-call rates from raw_syscalls ftrace (record_trace config=syscalls): per thread (default), process or
        syscall the call count and rate, total / max time inside the call, failed calls (ret < 0) and the most common
        errno. Finds busy-waiting and polling threads (thousands of futex / epoll / nanosleep calls per second, often
        timing out) and calls failing in a loop, which use CPU without showing up as slow slices.
        """,
        TimeWindow.AddParams(ProcessSelector.AddParams(new SchemaBuilder()))
            .Str("syscall", "Syscall name GLOB, e.g. `sys_futex`, `sys_epoll*` (default all).")
            .Enum("group_by", "Rows per thread and syscall (default), per process and syscall, or per syscall.",
                "thread", "process", "syscall")
            .Int("limit", "Max rows (default 25).")
            .TraceId());

    public override async Task<ToolCallResult> InvokeAsync(JsonObject args, RequestContext ctx)
    {
        TraceSession s = Traces.Resolve(Args.TraceId(args));
        TimeWindow w = TimeWindow.Parse(args);
        string proc = ProcessSelector.Predicate(args) ?? "1";
        int limit = Args.OptionalInt(args, "limit", 25, 1, 1000);
        string mode = Args.OptionalString(args, "group_by") ?? "thread";
        string nameFilter = Args.OptionalString(args, "syscall") is { Length: > 0 } g ? $"x.name GLOB {SqlText.Literal(g)}" : "x.name GLOB 'sys_*'";
        string owner = ProcessSelector.OwnerUpidOf("t");
        (string key, string cols) = mode switch
        {
            "process" => (owner, "MAX(c.process) AS process, COUNT(DISTINCT c.tid) AS threads"),
            "syscall" => ("NULL", "COUNT(DISTINCT c.tid) AS threads"),
            _ => ("t.utid", "MAX(c.tid) AS tid, MAX(c.thread) AS thread, MAX(c.process) AS process")
        };
        QueryTable t = await RunAsync(s, $"""
            {w.Prelude}WITH c AS (
              SELECT {key} AS k, x.name AS syscall, x.dur, t.tid, t.name AS thread, {ProcessSelector.NameOf("t")} AS process,
                     (SELECT a.int_value FROM args a WHERE a.arg_set_id = x.arg_set_id AND a.key = 'ret') AS ret
              FROM slice x JOIN thread_track tt ON x.track_id = tt.id JOIN thread t USING (utid) LEFT JOIN process p USING (upid)
              WHERE {nameFilter} AND x.ts >= {w.Start} AND x.ts < {w.End} AND {proc}),
            e AS (SELECT k, syscall, ret, ROW_NUMBER() OVER (PARTITION BY k, syscall ORDER BY COUNT(*) DESC) AS rn
                  FROM c WHERE ret < 0 GROUP BY k, syscall, ret)
            SELECT {cols},
                   c.syscall, COUNT(*) AS calls, ROUND(COUNT(*) * 1e9 / ({w.End} - {w.Start}), 1) AS per_s,
                   ROUND(SUM(c.dur) / 1e6, 2) AS total_ms, ROUND(MAX(c.dur) / 1e6, 2) AS max_ms,
                   ROUND(AVG(c.dur) / 1e3, 1) AS avg_us, SUM(c.ret < 0) AS failed,
                   (SELECT e.ret FROM e WHERE e.k IS c.k AND e.syscall = c.syscall AND e.rn = 1) AS top_errno
            FROM c GROUP BY c.k, c.syscall ORDER BY calls DESC LIMIT {limit}
            """, ctx, limit).ConfigureAwait(false);
        if (t.Rows.Count == 0)
        {
            throw new ToolException("No syscall slices in the window: record with `record_trace config=syscalls` "
                + "(ftrace raw_syscalls/sys_enter + sys_exit).");
        }
        JsonObject o = TableFormat.ToJson(t, limit);
        int errCol = t.Columns.IndexOf("top_errno");
        foreach (JsonArray row in o["rows"]!.AsArray().OfType<JsonArray>())
        {
            if (row[errCol] is JsonValue v && v.TryGetValue(out long errno))
            {
                row[errCol] = Errno.TryGetValue(-errno, out string? n) ? $"{n} ({errno})" : errno.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        o["window"] = w.Description;
        return ToolCallResult.Json(o);
    }

    private static readonly Dictionary<long, string> Errno = new()
    {
        [1] = "EPERM",
        [2] = "ENOENT",
        [3] = "ESRCH",
        [4] = "EINTR",
        [5] = "EIO",
        [9] = "EBADF",
        [11] = "EAGAIN",
        [12] = "ENOMEM",
        [13] = "EACCES",
        [14] = "EFAULT",
        [16] = "EBUSY",
        [17] = "EEXIST",
        [19] = "ENODEV",
        [20] = "ENOTDIR",
        [22] = "EINVAL",
        [25] = "ENOTTY",
        [28] = "ENOSPC",
        [32] = "EPIPE",
        [38] = "ENOSYS",
        [61] = "ENODATA",
        [95] = "EOPNOTSUPP",
        [101] = "ENETUNREACH",
        [104] = "ECONNRESET",
        [110] = "ETIMEDOUT",
        [111] = "ECONNREFUSED",
        [115] = "EINPROGRESS",
        [512] = "ERESTARTSYS",
        [516] = "ERESTART_RESTARTBLOCK"
    };
}
