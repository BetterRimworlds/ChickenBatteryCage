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
using UnityEngine;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * A stasis generator has to touch a battery cage, edge or corner, the same
 * way cages join into a network. Anywhere else the field would have nothing
 * to hold.
 */
public class PlaceWorker_StasisTouchesCage : PlaceWorker
{
    static readonly List<IntVec3> TouchedCages = new List<IntVec3>();

    static readonly Color LinkColor = new Color(0.45f, 0.9f, 1f, 0.9f);

    public override AcceptanceReport AllowsPlacing(
        BuildableDef checkingDef,
        IntVec3 loc,
        Rot4 rot,
        Map map,
        Thing thingToIgnore = null,
        Thing thing = null)
    {
        if (map == null || checkingDef == null)
        {
            return false;
        }

        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(loc, rot, checkingDef.Size))
        {
            if (!cell.InBounds(map))
            {
                continue;
            }

            foreach (Thing found in cell.GetThingList(map))
            {
                if (found is Building_ChickenBatteryCage cage
                    && cage != thingToIgnore
                    && !cage.Destroyed)
                {
                    return true;
                }
            }
        }

        return new AcceptanceReport("ChickenBatteryCage.Stasis.MustTouchCage".Translate());
    }

    public override void DrawGhost(
        ThingDef def,
        IntVec3 center,
        Rot4 rot,
        Color ghostCol,
        Thing thing = null)
    {
        Map map = Find.CurrentMap;
        if (map == null || def == null)
        {
            return;
        }

        TouchedCages.Clear();
        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(center, rot, def.size))
        {
            if (!cell.InBounds(map))
            {
                continue;
            }

            foreach (Thing found in cell.GetThingList(map))
            {
                if (found is Building_ChickenBatteryCage)
                {
                    TouchedCages.Add(cell);
                    break;
                }
            }
        }

        if (TouchedCages.Count > 0)
        {
            GenDraw.DrawFieldEdges(TouchedCages, LinkColor);
        }
    }
}
