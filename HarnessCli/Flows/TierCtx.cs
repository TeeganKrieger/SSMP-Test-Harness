using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>What `gen-plan --tier` needs: the tier, the ledger, SSMP change detection and the timing config; collects the per-unit choices for the plan's "tier" block.</summary>
internal sealed class TierCtx {
    public Tier Tier;
    public TierConfig Cfg = new(null);
    public LedgerStore Ledger = null!;
    public CodeAreas Areas = null!;
    public GitChangeSource? Src;
    public double Canary;
    public int Seed;
    public Random Rng = new();
    public readonly List<Choice> Choices = new();

    public static TierCtx Make(Args a) {
        var cfg = TierConfig.Load(a.Option("tiers"));
        var seed = int.TryParse(a.Option("seed"), out var sd) ? sd : Random.Shared.Next();
        return new TierCtx {
            Tier = TierSelector.Parse(a.Option("tier")), Cfg = cfg, Ledger = LedgerStore.Open(a.Option("ledger")), Areas = CodeAreas.Load(a.Option("code-areas")),
            Src = GitChangeSource.Locate(a.Option("ssmp-repo")),
            Canary = double.TryParse(a.Option("canary-pct"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : cfg.CanaryPercent,
            Seed = seed, Rng = new Random(seed)
        };
    }

    /// <summary>Applies the tier to the candidate units; returns the ones to run. For quick, <paramref name="smoke"/> is the smoke subset.</summary>
    public HashSet<string> Choose(IEnumerable<string> units, ISet<string>? smoke = null) {
        var ch = TierSelector.Select(units, Tier, Ledger, Areas, Src, Canary, Rng, smoke);
        Choices.AddRange(ch);
        return ch.Where(c => c.Run).Select(c => c.Unit).ToHashSet(StringComparer.Ordinal);
    }

    public double Seconds(string unit) => TierSelector.UnitSeconds(unit, Ledger, Cfg);

    private static string Bucket(string reason) =>
        reason.StartsWith("stale") ? "stale" : reason.StartsWith("canary") ? "canary" : reason.StartsWith("passed") ? "passed, up to date (skipped)" : reason.StartsWith("not in the quick") ? "outside the smoke set (skipped)" : reason;

    /// <summary>The plan's "tier" block (read by the session for its start line and summary).</summary>
    public JsonObject Meta(double estimateMin, double fullMin, double skippedMin) {
        var by = new JsonObject();
        foreach (var g in Choices.GroupBy(c => Bucket(c.Reason)).OrderBy(g => g.Key)) by[g.Key] = g.Count();
        return new JsonObject {
            ["name"] = Tier.ToString().ToLowerInvariant(),
            ["selected"] = Choices.Count(c => c.Run), ["skipped"] = Choices.Count(c => !c.Run), ["byReason"] = by,
            ["ssmpHead"] = Src?.Head, ["ssmpRepo"] = Src?.Repo, ["canaryPercent"] = Canary, ["seed"] = Seed,
            ["estimateMinutes"] = Math.Round(estimateMin, 1), ["fullEstimateMinutes"] = Math.Round(fullMin, 1), ["skippedMinutes"] = Math.Round(skippedMin, 1),
            ["run"] = new JsonArray(Choices.Where(c => c.Run).Select(c => (JsonNode) new JsonObject { ["unit"] = c.Unit, ["why"] = Hx.Trunc(c.Reason, 120) }).ToArray()),
            ["skippedUnits"] = new JsonArray(Choices.Where(c => !c.Run).Select(c => (JsonNode) JsonValue.Create(c.Unit)!).ToArray())
        };
    }

    public string Describe(string what, double estimateMin, double fullMin) {
        var run = Choices.Count(c => c.Run);
        var by = string.Join(", ", Choices.GroupBy(c => Bucket(c.Reason)).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key}"));
        return $"{what} [{Tier.ToString().ToLowerInvariant()}]: {run} of {Choices.Count} unit(s) to run ({by}); estimated {estimateMin:0} min, a full run about {fullMin:0} min" +
               (Tier == Tier.Normal && Src == null ? "; SSMP repo not found: every passed unit counts as stale (pass --ssmp-repo DIR)" : "");
    }
}
