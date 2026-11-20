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

using System;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * The Verse-free terrain table the fertilizer spread consults.
 *
 * Mirrors PoluxKeeper's fertilizer rehabilitation rules, including its target
 * table, fallback to driesTo/Gravel, and band-based spread priorities.
 */
public static class FertilizerTerrainRules
{
    /// The ordinary soil the natural progression passes through.
    public const string Soil = "Soil";

    /// Rich soil, the final step the progression ends at.
    public const string SoilRich = "SoilRich";

    /// Stony soil, the target of sand and of every rough natural stone.
    public const string Gravel = "Gravel";

    /// Lichen-covered soil, the step between stony ground and ordinary soil.
    public const string MossyTerrain = "MossyTerrain";

    /// Sand, the step above soft sand.
    public const string Sand = "Sand";

    public const int ReferenceSpreadRadius = 87;

    public static int ReferenceBandRadius(string targetDefName)
    {
        switch (targetDefName)
        {
            case MossyTerrain: return 57;
            case "MarshyTerrain": return 37;
            case Soil: return 23;
            case SoilRich:
            case "Riverbank": return 8;
            default: return ReferenceSpreadRadius;
        }
    }

    public static int BandPenalty(string targetDefName)
    {
        return targetDefName == Sand
            ? 0
            : 6 + ReferenceSpreadRadius - ReferenceBandRadius(targetDefName);
    }

    public static double SpreadScore(int dx, int dz, double variation, string targetDefName)
    {
        double clamped = variation < 0.0 ? 0.0 : (variation > 1.0 ? 1.0 : variation);
        double distance = Math.Sqrt((double)dx * dx + (double)dz * dz) + clamped * 2.0;
        return 1.0 / (1.0 + distance + BandPenalty(targetDefName));
    }

    /// True when this terrain is already fertile enough to count as improved.
    public static bool IsImproved(string defName)
    {
        return defName == SoilRich || defName == "Riverbank";
    }

    /**
     * The terrain this source becomes when a pack improves it, or null when it
     * cannot be improved. Rough natural stone is matched by the suffix the game
     * itself gives its generated rough-stone terrains.
     */
    public static string TargetFor(string defName)
    {
        if (string.IsNullOrEmpty(defName))
        {
            return null;
        }

        switch (defName)
        {
            case "SoftSand": return Sand;
            case Sand: return Gravel;
            case Gravel: return MossyTerrain;
            case MossyTerrain: return "MarshyTerrain";
            case "MarshyTerrain": return Soil;
            case Soil: return SoilRich;
            default:
                return IsRoughStone(defName) ? Gravel : null;
        }
    }

    /**
     * The terrain a convertible cell becomes. Unlisted natural ground follows
     * its own driesTo target when it has one; otherwise it becomes stony soil
     * and joins the normal progression.
     */
    public static string TargetForConvertible(string defName, string driesTo)
    {
        string target = TargetFor(defName);
        if (target != null || IsImproved(defName))
            return target;
        return !string.IsNullOrEmpty(driesTo) ? driesTo : Gravel;
    }

    /**
     * True when the spread may replace this terrain.
     *
     * All natural ground qualifies, plus the game's generated rough-hewn cave
     * stone: RimWorld leaves TerrainDef.natural unset on every *_RoughHewn
     * terrain even though it is the stone floor a mined-out wall leaves behind,
     * so testing that flag alone would reject the most common underground
     * floor. Floors — smoothed or built — water, and foundations never qualify
     * themselves; the map adapter checks the ground beneath coverings instead.
     * A cell holding mineable rock never qualifies, even when its buried
     * terrain would otherwise be convertible.
     */
    public static bool CanConvert(
        string defName,
        bool natural,
        bool isWater,
        bool isFoundation,
        bool isFloor,
        bool isMineableRock = false)
    {
        if (string.IsNullOrEmpty(defName)
            || isMineableRock
            || isWater
            || isFoundation
            || isFloor
            || IsImproved(defName))
        {
            return false;
        }

        return natural || IsRoughStone(defName);
    }

    /**
     * True when a pack sitting on this terrain can start or continue a fertile
     * patch. Finished ground anchors a patch too, so the spread can flood
     * through it to reach poorer ground beyond; mineable rock never anchors.
     */
    public static bool AnchorsSpread(
        string defName,
        bool natural,
        bool isWater,
        bool isFoundation,
        bool isFloor,
        bool isMineableRock = false)
    {
        if (isMineableRock)
        {
            return false;
        }

        return IsImproved(defName)
            || CanConvert(defName, natural, isWater, isFoundation, isFloor);
    }

    /// True when a terrain defName is one of the game's generated rough-stone
    /// cave-floor terrains (for example "Granite_Rough").
    public static bool IsRoughStone(string defName)
    {
        return defName != null
            && (defName.EndsWith("_Rough", StringComparison.Ordinal)
                || defName.EndsWith("_RoughHewn", StringComparison.Ordinal));
    }
}
