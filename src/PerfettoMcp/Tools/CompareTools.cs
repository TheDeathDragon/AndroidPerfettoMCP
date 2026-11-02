using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PerfettoMcp.Mcp;
using PerfettoMcp.Perfetto;

namespace PerfettoMcp.Tools;

internal sealed partial class CompareTracesTool : TraceToolBase
{
    public CompareTracesTool(TraceManager traces) : base(traces) { }

    public override ToolDescriptor Descriptor { get; } = Describe("compare_traces",
        """
        Diff loaded traces (e.g. base vs fix) with identical metrics: A value, B value, delta and delta %.
        With `process_name` the comparison focuses on that app (matched by name; pids differ between traces):
        its startup (dur / TTID / TTFD), CPU time, main-thread state split, sync binder time, GC, peak RSS, frame
        jank (visible jank per second, present stalls, vsync), plus per-thread CPU and per-slice totals matched by name
        and ranked by the largest change. System metrics (total CPU and scheduling rate per second, MemAvailable min,
        LMK kills, swap-out, kswapd CPU) are always included; without `process_name`, process_cpu_pct ranks the
        processes behind the CPU difference (% of one CPU, so traces of different length or from two devices compare).
        Several runs per side: `traces_a` / `traces_b` instead of `trace_a` / `trace_b`; a and b are then medians,
        `a_runs` / `b_runs` list every run and `separated` is true when the two sides' ranges do not overlap.
        align=startup uses each trace's Nth startup of the focus package as the window (best for launch A/B) and adds
        critical_path_ms: the main thread's critical path per thread on both sides (who the launch waited on);
        align=marker uses the span of the `marker_tag` log markers (scripted scenarios) and adds `segments`: per
        operation (repeats `op_1`, `op_2` merged) frames, visible jank and present stalls of the focus app;
        align=trace compares whole traces (normalize by duration yourself if they differ in length).
        """,
        new SchemaBuilder()
            .Str("trace_a", "Baseline trace_id (from load_trace).")
            .Str("trace_b", "Candidate trace_id.")
            .StrArray("traces_a", "Baseline runs (trace_ids) instead of trace_a.")
            .StrArray("traces_b", "Candidate runs (trace_ids) instead of trace_b.")
            .Str("process_name", "Focus process / package name (exact).")
            .Enum("align", "Window per trace: whole trace (default), the focus package's startup, or the log-marker span.",
                "trace", "startup", "marker")
            .Int("startup_index", "With align=startup: which startup of the package to use, 1-based (default 1).")
            .Str("marker_tag", "With align=marker: log tag of the operation markers (e.g. PerfTest).")
            .Str("end_marker", "With align=marker: marker message that only closes a segment (default `done`).")
            .Int("limit", "Rows in the thread / slice diff sections (default 12)."));

