using System.Globalization;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static class CloudQuartzDefinitions
{
    private const string Jobs = "QRTZ_JOB_DETAILS", Triggers = "QRTZ_TRIGGERS", Simple = "QRTZ_SIMPLE_TRIGGERS";
    internal static bool IsDefinitionTable(string table) => table is Jobs or Triggers or Simple;

    // The Quartz 4.7.2 records written by DurablePreparationRunner and DurableVectorRunner are
    // wake-up definitions, not work. Archive them, but never waive unknown rows or incomplete sets.
    // Keep these signatures tied to the legacy producers and 005_quartz_runner.sql, not current cloud config.
    internal static async Task CheckAsync(CloudLegacySnapshot source, List<CloudMigrationGap> gaps, CancellationToken ct)
    {
        string[] tables = [Jobs, Triggers, Simple];
        var sets = new Dictionary<string, long[]>(StringComparer.Ordinal);
        for (var i = 0; i < tables.Length; i++)
        {
            var table = tables[i]; var unknown = 0L;
            await foreach (var row in source.RowsAsync(table, ct))
            {
                var scheduler = Match(row);
                if (scheduler is null) { unknown++; continue; }
                if (!sets.TryGetValue(scheduler, out var counts)) sets.Add(scheduler, counts = new long[tables.Length]);
                counts[i]++;
            }
            if (unknown > 0) gaps.Add(new(table, unknown, "Unrecognized Quartz definition cannot be reconstructed."));
        }
        foreach (var counts in sets.Values)
        {
            if (counts.All(count => count == 1)) continue;
            for (var i = 0; i < tables.Length; i++)
                if (counts[i] > 0) gaps.Add(new(tables[i], counts[i], "Quartz dispatch definition set is incomplete or ambiguous."));
        }
    }

    private static string? Match(CloudLegacyRow row)
    {
        var fields = row.Cells.ToDictionary(cell => cell.Name, cell => cell.Value, StringComparer.Ordinal);
        string? Text(string column) => fields.GetValueOrDefault(column);
        bool Fix(params (string Column, string? Value)[] expected) => expected.All(e => fields.TryGetValue(e.Column, out var actual) && actual == e.Value);
        bool Flag(string column, bool expected) => expected ? Text(column) is "True" or "1" : Text(column) is "False" or "0";
        long Number(string column) => long.TryParse(Text(column), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : long.MinValue;

        var scheduler = Text("SCHED_NAME");
        var preparation = scheduler == "RadioManager.Preparation.v1";
        if (!preparation && (scheduler is null || !Regex.IsMatch(scheduler, @"\ARadioManager\.Vector\.v1\.rmv_[a-z0-9_]{1,32}\z", RegexOptions.CultureInvariant))) return null;
        var group = preparation ? "preparation-v1" : "vector-v1";
        var jobClass = preparation ? "RadioManager.Worker.PreparationDispatchJob, RadioManager.Worker" : "RadioManager.Worker.VectorDispatchJob, RadioManager.Worker";
        var known = row.Table switch
        {
            Jobs => fields.Count == 10 && Fix(("JOB_NAME", "dispatch"), ("JOB_GROUP", group), ("JOB_CLASS_NAME", jobClass), ("DESCRIPTION", null), ("JOB_DATA", null)) &&
                Flag("IS_DURABLE", true) && Flag("IS_NONCONCURRENT", true) && Flag("IS_UPDATE_DATA", false) && Flag("REQUESTS_RECOVERY", false),
            Triggers => fields.Count == 31 && Fix(("TRIGGER_NAME", "recurring"), ("TRIGGER_GROUP", group), ("JOB_NAME", "dispatch"), ("JOB_GROUP", group),
                ("DESCRIPTION", null), ("PRIORITY", "5"), ("TRIGGER_STATE", "WAITING"), ("TRIGGER_TYPE", "SIMPLE"), ("END_TIME", null), ("CALENDAR_NAME", null),
                ("MISFIRE_INSTR", "4"), ("MISFIRE_ORIG_FIRE_TIME", null), ("EXECUTION_GROUP", null), ("PREFERRED_NODE", null), ("RETRY_POLICY", null),
                ("RETRY_ATTEMPT", "0"), ("CONTINUES_TRIGGER_NAME", null), ("CONTINUES_TRIGGER_GROUP", null), ("CONTINUATION_CONDITION", null), ("OVERLAP_POLICY", null),
                ("PAUSE_REASON", null), ("PAUSED_BY", null), ("PAUSED_AT", null), ("MISFIRE_THRESHOLD", null), ("FIXED_DELAY", null), ("JOB_DATA", null)) &&
                Flag("PREFERRED_NODE_AUTO", false) && fields.ContainsKey("PREV_FIRE_TIME") &&
                ValidFireTimes(Number("START_TIME"), Number("NEXT_FIRE_TIME"), Text("PREV_FIRE_TIME") is null ? null : Number("PREV_FIRE_TIME")),
            Simple => fields.Count == 6 && Fix(("TRIGGER_NAME", "recurring"), ("TRIGGER_GROUP", group), ("REPEAT_COUNT", "-1")) && Number("TIMES_TRIGGERED") >= 0 &&
                (preparation ? Number("REPEAT_INTERVAL") is >= 1000 and <= 600_000 : Text("REPEAT_INTERVAL") == "5000"),
            _ => false
        };
        return known ? scheduler : null;
    }

    private static bool ValidFireTimes(long start, long next, long? previous) =>
        start > 0 && next >= start && next <= DateTime.MaxValue.Ticks &&
        (previous is null || (previous >= start && previous < next));
}