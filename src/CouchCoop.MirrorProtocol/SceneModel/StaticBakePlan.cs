namespace CouchCoop.MirrorProtocol.SceneModel;

// One baked region: `BakedIds` (paint order) are self-paint suppressed in the live tree and fully cloned into this
// region's bake viewport; `CarrierIds` are ancestors of the baked set that fall outside the segment — cloned as pure
// structural scaffolding (transform/modulate/clip cascade), never suppressed live. `BuildOrder` is (baked ∪ carriers)
// in pre-order so a clone's parent is always built first. `QuadZ` is the ABSOLUTE effective-Z the region's composite
// quad takes (v2 single region: the segment's boundary z; v3 multi-region: the dense re-leveled slot z).
public readonly record struct StaticBakeRegion(
    IReadOnlyList<string> BakedIds,
    IReadOnlyList<string> CarrierIds,
    IReadOnlyList<string> BuildOrder,
    int PaintCount,
    double Coverage,
    int QuadZ)
{
    // Every id CLONED for this region (baked ∪ carriers — Add members bake into the SAME region quad via the alpha-
    // preserving variant, so there is no separate partition). A drain that changes any of these moves or rebuilds the
    // region — the controller watches this set PER REGION so an upper region's churn releases only that region (and
    // the band above it), sparing the stable lower regions. Live re-leveled painters are deliberately NOT watched
    // (they draw live; only their z-order, an OrderChange, matters).
    public IEnumerable<string> WatchedIds()
    {
        foreach (var id in BakedIds)
        {
            yield return id;
        }

        foreach (var id in CarrierIds)
        {
            yield return id;
        }
    }
}

// An absolute effective-Z override the controller stamps on a LIVE band painter (an interleaved particle, or a
// sub-threshold static run) so it composites at its exact paint-order position BETWEEN the region quads. See
// MirrorNodeView.SetZOverride and StaticBakePlanner's re-leveling.
public readonly record struct LiveZOverride(string Id, int Z);

// A computed bake plan: an ordered list of `Regions` (bottom→top by QuadZ; v2 emits exactly one) plus the `LiveZ`
// absolute-z overrides for the live painters interleaved between the regions (empty for v2 single-region — a prefix
// has nothing live below it). `PaintCount`/`Coverage` are the totals; `QuadZ` is the top region's quad z (legacy).
// `BandIds` (order guard): the PROJECTED band paint-order prefix a flatten plan was computed from — every
// effZ==bucketZ id in paint order MINUS the descendants of `ExcludedLiveRoots` (the roots themselves stay) — so the
// controller can keep the bake across an OrderChanged drain whose reshuffle leaves this projection untouched (see
// IsBandOrderUnchanged; spawns/removals INSIDE an excluded subtree are invisible). `ExcludedLiveRoots` = the
// slot-collapsed live-subtree roots (exclusion policy + subtree bench): each re-levels its whole subtree via ONE
// LiveZ override on the root. Both are ALWAYS null for the exact planners (their plans and the controller's
// handling of them stay byte-identical).
public readonly record struct StaticBakePlan(
    IReadOnlyList<StaticBakeRegion> Regions,
    IReadOnlyList<LiveZOverride> LiveZ,
    int PaintCount,
    double Coverage,
    int QuadZ,
    IReadOnlyList<string>? BandIds = null,
    IReadOnlyList<string>? ExcludedLiveRoots = null)
{
    public bool IsBakeable => Regions.Count > 0;

    // Scoped invalidation: the indices of the regions whose WatchedIds intersect `changedIds` (in region
    // order). The controller releases these regions plus every region drawn ABOVE them (higher QuadZ) — a top-suffix
    // of the band — and keeps the stable lower regions baked byte-identically (position-stable z). A pure function
    // (the controller mirrors it with per-host HashSets to stay allocation-free on the drain path). Empty ⇒ no region
    // touched ⇒ the active bake stands.
    public List<int> RegionsTouchedBy(IReadOnlySet<string> changedIds)
    {
        var touched = new List<int>();
        for (int r = 0; r < Regions.Count; r++)
        {
            foreach (var id in Regions[r].WatchedIds())
            {
                if (changedIds.Contains(id))
                {
                    touched.Add(r);
                    break;
                }
            }
        }

        return touched;
    }

    // Single-region convenience accessors, read only by the tests and probes. For one region they ARE that region's
    // fields; for several they concatenate every region's list (diagnostics only, not a bake order).
    public IReadOnlyList<string> BakedIds => Regions.Count == 1 ? Regions[0].BakedIds : Aggregate(static r => r.BakedIds);

    public IReadOnlyList<string> CarrierIds => Regions.Count == 1 ? Regions[0].CarrierIds : Aggregate(static r => r.CarrierIds);

    public IReadOnlyList<string> BuildOrder => Regions.Count == 1 ? Regions[0].BuildOrder : Aggregate(static r => r.BuildOrder);

    private List<string> Aggregate(System.Func<StaticBakeRegion, IReadOnlyList<string>> pick)
    {
        var acc = new List<string>();
        foreach (var r in Regions)
        {
            acc.AddRange(pick(r));
        }

        return acc;
    }

    public static readonly StaticBakePlan None = new(
        System.Array.Empty<StaticBakeRegion>(), System.Array.Empty<LiveZOverride>(), 0, 0, 0);

    // Wrap a single region as a plan (the v2 prefix path) — exactly reproduces v2 (one region, no live re-leveling).
    public static StaticBakePlan Single(StaticBakeRegion region) =>
        new(new[] { region }, System.Array.Empty<LiveZOverride>(), region.PaintCount, region.Coverage, region.QuadZ);
}

