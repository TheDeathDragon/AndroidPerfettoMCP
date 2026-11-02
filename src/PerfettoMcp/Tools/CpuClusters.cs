using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PerfettoMcp.Mcp;
using PerfettoMcp.Perfetto;

namespace PerfettoMcp.Tools;

// CPU clusters, slowest first: cpu.capacity (linux.system_info), else cpu.cluster_id, else each CPU's highest
// observed frequency (wrong when clusters share a peak frequency).
internal sealed class CpuClusters
{
    private CpuClusters(Dictionary<long, int> clusterOf, List<string> labels, JsonArray description, string source)
    {
        ClusterOf = clusterOf;
        Labels = labels;
        Description = description;
        Source = source;
    }

    public Dictionary<long, int> ClusterOf { get; }

    public List<string> Labels { get; }

    public JsonArray Description { get; }

    public string Source { get; }

    // `cl(cpu, cluster)` rows for a WITH clause.
    public string Cte => "cl(cpu, cluster) AS (VALUES " + string.Join(", ", ClusterOf.Select(kv => $"({kv.Key}, {kv.Value})")) + ")";

    public static async Task<CpuClusters?> LoadAsync(Func<string, Task<QueryTable>> run)
    {
        QueryTable cpus = await run("SELECT cpu, capacity, cluster_id FROM cpu WHERE cpu IS NOT NULL ORDER BY cpu").ConfigureAwait(false);
        Dictionary<long, double> key = new();
        string source;
        if (cpus.Rows.Count > 1 && cpus.Rows.All(r => r[1] is long or double) && cpus.Rows.Select(r => Convert.ToDouble(r[1])).Distinct().Count() > 1)
        {
            source = "capacity";
            foreach (object?[] r in cpus.Rows)
            {
                key[(long)r[0]!] = Convert.ToDouble(r[1]);
            }
        }
        else if (cpus.Rows.Count > 1 && cpus.Rows.All(r => r[2] is long) && cpus.Rows.Select(r => (long)r[2]!).Distinct().Count() > 1)
        {
            source = "cluster_id";
            foreach (object?[] r in cpus.Rows)
            {
                key[(long)r[0]!] = (long)r[2]!;
            }
        }
        else
        {
            QueryTable peak;
            try
            {
                peak = await run("""
                    INCLUDE PERFETTO MODULE linux.cpu.frequency;
                    SELECT cpu, MAX(freq) FROM cpu_frequency_counters GROUP BY cpu ORDER BY cpu
                    """).ConfigureAwait(false);
            }
            catch (SqlQueryException)
            {
                peak = new QueryTable();
            }
            if (peak.Rows.Count > 1 && peak.Rows.Select(r => Convert.ToDouble(r[1])).Distinct().Count() > 1)
            {
                source = "max_frequency (no cpu capacity in the trace: add the linux.system_info data source)";
                foreach (object?[] r in peak.Rows)
                {
                    key[(long)r[0]!] = Convert.ToDouble(r[1]);
                }
            }
            else
            {
                return null;
            }
        }
        List<double> levels = key.Values.Distinct().Order().ToList();
        List<string> labels = levels.Count switch
        {
            2 => ["little", "big"],
            3 => ["little", "mid", "big"],
            _ => levels.Select((_, i) => $"cluster{i}").ToList()
        };
        Dictionary<long, int> clusterOf = key.ToDictionary(kv => kv.Key, kv => levels.IndexOf(kv.Value));
        JsonArray desc = new();
        for (int i = 0; i < levels.Count; i++)
        {
            desc.Add(new JsonObject
            {
                ["cluster"] = labels[i],
                ["cpus"] = string.Join(",", clusterOf.Where(kv => kv.Value == i).Select(kv => kv.Key)),
                [source.StartsWith("max_", StringComparison.Ordinal) ? "max_mhz" : source] =
                    source.StartsWith("max_", StringComparison.Ordinal) ? Math.Round(levels[i] / 1000) : levels[i]
            });
        }
        return new CpuClusters(clusterOf, labels, desc, source);
    }
}
