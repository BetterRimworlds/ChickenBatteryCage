/*
 * This file is part of BetterRimworlds.ChickenBatteryCage, a Better Rimworlds Project.
 *
 * Copyright © 2026 Theodore R. Smith
 * Author: Theodore R. Smith <hopeseekr@gmail.com>
 *   GPG Fingerprint: D8EA 6E4D 5952 159D 7759  2BB4 EEB6 CE72 F441 EC41
 *   https://github.com/BetterRimworlds/BetterRimworlds.ChickenBatteryCage
 *
 * This file is licensed under the MIT License.
 */

using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * Offers a fertilizer pack stored in an outdoor stockpile so a grower can
 * spread the whole stack. A loose pack, or one in an indoor stockpile, is not
 * automatic work: it is hauled or kept first. A player can still order any
 * spreadable pack spread by hand.
 */
public class WorkGiver_SpreadFertilizer : WorkGiver_Scanner
{
    public override PathEndMode PathEndMode => PathEndMode.ClosestTouch;

    public override IEnumerable<Thing> PotentialWorkThingsGlobal(Pawn pawn)
    {
        return pawn.Map.listerThings.ThingsOfDef(ChickenBatteryCageDefOf.CBC_FertilizerPack);
    }

    public override bool ShouldSkip(Pawn pawn, bool forced)
    {
        if (forced)
        {
            return false;
        }

        List<Thing> packs = pawn.Map.listerThings.ThingsOfDef(ChickenBatteryCageDefOf.CBC_FertilizerPack);
        for (int i = 0; i < packs.Count; i++)
        {
            CompFertilizerDissolution comp = packs[i].TryGetComp<CompFertilizerDissolution>();
            if (comp != null && comp.CanBeSpread && InOutdoorStockpile(packs[i], comp))
            {
                return false;
            }
        }

        return true;
    }

    public override bool HasJobOnThing(Pawn pawn, Thing t, bool forced = false)
    {
        if (t == null || t.Destroyed || t.def != ChickenBatteryCageDefOf.CBC_FertilizerPack)
        {
            return false;
        }

        CompFertilizerDissolution comp = t.TryGetComp<CompFertilizerDissolution>();
        if (comp == null || !comp.CanBeSpread)
        {
            return false;
        }

        // Automatic work is limited to packs already stored in an outdoor
        // stockpile. A loose pack is hauled into storage first, and an indoor
        // stockpile keeps its packs. A player's order still spreads any
        // spreadable pack by hand.
        if (!forced && !InOutdoorStockpile(t, comp))
        {
            return false;
        }

        // The job consumes the whole stack, so the reservation has to cover
        // every pack in it.
        if (t.IsForbidden(pawn) || !pawn.CanReserve(t, 1, -1))
        {
            return false;
        }

        if (!pawn.CanReach(t, PathEndMode.ClosestTouch, Danger.Deadly))
        {
            JobFailReason.Is("NoPath".Translate());
            return false;
        }

        return true;
    }

    public override Job JobOnThing(Pawn pawn, Thing t, bool forced = false)
    {
        if (!HasJobOnThing(pawn, t, forced))
        {
            return null;
        }

        Job job = JobMaker.MakeJob(ChickenBatteryCageDefOf.CBC_SpreadFertilizer, t);
        job.count = t.stackCount;
        return job;
    }

    /// True when the pack sits in an outdoor-temperature stockpile zone that
    /// still accepts it. A shelf is a building, not a stockpile zone, so it
    /// never qualifies; neither does a stockpile inside a room that uses
    /// indoor temperature. A pack left in a stockpile whose filter no longer
    /// accepts it is waiting to be hauled, not stored, and is not spread.
    static bool InOutdoorStockpile(Thing pack, CompFertilizerDissolution comp)
    {
        if (pack == null || comp == null || !comp.IsOutdoors || !pack.Spawned)
        {
            return false;
        }

        Map map = pack.MapHeld;
        if (map == null)
        {
            return false;
        }

        SlotGroup group = pack.PositionHeld.GetSlotGroup(map);
        return group != null
            && group.parent is Zone_Stockpile stockpile
            && stockpile.Accepts(pack);
    }
}
