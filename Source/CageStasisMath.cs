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
 * Verse-free clock arithmetic for a flock held in stasis.
 *
 * A housed hen's biological age is entry age plus the ticks since she was
 * caged. Moving her entry tick forward by the time the field was on leaves
 * that age unchanged. Food, eggs, and waste are not computed here: the
 * settlement that calls this also skips those accruals for the same interval.
 */
public static class CageStasisMath
{
    /**
     * Entry tick that keeps biological age unchanged from
     * <paramref name="intervalStartTick"/> through <paramref name="now"/>.
     *
     * A hen caged partway through the interval is held at the age she had on
     * entry. She is not pushed younger than that, and a tick already at or
     * ahead of <paramref name="now"/> is left alone.
     */
    public static int FrozenEntryTick(int enteredAtGameTick, int intervalStartTick, int now)
    {
        int elapsed = now - intervalStartTick;
        if (elapsed <= 0)
        {
            return enteredAtGameTick;
        }

        int sinceEntry = now - enteredAtGameTick;
        if (sinceEntry <= 0)
        {
            return enteredAtGameTick;
        }

        int shift = sinceEntry < elapsed ? sinceEntry : elapsed;
        return enteredAtGameTick + shift;
    }
}
