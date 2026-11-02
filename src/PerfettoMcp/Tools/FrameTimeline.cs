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
}
