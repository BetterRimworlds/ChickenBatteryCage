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

using NUnit.Framework;

namespace BetterRimworlds.ChickenBatteryCage.Tests;

[TestFixture]
public class CageStasisTests
{
    const long AgeAtEntry = 2_000_000;

    [Test]
    public void StasisHoldsAgeAcrossTheWholeInterval()
    {
        const int entered = 1_000;
        const int start = 50_000;
        const int now = 80_000;

        long ageAtStart = CagedChickenMath.BiologicalAgeTicksAt(AgeAtEntry, entered, start);
        int frozen = CageStasisMath.FrozenEntryTick(entered, start, now);
        long ageAfter = CagedChickenMath.BiologicalAgeTicksAt(AgeAtEntry, frozen, now);

        Assert.AreEqual(ageAtStart, ageAfter);
        Assert.Greater(now - entered, now - frozen);
    }

    [Test]
    public void HenCagedDuringStasisStaysAtHerEntryAge()
    {
        const int start = 10_000;
        const int entered = 10_400;
        const int now = 11_000;

        int frozen = CageStasisMath.FrozenEntryTick(entered, start, now);
        long ageAfter = CagedChickenMath.BiologicalAgeTicksAt(AgeAtEntry, frozen, now);

        Assert.AreEqual(AgeAtEntry, ageAfter);
    }

    [Test]
    public void ZeroElapsedLeavesTheEntryTickAlone()
    {
        Assert.AreEqual(400, CageStasisMath.FrozenEntryTick(400, 900, 900));
    }

    [Test]
    public void EntryAlreadyAtNowIsNotPushedBackward()
    {
        Assert.AreEqual(1_000, CageStasisMath.FrozenEntryTick(1_000, 100, 1_000));
    }

    [Test]
    public void FreezeSurvivesTheGameTickCounterWrapping()
    {
        int start = int.MaxValue - 50;
        int entered = start - 50;
        int now = start + 80;

        long ageAtStart = CagedChickenMath.BiologicalAgeTicksAt(AgeAtEntry, entered, start);
        int frozen = CageStasisMath.FrozenEntryTick(entered, start, now);
        long ageAfter = CagedChickenMath.BiologicalAgeTicksAt(AgeAtEntry, frozen, now);

        Assert.AreEqual(ageAtStart, ageAfter);
        Assert.Less(now, start);
    }
}
