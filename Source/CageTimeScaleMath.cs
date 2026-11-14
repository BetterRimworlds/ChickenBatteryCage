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

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * Verse-free arithmetic for the cage network's time field.
 *
 * A chicken stasis generator is a clock, not a switch. At 0x it holds the
 * flock still; at 1x the cages keep ordinary game time; above 1x they run a
 * multiple of game time. The maximum, 24x, turns one in-game hour into a whole
 * day of flock life. Everything the field drives - aging, feed, eggs, manure,
 * toxic buildup, and mortality exposure - is billed on the same scaled clock.
 */
public static class CageTimeScaleMath
{
    public const int MinScale = 0;

    public const int MaxScale = 24;

    /// Ordinary game time. A network with no powered generator runs here.
    public const int NormalScale = 1;

    /// The setting that holds a flock completely still.
    public const int StasisScale = 0;

    public static int Clamp(int scale)
    {
        if (scale < MinScale)
        {
            return MinScale;
        }

        return scale > MaxScale ? MaxScale : scale;
    }

    public static bool IsStasis(int scale)
    {
        return Clamp(scale) == StasisScale;
    }

    /**
     * Ticks of cage life earned by <paramref name="ticks"/> of game time at
     * <paramref name="scale"/>. Stasis earns none. The result saturates instead
     * of wrapping when a very long elapsed interval is multiplied.
     */
    public static int ScaleTicks(int ticks, int scale)
    {
        if (ticks <= 0)
        {
            return 0;
        }

        int clamped = Clamp(scale);
        if (clamped == NormalScale)
        {
            return ticks;
        }

        long scaled = (long)ticks * clamped;
        return scaled > int.MaxValue ? int.MaxValue : (int)scaled;
    }

    /// Long-window form used by biological age, which is not bounded by an int.
    public static long ScaleTicks(long ticks, int scale)
    {
        if (ticks <= 0)
        {
            return 0L;
        }

        int clamped = Clamp(scale);
        if (clamped == StasisScale)
        {
            return 0L;
        }

        if (clamped == NormalScale)
        {
            return ticks;
        }

        if (ticks > long.MaxValue / clamped)
        {
            return long.MaxValue;
        }

        return ticks * clamped;
    }
}
