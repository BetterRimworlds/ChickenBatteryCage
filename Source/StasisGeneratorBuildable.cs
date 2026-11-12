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

using HarmonyLib;
using RimWorld;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * The stasis generator is deliberately absent from the architect menu, so its
 * def sets canGenerateDefaultDesignator to false. RimWorld also reads that flag
 * as "this is an ideoligion-specific building": Ideo.MembersCanBuild refuses
 * any def that no precept owns, which leaves a placed stasis blueprint with no
 * pawn willing to haul to it or finish its frame.
 *
 * The generator is an ordinary colony machine, so let every member build it
 * even though its designator stays hidden.
 */
[HarmonyPatch(typeof(Ideo), nameof(Ideo.MembersCanBuild))]
public static class Patch_StasisGeneratorMembersCanBuild
{
    static void Postfix(Thing thing, ref bool __result)
    {
        if (__result || thing == null)
        {
            return;
        }

        BuildableDef buildable = thing.def.entityDefToBuild ?? thing.def;
        if (buildable == ChickenBatteryCageDefOf.ChickenStasisGenerator)
        {
            __result = true;
        }
    }
}
