using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PerfettoMcp.Device;
using PerfettoMcp.Mcp;
using PerfettoMcp.Perfetto;

namespace PerfettoMcp.Tools;

internal sealed partial class RecordTraceTool : TraceToolBase
{
    // perfetto can only read configs from here (SELinux denies /data/local/tmp) and write traces to perfetto-traces.
    private const string RemoteConfigDir = "/data/misc/perfetto-configs";
    private const string RemoteTraceDir = "/data/misc/perfetto-traces";
    private static readonly TimeSpan ShortCmd = DeviceSteps.ShortCmd;

    private readonly Adb adb;

    public RecordTraceTool(TraceManager traces, Adb? adb = null) : base(traces)
    {
        this.adb = adb ?? new Adb();
    }

    public override ToolDescriptor Descriptor { get; } = Describe("record_trace",
        """
        Record a Perfetto trace on an adb-connected Android device, pull it to this machine and (by default) load it.
        `config` is a built-in name — `scenario` (sched / freq / block / atrace am wm gfx view input dalvik binder ... /
        FrameTimeline / process & sys stats / logcat, no callstack sampling), `idle` (standby / power: sched, wakeups,
        freq, idle, suspend, IRQs; process list once, low own overhead), `heap` (Java heap dump of `process`, for
        java_heap), `syscalls` (raw_syscalls enter / exit + sched, for syscall_stats; keep it short), `boot` — or a local
        .pbtxt path; or `config_text`: a whole TraceConfig in text format composed for
        the question at hand (data sources, ftrace events, atrace categories / apps, buffers), e.g. a built-in config
        plus `ftrace_events: "block/block_rq_issue"`. `duration_s`
        overrides the config's duration_ms. The device keeps running normally while recording, so drive the scenario
        (launch, scroll, unlock ...) in parallel, e.g. with an Android-automation MCP, after this call has started;
        or let this tool run it: `drive_script` (local shell script) / `drive_command` is pushed and run with the
        device's sh `drive_delay_s` after tracing starts (default 2 s: android.log starts ~1 s after ftrace), killed if
        still running at the trace end; mark
        operations in it with `log -t <tag> <op>` for android_jank_frames segment_by_log_tag. `repeat`=N records N runs
        (`<name>_r1` ...; `repeat_gap_s` apart) and loads them all; compare them with compare_traces traces_a / traces_b.
        Progress is reported every second. Device-side files are removed after a successful pull. Uses `adb` from PATH
        (or PERFETTO_MCP_ADB); does not call `adb root` by default (pass `root`=true to restart adbd as root on
        userdebug builds).
        On user builds the android.log data source gets nothing (SELinux denies traced_probes the logdr socket), so by
        default (`logcat`=auto) `adb logcat` runs on the host during the recording and is merged with the trace into
        <trace>+logcat.zip, which is what gets loaded: log-based analyses keep working.
        """,
        new SchemaBuilder()
            .Str("serial", "adb serial; optional when exactly one device is connected.")
            .Str("config", "Built-in config name (scenario, idle, boot, heap, syscalls) or a local .pbtxt path (default scenario).")
            .Str("config_text", "Inline TraceConfig (pbtxt text) instead of `config`; needs duration_ms or `duration_s`.")
            .Num("duration_s", "Recording length in seconds (overrides duration_ms in the config; default: the config's).")
            .Str("process", "Target process for configs with a PROCESS placeholder (built-in `heap`: Java heap dump).")
            .Str("out_dir", "Local directory for the trace (default ~/perfetto-traces).")
            .Str("name", "File name prefix (default: the config name).")
            .Bool("load", "Load the pulled trace and return its overview (default true; with repeat: load all, no overview).")
            .Str("drive_script", "Local shell script run on the device (sh) while recording, e.g. input / am / log -t commands.")
            .Str("drive_command", "Inline shell commands instead of drive_script.")
            .Num("drive_delay_s", "Seconds between the trace start and the driver start (default 2).")
            .Int("repeat", "Record this many runs back to back (default 1, max 20).")
            .Num("repeat_gap_s", "Pause between runs in seconds (default 3).")
            .Bool("root", "Run `adb root` before recording (default false; restarts adbd on userdebug builds).")
            .Enum("logcat", "Capture `adb logcat` alongside and merge it: auto (user builds whose config asks for android.log), "
                + "on, off. Default auto.", "auto", "on", "off"));