// Why the prefix ended where it did (the boundary node's failing rule), or None when the plan is bakeable. Surfaced
// for the soak / M3_WALK so "nothing baked" is diagnosable.
public enum BakeReject
{
    None,          // bakeable (or the boundary node was simply eligible up to the end)
    EmptyScene,    // no ordered ids at all
    Effect,        // particle / spine / intent / a shader not cleared for Static / (retreat) a material ref
    Dynamic,       // tween / anim-ticker / input-lift / unsettled-texture (from the controller's excluded set)
    Thrash,        // benched by the thrash guard
    Unstable,      // has not sat still long enough (stability window)
    ZOrderUncertain,// a cross-z ShowBehindParent node the paint-order model can't place
    Blend,         // an unsupported canvas blend mode
    UnknownBounds, // paints but has no trusted design-space box
    CarrierBlocked,// a strict ancestor (carrier) clips but its suppressed clone can't reproduce the stencil
    CarrierUnstable,// a strict ancestor has not sat still long enough
    CarrierDynamic, // a strict ancestor is live-owned (tween / anim / lift / unsettled)
    CarrierThrash,  // a strict ancestor is benched by the thrash guard
    TrimmedToEmpty,// the boundary trims (open clip / live show-behind-parent child) cut the whole prefix
    BudgetGate,    // too few painters or too little coverage
    NoBand,        // The bottom bucket is not a z<0 background band — band flatten refused, exact path decides
}

// Diagnostics from a Plan call (indices into the PAINT order). RawBoundary = the first-ineligible cut; TrimmedBoundary
// = after the open-clip / show-behind trims; BoundaryId/Reason = what stopped the raw prefix; MinZ/QuadZ = the baked
// band's effZ span (QuadZ = the boundary z the quad takes); CarrierCount = ancestor scaffolding clones;
// StaticShaderCount = baked shader nodes (cleared for Static-mode baking).
public readonly record struct StaticBakeDiagnostic(
    int RawBoundary,
    int TrimmedBoundary,
    int PaintCount,
    double Coverage,
    string? BoundaryId,
    BakeReject BoundaryReason,
    int MinZ,
    int QuadZ,
    int CarrierCount,
    int StaticShaderCount)
{
    public static StaticBakeDiagnostic Empty(BakeReject reason, string? boundaryId = null) =>
        new(0, 0, 0, 0, boundaryId, reason, 0, 0, 0, 0);
}
