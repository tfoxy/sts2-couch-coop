namespace CouchCoop.MirrorProtocol.SceneModel;

// What the controller should do about the culprits of a drain that touched a live BAND bake's watch.
public enum BandDrainDecision
{
    None,             // no culprit touched a cloned id — the bake stands untouched
    Follow,           // every culprit is a Transform-only move of a spine carrier — retransform the quads, keep the bake
    Teardown,         // some culprit can be neither followed nor benched — tear down exactly as before
    BenchAndTeardown, // baked-member culprits — register their room-bench strikes, then tear down as before
}

// The PURE culprit classifier behind the band-bake drain decision (unit-tested truth table; the
// controller supplies the Godot-side lookups as delegates). Given the changed-id and hint-target culprits that hit
// some region's watch:
//   * a BAKED MEMBER culprit (any flags, changed or hint) ⇒ BenchAndTeardown, and it joins `outBenchIds` — the next
//     plan exiles second-strike offenders (wave banner) to live interlopers via the planner's room bench;
//   * a CARRIER culprit ⇒ follow-eligible ONLY when its flags are EXACTLY Transform and it is a spine carrier (an
//     ancestor of ALL baked members in EVERY region — in practice the band's root container, i.e. screen shake);
//   * a HINT targeting a carrier is NEVER followed (a mid-tween quad would lag the live views) ⇒ Teardown;
//   * anything else unfollowable (carrier with Draw/Tint/Text/… flags, a non-spine carrier) ⇒ Teardown — and a
//     NON-SPINE carrier culprit (changed or hint) additionally joins `outSubtreeBenchIds`: the controller registers
//     its room-scoped SUBTREE strikes, so a carrier that keeps animating as a unit (the fading enemy-intent row —
//     exiled as a member, it kept scaffolding bakeable children and its fade hint tore the band down forever) is
//     exiled WITH its subtree on the second strike. A SPINE carrier is never benched in any form: subtree-benching
//     is restricted to non-spine carriers precisely so the blast radius is that carrier's own subtree — it can never
//     reject the band itself.
// BenchAndTeardown dominates Teardown dominates Follow; no culprits at all ⇒ None.
// The PURE band-bake exclusion policy — wire-data selectors (QaHideSelector idiom: NodeType
// case-insensitive SUFFIX / Name case-insensitive EXACT, never ids) naming the subtrees that must NEVER be baked:
// the whole combat world shares effZ=−10, so creatures AND their HUD (HealthBar / HpMiddleground / Nameplate /
// Intents / reticles / orbs) are band nodes — an earlier approach SPLIT the HealthBar subtree (static parts baked, the
// tween-owned orange HpMiddleground re-leveled on top = the stale-orange-bar defect). An excluded root becomes a
// LIVE SUBTREE ROOT: one LiveZ slot at its band position, the whole subtree skipped (never member / carrier /
// watched) and re-leveled coherently via the root override (SetZOverride flips ZAsRelative on the ROOT only;
// children stay relative — the recording's creature subtrees are z-flat). The VFX containers are excluded so
// combat-vfx SPAWNS land inside an already-live subtree: invisible to the order guard, correctly depth-sorted.
public static class BandBakeExclusionPolicy
{
    private static readonly QaHideSelector[] Selectors = BuildSelectors();

    private static QaHideSelector[] BuildSelectors()
    {
        var defaults = new[]
        {
            "type:Combat.NCreature",             // whole creature subtree: spine + HealthBar + Nameplate + Intents + reticle + orbs
            "type:Combat.NCreatureStateDisplay", // belt-and-braces if ever mounted outside a creature
            "type:Combat.NHealthBar",
            "type:Combat.NIntent",
            "name:Intents",
            "type:Combat.NSelectionReticle",
            "name:BackCombatVfxContainer",       // combat VFX spawn points — spawns become guard-invisible
            "name:FrontCombatVfxContainer",
        };

        var list = new List<QaHideSelector>(defaults.Length + 2);
        foreach (var text in defaults)
        {
            if (QaHideSelector.TryParse(text, out var sel))
            {
                list.Add(sel);
            }
        }

        return list.ToArray();
    }

    // Does the policy name this node as a live-subtree root? Pure wire-data match; the planner unifies this with the
    // runtime subtree bench behind IsLiveSubtreeRoot.
    public static bool IsExcludedRoot(MirrorNode node)
    {
        foreach (var sel in Selectors)
        {
            if (sel.Matches(node))
            {
                return true;
            }
        }

        return false;
    }
}

public static class BandInvalidationPolicy
{
    public static BandDrainDecision Classify(
        IEnumerable<string> changedCulprits,
        IEnumerable<string> hintCulprits,
        System.Func<string, NodeChangeFlags> flagsOf,
        System.Func<string, bool> isBakedMember,
        System.Func<string, bool> isSpineCarrier,
        ICollection<string> outBenchIds,
        ICollection<string> outSubtreeBenchIds)
    {
        bool any = false, anyMember = false, anyUnfollowable = false;
        foreach (var id in changedCulprits)
        {
            any = true;
            if (isBakedMember(id))
            {
                anyMember = true;
                outBenchIds.Add(id); // members only — a carrier/ancestor must NEVER be room-benched
            }
            else if (!isSpineCarrier(id))
            {
                anyUnfollowable = true;
                outSubtreeBenchIds.Add(id); // non-spine carrier — learn its subtree exile (this drain still tears down)
            }
            else if (flagsOf(id) != NodeChangeFlags.Transform)
            {
                anyUnfollowable = true; // spine carrier with non-Transform flags — unfollowable but NEVER benched
            }
        }

        foreach (var id in hintCulprits)
        {
            any = true;
            if (isBakedMember(id))
            {
                anyMember = true;
                outBenchIds.Add(id);
            }
            else
            {
                anyUnfollowable = true; // an armed tween on a carrier — never follow blind mid-tween
                if (!isSpineCarrier(id))
                {
                    outSubtreeBenchIds.Add(id); // the Intents case: a per-action fade hint on a non-spine carrier
                }
            }
        }

        if (!any)
        {
            return BandDrainDecision.None;
        }

        if (anyMember)
        {
            return BandDrainDecision.BenchAndTeardown;
        }

        return anyUnfollowable ? BandDrainDecision.Teardown : BandDrainDecision.Follow;
    }
}
