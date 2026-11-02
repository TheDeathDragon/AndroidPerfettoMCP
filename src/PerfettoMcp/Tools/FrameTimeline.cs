namespace PerfettoMcp.Tools;

// User-visible jank on actual_frame_timeline_slice rows (alias `a`).
internal static class FrameTimeline
{
    // Pure "Buffer Stuffing" frames are Late Present only because the app queued ahead of the display.
    public static string LateVisible(string a) =>
        $"({a}.present_type = 'Late Present' AND {a}.jank_type != 'Buffer Stuffing')";

    // A dropped buffer is superseded when a newer buffer of the same layer was presented in the same display frame:
    // the screen still refreshed.
    public static string Superseded(string a) =>
        $"({a}.present_type = 'Dropped Frame' AND EXISTS (SELECT 1 FROM actual_frame_timeline_slice sup " +
        $"WHERE sup.display_frame_token = {a}.display_frame_token AND sup.layer_name = {a}.layer_name " +
        "AND sup.present_type != 'Dropped Frame'))";

    public static string Visible(string a) =>
        $"({LateVisible(a)} OR ({a}.present_type = 'Dropped Frame' AND NOT {Superseded(a)}))";

    // Median interval of surfaceflinger's expected display frames in [start, end): the vsync period.
    public static string VsyncSql(string start, string end) => $"""
        SELECT d FROM (SELECT d, ROW_NUMBER() OVER (ORDER BY d) AS rn, COUNT(*) OVER () AS c
          FROM (SELECT e.ts - LAG(e.ts) OVER (ORDER BY e.ts) AS d FROM expected_frame_timeline_slice e
                JOIN process sp ON sp.upid = e.upid WHERE sp.name GLOB '*surfaceflinger' AND e.ts >= {start} AND e.ts < {end})
          WHERE d > 0) WHERE rn = (c + 1) / 2
        """;
}

// Frame statistics per segment and process (or layer), incl. the present cadence of the main layer: intervals
// between consecutive presented buffers, stalls longer than 1.5 vsync and the time stuck beyond one vsync.
internal sealed class FrameStats
{
    private readonly TimeWindow window;
    private readonly string processPredicate;

    private FrameStats(TimeWindow window, string processPredicate, string? markerTag, string endMarker, bool byLayer)
    {
        this.window = window;
        this.processPredicate = processPredicate;
        MarkerTag = markerTag;
        EndMarker = endMarker;
        ByLayer = byLayer;
    }

    public string? MarkerTag { get; }

    public string EndMarker { get; }

    public bool ByLayer { get; }

    public static FrameStats Whole(TimeWindow w, string proc, bool byLayer) => new(w, proc, null, string.Empty, byLayer);

    public static FrameStats Segmented(TimeWindow w, string proc, string tag, string endMarker, bool byLayer) =>
        new(w, proc, tag, endMarker, byLayer);

    private const string Ws = "' ' || char(9) || char(10) || char(13)";

    // Segments: each marker message opens one that runs to the next marker (or the window end); EndMarker only closes.
    private string SegCte => MarkerTag is null
        ? $"seg AS (SELECT 1 AS k, NULL AS op, {window.Start} AS ts, {window.End} AS te)"
        : $"""
          mk AS (SELECT ts, TRIM(msg, {Ws}) AS msg, LEAD(ts) OVER (ORDER BY ts) AS nx FROM android_logs
                 WHERE tag = {SqlText.Literal(MarkerTag)} AND ts >= {window.Start} AND ts < {window.End}),
          seg AS (SELECT ROW_NUMBER() OVER (ORDER BY ts) AS k, msg AS op, ts, COALESCE(nx, {window.End}) AS te
                  FROM mk WHERE msg != {SqlText.Literal(EndMarker)})
          """;

