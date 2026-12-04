namespace MareSynchronos.Services;

/// <summary>
/// 1.15.6.418 (VierAI): the order the memory budget fills its cap in. Pure code (no game or Dalamud types) so
/// build/promote-redraw-wait-test runs it.
/// Priority tiers always come first (0 listed, 1 friends, 2 party/alliance, 3 direct pairs, 4 everyone else); the sort mode only
/// orders people inside one tier.
/// - <see cref="NearestFirst"/> (default, the behaviour before 418): nearest first, nothing else changes.
/// - <see cref="CheapestFirst"/>: lowest estimated VRAM first, so the most people fit. Known costs are grouped in
///   <see cref="CostBucketBytes"/> steps and people who are already shown count as <see cref="RenderedCostFactor"/> of their
///   cost, so small estimate changes or someone slightly cheaper walking up do not reorder them. Inside a group the person who
///   is already shown goes first, then the nearer one, then UID (so the order is the same every pass).
///   Unknown costs (-1: nothing downloaded or estimated yet) use the median known cost of the same tier for ordering (or 0 if
///   nobody in the tier has a cost yet), so they are not stuck at the end and can be measured. A missing or invalid distance
///   is treated as far away (1.15.6.419).
/// </summary>
public static class PSyncBudgetOrder
{
    public const int NearestFirst = 0;
    public const int CheapestFirst = 1;
    public const long CostBucketBytes = 16L * 1024 * 1024;
    public const double RenderedCostFactor = 0.85;

    public static int ClampMode(int mode) => mode == CheapestFirst ? CheapestFirst : NearestFirst;

    public readonly record struct Candidate(string Uid, int Tier, float Distance, long CostBytes, bool Rendered);

    /// <summary>Grouping value for a known cost (lower = earlier). Rendered people count as 85% of their estimate.</summary>
    public static long CostGroup(long costBytes, bool rendered)
    {
        var effective = rendered ? costBytes * RenderedCostFactor : costBytes;
        return (long)(Math.Max(0, effective) / CostBucketBytes);
    }

    /// <summary>1.15.6.419 (418 audit I-2): a missing or invalid distance sorts last, not first.</summary>
    public static float SortDistance(float distance)
        => float.IsFinite(distance) ? distance : float.MaxValue;

    /// <summary>
    /// 1.15.6.419 (418 audit L-1): an unknown cost sorts as the median known cost in the same tier (or 0 if there is none),
    /// so a newcomer is not always last and can be measured when there is room.
    /// </summary>
    public static long SortCost(long costBytes, IReadOnlyList<long> knownCostsInTier)
    {
        if (costBytes >= 0) return costBytes;
        if (knownCostsInTier.Count == 0) return 0;
        var ordered = knownCostsInTier.OrderBy(c => c).ToList();
        return ordered[ordered.Count / 2];
    }

    public static List<T> Order<T>(IEnumerable<T> items, Func<T, Candidate> select, int mode)
    {
        var list = items.Select(i => (Item: i, C: select(i))).ToList();
        var knownByTier = list.Where(x => x.C.CostBytes >= 0)
            .GroupBy(x => x.C.Tier)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<long>)g.Select(x => x.C.CostBytes).ToList());
        IReadOnlyList<long> Known(int tier) => knownByTier.TryGetValue(tier, out var k) ? k : [];

        if (ClampMode(mode) == NearestFirst)
        {
            // pre-418 ordering, with invalid distances last (418 audit I-2)
            return list.OrderBy(x => x.C.Tier).ThenBy(x => SortDistance(x.C.Distance)).Select(x => x.Item).ToList();
        }
        return list
            .OrderBy(x => x.C.Tier)
            .ThenBy(x => CostGroup(SortCost(x.C.CostBytes, Known(x.C.Tier)), x.C.Rendered))
            .ThenBy(x => x.C.Rendered ? 0 : 1)
            .ThenBy(x => SortDistance(x.C.Distance))
            .ThenBy(x => x.C.Uid, StringComparer.Ordinal)
            .Select(x => x.Item).ToList();
    }
}