    public override async Task<ToolCallResult> InvokeAsync(JsonObject args, RequestContext ctx)
    {
        CancellationToken ct = ctx.Cancellation;
        string serial = await DeviceSteps.ResolveSerialAsync(adb, Args.OptionalString(args, "serial"), ct).ConfigureAwait(false);
        string? configText = Args.OptionalString(args, "config_text");
        if (configText is not null && Args.OptionalString(args, "config") is not null)
        {
            throw new McpInvalidParamsException("pass `config` or `config_text`, not both");
        }
        string configArg = configText is null ? Args.OptionalString(args, "config") ?? "scenario" : "inline";
        string config = configText ?? LoadConfig(configArg);
        if (config.Contains("\"PROCESS\"", StringComparison.Ordinal))
        {
            string process = Args.OptionalString(args, "process")
                ?? throw new McpInvalidParamsException($"config '{configArg}' needs `process` (e.g. com.android.systemui)");
            config = config.Replace("\"PROCESS\"", "\"" + process.Replace("\"", string.Empty) + "\"", StringComparison.Ordinal);
        }
        if (Args.OptionalDouble(args, "duration_s") is { } d)
        {
            config = WithDuration(config, (long)(Math.Clamp(d, 1, 3600) * 1000));
        }
        long durationMs = DurationMs(config)
            ?? throw new McpInvalidParamsException("the config has no duration_ms; pass duration_s");
        string? drive = DriveScript(args);
        double driveDelayS = Math.Clamp(Args.OptionalDouble(args, "drive_delay_s") ?? 2, 0, 60);
        int repeat = Args.OptionalInt(args, "repeat", 1, 1, 20);
        double gapS = Math.Clamp(Args.OptionalDouble(args, "repeat_gap_s") ?? 3, 0, 600);

        string label = SafeName(Args.OptionalString(args, "name") ?? Path.GetFileNameWithoutExtension(configArg));
        string outDir = Args.OptionalString(args, "out_dir")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "perfetto-traces");
        Directory.CreateDirectory(outDir);

        if (Args.OptionalBool(args, "root", false))
        {
            await DeviceSteps.RootAsync(adb, serial, ct).ConfigureAwait(false);
        }
        string logcatMode = Args.OptionalString(args, "logcat") ?? "auto";
        bool hostLogcat = logcatMode == "on" || (logcatMode == "auto" && config.Contains("\"android.log\"", StringComparison.Ordinal)
            && (await adb.ShellAsync(serial, "getprop ro.build.type", ShortCmd, ct).ConfigureAwait(false)).Stdout.Trim() == "user");

