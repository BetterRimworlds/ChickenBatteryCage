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
public class CageTimeScaleTests
{
    [Test]
    public void ScaleIsClampedToTheSupportedRange()
    {
        Assert.AreEqual(0, CageTimeScaleMath.Clamp(-3));
        Assert.AreEqual(0, CageTimeScaleMath.Clamp(0));
        Assert.AreEqual(1, CageTimeScaleMath.Clamp(1));
        Assert.AreEqual(24, CageTimeScaleMath.Clamp(24));
        Assert.AreEqual(24, CageTimeScaleMath.Clamp(25));
    }

    [Test]
    public void StasisEarnsNoTicks()
    {
        Assert.AreEqual(0, CageTimeScaleMath.ScaleTicks(2_500, 0));
        Assert.IsTrue(CageTimeScaleMath.IsStasis(0));
        Assert.IsFalse(CageTimeScaleMath.IsStasis(1));
    }

    [Test]
    public void OrdinaryTimeIsUnchanged()
    {
        Assert.AreEqual(2_500, CageTimeScaleMath.ScaleTicks(2_500, 1));
    }

    [Test]
    public void MaximumScaleRunsADayPerGameHour()
    {
        const int oneGameHour = CagedChickenMath.TicksPerDay / 24;

        Assert.AreEqual(
            CagedChickenMath.TicksPerDay,
            CageTimeScaleMath.ScaleTicks(oneGameHour, CageTimeScaleMath.MaxScale));
    }

    [Test]
    public void ScalingSaturatesInsteadOfWrapping()
    {
        Assert.AreEqual(int.MaxValue, CageTimeScaleMath.ScaleTicks(int.MaxValue, 24));
    }

    [Test]
    public void LongScaleAlsoSaturates()
    {
        Assert.AreEqual(long.MaxValue, CageTimeScaleMath.ScaleTicks(long.MaxValue, 24));
    }
}