    public override async Task<ToolCallResult> InvokeAsync(JsonObject args, RequestContext ctx)
    {
        List<TraceSession> sa = Side(args, "trace_a", "traces_a");
        List<TraceSession> sb = Side(args, "trace_b", "traces_b");
        string? focus = Args.OptionalString(args, "process_name");
        string align = Args.OptionalString(args, "align") ?? "trace";
        int index = Args.OptionalInt(args, "startup_index", 1, 1, 1000);
        int limit = Args.OptionalInt(args, "limit", 12, 1, 200);
        string? marker = Args.OptionalString(args, "marker_tag")?.Trim();
        string endMarker = Args.OptionalString(args, "end_marker") ?? "done";
        if (align != "trace" && string.IsNullOrWhiteSpace(focus))
        {
            throw new McpInvalidParamsException($"align={align} needs process_name (the app to align on)");
        }
        if (align == "marker" && string.IsNullOrWhiteSpace(marker))
        {
            throw new McpInvalidParamsException("align=marker needs marker_tag (the log tag of the operation markers)");
        }
        bool multi = sa.Count > 1 || sb.Count > 1;

        List<Run> ra = await RunsAsync(sa, focus, align, index, marker, endMarker, ctx).ConfigureAwait(false);
        List<Run> rb = await RunsAsync(sb, focus, align, index, marker, endMarker, ctx).ConfigureAwait(false);
        JsonObject report = new()
        {
            ["a"] = DescribeRuns(ra),
            ["b"] = DescribeRuns(rb),
            ["metrics"] = DiffRuns(ra.Select(r => r.Metrics).ToList(), rb.Select(r => r.Metrics).ToList(), "metric", multi)
        };
        double[] va = ra.Select(r => r.Metrics.GetValueOrDefault("frames.vsync_ms")).OfType<double>().ToArray();
        double[] vb = rb.Select(r => r.Metrics.GetValueOrDefault("frames.vsync_ms")).OfType<double>().ToArray();
        if (va.Length > 0 && vb.Length > 0 && Math.Abs(Median(va) - Median(vb)) > 0.05 * Median(va))
        {
            report["warning"] = $"refresh rates differ ({1000 / Median(va):0} vs {1000 / Median(vb):0} Hz): frame counts and jank % "
                + "do not compare; use frames.visible_jank_per_s and frames.stall_ms";
        }
        if (!string.IsNullOrWhiteSpace(focus))
        {
            string threadSql(TimeWindow w) => $"""
                SELECT t.name AS key, SUM({w.Clipped("x.ts", "x.dur")}) / 1e6 AS v
                FROM sched x JOIN thread t USING (utid) JOIN process p USING (upid)
                WHERE {FocusProc(focus)} AND {w.Overlaps("x.ts", "x.dur")} GROUP BY t.name
                """;
            report["thread_cpu_ms"] = await KeyedDiffAsync(ra, rb, threadSql, limit, multi, ctx).ConfigureAwait(false);

            string sliceSql(TimeWindow w) => $"""
                INCLUDE PERFETTO MODULE slices.with_context;
                SELECT x.name AS key, SUM(x.dur) / 1e6 AS v
                FROM thread_slice x JOIN process p USING (upid)
                WHERE {FocusProc(focus)} AND x.is_main_thread AND (p.name IS NOT NULL OR p.cmdline IS NOT NULL) AND x.dur > 0 AND x.ts >= {w.Start} AND x.ts < {w.End}
                GROUP BY x.name
                """;
            report["main_thread_slices_ms"] = await KeyedDiffAsync(ra, rb, sliceSql, limit, multi, ctx).ConfigureAwait(false);
        }
        else
        {
            // Processes behind the CPU difference, in % of one CPU so traces of different length compare.
            // Summed per utid first: the owner-name expression is then evaluated once per thread, not per sched row.
            string procSql(TimeWindow w) => $"""
                WITH per AS (SELECT x.utid, SUM({w.Clipped("x.ts", "x.dur")}) AS d FROM sched x
                             WHERE x.utid != 0 AND {w.Overlaps("x.ts", "x.dur")} GROUP BY x.utid)
                SELECT {ProcessSelector.NameOf("t")} AS key, SUM(per.d) * 100.0 / ({w.End} - {w.Start}) AS v
                FROM per JOIN thread t USING (utid) LEFT JOIN process p USING (upid) GROUP BY 1
                """;
            // Floor 0.1 percentage point of a CPU (30 ms in 30 s): in idle traces whole processes are below 1 %.
            report["process_cpu_pct"] = await KeyedDiffAsync(ra, rb, procSql, limit, multi, ctx, floor: 0.1).ConfigureAwait(false);
        }
        if (align == "startup")
        {
            // Critical-path time per thread on each side: a thread dropping off the path is invisible in CPU alone.
            List<Dictionary<string, double?>> ca = new();
            List<Dictionary<string, double?>> cb = new();
            foreach (Run r in ra)
            {
                ca.Add(await CriticalPathMsAsync(r.Session, r.Window, focus!, ctx).ConfigureAwait(false));
            }
            foreach (Run r in rb)
            {
                cb.Add(await CriticalPathMsAsync(r.Session, r.Window, focus!, ctx).ConfigureAwait(false));
            }
            report["critical_path_ms"] = DiffRuns(ca, cb, "thread / process", multi, missingIsZero: true, limit: limit);
        }
        if (align == "marker")
        {
            report["segments"] = await SegmentsDiffAsync(ra, rb, focus!, marker!, endMarker, multi, ctx).ConfigureAwait(false);
        }
        return ToolCallResult.Json(report);
    }