        JsonObject result = new() { ["serial"] = serial, ["config"] = configArg, ["duration_s"] = durationMs / 1000.0 };
        JsonArray runs = new();
        for (int i = 1; i <= repeat; i++)
        {
            if (i > 1 && gapS > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(gapS), ct).ConfigureAwait(false);
            }
            string runLabel = repeat > 1 ? $"{label}_r{i}" : label;
            string progressPrefix = repeat > 1 ? $"run {i}/{repeat}: " : string.Empty;
            JsonObject run = await CaptureAsync(serial, config, durationMs, outDir, runLabel, hostLogcat, drive, driveDelayS,
                progressPrefix, ctx).ConfigureAwait(false);
            runs.Add(run);
        }
        if (repeat == 1)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in runs[0]!.AsObject().ToList())
            {
                result[kv.Key] = kv.Value?.DeepClone();
            }
        }
        else
        {
            result["runs"] = runs;
        }

        if (Args.OptionalBool(args, "load", true))
        {
            // The merged zip copies the trace, so it is only built when it is loaded.
            List<string> toLoad = runs.Select(r => hostLogcat
                ? TraceBundle.WithLogcat(r!["path"]!.GetValue<string>(), r["logcat_path"]!.GetValue<string>())
                : r!["path"]!.GetValue<string>()).ToList();
            JsonObject loadArgs = repeat == 1
                ? new JsonObject { ["path"] = toLoad[0] }
                : new JsonObject { ["paths"] = new JsonArray(toLoad.Select(p => (JsonNode)p).ToArray()), ["overview"] = false };
            ToolCallResult loaded = await new LoadTraceTool(Traces).InvokeAsync(loadArgs, ctx).ConfigureAwait(false);
            result["load"] = JsonNode.Parse(loaded.Content[0].Text!);
        }
        return ToolCallResult.Json(result);
    }

    // The scenario driver as shell text: a local script file or an inline command.
    private static string? DriveScript(JsonObject args)
    {
        string? path = Args.OptionalString(args, "drive_script");
        string? inline = Args.OptionalString(args, "drive_command");
        if (path is not null && inline is not null)
        {
            throw new McpInvalidParamsException("pass `drive_script` or `drive_command`, not both");
        }
        if (path is not null && !File.Exists(path))
        {
            throw new ToolException($"drive_script not found: {path}");
        }
        string? text = path is not null ? File.ReadAllText(path) : inline;
        // Scripts edited on Windows carry CRLF, which breaks every line for the device's sh.
        return text?.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private async Task<JsonObject> CaptureAsync(string serial, string config, long durationMs, string outDir, string label,
        bool hostLogcat, string? drive, double driveDelayS, string progressPrefix, RequestContext ctx)
    {
        CancellationToken ct = ctx.Cancellation;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string local = Path.Combine(outDir, $"{label}_{SafeName(serial)}_{stamp}.pftrace");
        string id = "mcp_" + stamp;
        string remoteCfg = $"{RemoteConfigDir}/{id}.pbtxt";
        string remoteTrace = $"{RemoteTraceDir}/{id}.pftrace";
        string remoteDrive = $"/data/local/tmp/{id}_drive.sh";
        string localLogcat = Path.ChangeExtension(local, ".logcat.txt");
        await PushTextAsync(serial, config, remoteCfg, ct).ConfigureAwait(false);
        if (drive is not null)
        {
            await PushTextAsync(serial, drive, remoteDrive, ct).ConfigureAwait(false);
        }

        JsonObject result = new();
        // Started first so the log covers the whole trace; `-T 1` skips the backlog already in logd's buffers.
        AdbStream? logcat = hostLogcat
            ? adb.Stream(["-s", serial, "logcat", "-b", "all", "-v", "threadtime", "-v", "year", "-T", "1"], localLogcat)
            : null;
        using CancellationTokenSource driveStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<AdbResult>? driving = null;
        bool pulled = false;
        try
        {
            AdbResult start = await adb.ShellAsync(serial,
                $"perfetto --background --txt -c {remoteCfg} -o {remoteTrace}", ShortCmd, ct).ConfigureAwait(false);
            // --background prints the pid of the detached tracing session.
            string? pid = start.Stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && l.All(char.IsDigit));
            if (!start.Ok || pid is null)
            {
                throw new ToolException($"perfetto did not start: {start.Output}");
            }
            if (drive is not null)
            {
                // The detached session starts ftrace right away; the android.log reader follows about a second later.
                driving = DriveAsync(serial, remoteDrive, driveDelayS, durationMs, driveStop.Token);
            }
            await WaitAsync(serial, pid, durationMs, progressPrefix, ctx).ConfigureAwait(false);
            if (driving is not null)
            {
                result["drive"] = await StopDriveAsync(serial, id, driving, driveStop).ConfigureAwait(false);
                driving = null;
            }
            if (logcat is not null)
            {
                await logcat.DisposeAsync().ConfigureAwait(false);
                logcat = null;
            }

            DeviceSteps.Check(await adb.RunAsync(["-s", serial, "pull", remoteTrace, local], TimeSpan.FromMinutes(5), ct).ConfigureAwait(false),
                "pull trace");
            if (!File.Exists(local) || new FileInfo(local).Length == 0)
            {
                throw new ToolException($"pulled trace is missing or empty: {local}");
            }
            pulled = true;
        }
        finally
        {
            if (driving is not null)
            {
                await StopDriveAsync(serial, id, driving, driveStop).ConfigureAwait(false);
            }
            if (logcat is not null)
            {
                await logcat.DisposeAsync().ConfigureAwait(false);
            }
            if (!pulled && hostLogcat)
            {
                File.Delete(localLogcat);
            }
            // Only after the pull (or on failure) — never leave configs/traces/scripts behind on the device.
            await adb.ShellAsync(serial, $"rm -f {remoteCfg} {remoteTrace} {remoteDrive}", ShortCmd, CancellationToken.None).ConfigureAwait(false);
        }
        result["path"] = local;
        result["size_mb"] = Math.Round(new FileInfo(local).Length / 1048576.0, 1);
        if (hostLogcat)
        {
            result["logcat_path"] = localLogcat;
        }
        return result;
    }

    private async Task PushTextAsync(string serial, string text, string remote, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetFileName(remote));
        try
        {
            await File.WriteAllTextAsync(tmp, text, ct).ConfigureAwait(false);
            DeviceSteps.Check(await adb.RunAsync(["-s", serial, "push", tmp, remote], ShortCmd, ct).ConfigureAwait(false), "push " + Path.GetFileName(remote));
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    private async Task<AdbResult> DriveAsync(string serial, string remoteDrive, double delayS, long durationMs, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(delayS), ct).ConfigureAwait(false);
        return await adb.ShellAsync(serial, $"sh {remoteDrive} 2>&1", TimeSpan.FromMilliseconds(durationMs + 120_000), ct).ConfigureAwait(false);
    }

    // A driver still running when the trace ends is killed on the device (killing the adb client alone would not).
    private async Task<JsonObject> StopDriveAsync(string serial, string id, Task<AdbResult> driving, CancellationTokenSource stop)
    {
        bool finished = driving.IsCompleted;
        if (!finished)
        {
            // Children first: a running `sleep` / `input` keeps the adb shell session open after its parent dies.
            await adb.ShellAsync(serial, $"for p in $(pgrep -f {id}_drive.sh); do pkill -P $p; kill $p; done", ShortCmd,
                CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAny(driving, Task.Delay(5000, CancellationToken.None)).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
        }
        string output;
        int? exit = null;
        try
        {
            AdbResult r = await driving.ConfigureAwait(false);
            output = r.Output;
            exit = r.ExitCode;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ToolException)
        {
            output = ex.Message;
        }
        string[] lines = output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        return new JsonObject
        {
            ["finished_before_trace_end"] = finished,
            ["exit_code"] = exit,
            ["output_tail"] = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 15)))
        };
    }

    // Wait on the host while recording (a device-side sleep loop costs measurable CPU in idle traces); only the
    // final flush is awaited on the device.
    private async Task WaitAsync(string serial, string pid, long durationMs, string progressPrefix, RequestContext ctx)
    {
        double totalS = durationMs / 1000.0;
        const int TailLimitS = 60;
        Stopwatch sw = Stopwatch.StartNew();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancellation);
        try
        {
            while (sw.ElapsedMilliseconds < durationMs)
            {
                long left = durationMs - sw.ElapsedMilliseconds;
                await Task.Delay((int)Math.Clamp(left, 1, 1000), ctx.Cancellation).ConfigureAwait(false);
                double s = sw.Elapsed.TotalSeconds;
                await ctx.ReportProgressAsync(Math.Min(s, totalS), totalS, $"{progressPrefix}recording on {serial}: {s:0} / {totalS:0} s")
                    .ConfigureAwait(false);
            }
            Task<AdbResult> wait = adb.ShellAsync(serial,
                $"i=0; while [ -d /proc/{pid} ] && [ $i -lt {TailLimitS} ]; do sleep 1; i=$((i+1)); done; echo waited=$i",
                TimeSpan.FromSeconds(TailLimitS + 30), stop.Token);
            while (!wait.IsCompleted)
            {
                await Task.WhenAny(wait, Task.Delay(1000, ctx.Cancellation)).ConfigureAwait(false);
                ctx.Cancellation.ThrowIfCancellationRequested();
                await ctx.ReportProgressAsync(totalS, totalS, $"{progressPrefix}finalizing trace on {serial}").ConfigureAwait(false);
            }
            AdbResult r = await wait.ConfigureAwait(false);
            if (r.Stdout.Contains($"waited={TailLimitS}", StringComparison.Ordinal))
            {
                // Still running a minute past its duration: stop it so the file is finalized.
                await adb.ShellAsync(serial, $"kill -INT {pid}; sleep 3", ShortCmd, ctx.Cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            stop.Cancel();
            // SIGINT makes perfetto stop and finalize the file; the caller's finally removes it.
            await adb.ShellAsync(serial, $"kill -INT {pid}", ShortCmd, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal static string LoadConfig(string config)
    {
        if (config.EndsWith(".pbtxt", StringComparison.OrdinalIgnoreCase) || config.Contains(Path.DirectorySeparatorChar)
            || config.Contains('/'))
        {
            return File.Exists(config) ? File.ReadAllText(config) : throw new ToolException($"config not found: {config}");
        }
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"config.{config}.pbtxt");
        if (s is null)
        {
            throw new McpInvalidParamsException($"unknown built-in config '{config}' (available: scenario, idle, boot, heap, syscalls) and not a .pbtxt path");
        }
        using StreamReader r = new(s);
        return r.ReadToEnd();
    }

    internal static string WithDuration(string config, long ms) => DurationLine().IsMatch(config)
        ? DurationLine().Replace(config, $"duration_ms: {ms}", 1)
        : config.TrimEnd() + $"\nduration_ms: {ms}\n";

    internal static long? DurationMs(string config) =>
        DurationLine().Match(config) is { Success: true } m ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    internal static string SafeName(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    // Top-level duration_ms only (nested messages are indented).
    [GeneratedRegex(@"(?m)^duration_ms:\s*(\d+)")]
    private static partial Regex DurationLine();
}