    // Per-segment rows with raw sums (ns); `key` columns: k, upid[, layer_name].
    public string RowsCte()
    {
        string keyCols = ByLayer ? "f.k, f.upid, f.layer_name" : "f.k, f.upid";
        string mainLayer = ByLayer
            ? "ml AS (SELECT DISTINCT k, upid, layer_name FROM f WHERE layer_name IS NOT NULL)"
            : """
              ml AS (SELECT k, upid, layer_name FROM (SELECT k, upid, layer_name,
                       ROW_NUMBER() OVER (PARTITION BY k, upid ORDER BY COUNT(*) DESC) AS rn
                     FROM f WHERE layer_name IS NOT NULL GROUP BY 1, 2, 3) WHERE rn = 1)
              """;
        // Without segments the window spans idle time and hidden layers: a long interval only counts up to one vsync
        // plus how late the buffer that ended it was.
        string gap = MarkerTag is null
            ? "IIF(g0.pe - g0.ps > 1.5 * v.period, MIN(g0.pe - g0.ps, v.period + MAX(0, g0.pe - COALESCE((SELECT e.ts + e.dur " +
              "FROM expected_frame_timeline_slice e WHERE e.upid = g0.upid AND e.name = g0.token LIMIT 1), g0.pe))), g0.pe - g0.ps)"
            : "g0.pe - g0.ps";
        string gsJoin = ByLayer ? "gs.k = f.k AND gs.upid = f.upid AND gs.layer_name = f.layer_name" : "gs.k = f.k AND gs.upid = f.upid";
        return $"""
            {SegCte},
            f AS (SELECT seg.k, a.upid, p.name AS process, a.layer_name, a.name AS token, a.ts, a.dur, a.ts + a.dur AS pe, a.present_type,
                         a.jank_type, {FrameTimeline.Visible("a")} AS vis, {FrameTimeline.Superseded("a")} AS sup
                  FROM seg JOIN actual_frame_timeline_slice a ON a.ts >= seg.ts AND a.ts < seg.te
                  LEFT JOIN process p USING (upid) WHERE {processPredicate}),
            vw AS ({FrameTimeline.VsyncSql(window.Start, window.End)}),
            sfe AS (SELECT e.ts, e.ts - LAG(e.ts) OVER (ORDER BY e.ts) AS d FROM expected_frame_timeline_slice e
                    JOIN process sp ON sp.upid = e.upid WHERE sp.name GLOB '*surfaceflinger'
                      AND e.ts >= {window.Start} AND e.ts < {window.End}),
            vs AS (SELECT seg.k, sfe.d, ROW_NUMBER() OVER (PARTITION BY seg.k ORDER BY sfe.d) AS rn,
                          COUNT(*) OVER (PARTITION BY seg.k) AS c
                   FROM seg JOIN sfe ON sfe.ts >= seg.ts AND sfe.ts < seg.te WHERE sfe.d > 0 AND sfe.d <= 2 * (SELECT d FROM vw)),
            v AS (SELECT seg.k, COALESCE((SELECT d FROM vs WHERE vs.k = seg.k AND vs.c >= 5 AND rn = (c + 1) / 2),
                                         (SELECT d FROM vw)) AS period FROM seg),
            {mainLayer},
            g0 AS (SELECT f.k, f.upid, f.layer_name, LAG(f.pe) OVER (PARTITION BY f.k, f.upid, f.layer_name ORDER BY f.pe) AS ps, f.pe, f.token
                   FROM f JOIN ml USING (k, upid, layer_name) WHERE f.present_type != 'Dropped Frame'),
            g AS (SELECT g0.k, g0.upid, g0.layer_name, {gap} AS gap, v.period FROM g0 JOIN v USING (k) WHERE g0.ps IS NOT NULL),
            gs AS (SELECT k, upid, layer_name, SUM(gap > 1.5 * period) AS stalls,
                          SUM(IIF(gap > 1.5 * period, gap - period, 0)) AS stall, MAX(gap) AS max_gap
                   FROM g GROUP BY 1, 2, 3),
            r AS (SELECT f.k, f.upid, MAX(f.process) AS process, {(ByLayer ? "f.layer_name" : "MAX(ml.layer_name)")} AS layer,
                         COUNT(*) AS frames, SUM(f.vis) AS vis, SUM(f.present_type = 'Dropped Frame') AS dropped,
                         SUM(f.sup) AS sup, SUM(f.jank_type != 'None') AS janky, SUM(f.jank_type = 'Buffer Stuffing') AS bs,
                         SUM(f.dur) AS sum_dur, MAX(f.dur) AS max_dur, MIN(f.ts) AS first_ts, MAX(f.pe) AS last_pe,
                         MAX(gs.stalls) AS stalls, MAX(gs.stall) AS stall, MAX(gs.max_gap) AS max_gap
                  FROM f LEFT JOIN ml ON ml.k = f.k AND ml.upid = f.upid {(ByLayer ? "AND ml.layer_name = f.layer_name" : string.Empty)}
                  LEFT JOIN gs ON {gsJoin}
                  GROUP BY {keyCols})
            """;
    }

    public string VsyncQuery() => $"{window.Prelude}{FrameTimeline.VsyncSql(window.Start, window.End)}";