    private sealed record Run(TraceSession Session, TimeWindow Window, Dictionary<string, double?> Metrics);

    private async Task<List<Run>> RunsAsync(List<TraceSession> sessions, string? focus, string align, int index, string? marker,
        string endMarker, RequestContext ctx)
    {
        List<Run> runs = new();
        foreach (TraceSession s in sessions)
        {
            TimeWindow w = await WindowAsync(s, focus, align, index, marker, endMarker, ctx).ConfigureAwait(false);
            runs.Add(new Run(s, w, await MetricsAsync(s, w, focus, ctx).ConfigureAwait(false)));
        }
        return runs;
    }

    private List<TraceSession> Side(JsonObject args, string single, string list)
    {
        List<string>? ids = Args.OptionalStringList(args, list);
        string? one = Args.OptionalString(args, single);
        if (ids is { Count: > 0 } && one is not null)
        {
            throw new McpInvalidParamsException($"give either '{single}' or '{list}', not both");
        }
        List<string> all = ids is { Count: > 0 } ? ids
            : one is not null ? [one]
            : throw new McpInvalidParamsException($"missing '{single}' (or '{list}' for several runs)");
        return all.Select(Traces.Resolve).ToList();
    }

    private static JsonNode DescribeRuns(List<Run> runs)
    {
        JsonObject[] items = runs.Select(r => new JsonObject
        {
            ["trace_id"] = r.Session.Id,
            ["file"] = r.Session.FileName,
            ["window"] = r.Window.Description
        }).ToArray();
        return items.Length == 1 ? items[0] : new JsonArray(items.Select(x => (JsonNode)x).ToArray());
    }

    // Per operation (repeats merged) of the focus app: the same metrics on every run, aligned by operation name.
    private async Task<JsonObject> SegmentsDiffAsync(List<Run> ra, List<Run> rb, string focus, string marker, string endMarker,
        bool multi, RequestContext ctx)
    {
        string[] metrics = ["frames", "visible_jank", "stalls", "stall_ms", "max_gap_ms", "max_ms"];
        async Task<List<Dictionary<string, double?>>> PerRunAsync(List<Run> runs)
        {
            List<Dictionary<string, double?>> list = new();
            foreach (Run r in runs)
            {
                FrameStats fs = FrameStats.Segmented(r.Window, FocusProc(focus), marker, endMarker, byLayer: false);
                QueryTable t = await RunAsync(r.Session, fs.SegmentQuery(merge: true, 1000), ctx).ConfigureAwait(false);
                Dictionary<string, double?> d = new(StringComparer.Ordinal);
                int seg = t.Columns.IndexOf("segment");
                foreach (object?[] row in t.Rows)
                {
                    foreach (string m in metrics)
                    {
                        string key = $"{row[seg]} / {m}";
                        double v = row[t.Columns.IndexOf(m)] is { } x ? Convert.ToDouble(x) : 0;
                        double prev = d.GetValueOrDefault(key) ?? 0;
                        // A restarted app shows as two processes: counts add up, maxima take the larger.
                        d[key] = m.StartsWith("max_", StringComparison.Ordinal) ? Math.Max(prev, v) : prev + v;
                    }
                }
                list.Add(d);
            }
            return list;
        }
        List<Dictionary<string, double?>> a = await PerRunAsync(ra).ConfigureAwait(false);
        List<Dictionary<string, double?>> b = await PerRunAsync(rb).ConfigureAwait(false);
        return DiffRuns(a, b, "segment / metric", multi);
    }

