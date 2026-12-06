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
using System.Text;
using RimWorld;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * A powered field generator for one battery-cage network.
 *
 * Placement is offered from a cage's action menu, not the architect menu.
 * While this building touches a cage and has power, it drives that cage's
 * whole connected network. The selected scale ranges from 0x, which holds
 * every hen still, through ordinary game time at 1x, to 24x, where one in-game
 * hour carries a whole day of flock life.
 */
public class Building_ChickenStasisGenerator : Building
{
    const string TimeScaleField = "timeScale";

    CompPowerTrader power;

    /// Defaults to stasis so an existing generator, and a generator loaded from
    /// an older save, keeps the behaviour the research describes.
    int timeScale = CageTimeScaleMath.StasisScale;

    /// The network multiplier this generator asks for, clamped to the supported
    /// range. A powered generator at 0 holds the cages in stasis.
    public int TimeScale => CageTimeScaleMath.Clamp(timeScale);

    public override void SpawnSetup(Map map, bool respawningAfterLoad)
    {
        base.SpawnSetup(map, respawningAfterLoad);
        power = GetComp<CompPowerTrader>();
        timeScale = CageTimeScaleMath.Clamp(timeScale);

        // A new generator changes which networks are driven, and the cluster
        // cache also remembers its time-field membership, so rebuild both now
        // rather than leaving the field invisible for up to one cache window.
        CageNetwork.Invalidate(map);
    }

    public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
    {
        Map map = Map;
        if (map != null)
        {
            // Removing a generator leaves its network running at ordinary time;
            // drop the cached membership at once.
            CageNetwork.Invalidate(map);
        }

        base.DeSpawn(mode);
    }

    /// True while the building is spawned, switched on, and actually powered.
    /// A breakdown or a flicked switch leaves the attached flock running at
    /// ordinary game speed.
    public bool IsFieldOn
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

    /// True while the field is powered and set to 0x.
    public bool IsHoldingStasis => IsFieldOn && TimeScale == CageTimeScaleMath.StasisScale;

    /**
     * Changes the network clock. The interval up to now is settled at the old
     * scale first, so turning the dial never retroactively rewrites time that
     * has already been lived.
     */
    public void SetTimeScale(int scale)
    {
        int clamped = CageTimeScaleMath.Clamp(scale);
        if (clamped == timeScale)
        {
            return;
        }

        CageNetwork.SettleAttachedNetworks(this);
        timeScale = clamped;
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

        if (!AttachedToCage())
        {
            sb.Append("ChickenBatteryCage.Stasis.Unattached".Translate());
        }
        else if (!IsFieldOn)
        {
            sb.Append("ChickenBatteryCage.Stasis.Idle".Translate());
        }
        else if (TimeScale == CageTimeScaleMath.StasisScale)
        {
            sb.Append("ChickenBatteryCage.Stasis.Holding".Translate());
        }
        else
        {
            sb.Append("ChickenBatteryCage.Stasis.Running".Translate(TimeScale));
        }

        return sb.ToString().TrimEnd();
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        foreach (Gizmo gizmo in base.GetGizmos())
        {
            yield return gizmo;
        }

        yield return new Command_Action
        {
            defaultLabel = "ChickenBatteryCage.Gizmo.TimeScale".Translate(TimeScale),
            defaultDesc = "ChickenBatteryCage.Gizmo.TimeScaleDesc".Translate(),
            icon = def.uiIcon,
            action = delegate
            {
                Find.WindowStack.Add(new Window_CageTimeScale(this));
            },
        };
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref timeScale, TimeScaleField, CageTimeScaleMath.StasisScale);
        timeScale = CageTimeScaleMath.Clamp(timeScale);
    }

    /// True when a finished battery cage shares an edge or a corner with this
    /// generator. The cage's whole network is what the field drives.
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
