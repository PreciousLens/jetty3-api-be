using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Procedure types, as agreed in the prototype (docs/procedures-handover/prototype/author.html): the name, a
/// one-line description for the picker, how often an approved one is reviewed, and how it runs. "Once" types (start-up,
/// commissioning, pre-commissioning) run once, and a second run needs a reason; the others keep a history of runs.
/// The six short names used before 28 Dec are still accepted and are renamed once in the database.</summary>
public static partial class ProcedureEndpoints
{
    public sealed record ProcTypeDef(string Name, string Desc, int ReviewMonths, bool Once, bool OnDemand = false, bool Practise = false);
    internal static readonly ProcTypeDef[] ProcTypes =
    {
        new("Initial Start-up Procedure", "First start-up of new plant or equipment", 36, Once: true),
        new("Normal Operating Procedure", "Routine running of the plant", 36, Once: false),
        new("Emergency Response Procedure", "What to do when something goes wrong", 12, Once: false, OnDemand: true, Practise: true),
        new("Commissioning Test Procedure", "Testing equipment before start-up", 36, Once: true),
        new("Cleaning Procedure", "Flushing, purging and cleaning", 36, Once: false),
        new("Pre-Commissioning Procedure", "Flushing, drying, leak and pressure tests", 36, Once: true),
        new("Normal Shutdown Procedure", "Planned shutdown of plant or equipment", 36, Once: false),
        new("Restart Procedure", "Restart after a trip or shutdown", 36, Once: false),
        new("Abnormal Operating Procedure", "Running through an upset or degraded mode", 24, Once: false),
        new("Isolation and Reinstatement Procedure", "Isolating and returning equipment to service", 36, Once: false),
        new("Maintenance Procedure", "Planned maintenance tasks", 36, Once: false),
        new("Work Instruction", "A single task in detail", 36, Once: false),
        new("Checklist", "A list of checks with no sequence", 24, Once: false),
        new("Other", "Any other type", 36, Once: false),
    };
    private static readonly string[] TypeNames = ProcTypes.Select(t => t.Name).ToArray();
    /// <summary>the names used before the agreed list</summary>
    internal static readonly Dictionary<string, string> OldTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Start-up"] = "Initial Start-up Procedure", ["Commissioning"] = "Commissioning Test Procedure", ["Normal operating"] = "Normal Operating Procedure",
        ["Maintenance"] = "Maintenance Procedure", ["Emergency response"] = "Emergency Response Procedure",
    };
    /// <summary>the agreed name for a type as sent or stored (an old name, or any letter case); unknown names come back unchanged</summary>
    internal static string CanonType(string? t)
    {
        t = (t ?? "").Trim();
        return OldTypeNames.TryGetValue(t, out var n) ? n : TypeNames.FirstOrDefault(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)) ?? t;
    }
    private static ProcTypeDef? TypeDef(string? t) { var n = CanonType(t); return ProcTypes.FirstOrDefault(x => x.Name == n); }
    private static int ReviewMonthsOf(string type) => TypeDef(type)?.ReviewMonths ?? 36;
    private static bool IsOnceType(string type) => TypeDef(type)?.Once == true;

    /// <summary>Renames the old type names on saved procedures and on Procedures › Rules type defaults, once (audit marker).</summary>
    public static async Task RenameOldTypesOnceAsync(MongoStore db, ILogger log)
    {
        const string done = "proc.types.v2";
        if (await db.Audit.Find(x => x.Action == done).AnyAsync()) return;
        long n = 0;
        foreach (var (old, now) in OldTypeNames)
            n += (await db.Procedures.UpdateManyAsync(x => x.Type == old, Builders<Procedure>.Update.Set(x => x.Type, now))).ModifiedCount;
        var rules = 0;
        foreach (var r in await db.ProcCheckRules.Find(FilterDefinition<ProcCheckRules>.Empty).ToListAsync())
        {
            var hit = false;
            foreach (var t in r.Types) if (OldTypeNames.TryGetValue(t.Type, out var nn)) { t.Type = nn; hit = true; }
            if (!hit) continue;
            r.Types = r.Types.GroupBy(t => t.Type).Select(g => g.First()).ToList();
            await db.ProcCheckRules.ReplaceOneAsync(x => x.Id == r.Id, r); rules++;
        }
        await db.InsertAuditAsync(new AuditEntry { Actor = "system", ActorName = "System", Action = done, Detail = $"Procedure types renamed to the agreed list ({n} procedures, {rules} rule sets)" });
        log.LogInformation("Procedure types renamed: {N} procedures, {R} rule sets", n, rules);
    }
}