    private async Task<JsonObject> KeyedDiffAsync(List<Run> ra, List<Run> rb, Func<TimeWindow, string> sql, int limit, bool multi,
        RequestContext ctx, double? floor = null)
    {
        List<Dictionary<string, double?>> a = new();
        List<Dictionary<string, double?>> b = new();
        foreach (Run r in ra)
        {
            a.Add(await KeyedAsync(r.Session, sql(r.Window), ctx).ConfigureAwait(false));
        }
        foreach (Run r in rb)
        {
            b.Add(await KeyedAsync(r.Session, sql(r.Window), ctx).ConfigureAwait(false));
        }
        // With several runs a name missing from one run had 0 there; a single pair keeps "absent" visible.
        return DiffRuns(a, b, "name", multi, missingIsZero: multi, limit: limit, floor: floor);
    }

    // One dictionary per run and side; a / b are the per-side medians. `limit` ranks keys by the largest change.
    private static JsonObject DiffRuns(List<Dictionary<string, double?>> a, List<Dictionary<string, double?>> b, string keyName,
        bool multi, bool missingIsZero = false, int? limit = null, double? floor = null)
    {
        List<string> keys = a.SelectMany(d => d.Keys).Concat(b.SelectMany(d => d.Keys)).Distinct(StringComparer.Ordinal).ToList();
        double?[] Values(List<Dictionary<string, double?>> runs, string k) =>
            runs.Select(d => d.TryGetValue(k, out double? v) && v is not null ? v : missingIsZero ? 0 : (double?)null).ToArray();
        Dictionary<string, double?> ma = new(StringComparer.Ordinal);
        Dictionary<string, double?> mb = new(StringComparer.Ordinal);
        foreach (string k in keys)
        {
            double[] xa = Values(a, k).OfType<double>().ToArray();
            double[] xb = Values(b, k).OfType<double>().ToArray();
            ma[k] = xa.Length > 0 ? Median(xa) : null;
            mb[k] = xb.Length > 0 ? Median(xb) : null;
        }
        if (limit is not null)
        {
            keys = keys.OrderByDescending(k => Math.Abs((mb[k] ?? 0) - (ma[k] ?? 0))).Take(limit.Value).ToList();
        }
        JsonObject table = DiffTable(keys, ma, mb, keyName, floor);
        if (!multi)
        {
            return table;
        }
        JsonArray cols = table["columns"]!.AsArray();
        cols.Add("a_runs");
        cols.Add("b_runs");
        cols.Add("separated");
        foreach (JsonArray row in table["rows"]!.AsArray().OfType<JsonArray>())
        {
            string k = row[0]!.GetValue<string>();
            double?[] xa = Values(a, k);
            double?[] xb = Values(b, k);
            row.Add(new JsonArray(xa.Select(v => (JsonNode?)Round(v)).ToArray()));
            row.Add(new JsonArray(xb.Select(v => (JsonNode?)Round(v)).ToArray()));
            double[] pa = xa.OfType<double>().ToArray();
            double[] pb = xb.OfType<double>().ToArray();
            row.Add(pa.Length > 0 && pb.Length > 0 && (pa.Max() < pb.Min() || pb.Max() < pa.Min()));
        }
        return table;
    }