    // Whole window: one row per process (or process + layer).
    public string WholeQuery(int maxRows) => $"""
        {window.Prelude}WITH {RowsCte()}
        SELECT r.upid, r.process, {(ByLayer ? "r.layer AS layer_name, " : string.Empty)}r.frames, r.vis AS visible_jank,
               ROUND(100.0 * r.vis / r.frames, 1) AS visible_jank_pct,
               ROUND(r.vis / MAX((r.last_pe - r.first_ts) / 1e9, 1.0), 2) AS visible_jank_per_s,
               r.dropped, r.sup AS dropped_superseded, r.janky, r.bs AS buffer_stuffing_only,
               ROUND(r.sum_dur / 1e6 / r.frames, 2) AS avg_ms, ROUND(r.max_dur / 1e6, 2) AS max_ms,
               {(ByLayer ? string.Empty : "r.layer AS main_layer, ")}r.stalls, ROUND(r.max_gap / 1e6, 1) AS max_gap_ms,
               ROUND(r.stall / 1e6, 1) AS stall_ms
        FROM r ORDER BY r.vis DESC, r.janky DESC LIMIT {maxRows}
        """;

    // Operation name without a trailing `_<digits>` repeat counter (`drawer_up2_1` -> `drawer_up2`).
    private static string BaseName(string op) =>
        $"IIF(RTRIM({op}, '0123456789') != {op} AND RTRIM({op}, '0123456789') GLOB '*_', " +
        $"SUBSTR({op}, 1, LENGTH(RTRIM({op}, '0123456789')) - 1), {op})";

    // One row per segment and process (or layer); merge folds repeated operations (`name_1`, `name_2`) together.
    public string SegmentQuery(bool merge, int maxRows)
    {
        string layerCol = ByLayer ? "r.layer AS layer_name, " : string.Empty;
        string mainLayer = ByLayer ? string.Empty : "r.layer AS main_layer, ";
        if (!merge)
        {
            return $"""
                {window.Prelude}WITH {RowsCte()}
                SELECT seg.op AS segment, seg.ts, ROUND((seg.te - seg.ts) / 1e9, 2) AS dur_s,
                       ROUND(v.period / 1e6, 2) AS vsync_ms, r.process, {layerCol}IFNULL(r.frames, 0) AS frames,
                       r.vis AS visible_jank, r.sup AS dropped_superseded,
                       ROUND(r.sum_dur / 1e6 / r.frames, 1) AS avg_ms, ROUND(r.max_dur / 1e6, 1) AS max_ms,
                       {mainLayer}r.stalls, ROUND(r.max_gap / 1e6, 1) AS max_gap_ms, ROUND(r.stall / 1e6, 1) AS stall_ms
                FROM seg JOIN v USING (k) LEFT JOIN r USING (k)
                ORDER BY seg.k, r.frames DESC LIMIT {maxRows}
                """;
        }
        string layerKey = ByLayer ? ", r.layer" : string.Empty;
        return $"""
            {window.Prelude}WITH {RowsCte()},
            sn AS (SELECT seg.k, {BaseName("seg.op")} AS op, seg.te - seg.ts AS dur, v.period FROM seg JOIN v USING (k)),
            ops AS (SELECT op, MIN(k) AS first_k, COUNT(*) AS runs, SUM(dur) AS dur, AVG(period) AS period FROM sn GROUP BY op),
            m AS (SELECT sn.op, r.upid, MAX(r.process) AS process{(ByLayer ? ", r.layer" : string.Empty)}, SUM(r.frames) AS frames,
                         SUM(r.vis) AS vis, SUM(r.sup) AS sup, SUM(r.sum_dur) AS sum_dur, MAX(r.max_dur) AS max_dur,
                         SUM(r.stalls) AS stalls, MAX(r.max_gap) AS max_gap, SUM(r.stall) AS stall
                  FROM sn JOIN r USING (k) GROUP BY sn.op, r.upid{layerKey})
            SELECT ops.op AS segment, ops.runs, ROUND(ops.dur / 1e9, 2) AS dur_s, ROUND(ops.period / 1e6, 2) AS vsync_ms,
                   r.process, {layerCol}IFNULL(r.frames, 0) AS frames, r.vis AS visible_jank, r.sup AS dropped_superseded,
                   ROUND(r.sum_dur / 1e6 / r.frames, 1) AS avg_ms, ROUND(r.max_dur / 1e6, 1) AS max_ms, r.stalls,
                   ROUND(r.max_gap / 1e6, 1) AS max_gap_ms, ROUND(r.stall / 1e6, 1) AS stall_ms
            FROM ops LEFT JOIN m r USING (op)
            ORDER BY ops.first_k, r.frames DESC LIMIT {maxRows}
            """;
    }
}
