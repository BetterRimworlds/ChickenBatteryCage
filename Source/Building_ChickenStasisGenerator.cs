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

using System.Text;
using RimWorld;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * A powered field generator for one battery-cage network.
 *
 * Placement is offered from a cage's action menu, not the architect menu.
 * While this building touches a cage and has power, every hen in that cage's
 * whole connected network stops aging, eating, laying, and producing waste.
 */
public class Building_ChickenStasisGenerator : Building
{
    CompPowerTrader power;

    public override void SpawnSetup(Map map, bool respawningAfterLoad)
    {
        base.SpawnSetup(map, respawningAfterLoad);
        power = GetComp<CompPowerTrader>();
    }

    /// True while the building is spawned, switched on, and actually powered.
    /// A breakdown or a flicked switch leaves the attached flock running.
    public bool IsHoldingStasis
    {
        get
        {
            if (!Spawned || Destroyed)
            {
                return false;
            }

            power ??= GetComp<CompPowerTrader>();
            return power != null && power.PowerOn;
        }
    }

    public override string GetInspectString()
    {
        var sb = new StringBuilder();
        string baseString = base.GetInspectString();
        if (!baseString.NullOrEmpty())
        {
            sb.Append(baseString);
            sb.AppendLine();
        }

        sb.Append(AttachedToCage()
            ? (IsHoldingStasis
                ? "ChickenBatteryCage.Stasis.Holding".Translate()
                : "ChickenBatteryCage.Stasis.Idle".Translate())
            : "ChickenBatteryCage.Stasis.Unattached".Translate());

        return sb.ToString().TrimEnd();
    }

    /// True when a finished battery cage shares an edge or a corner with this
    /// generator. The cage's whole network is what the field holds.
    bool AttachedToCage()
    {
        if (!Spawned || Map == null)
        {
            return false;
        }

        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(this))
        {
            if (!cell.InBounds(Map))
            {
                continue;
            }

            foreach (Thing thing in cell.GetThingList(Map))
            {
                if (thing is Building_ChickenBatteryCage cage && !cage.Destroyed)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