    private static double Median(double[] v)
    {
        double[] s = v.OrderBy(x => x).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[(s.Length / 2) - 1] + s[s.Length / 2]) / 2;
    }

    // On-path milliseconds per "thread / process" (digits normalized) for the main thread of the startup that opens `w`.
    private async Task<Dictionary<string, double?>> CriticalPathMsAsync(TraceSession s, TimeWindow w, string package, RequestContext ctx)
    {
        Dictionary<string, double?> d = new();
        long ws = long.Parse(w.Start, System.Globalization.CultureInfo.InvariantCulture);
        long we = long.Parse(w.End, System.Globalization.CultureInfo.InvariantCulture);
        QueryTable root = await RunAsync(s, $"""
            INCLUDE PERFETTO MODULE android.startup.startups;
            SELECT st.utid FROM android_startups x JOIN android_startup_threads st USING (startup_id)
            WHERE st.is_main_thread AND x.package = {SqlText.Literal(package)} AND x.ts = {ws} LIMIT 1
            """, ctx).ConfigureAwait(false);
        if (root.Rows.Count == 0 || root.Rows[0][0] is not long utid)
        {
            return d;
        }
        JsonObject cp = await CriticalPathAsync(s, utid, ws, we, ctx).ConfigureAwait(false);
        if (cp["by_thread"]?["rows"] is not JsonArray rows)
        {
            return d;
        }
        foreach (JsonArray row in rows.OfType<JsonArray>())
        {
            string thread = row[0]?.GetValue<string>() ?? "?";
            string process = row[2] is JsonValue pv && pv.TryGetValue(out string? pn) ? pn : "?";
            string key = NormalizeName(row[8] is JsonValue rv && rv.TryGetValue(out long isRoot) && isRoot == 1
                ? $"{thread} (main)" : $"{thread} / {System.IO.Path.GetFileName(process)}");
            double ms = row[3] is JsonValue mv && mv.TryGetValue(out double v) ? v : 0;
            d[key] = (d.GetValueOrDefault(key) ?? 0) + ms;
        }
        return d;
    }

    private static string FocusProc(string name) =>
        $"p.upid IN (SELECT p.upid FROM process p WHERE p.name = {SqlText.Literal(name)} OR p.cmdline = {SqlText.Literal(name)} " +
        $"UNION SELECT ps.upid FROM process ps WHERE ps.name IS NULL AND ps.cmdline IS NULL AND ps.pid IN " +
        $"(SELECT st.tid FROM thread st JOIN process sp ON sp.upid = st.upid WHERE sp.name = {SqlText.Literal(name)}))";

    private async Task<TimeWindow> WindowAsync(TraceSession s, string? focus, string align, int index, string? marker, string endMarker,
        RequestContext ctx)
    {
        if (align == "marker")
        {
            // From the first marker to the closing marker (or the trace end when the last operation is open).
            QueryTable m = await RunAsync(s, $"""
                SELECT MIN(ts), MAX(ts), (SELECT TRIM(msg, ' ' || char(9) || char(10) || char(13)) FROM android_logs
                  WHERE tag = {SqlText.Literal(marker!)} ORDER BY ts DESC LIMIT 1), (SELECT end_ts FROM trace_bounds)
                FROM android_logs WHERE tag = {SqlText.Literal(marker!)}
                """, ctx).ConfigureAwait(false);
            if (m.Rows.Count == 0 || m.Rows[0][0] is not long first)
            {
                throw new ToolException($"Trace {s.Id} has no android_logs lines with tag '{marker}'. User builds need the merged host logcat.");
            }
            long last = (string?)m.Rows[0][2] == endMarker ? (long)m.Rows[0][1]! : (long)m.Rows[0][3]!;
            return TimeWindow.Of(first, Math.Max(last, first + 1), $"'{marker}' markers");
        }
        if (align != "startup")
        {
            QueryTable b = await RunAsync(s, "SELECT start_ts, end_ts FROM trace_bounds", ctx).ConfigureAwait(false);
            return TimeWindow.Of((long)b.Rows[0][0]!, (long)b.Rows[0][1]!, "whole trace");
        }
        QueryTable t = await RunAsync(s, $"""
            INCLUDE PERFETTO MODULE android.startup.startups;
            SELECT ts, ts + dur, startup_type FROM android_startups WHERE package = {SqlText.Literal(focus!)}
            ORDER BY ts LIMIT 1 OFFSET {index - 1}
            """, ctx).ConfigureAwait(false);
        if (t.Rows.Count == 0)
        {
            throw new ToolException($"Trace {s.Id} has no startup #{index} of {focus}. Check android_startups.");
        }
        return TimeWindow.Of((long)t.Rows[0][0]!, (long)t.Rows[0][1]!, $"startup #{index} of {focus} ({t.Rows[0][2]})");
    }

    private async Task<Dictionary<string, double?>> MetricsAsync(TraceSession s, TimeWindow w, string? focus, RequestContext ctx)
    {
        Dictionary<string, double?> m = new();
        await AddAsync(m, s, $"""
            SELECT ({w.End} - {w.Start}) / 1e6 AS "window_ms",
              (SELECT MIN(c.value) FROM counter c JOIN track tr ON c.track_id = tr.id
               WHERE tr.type = 'meminfo' AND tr.name = 'MemAvailable' AND c.ts BETWEEN {w.Start} AND {w.End}) / 1048576.0 AS "system.mem_available_min_mb",
              (SELECT SUM({w.Clipped("x.ts", "x.dur")}) FROM sched x JOIN thread t USING (utid)
               WHERE t.name GLOB 'kswapd*' AND {w.Overlaps("x.ts", "x.dur")}) / 1e6 AS "system.kswapd_cpu_ms",
              (SELECT MAX(c.value) - MIN(c.value) FROM counter c JOIN track tr ON c.track_id = tr.id
               WHERE tr.type = 'vmstat' AND tr.name = 'pswpout' AND c.ts BETWEEN {w.Start} AND {w.End}) AS "system.swap_out_pages",
              -- Normalized by the window so traces of different length compare (idle / power A-B, two devices).
              (SELECT SUM({w.Clipped("x.ts", "x.dur")}) FROM sched x WHERE x.utid != 0 AND {w.Overlaps("x.ts", "x.dur")})
                * 100.0 / ({w.End} - {w.Start}) AS "system.cpu_pct",
              (SELECT COUNT(*) FROM sched x WHERE x.utid != 0 AND x.ts BETWEEN {w.Start} AND {w.End})
                * 1e9 / ({w.End} - {w.Start}) AS "system.sched_slices_per_s"
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            INCLUDE PERFETTO MODULE android.memory.lmk;
            SELECT COUNT(*) AS "system.lmk_kills" FROM android_lmk_events WHERE ts BETWEEN {w.Start} AND {w.End}
            """, ctx).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(focus))
        {
            return m;
        }

        string lit = SqlText.Literal(focus);
        string proc = FocusProc(focus);
        await AddAsync(m, s, $"""
            INCLUDE PERFETTO MODULE android.startup.startups;
            INCLUDE PERFETTO MODULE android.startup.time_to_display;
            SELECT COUNT(*) AS "startup.count",
                   (SELECT s.dur FROM android_startups s WHERE s.package = {lit} AND s.ts >= {w.Start} ORDER BY s.ts LIMIT 1) / 1e6 AS "startup.dur_ms",
                   (SELECT d.time_to_initial_display FROM android_startups s JOIN android_startup_time_to_display d USING (startup_id)
                    WHERE s.package = {lit} AND s.ts >= {w.Start} ORDER BY s.ts LIMIT 1) / 1e6 AS "startup.ttid_ms",
                   (SELECT d.time_to_full_display FROM android_startups s JOIN android_startup_time_to_display d USING (startup_id)
                    WHERE s.package = {lit} AND s.ts >= {w.Start} ORDER BY s.ts LIMIT 1) / 1e6 AS "startup.ttfd_ms"
            FROM android_startups WHERE package = {lit} AND ts BETWEEN {w.Start} AND {w.End}
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            SELECT SUM({w.Clipped("x.ts", "x.dur")}) / 1e6 AS "app.cpu_ms", COUNT(DISTINCT t.tid) AS "app.threads_on_cpu"
            FROM sched x JOIN thread t USING (utid) JOIN process p USING (upid)
            WHERE {proc} AND {w.Overlaps("x.ts", "x.dur")}
            """, ctx).ConfigureAwait(false);

        QueryTable states = await RunAsync(s, $"""
            INCLUDE PERFETTO MODULE sched.states;
            SELECT 'main.' || sched_state_io_to_human_readable_string(x.state, x.io_wait) || '_ms' AS key,
                   SUM({w.Clipped("x.ts", "x.dur")}) / 1e6 AS v
            FROM thread_state x JOIN thread t USING (utid) JOIN process p USING (upid)
            WHERE (p.name = {lit} OR p.cmdline = {lit}) AND t.tid = p.pid AND {w.Overlaps("x.ts", "x.dur")}
              -- An earlier, dead instance of the process ends in an open-ended Z / X state that would cover the window.
              AND x.state NOT IN ('Z', 'X', 'x')
            GROUP BY 1
            """, ctx).ConfigureAwait(false);
        foreach (object?[] r in states.Rows)
        {
            m[(string)r[0]!] = Convert.ToDouble(r[1]);
        }

        await AddAsync(m, s, $"""
            INCLUDE PERFETTO MODULE android.binder;
            SELECT COUNT(*) AS "app.sync_binder_calls", SUM(b.client_dur) / 1e6 AS "app.sync_binder_ms",
                   SUM(IIF((b.is_main_thread AND b.client_upid IN (SELECT upid FROM process WHERE name IS NOT NULL OR cmdline IS NOT NULL)), b.client_dur, 0)) / 1e6 AS "main.sync_binder_ms"
            FROM android_binder_txns b
            WHERE b.is_sync AND b.client_upid IN (SELECT p.upid FROM process p WHERE {proc})
              AND b.client_ts >= {w.Start} AND b.client_ts < {w.End}
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            INCLUDE PERFETTO MODULE android.garbage_collection;
            SELECT COUNT(*) AS "app.gc_count", SUM(g.gc_dur) / 1e6 AS "app.gc_ms"
            FROM android_garbage_collection_events g
            WHERE g.upid IN (SELECT p.upid FROM process p WHERE {proc}) AND {w.Overlaps("g.gc_ts", "g.gc_dur")}
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            WITH {MemorySummaryTool.MemCountersCte($"t.upid IN (SELECT p.upid FROM process p WHERE {proc})", w, "'mem.rss', 'mem.swap'")}
            SELECT MAX(IIF(name = 'mem.rss', value, NULL)) / 1048576.0 AS "app.peak_rss_mb",
                   MAX(IIF(name = 'mem.swap', value, NULL)) / 1048576.0 AS "app.peak_swap_mb"
            FROM mc
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            SELECT COUNT(*) AS "frames.count", SUM(a.jank_type != 'None') AS "frames.janky",
                   100.0 * SUM(a.jank_type != 'None') / NULLIF(COUNT(*), 0) AS "frames.jank_pct",
                   100.0 * SUM({FrameTimeline.Visible("a")}) / NULLIF(COUNT(*), 0) AS "frames.visible_jank_pct",
                   MAX(a.dur) / 1e6 AS "frames.max_ms"
            FROM actual_frame_timeline_slice a JOIN process p USING (upid)
            WHERE {proc} AND {w.Overlaps("a.ts", "a.dur")}
            """, ctx).ConfigureAwait(false);
        await AddAsync(m, s, $"""
            WITH {FrameStats.Whole(w, proc, byLayer: false).RowsCte()}
            SELECT SUM(r.vis) AS "frames.visible_jank", SUM(r.vis) * 1e9 / ({w.End} - {w.Start}) AS "frames.visible_jank_per_s",
                   SUM(r.stalls) AS "frames.stalls", SUM(r.stall) / 1e6 AS "frames.stall_ms", MAX(r.max_gap) / 1e6 AS "frames.max_gap_ms",
                   ({FrameTimeline.VsyncSql(w.Start, w.End)}) / 1e6 AS "frames.vsync_ms"
            FROM r
            """, ctx).ConfigureAwait(false);
        return m;
    }

    // Single-row query; every column becomes a metric. SQL errors (missing data source) skip silently.
    private async Task AddAsync(Dictionary<string, double?> m, TraceSession s, string sql, RequestContext ctx)
    {
        QueryTable t;
        try
        {
            t = await RunAsync(s, sql, ctx).ConfigureAwait(false);
        }
        catch (SqlQueryException)
        {
            return;
        }
        if (t.Rows.Count == 0)
        {
            return;
        }
        for (int i = 0; i < t.Columns.Count; i++)
        {
            m[t.Columns[i]] = t.Rows[0][i] is null ? null : Convert.ToDouble(t.Rows[0][i]);
        }
    }

    private async Task<Dictionary<string, double?>> KeyedAsync(TraceSession s, string sql, RequestContext ctx)
    {
        QueryTable t = await RunAsync(s, sql, ctx).ConfigureAwait(false);
        Dictionary<string, double?> d = new();
        foreach (object?[] r in t.Rows)
        {
            string key = NormalizeName(r[0]?.ToString() ?? "(null)");
            double v = r[1] is null ? 0 : Convert.ToDouble(r[1]);
            d[key] = (d.GetValueOrDefault(key) ?? 0) + v;
        }
        return d;
    }

    // Normalize run-specific numbers (pids, frame numbers, binder pool indexes) so names match across runs.
    internal static string NormalizeName(string name) => Digits().Replace(BinderThread().Replace(name, "binder:N_N"), "N");

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+")]
    private static partial System.Text.RegularExpressions.Regex Digits();

    [System.Text.RegularExpressions.GeneratedRegex(@"binder:\d+_[0-9A-Fa-f]+")]
    private static partial System.Text.RegularExpressions.Regex BinderThread();

    private static JsonObject DiffTable(IEnumerable<string> keys, Dictionary<string, double?> a, Dictionary<string, double?> b, string keyName,
        double? floor = null)
    {
        JsonArray rows = new();
        foreach (string k in keys)
        {
            double? x = a.GetValueOrDefault(k);
            double? y = b.GetValueOrDefault(k);
            if (x is null && y is null)
            {
                continue;
            }
            double? delta = x is not null && y is not null ? y - x : null;
            double? pct = delta is not null && x is not null && Math.Abs(x.Value) > 1e-9 ? 100 * delta / Math.Abs(x.Value) : null;
            rows.Add(new JsonArray(k, Round(x), Round(y), Round(delta), Round(pct), Verdict(k, delta, pct, floor)));
        }
        return new JsonObject
        {
            ["columns"] = new JsonArray(keyName, "a", "b", "delta", "delta_pct", "verdict"),
            ["rows"] = rows
        };
    }

    private static JsonValue? Round(double? v) => v is null ? null : JsonValue.Create(Math.Round(v.Value, 2));

    // Context metrics: a change is informative but neither better nor worse.
    private static readonly HashSet<string> Neutral = new(StringComparer.Ordinal)
    {
        "window_ms", "startup.count", "frames.count", "frames.vsync_ms", "app.threads_on_cpu",
        // Idle or waiting on binder / locks, and it scales with the window (startup-aligned windows differ): no direction.
        "main.Sleeping_ms"
    };

    // A change counts past an absolute floor for its unit AND 5 % relative (percentages: floor only); lower is
    // better except MemAvailable. Thresholds after SmartPerfetto.
    internal static string? Verdict(string key, double? delta, double? pct, double? floorOverride = null)
    {
        if (delta is null || Neutral.Contains(key) || key.EndsWith(" / frames", StringComparison.Ordinal))
        {
            return null;
        }
        bool isPct = key.EndsWith("_pct", StringComparison.Ordinal);
        double floor = floorOverride ?? (key.EndsWith("_ms", StringComparison.Ordinal) ? 5
            : key.EndsWith("_per_s", StringComparison.Ordinal) ? 0.1 : 1);
        bool absOk = Math.Abs(delta.Value) >= floor;
        bool relOk = pct is null ? delta.Value != 0 : Math.Abs(pct.Value) >= 5;
        if (!(isPct ? absOk : absOk && relOk))
        {
            return "same";
        }
        bool higherIsBetter = key.Contains("mem_available", StringComparison.Ordinal);
        bool better = higherIsBetter ? delta > 0 : delta < 0;
        return better ? "improved" : "regressed";
    }
}
