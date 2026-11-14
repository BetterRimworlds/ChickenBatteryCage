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

using UnityEngine;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * The dial for one chicken stasis generator.
 *
 * The slider runs from 0x, where the field holds the attached network still,
 * to 24x, where a whole day of flock life passes in one in-game hour. Presets
 * cover the stops a player is likely to want, while the slider accepts every
 * whole step in between.
 */
public class Window_CageTimeScale : Window
{
    readonly Building_ChickenStasisGenerator generator;

    public Window_CageTimeScale(Building_ChickenStasisGenerator generator)
    {
        this.generator = generator;
        doCloseX = true;
        closeOnCancel = true;
        absorbInputAroundWindow = true;
        draggable = true;
        onlyOneOfTypeAllowed = true;
        optionalTitle = "ChickenBatteryCage.TimeScale.Title".Translate();
    }

    public override Vector2 InitialSize => new Vector2(500f, 330f);

    public override void DoWindowContents(Rect inRect)
    {
        if (generator == null || generator.Destroyed || generator.Map == null)
        {
            Close();
            return;
        }

        Widgets.Label(
            new Rect(0f, 0f, inRect.width, 70f),
            "ChickenBatteryCage.TimeScale.Description".Translate());

        Widgets.Label(
            new Rect(0f, 78f, inRect.width, 30f),
            "ChickenBatteryCage.TimeScale.Current".Translate(generator.TimeScale));

        float selected = Widgets.HorizontalSlider(
            new Rect(0f, 116f, inRect.width, 20f),
            generator.TimeScale,
            CageTimeScaleMath.MinScale,
            CageTimeScaleMath.MaxScale,
            true,
            null,
            "0",
            "24",
            1f);
        int rounded = Mathf.RoundToInt(selected);
        if (rounded != generator.TimeScale)
        {
            generator.SetTimeScale(rounded);
        }

        float buttonY = 156f;
        const float gap = 8f;
        float buttonWidth = (inRect.width - gap * 4f) / 5f;
        DrawPreset(0f, buttonY, buttonWidth, CageTimeScaleMath.StasisScale, "0x");
        DrawPreset(buttonWidth + gap, buttonY, buttonWidth, 1, "1x");
        DrawPreset((buttonWidth + gap) * 2f, buttonY, buttonWidth, 6, "6x");
        DrawPreset((buttonWidth + gap) * 3f, buttonY, buttonWidth, 12, "12x");
        DrawPreset((buttonWidth + gap) * 4f, buttonY, buttonWidth, CageTimeScaleMath.MaxScale, "24x");

        Widgets.Label(
            new Rect(0f, 198f, inRect.width, 55f),
            "ChickenBatteryCage.TimeScale.Hint".Translate());

        if (Widgets.ButtonText(
                new Rect(inRect.xMax - 140f, inRect.yMax - 32f, 140f, 32f),
                "CloseButton".Translate()))
        {
            Close();
        }
    }

    void DrawPreset(float x, float y, float width, int scale, string label)
    {
        if (Widgets.ButtonText(new Rect(x, y, width, 32f), label))
        {
            generator.SetTimeScale(scale);
        }
    }
}
