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
using System.Collections.Generic;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace BetterRimworlds.ChickenBatteryCage;

public class Building_ChickenBatteryCage : Building
{
    public const int ChickenCapacity = 10;

    /// When false the cage's pen system is inactive. Handlers stop roping hens
    /// in, but the player can still release hens by hand and the hens already
    /// housed stay exactly as they are.
    protected bool penSystemEnabled = true;
    // Negative means unrestricted; stored per cage so split networks retain policy.
    float maximumIntakeAgeYears = -1f;

    public float MaximumIntakeAgeYears => maximumIntakeAgeYears;

    internal void SetMaximumIntakeAgeYears(float years)
    {
        maximumIntakeAgeYears = years;
    }

    /// The entire confined flock, stored as compact biological records. No
    /// spawned Pawn is kept here.
    protected List<CagedChickenRecord> chickens = new List<CagedChickenRecord>();

    /// Collective nutrition held for the whole flock and drained by the summed
    /// demand of its members. No caged bird owns a personal food need, so feed
    /// is stored, consumed, and displayed at the cage level only.
    protected float nutritionStored;

    /// Absolute tick at which <see cref="nutritionStored"/> was last settled
    /// against elapsed time, so consumption is computed lazily instead of on
    /// a per-chicken schedule.
    protected int nutritionSettledAtTick;

    /// Accumulated ticks the flock has spent with an empty store. Only used to
    /// describe and to roll starvation mortality; it never spawns a starving
    /// Pawn or applies a malnutrition Hediff.
    protected int starvingTicks;

    /// Refill hysteresis. Set while the cluster's pool is below the low-water
    /// mark and cleared only once the pool is full, so one feeding burst tops
    /// the flock up instead of sipping at it every time a unit is eaten.
    protected bool feedTopUpRequested;

    /// Which foods haulers may bring to this cage. Persisted per cage and, like
    /// the shared feed pool, resolved once for the whole cluster by
    /// <see cref="ClusterFeedFilter"/>.
    protected ThingFilter feedFilter;

    /// Whether haulers may bring any food to this cage. On by default; the
    /// allow/deny gizmo turns it off for the whole cluster at once.
    protected bool feedAllowed = true;

    /// Fraction of capacity below which a cluster asks to be refilled.
    public const float FeedLowWaterFraction = 0.5f;

    /// How often the flock is rolled for mortality. Coarse on purpose: a caged
    /// flock never pays a per-bird death check on every tick.
    protected const int MortalityEvaluationIntervalTicks = 2500;

    /// Absolute tick at which mortality was last rolled.
    protected int mortalityCheckedAtTick;

    /// Fractional exposure damage not yet handed to the building, kept below
    /// one hit point. A slow drip is accumulated here so it becomes whole hit
    /// points at a steady rate instead of being rounded away every rare tick.
    protected float degradationDamageCarry;

    /// Developer-simulation clock offset. Never persisted, and always zero
    /// outside a run; the dev simulator advances it to age the flock quickly
    /// and clears it when the run ends, so normal play never sees a shifted
    /// clock.
    int simulationOffsetTicks;

    /// True while the dev simulator is advancing the cage math directly, so
    /// notices and egg spawning can be suppressed.
    bool simulating;

    /// True during the developer time-skip. Stasis must not rewrite entry
    /// ticks on that temporary clock.
    internal bool IsSimulating => simulating;

    /// Eggs produced during a dev simulation, logged instead of spawned. Kept
    /// fractional so a short step's sub-egg output is not rounded away before
    /// the run total is summed.
    double debugEggsProduced;

    /// Now, including any developer-simulation offset.
    int NowTick => GenTicks.TicksAbs + simulationOffsetTicks;

    /// Fractional eggs held inside the cage's egg box, on their way to the next
    /// whole egg. Once the box holds a full batch it spits the eggs out as one
    /// haulable stack and starts filling again.
    protected float eggProgress;

    /// Absolute tick at which egg output was last settled.
    protected int eggCheckedAtTick;

    /// Manure accumulated by the flock, in whole and fractional Fertilizer
    /// Pack-equivalents. It is accrued from hen count and elapsed time, never
    /// from spawned waste Things, and only whole packs are ever cleaned away.
    protected float wastePacks;

    /// Absolute tick of the last completed cleaning. The flock is serviceable
    /// again one day later, and the inspect panel counts that down.
    protected int cleanedAtTick;

    /// The flock's virtual Toxic Buildup severity, in the same band as vanilla
    /// ToxicBuildup. It is a cage-level number while the birds are serialized
    /// and becomes a real Hediff on the Pawn when a bird is unloaded.
    protected float toxicBuildup;

    /// The smallest egg stack a cage releases. A lone cage holds at most ten
    /// hens, each laying no more than one egg a day at her prime, so this floor
    /// keeps a single cage's box at its familiar size. Cages that touch pool
    /// their output and release a full day of the whole network instead.
    public const int MinEggsPerStack = 10;

    /**
     * The size of the next egg stack this cage releases: one whole day of the
     * whole network's laying, floored to whole eggs and never below
     * <see cref="MinEggsPerStack"/>. The network box is shared, so this is the
     * same figure on every member. Feeding penalties slow how quickly the box
     * fills, not how large one day's stack is.
     */
    public int EggStackSize => CageNetwork.EggStackSize(
        CageNetwork.Cluster(this),
        MinEggsPerStack);

    /// Whole eggs currently waiting in the box for the next release.
    public int EggsHeld => CageEggMath.WholeEggsInBox(eggProgress);

    /// The raw fractional egg count, including the partial egg on the way.
    public float EggProgress => eggProgress;

    /// Fractional progress toward the next whole egg, in [0, 1). Drives the
    /// inspection readout so a player can see an egg coming.
    public float ProgressToNextEgg => CageEggMath.ProgressToNextEgg(eggProgress);
    /// The exact birds the player has marked for unloading, in the order they
    /// were marked. An animal handler resolves the front of the queue when the
    /// unload job reaches the cage. Each entry is the record itself, so a mark
    /// survives the flock list shifting under it. Persisted so marks survive
    /// save/load.
    protected List<CagedChickenRecord> pendingUnloads = new List<CagedChickenRecord>();

    /// Sentinel kept at long.MaxValue while unresolved so that, even if a
    /// caller somehow bypasses the guard in IsAdult, no bird is misread as
    /// an adult before the chicken def's life stages are known.
    static long adultMinAgeTicks = long.MaxValue;

    static bool adultMinAgeTicksResolved;
    static bool warnedMissingChickenDef;

    /// Species life expectancy, resolved from the chicken def once available.
    static float lifeExpectancyYears = CageMortalityMath.DefaultLifeExpectancyYears;
    static bool lifeExpectancyResolved;

    /// True while this cage should be offered to haulers as a feeding target.
    /// The decision is shared across the cluster's pool: a member is only a
    /// target while feeding is allowed, the flock needs feed, and the pool is
    /// still filling.
    public bool NeedsFeeding => feedAllowed
        && chickens.Count > 0
        && feedTopUpRequested;

    /// The persisted per-member copy of the cluster's refill request. The
    /// cluster settle keeps every member's copy in step.
    internal bool FeedTopUpRequested
    {
        get => feedTopUpRequested;
        set => feedTopUpRequested = value;
    }

    /**
     * Drains the shared store for the time that has passed since the cluster
     * last settled. Aging-style: no per-chicken food tick exists, the cluster's
     * summed demand is applied in one calculation whenever a value is needed.
     * Touching cages are one giant cage, so whichever member settles bills the
     * whole pool exactly once.
     */
    public void SettleNutrition()
    {
        IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(this);
        int now = GenTicks.TicksAbs;

        // The cage runs whether or not it is roofed: an unroofed cage still
        // eats, ages, and dies exactly as a roofed one does.
        CageNetwork.SettleCluster(cluster, now);
    }

    /// Controls whether handlers may rope hens into this cage automatically.
    /// Defaults to true and persists across saves. Manual release is unaffected.
    public bool PenSystemEnabled => penSystemEnabled;

    /// True while at least one chicken is marked to be unloaded by a handler.
    public bool HasPendingUnload => pendingUnloads.Count > 0;

    public int PendingUnloadCount => pendingUnloads.Count;

    public bool IsFull => chickens.Count >= ChickenCapacity;

    public virtual int ChickenCount => chickens.Count;

    public CagedChickenRecord RecordAt(int index)
    {
        return (index >= 0 && index < chickens.Count) ? chickens[index] : null;
    }

    /// Collective nutrition currently held for the flock.
    public float StoredNutrition => nutritionStored;

    /// Largest collective store the cage can hold, scaled by bird capacity.
    public float NutritionCapacity => CageNutritionMath.MaxNutrition(ChickenCapacity);

    /// Free room left in the collective store.
    public float NutritionSpace =>
        nutritionStored >= NutritionCapacity ? 0f : NutritionCapacity - nutritionStored;

    /// Feed held across this cage's whole cluster — the shared pool.
    public float ClusterStoredNutrition => CageNetwork.StoredNutrition(CageNetwork.Cluster(this));

    /// Combined storage of every cage in the cluster.
    public float ClusterNutritionCapacity => CageNetwork.NutritionCapacity(CageNetwork.Cluster(this));

    /// Free room left in the cluster's shared pool.
    public float ClusterNutritionSpace => CageNetwork.NutritionSpace(CageNetwork.Cluster(this));

    /// Fed, hungry, or starving, derived from the cluster's shared pool.
    public CageNutritionState ClusterNutritionState => CageNetwork.NutritionState(CageNetwork.Cluster(this));

    /// The feed selector for this cage's whole cluster. Touching cages share
    /// one feed store, so they must also share the list of foods allowed into
    /// it. The network picks one member's selector as the effective one.
    public ThingFilter ClusterFeedFilter => CageNetwork.FeedFilter(CageNetwork.Cluster(this));

    /// Whether haulers may bring food to this cage at all.
    public bool FeedAllowed => feedAllowed;

    /// Internal hook the cluster toggle uses to write the setting across every
    /// member.
    internal void SetFeedAllowed(bool allowed)
    {
        feedAllowed = allowed;
    }

    /// This cage's own persisted selector, created with the default staples
    /// the first time it is needed.
    public ThingFilter FeedFilter
    {
        get
        {
            if (feedFilter == null)
            {
                feedFilter = CageFeed.CreateDefaultFilter();
            }

            return feedFilter;
        }
    }

    /// Replaces this cage's selector with a copy of another member's, so a cage
    /// joining or outliving a cluster keeps the player's choice.
    internal void CopyFeedFilterFrom(ThingFilter source)
    {
        if (source == null || source == FeedFilter)
        {
            return;
        }

        FeedFilter.CopyAllowancesFrom(source);
    }

    /// Manure stored across this cage's whole cluster, in whole and fractional
    /// Fertilizer Pack-equivalents.
    public float ClusterWastePacks => CageNetwork.WastePacks(CageNetwork.Cluster(this));

    /// The cluster's waste gauge full mark, scaled to its flock size.
    public float ClusterWasteCapacity => CageNetwork.WasteCapacity(CageNetwork.Cluster(this));

    /// Pack-equivalents at which the cluster asks to be cleaned.
    public float ClusterCleaningThreshold =>
        CageNetwork.CleaningThresholdPacks(CageNetwork.Cluster(this));

    /// The flock's virtual Toxic Buildup severity, mirrored across the cluster.
    public float ClusterToxicBuildup => CageNetwork.ToxicBuildup(CageNetwork.Cluster(this));

    /// Clean, needs cleaning, or critical, derived from the pooled waste.
    public CageWasteMath.CleaningStatus ClusterCleaningStatus =>
        CageNetwork.CleaningStatus(Map, CageNetwork.Cluster(this));

    /// Stable, increasing, or recovering, derived from the pooled waste and
    /// the flock's current severity.
    public CageWasteMath.ToxicTrend ClusterToxicTrend => CageWasteMath.ClassifyTrend(
        ClusterToxicBuildup,
        ClusterWastePacks,
        CageNetwork.ChickenCount(CageNetwork.Cluster(this)));

    /// True while the cluster's waste is worth a cleaner's visit.
    public bool NeedsCleaning => CageNetwork.NeedsCleaning(Map, CageNetwork.Cluster(this));

    /// The cluster's daily manure output, for the inspection estimates.
    public float ClusterManurePacksPerDay =>
        CageWasteMath.PacksPerDay(CageNetwork.ChickenCount(CageNetwork.Cluster(this)));

    /// Hours until the cluster's next scheduled cleaning, for the countdown.
    /// Zero once the daily cycle has elapsed.
    public float ClusterCleaningCountdownHours => CageWasteMath.HoursUntilCleaning(
        CageNetwork.TicksSinceCleaning(CageNetwork.Cluster(this), GenTicks.TicksAbs));

    /**
     * Internal hooks the cluster settlement uses to write its single result
     * back into each member's own persisted store. A cage's store therefore
     * stays per-cage on disk even though the pool is shared at runtime.
     */
    internal int NutritionSettledAtTick
    {
        get => nutritionSettledAtTick;
        set => nutritionSettledAtTick = value;
    }

    internal int StarvingTicks
    {
        get => starvingTicks;
        set => starvingTicks = value;
    }

    internal void SetStoredNutrition(float value)
    {
        nutritionStored = value;
    }

    /// Internal hook the network uses to rebalance the shared egg box back over
    /// the members after a stack has been released.
    internal void SetEggProgress(float value)
    {
        eggProgress = value;
    }

    /// The cage's own persisted manure, read as an aggregate by the network.
    public float WastePacks => wastePacks;

    /// The cage's own persisted last-cleaning tick.
    public int CleanedAtTick => cleanedAtTick;

    /// Internal hook used when the cluster stamps a completed service.
    internal int CleanedAtTickValue
    {
        get => cleanedAtTick;
        set => cleanedAtTick = value;
    }

    /// The cage's own persisted virtual Toxic Buildup severity.
    public float ToxicBuildup => toxicBuildup;

    /// Internal hooks the networked settlement uses to write its single result
    /// back into each member's own persisted field, so the state stays per-cage
    /// on disk even though it is settled as a cluster.
    internal float WastePacksValue
    {
        get => wastePacks;
        set
        {
            wastePacks = value;

            // The pooled waste just moved, so any remembered cleaning verdict
            // for the clusters on this map is out of date.
            CageNetwork.InvalidateCleaning(Map);
        }
    }

    internal float ToxicBuildupValue
    {
        get => toxicBuildup;
        set => toxicBuildup = value;
    }

    /// Forgets the flock's exposure once no bird remains, so a later flock
    /// starts clean instead of inheriting the departed one's Toxic Buildup.
    void ForgetToxicBuildupIfEmpty()
    {
        if (chickens == null || chickens.Count == 0)
        {
            toxicBuildup = 0f;
        }
    }

    /// The cluster's cleaning threshold is scaled by its flock size, so a bird
    /// joining or leaving changes the answer the work giver would get. Drop any
    /// remembered verdict for the map.
    void NotifyFlockSizeChanged()
    {
        CageNetwork.InvalidateCleaning(Map);
    }

    /// Bills this cage's own flock for the elapsed interval. No per-hen work
    /// runs; the sum is a pure function of hen count, time, and the cluster's
    /// daily random seed.
    internal void AccrueManure(int startTick, int elapsed, uint seed)
    {
        if (elapsed <= 0 || chickens == null || chickens.Count == 0)
        {
            return;
        }

        wastePacks += CageWasteMath.PacksOverTicks(chickens.Count, startTick, elapsed, seed);

        if (float.IsNaN(wastePacks) || float.IsInfinity(wastePacks) || wastePacks < 0f)
        {
            wastePacks = 0f;
        }
        else if (wastePacks > CageWasteMath.MaxWastePacks)
        {
            wastePacks = CageWasteMath.MaxWastePacks;
        }
    }

    /// Summed daily demand of every bird currently housed.
    public float NutritionDemandPerDay => CageNutritionMath.DemandPerDay(
        chickens.Count,
        CageNutritionMath.DefaultNutritionPerChickenPerDay);

    /// Summed daily laying rate of the housed hens, derived from their exact
    /// biological age. The age decline is dropped when the player turns it off
    /// in the mod settings, leaving every adult hen at one egg a day. No hen
    /// owns a ticking egg-production component either way.
    public float EggLayingRatePerDay
    {
        get
        {
            if (chickens.Count == 0)
            {
                return 0f;
            }

            float adultYears = AdultMinAgeYears;
            int now = NowTick;
            float rate = 0f;

            // Gender is no longer persisted: every housed bird is a hen by
            // construction, so each record contributes laying directly.
            foreach (CagedChickenRecord record in chickens)
            {
                rate += CageEggMath.EggsPerHenPerDay(
                    record.BiologicalAgeYearsAt(now),
                    adultYears,
                    ChickenBatteryCage.Settings?.ageDeclineEnabled ?? true);
            }

            return rate;
        }
    }

    static float AdultMinAgeYears => EnsureLifeStageTicks()
        ? adultMinAgeTicks / (float)GenDate.TicksPerYear
        : 0.2f;

    /**
     * How many ticks of an elapsed interval the flock was actually fed, given
     * the cluster's shared store. See <see cref="CageNetwork.FedTicksWithin"/>.
     */
    int FedTicksWithin(int elapsed)
    {
        return CageNetwork.FedTicksWithin(CageNetwork.Cluster(this), elapsed);
    }

    /**
     * Settles accrued laying into this cage's own box at a state transition.
     * Exposed so a feed delivery can bound an interval at the moment the store
     * changes, instead of letting the next rare tick judge the whole span
     * against the refilled store.
     */
    internal void SettleEggProduction()
    {
        AccrueEggProduction();
    }

    /// The juvenile stage's own lower age, in ticks, from the chicken def.
    /// Sentinel at long.MaxValue until the def resolves, mirroring
    /// <see cref="adultMinAgeTicks"/>.
    static long juvenileMinAgeTicks = long.MaxValue;

    static bool juvenileMinAgeTicksResolved;

    /// A caged bird's exact biological age right now, in years.
    public float BiologicalAgeYears(CagedChickenRecord record)
    {
        return record == null
            ? 0f
            : record.BiologicalAgeYearsAt(GenTicks.TicksAbs);
    }

    /// Which of chick, juvenile, or adult this bird currently is, derived from
    /// its exact stored age and the chicken def's own life-stage ages.
    public CagedChickenStage StageOf(CagedChickenRecord record)
    {
        if (record == null)
        {
            return CagedChickenStage.Adult;
        }

        // Pass a non-positive threshold for any stage the def has not yet
        // supplied, so StageAt's documented Adult fallback applies instead of
        // the long.MaxValue sentinel mislabelling every bird as a Chick.
        bool adultResolved = EnsureLifeStageTicks();
        EnsureJuvenileStageTicks();

        return CagedChickenStageMath.StageAt(
            record.BiologicalAgeTicksAt(GenTicks.TicksAbs),
            juvenileMinAgeTicksResolved ? juvenileMinAgeTicks : 0,
            adultResolved ? adultMinAgeTicks : 0);
    }

    /**
     * The name RimWorld itself gives a bird of this life stage. Caged birds are
     * always hens, so the female label is preferred and falls back through the
     * stage and kind labels. A chick therefore reads "Chick" and a grown bird
     * "Hen", matching the game rather than labelling every bird a "chicken".
     * Our own stage words are the last resort if the def cannot be read.
     */
    public string LifeStageName(CagedChickenStage stage)
    {
        PawnKindDef kind = ChickenBatteryCageDefOf.Chicken;
        List<PawnKindLifeStage> stages = kind?.lifeStages;
        int index = (int)stage;

        if (stages != null && index >= 0 && index < stages.Count)
        {
            PawnKindLifeStage lifeStage = stages[index];
            string label = FirstNonEmpty(
                lifeStage.labelFemale,
                lifeStage.label,
                kind.labelFemale,
                kind.label);
            if (!label.NullOrEmpty())
            {
                return label.CapitalizeFirst();
            }
        }

        switch (stage)
        {
            case CagedChickenStage.Chick:
                return "ChickenBatteryCage.Picker.StageChick".Translate();
            case CagedChickenStage.Juvenile:
                return "ChickenBatteryCage.Picker.StageJuvenile".Translate();
            default:
                return "ChickenBatteryCage.Picker.StageAdult".Translate();
        }
    }

    static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
        {
            if (!value.NullOrEmpty())
            {
                return value;
            }
        }

        return null;
    }

    /// Days the flock has spent with an empty store.
    public float StarvingDays => starvingTicks / (float)CagedChickenMath.TicksPerDay;

    /// Fed, hungry, or starving, derived from the cluster's shared pool alone.
    public CageNutritionState NutritionState => ClusterNutritionState;

    /// Adds feed to the cluster's shared pool and returns how much was
    /// accepted. Anything above the cluster's combined capacity is refused
    /// rather than silently wasted. Only <see cref="CageFeed.Feed"/> may call
    /// this: hauling food straight to a cage is the sole way feed enters it.
    public float AddNutrition(float amount)
    {
        return CageNetwork.AddNutrition(CageNetwork.Cluster(this), amount);
    }

    /// Stops the cluster asking for feed once no further whole unit fits, so a
    /// sub-unit gap cannot leave the feeding work running indefinitely. The
    /// low-water mark re-arms the request on the next dip.
    public void ClearFeedRequest()
    {
        CageNetwork.ClearFeedRequest(CageNetwork.Cluster(this));
    }

    protected virtual string FeedInspectValue => "ChickenBatteryCage.Feed.Status".Translate(
        ClusterStoredNutrition.ToString("0.#"),
        ClusterNutritionCapacity.ToString("0.#"),
        DaysOfFeedLabel);

    /// How long the cluster's shared store lasts at the current flock's summed
    /// appetite, phrased for the inspection panel. Fewer hens stretch the same
    /// feed further; an empty flock never drains it, so it reports that rather
    /// than a divide-by-zero.
    string DaysOfFeedLabel
    {
        get
        {
            int hens = CageNetwork.ChickenCount(CageNetwork.Cluster(this));
            if (hens <= 0)
            {
                return "ChickenBatteryCage.Feed.NoHens".Translate();
            }

            // An empty store has no days of feed left to report. Only call it
            // starving once the flock actually is; before the measured onset
            // it is merely out of feed, not yet taking starvation damage.
            if (ClusterStoredNutrition <= 0f)
            {
                return ClusterNutritionState == CageNutritionState.Starving
                    ? "ChickenBatteryCage.Feed.Starving".Translate()
                    : "ChickenBatteryCage.Feed.NoFeed".Translate();
            }

            float days = CageNutritionMath.DaysOfFeed(
                ClusterStoredNutrition,
                hens,
                CageNutritionMath.DefaultNutritionPerChickenPerDay);

            if (days < 1f)
            {
                return "ChickenBatteryCage.Feed.LessThanADay".Translate();
            }

            int wholeDays = (int)Math.Round(days);
            return wholeDays <= 1
                ? "ChickenBatteryCage.Feed.OneDay".Translate()
                : "ChickenBatteryCage.Feed.Days".Translate(wholeDays);
        }
    }

    protected virtual string EggsInspectValue
    {
        get
        {
            // Pooled on purpose. The network box is shared, so the whole-egg
            // count is the floor of the pooled progress — not the sum of each
            // cage's floored share — because that is exactly what
            // ReleaseEggBatches releases. Keep the two in step.
            float raw = CageNetwork.EggProgress(CageNetwork.Cluster(this));
            int held = CageEggMath.WholeEggsInBox(raw);
            string batch = "ChickenBatteryCage.Eggs.Held".Translate(
                held,
                EggStackSize);
            string progress = "ChickenBatteryCage.Eggs.Progress".Translate(
                (CageEggMath.ProgressToNextEgg(raw) * 100f).ToString("0"));
            return batch + " " + progress;
        }
    }

    /// Waste stored and the cluster's gauge, for the inspection panel.
    protected virtual string WasteInspectValue => "ChickenBatteryCage.Waste.Status".Translate(
        ClusterWastePacks.ToString("0.0"),
        ClusterWasteCapacity.ToString("0.0"));

    /// Clean, needs cleaning, or critical, with the 24-hour countdown to the
    /// next scheduled service while the cage is still clean.
    protected virtual string CleaningInspectValue
    {
        get
        {
            switch (ClusterCleaningStatus)
            {
                case CageWasteMath.CleaningStatus.NeedsCleaning:
                    return "ChickenBatteryCage.Cleaning.NeedsCleaning".Translate();
                case CageWasteMath.CleaningStatus.Critical:
                    return "ChickenBatteryCage.Cleaning.Critical".Translate();
                default:
                    float hours = ClusterCleaningCountdownHours;
                    if (hours <= 0f)
                    {
                        return "ChickenBatteryCage.Cleaning.Clean".Translate();
                    }

                    return "ChickenBatteryCage.Cleaning.CleanCountdown".Translate(
                        Mathf.Max(1, Mathf.CeilToInt(hours)));
            }
        }
    }

    /// Whole Fertilizer Packs available versus the cluster's cleaning threshold.
    protected virtual string FertilizerInspectValue => "ChickenBatteryCage.Fertilizer.Yield".Translate(
        CageWasteMath.WholePacks(ClusterWastePacks),
        Mathf.CeilToInt(ClusterCleaningThreshold));

    /// Virtual Toxic Buildup severity and which way it is moving.
    protected virtual string ToxicityInspectValue
    {
        get
        {
            string trend;
            switch (ClusterToxicTrend)
            {
                case CageWasteMath.ToxicTrend.Increasing:
                    trend = "ChickenBatteryCage.Toxic.Increasing".Translate();
                    break;
                case CageWasteMath.ToxicTrend.Recovering:
                    trend = "ChickenBatteryCage.Toxic.Recovering".Translate();
                    break;
                default:
                    trend = "ChickenBatteryCage.Toxic.Stable".Translate();
                    break;
            }

            return "ChickenBatteryCage.Toxic.Status".Translate(
                ClusterToxicBuildup.ToString("0.00"),
                trend);
        }
    }

    public static bool IsChicken(Pawn pawn)
    {
        return pawn != null
            && !pawn.Dead
            && pawn.RaceProps != null
            && pawn.RaceProps.Animal
            && pawn.kindDef == ChickenBatteryCageDefOf.Chicken;
    }

    public static bool IsHen(Pawn pawn)
    {
        return IsChicken(pawn) && pawn.gender == Gender.Female;
    }

    public override void SpawnSetup(Map map, bool respawningAfterLoad)
    {
        base.SpawnSetup(map, respawningAfterLoad);

        if (chickens == null)
        {
            chickens = new List<CagedChickenRecord>();
        }

        // A fresh cage starts its daily cleaning countdown now. On load the
        // persisted tick is kept, and a missing one is repaired below.
        if (!respawningAfterLoad)
        {
            cleanedAtTick = GenTicks.TicksAbs;
        }

        // A new cage changes which cages touch; rebuild the clusters now so the
        // just-built cage immediately joins its neighbours and inherits their
        // feed selector rather than starting with fresh defaults.
        CageNetwork.Invalidate(map);
        if (!respawningAfterLoad)
        {
            IReadOnlyList<Building_ChickenBatteryCage> joined = CageNetwork.Cluster(this);
            CageNetwork.CopyFeedFilterAcross(joined);
            CageNetwork.SetFeedAllowed(joined, CageNetwork.FeedAllowed(joined));
            CageNetwork.SetMaximumIntakeAgeYears(joined, CageNetwork.MaximumIntakeAgeYears(joined));
        }
    }

    public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
    {
        Map map = Map;
        if (map != null)
        {
            // Removing a cage can split or shrink a cluster; rebuild at once.
            CageNetwork.Invalidate(map);
        }

        base.DeSpawn(mode);
    }

    /// A cage that goes away hands its whole flock back to the map, the records
    /// being the only copy of those birds. Peaceful deconstruction by a
    /// colonist frees them unharmed; any other destruction, such as combat
    /// damage or fire, leaves the flock wounded.
    ///
    /// A bird that cannot be materialized at that instant is not abandoned: the
    /// record is handed to <see cref="MapComponent_CagedChickenRescue"/>, which
    /// holds it past the building's destruction and retries the release.
    public override void Destroy(DestroyMode mode = DestroyMode.Vanish)
    {
        // Hand the cluster's effective selector to the cages that will outlive
        // this one, so the player's feed choice is not lost with the leader.
        CageNetwork.CopyFeedFilterAcross(CageNetwork.Cluster(this));

        // Capture the network's surviving cages while this cage is still a live
        // member: after base.Destroy the building is gone and its cluster can no
        // longer be discovered from here. Every bird released below must not be
        // roped straight back in, so those survivors' intake is cut off in turn.
        IReadOnlyList<Building_ChickenBatteryCage> origin = SurvivingNetwork();

        // Credit laying accrued since the last rare tick before the flock can
        // leave. This runs before ReleaseFlock's SettleNutrition so a fed
        // interval is not evaluated against a pool that is already drained.
        AccrueEggProduction();

        // Spit out the box's eggs: whole batches, then any partial remainder,
        // so a destroyed cage never swallows eggs it already laid.
        ReleaseEggBatches();
        ReleasePartialEggs();

        if (chickens.Count > 0)
        {
            bool injured = mode != DestroyMode.Deconstruct;
            ReleaseFlock(injured, origin);
            PreserveUnreleasedFlock(injured, origin);
        }

        base.Destroy(mode);
    }

    /// The connected cages that will outlive this one, excluding the cage being
    /// destroyed. Captured before base.Destroy so the cluster is still
    /// discoverable; used to cut intake off after a release.
    IReadOnlyList<Building_ChickenBatteryCage> SurvivingNetwork()
    {
        var survivors = new List<Building_ChickenBatteryCage>();
        if (Map == null)
        {
            return survivors;
        }

        foreach (Building_ChickenBatteryCage cage in CageNetwork.Cluster(this))
        {
            if (cage != null && cage != this && !cage.Destroyed)
            {
                survivors.Add(cage);
            }
        }

        return survivors;
    }

    /// Materializes and releases every housed chicken when the cage itself is
    /// going away. A deconstructed cage is taken apart carefully, so its birds
    /// come out unharmed; a cage wrecked by force spits them out wounded.
    /// Flock-level, so it neither consults nor keeps the pending unload queue.
    /// <paramref name="origin"/> is the releasing network, captured while this
    /// cage was still spawned, and is cut off so the freed birds are not roped
    /// straight back in.
    void ReleaseFlock(bool injured, IReadOnlyList<Building_ChickenBatteryCage> origin)
    {
        if (!Spawned || Map == null || chickens.Count == 0)
        {
            return;
        }

        SettleNutrition();

        Map map = Map;
        EvaluateMortality(force: true);
        IntVec3 near = FindDropCell();
        int released = 0;
        for (int i = chickens.Count - 1; i >= 0; i--)
        {
            Pawn chicken = CageChickenFactory.Generate(chickens[i], map, near, toxicBuildup);
            if (chicken == null)
            {
                continue;
            }

            chickens.RemoveAt(i);
            if (injured)
            {
                CageChickenInjuries.Injure(chicken);
            }

            released++;
        }

        ClearPendingUnloads();
        NotifyFlockSizeChanged();

        if (released > 0)
        {
            // The flock just spilled onto the map; shut the network's intake so
            // handlers cannot immediately rope it back into a cage.
            CageNetwork.DisableIntakeOnRelease(origin);

            string message = injured
                ? "ChickenBatteryCage.Message.ReleasedInjured"
                : "ChickenBatteryCage.Message.ReleasedOnDeconstruct";
            Messages.Message(
                message.Translate(released),
                MessageTypeDefOf.NeutralEvent,
                historical: false);
        }
    }

    /// Handles the records that <see cref="ReleaseFlock"/> could not turn into
    /// pawns. They outlive the building by moving to a map component, which
    /// keeps them across save/load and retries the release. A record must never
    /// be deleted just because the cage that held it is gone. The releasing
    /// network is recorded alongside each record so the eventual rescue release
    /// can cut its intake too.
    void PreserveUnreleasedFlock(bool injured, IReadOnlyList<Building_ChickenBatteryCage> origin)
    {
        if (chickens.Count == 0)
        {
            return;
        }

        Map map = Map;
        MapComponent_CagedChickenRescue rescue =
            map?.GetComponent<MapComponent_CagedChickenRescue>();

        if (rescue == null)
        {
            // Nowhere to keep them. There is no map to attach the records to,
            // so their only copy disappears with the building. Say so loudly
            // instead of dropping them in silence.
            Log.Error("[ChickenBatteryCage] Destroying a battery cage with " +
                chickens.Count + " unreleased chicken record(s) but no map to " +
                "preserve them on; those chickens were lost.");
            chickens.Clear();
            ClearPendingUnloads();
            return;
        }

        IntVec3 near = FindDropCell();
        int preserved = chickens.Count;
        foreach (CagedChickenRecord record in chickens)
        {
            rescue.Preserve(record, near, injured, origin, toxicBuildup);
        }

        chickens.Clear();
        ClearPendingUnloads();

        Log.Warning("[ChickenBatteryCage] " + preserved +
            " caged chicken record(s) could not be released when their cage was " +
            "destroyed; they were handed to the map's rescue component and will " +
            "be released as soon as a placement cell is free.");
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref penSystemEnabled, "penSystemEnabled", true);
        Scribe_Values.Look(ref maximumIntakeAgeYears, "maximumIntakeAgeYears", -1f);
        Scribe_Values.Look(ref nutritionStored, "nutritionStored", 0f);
        Scribe_Values.Look(ref nutritionSettledAtTick, "nutritionSettledAtTick", 0);
        Scribe_Values.Look(ref starvingTicks, "starvingTicks", 0);
        Scribe_Values.Look(ref feedTopUpRequested, "feedTopUpRequested", false);
        Scribe_Values.Look(ref feedAllowed, "feedAllowed", true);
        Scribe_Deep.Look(ref feedFilter, "feedFilter");
        Scribe_Values.Look(ref eggProgress, "eggProgress", 0f);
        Scribe_Values.Look(ref eggCheckedAtTick, "eggCheckedAtTick", 0);
        Scribe_Values.Look(ref wastePacks, "wastePacks", 0f);
        Scribe_Values.Look(ref cleanedAtTick, "cleanedAtTick", 0);
        Scribe_Values.Look(ref toxicBuildup, "toxicBuildup", 0f);
        Scribe_Values.Look(ref mortalityCheckedAtTick, "mortalityCheckedAtTick", 0);
        Scribe_Values.Look(ref degradationDamageCarry, "degradationDamageCarry", 0f);
        Scribe_Collections.Look(ref chickens, "chickens", LookMode.Deep);

        // The queue is saved as positions in "chickens", not deep copies:
        // every consumer matches records against the reloaded list by
        // reference, so a deep copy would never match and the mark would be
        // silently dropped. A pre-picker save also carried a parallel list of
        // legacy kind selectors under "pendingUnloads"; those marks named a
        // kind rather than a bird and have no position here, so they are
        // intentionally never read and are dropped on load.
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            List<int> targetIndices = new List<int>(pendingUnloads.Count);
            foreach (CagedChickenRecord target in pendingUnloads)
            {
                targetIndices.Add(target == null ? -1 : chickens.IndexOf(target));
            }

            Scribe_Collections.Look(ref targetIndices, "pendingUnloadTargetIndices", LookMode.Value);
        }
        else if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            List<int> targetIndices = null;
            Scribe_Collections.Look(ref targetIndices, "pendingUnloadTargetIndices", LookMode.Value);
            pendingUnloads = new List<CagedChickenRecord>();
            if (targetIndices != null)
            {
                foreach (int index in targetIndices)
                {
                    if (index >= 0 && index < chickens.Count && chickens[index] != null)
                    {
                        pendingUnloads.Add(chickens[index]);
                    }
                }
            }
        }

        if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            if (chickens == null)
            {
                chickens = new List<CagedChickenRecord>();
            }

            if (pendingUnloads == null)
            {
                pendingUnloads = new List<CagedChickenRecord>();
            }

            // Saves made before the feed selector existed start with the
            // familiar staples instead of an empty (nothing allowed) filter.
            if (feedFilter == null)
            {
                feedFilter = CageFeed.CreateDefaultFilter();
            }

            SanitizeLoadedState();
        }
    }

    /**
     * Repairs or drops malformed loaded state so a single bad number cannot
     * brick the save. Cheap fields are repaired; only an impossible chicken
     * record is dropped, and even then the rest of the cage is kept.
     */
    void SanitizeLoadedState()
    {
        int now = GenTicks.TicksAbs;

        // Plain range checks let NaN and infinities through, so repair the
        // floating-point totals explicitly rather than with bare comparisons.
        nutritionStored = CagedChickenValidation.RepairStored(nutritionStored, NutritionCapacity);
        eggProgress = CagedChickenValidation.RepairEggProgress(eggProgress);

        // A corrupt waste total is repaired into a sane band: non-finite or
        // negative becomes nothing, an absurd value is capped rather than
        // allowed to poison the cleaning and toxicity math.
        wastePacks = CagedChickenValidation.RepairStored(wastePacks, CageWasteMath.MaxWastePacks);

        // A severity outside the vanilla band is impossible; repair it.
        toxicBuildup = CageWasteMath.RepairSeverity(toxicBuildup, CageWasteMath.LethalSeverity);

        if (starvingTicks < 0)
        {
            starvingTicks = 0;
        }

        // The degradation carry is only ever a fraction of one hit point. A
        // corrupt value could otherwise dump a huge damage load on the cage in
        // a single tick, so keep it inside [0, 1).
        if (degradationDamageCarry < 0f
            || degradationDamageCarry >= 1f
            || float.IsNaN(degradationDamageCarry))
        {
            degradationDamageCarry = 0f;
        }

        // A tick marker that is future-dated or a corrupt negative loses no
        // real elapsed time by starting over from now; the wrapping test keeps
        // a legitimate pre-wrap marker valid after the counter wraps.
        if (CagedChickenMath.IsImpossibleTick(nutritionSettledAtTick, now))
        {
            nutritionSettledAtTick = now;
        }

        if (CagedChickenMath.IsImpossibleTick(eggCheckedAtTick, now))
        {
            eggCheckedAtTick = now;
        }

        if (CagedChickenMath.IsImpossibleTick(mortalityCheckedAtTick, now))
        {
            mortalityCheckedAtTick = now;
        }

        // A save made before the daily cleaning clock existed has no value to
        // read. Start its countdown now rather than treating tick zero as an
        // ancient cleaning that would demand service immediately.
        if (cleanedAtTick == 0 || CagedChickenMath.IsImpossibleTick(cleanedAtTick, now))
        {
            cleanedAtTick = now;
        }

        int dropped = 0;
        for (int i = chickens.Count - 1; i >= 0; i--)
        {
            CagedChickenRecord record = chickens[i];
            if (record == null || !record.TryRepair(now))
            {
                chickens.RemoveAt(i);
                dropped++;
            }
        }

        ForgetToxicBuildupIfEmpty();

        if (dropped > 0)
        {
            NotifyFlockSizeChanged();
        }

        // A dropped bird can leave an unload mark with nothing left to satisfy
        // it. Prune the queue exactly as a death does, so a stale mark cannot
        // keep reporting an unavailable bird or hold a request slot.
        ReconcilePendingUnloads();

        if (dropped > 0)
        {
            Log.Warning(
                "[ChickenBatteryCage] Dropped " + dropped + " malformed caged " +
                "chicken record(s) from " + DescribeCageForLog() +
                " while loading; the rest of the cage was kept.");
        }
    }

    /// Identifies this cage for load-repair log messages: its ThingID, cell
    /// and map when available, so a bad save can be tracked down in the wild.
    string DescribeCageForLog()
    {
        if (ThingID.NullOrEmpty())
        {
            return "(unknown cage)";
        }

        return Map != null
            ? ThingID + " at " + Position + " on map " + Map.uniqueID
            : ThingID;
    }

    public override string GetInspectString()
    {
        SettleNutrition();

        IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(this);

        var sb = new StringBuilder();
        string baseString = base.GetInspectString();
        if (!baseString.NullOrEmpty())
        {
            sb.Append(baseString);
        }

        if (sb.Length > 0)
        {
            sb.AppendLine();
        }

        if (!penSystemEnabled)
        {
            sb.AppendLine("ChickenBatteryCage.Inspect.PenSystemOff".Translate());
        }

        if (Spawned && Map != null && !IsFullyRoofed())
        {
            int daysLeft = (int)Math.Round(DaysUntilDegradation());
            sb.AppendLine("ChickenBatteryCage.Inspect.Unroofed".Translate(daysLeft));
        }

        int timeScale = CageNetwork.TimeScale(cluster);
        if (timeScale == CageTimeScaleMath.StasisScale)
        {
            sb.AppendLine("ChickenBatteryCage.Inspect.Stasis".Translate());
        }
        else if (timeScale != CageTimeScaleMath.NormalScale)
        {
            sb.AppendLine("ChickenBatteryCage.Inspect.TimeScale".Translate(timeScale));
        }

        int clusterChickens = CageNetwork.ChickenCount(cluster);
        sb.AppendLine("ChickenBatteryCage.Inspect.Chickens".Translate(
            clusterChickens,
            CageNetwork.TotalCapacity(cluster)));

        int cageCount = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (cage != null && !cage.Destroyed)
            {
                cageCount++;
            }
        }

        if (cageCount > 1)
        {
            sb.AppendLine("ChickenBatteryCage.Inspect.Network".Translate(
                clusterChickens,
                CageNetwork.TotalCapacity(cluster),
                cageCount));
        }

        if (CageNetwork.HasPendingUnload(cluster))
        {
            sb.AppendLine("ChickenBatteryCage.Inspect.PendingUnload".Translate(
                CageNetwork.PendingUnloadCount(cluster)));
        }

        sb.AppendLine("ChickenBatteryCage.Inspect.Feed".Translate(FeedInspectValue));
        sb.AppendLine("ChickenBatteryCage.Inspect.Eggs".Translate(EggsInspectValue));
        sb.AppendLine("ChickenBatteryCage.Inspect.Waste".Translate(WasteInspectValue));
        sb.AppendLine("ChickenBatteryCage.Inspect.Cleaning".Translate(CleaningInspectValue));
        sb.AppendLine("ChickenBatteryCage.Inspect.FertilizerYield".Translate(FertilizerInspectValue));
        sb.Append("ChickenBatteryCage.Inspect.Toxicity".Translate(ToxicityInspectValue));

        return sb.ToString().TrimEnd();
    }

    public override IEnumerable<Gizmo> GetGizmos()
    {
        foreach (Gizmo gizmo in base.GetGizmos())
        {
            yield return gizmo;
        }

        // Every gizmo below reads from this cage's cluster, so all cages that
        // touch present identical labels and merge into one control on
        // multi-select. Separate clusters stay independent.
        IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(this);

        int chickenCount = CageNetwork.ChickenCount(cluster);
        int totalCapacity = CageNetwork.TotalCapacity(cluster);
        bool penSystemEnabled = CageNetwork.PenSystemEnabled(cluster);

        Command_Action capacityGizmo = new Command_Action
        {
            defaultLabel = "ChickenBatteryCage.Gizmo.Capacity".Translate(chickenCount, totalCapacity),
            defaultDesc = "ChickenBatteryCage.Gizmo.CapacityDesc".Translate(
                chickenCount,
                totalCapacity),
            icon = def.uiIcon,
            action = delegate
            {
                Find.WindowStack.Add(new Window_CageChickens(this));
            },
        };
        if (chickenCount == 0)
        {
            capacityGizmo.Disable("ChickenBatteryCage.Gizmo.UnloadEmpty".Translate());
        }
        yield return capacityGizmo;

        // Styled after the vanilla item allow toggle: same label, same F
        // hotkey, same Forbid icons. "Allowed" means handlers may rope hens
        // into the network's cages.
        Command_Toggle penSystemGizmo = new Command_Toggle
        {
            defaultLabel = "CommandAllow".Translate(),
            defaultDesc = "ChickenBatteryCage.Gizmo.AllowDesc".Translate(),
            icon = penSystemEnabled ? TexCommand.ForbidOff : TexCommand.ForbidOn,
            hotKey = KeyBindingDefOf.Command_ItemForbid,
            isActive = () => CageNetwork.PenSystemEnabled(CageNetwork.Cluster(this)),
            toggleAction = delegate
            {
                IReadOnlyList<Building_ChickenBatteryCage> current = CageNetwork.Cluster(this);
                CageNetwork.SetPenSystemEnabled(current, !CageNetwork.PenSystemEnabled(current));
            },
        };
        yield return penSystemGizmo;

        Command_Toggle feedAllowedGizmo = new Command_Toggle
        {
            defaultLabel = "ChickenBatteryCage.Gizmo.FeedAllowed".Translate(),
            defaultDesc = "ChickenBatteryCage.Gizmo.FeedAllowedDesc".Translate(),
            icon = CageNetwork.FeedAllowed(cluster) ? TexCommand.ForbidOff : TexCommand.ForbidOn,
            isActive = () => CageNetwork.FeedAllowed(CageNetwork.Cluster(this)),
            toggleAction = delegate
            {
                IReadOnlyList<Building_ChickenBatteryCage> current = CageNetwork.Cluster(this);
                CageNetwork.SetFeedAllowed(current, !CageNetwork.FeedAllowed(current));
            },
        };
        yield return feedAllowedGizmo;

        Command_Action feedFilterGizmo = new Command_Action
        {
            defaultLabel = "ChickenBatteryCage.Gizmo.FeedFilter".Translate(),
            defaultDesc = "ChickenBatteryCage.Gizmo.FeedFilterDesc".Translate(),
            icon = ThingDefOf.Hay.uiIcon,
            action = delegate
            {
                Find.WindowStack.Add(new Window_CageFeedFilter(this));
            },
        };
        yield return feedFilterGizmo;

        float maximumAge = CageNetwork.MaximumIntakeAgeYears(cluster);
        yield return new Command_Action
        {
            defaultLabel = maximumAge < 0f
                ? "ChickenBatteryCage.Intake.AnyLabel".Translate()
                : "ChickenBatteryCage.Intake.LimitLabel".Translate(maximumAge.ToString("0.##")),
            defaultDesc = "ChickenBatteryCage.Intake.Description".Translate(),
            icon = def.uiIcon,
            action = () => Find.WindowStack.Add(new Window_CageHenIntake(this)),
        };

        // The generator is not in the architect menu. Once the research is
        // done, any cage in the network offers the placement tool.
        ResearchProjectDef stasisResearch = ChickenBatteryCageDefOf.ChickenStasis;
        if (stasisResearch != null && stasisResearch.IsFinished)
        {
            ThingDef generator = ChickenBatteryCageDefOf.ChickenStasisGenerator;
            yield return new Command_Action
            {
                defaultLabel = "ChickenBatteryCage.Gizmo.BuildStasis".Translate(),
                defaultDesc = "ChickenBatteryCage.Gizmo.BuildStasisDesc".Translate(),
                icon = generator.uiIcon,
                action = delegate
                {
                    Find.DesignatorManager.Select(new Designator_Build(generator));
                },
            };
        }

        // The stress tools are destructive, so they need both the game's dev
        // mode and God mode turned on.
        if (Prefs.DevMode && DebugSettings.godMode)
        {
            Command_Action devGizmo = new Command_Action
            {
                defaultLabel = "Dev: poultry stress tools",
                defaultDesc = "Fill cages, flood the map with chickens or egg stacks, and log population figures.",
                icon = def.uiIcon,
                action = delegate
                {
                    FloatMenu menu = new FloatMenu(BuildDevMenu());
                    menu.vanishIfMouseDistant = false;
                    Find.WindowStack.Add(menu);
                },
            };
            yield return devGizmo;
        }
    }

    List<FloatMenuOption> BuildDevMenu()
    {
        Map map = Map;
        List<FloatMenuOption> menu = new List<FloatMenuOption>
        {
            new FloatMenuOption("Fill this cage", delegate { CageDevTools.FillCage(this); }),
            new FloatMenuOption("Fill all cages", delegate { CageDevTools.FillAllCages(map); }),
            new FloatMenuOption("Spawn 500 free-range chickens", delegate { CageDevTools.SpawnFreeRangeChickens(map, 500); }),
            new FloatMenuOption("Spawn 2,000 free-range chickens", delegate { CageDevTools.SpawnFreeRangeChickens(map, 2000); }),
            new FloatMenuOption("Generate 10,000 eggs", delegate { CageDevTools.SpawnEggStacks(map, 10000); }),
            new FloatMenuOption("Add 1 fertilizer pack", delegate { CageDevTools.SpawnFertilizerPacks(map, 1); }),
            new FloatMenuOption("Add 5 fertilizer packs", delegate { CageDevTools.SpawnFertilizerPacks(map, 5); }),
            new FloatMenuOption("Add 45 fertilizer packs", delegate { CageDevTools.SpawnFertilizerPacks(map, 45); }),
            new FloatMenuOption("Advance fertilizer decomposition", delegate { CageDevTools.AdvanceFertilizerDecomposition(map); }),
            new FloatMenuOption("Fill this cage's waste", delegate { CageDevTools.FillCageWaste(this); }),
            new FloatMenuOption("Clean this cage instantly", delegate { CageDevTools.CleanCageInstantly(this); }),
            new FloatMenuOption("Force toxic buildup", delegate { CageDevTools.ForceToxicProgression(this); }),
            new FloatMenuOption("Force toxic recovery", delegate { CageDevTools.ForceToxicRecovery(this); }),
            new FloatMenuOption("Log population report", delegate { CageDevTools.LogPopulationReport(map, "manual"); }),
            new FloatMenuOption("Simulate 10 days (all cages)", delegate { DebugSimulateAllCages(map, 10); }),
            new FloatMenuOption("Simulate 60 days (all cages)", delegate { DebugSimulateAllCages(map, 60); }),
            new FloatMenuOption("Simulate 600 days (all cages)", delegate { DebugSimulateAllCages(map, 600); }),
            new FloatMenuOption("Simulate 1 year (all cages)", delegate { DebugSimulateAllCages(map, 60); }),
            new FloatMenuOption("Simulate 5 years (all cages)", delegate { DebugSimulateAllCages(map, 300); }),
        };

        // The profiler is a God Mode-only aid; hide its entries otherwise.
        if (CageProfiler.Debug)
        {
            menu.Insert(menu.Count - 2, new FloatMenuOption("Begin benchmark", delegate { CageProfiler.Begin(map); }));
            menu.Insert(menu.Count - 2, new FloatMenuOption("End benchmark", delegate { CageProfiler.End(map, "manual"); }));
        }

        return menu;
    }

    public bool CanAcceptChicken(Pawn chicken)
    {
        return IsHen(chicken)
            && penSystemEnabled
            && AcceptsIntakeAge(chicken)
            && !IsFull;
    }

    bool AcceptsIntakeAge(Pawn chicken)
    {
        float maximum = CageNetwork.MaximumIntakeAgeYears(CageNetwork.Cluster(this));
        return CageIntakeMath.AcceptsAge(chicken.ageTracker.AgeBiologicalTicks, maximum, GenDate.TicksPerYear);
    }

    public static bool AnyCageWithPendingUnload(Map map)
    {
        if (map == null)
        {
            return false;
        }

        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            if (cage.HasPendingUnload)
            {
                return true;
            }
        }

        return false;
    }

    /// True while any cage on the map is below its cluster's low-water mark and
    /// should be offered to haulers, so the feeding work giver can skip the map
    /// entirely when every flock is settled.
    public static bool AnyCageNeedingFeed(Map map)
    {
        if (map == null)
        {
            return false;
        }

        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            if (cage.NeedsFeeding)
            {
                return true;
            }
        }

        return false;
    }

    /// True while any cage on the map belongs to a cluster asking for a
    /// cleaning, so the work giver can skip the map entirely when every flock
    /// is tidy.
    public static bool AnyCageNeedingCleaning(Map map)
    {
        if (map == null)
        {
            return false;
        }

        // A cluster answers from its pooled waste and flock, not from any one
        // member, so each connected network must only be asked once. Every
        // member receives the same cluster instance, which makes it a natural
        // identity for the dedupe; without it a packed network of N cages would
        // be summed N times over.
        var checkedClusters = new HashSet<IReadOnlyList<Building_ChickenBatteryCage>>();

        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(cage);
            if (!checkedClusters.Add(cluster))
            {
                continue;
            }

            if (CageNetwork.NeedsCleaning(map, cluster))
            {
                return true;
            }
        }

        return false;
    }

    public static bool AnyAcceptingCage(Map map)
    {
        if (map == null)
        {
            return false;
        }

        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            if (cage.penSystemEnabled && !cage.IsFull)
            {
                return true;
            }
        }

        return false;
    }

    public static string NoAcceptingCageReason(Map map)
    {
        bool any = false;
        bool anyEnabled = false;
        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            any = true;
            if (!cage.penSystemEnabled)
            {
                continue;
            }

            anyEnabled = true;
            if (!cage.IsFull)
            {
                return "ChickenBatteryCage.Job.NoReachableCage".Translate();
            }
        }

        if (!any)
        {
            return "ChickenBatteryCage.Job.NoCage".Translate();
        }

        if (!anyEnabled)
        {
            return "ChickenBatteryCage.FloatMenu.Disabled".Translate();
        }

        return "ChickenBatteryCage.FloatMenu.Full".Translate();
    }

    /**
     * Finds a cage that can accept the chicken and a cage in the same network
     * the handler can actually walk to.
     *
     * Usually both are the same cage. When the accepting cage is buried inside
     * a tightly packed network, the service cage is a reachable neighbour and
     * the chicken is still filed into the accepting cage: the flock is shared
     * across the network, so the handler does not need to stand on the exact
     * cage that owns the record.
     */
    public static bool TryFindAcceptingCage(
        Pawn chicken,
        Pawn handler,
        out Building_ChickenBatteryCage target,
        out Building_ChickenBatteryCage service,
        out IntVec3 standCell)
    {
        target = null;
        service = null;
        standCell = IntVec3.Invalid;
        if (chicken?.Map == null || handler == null)
        {
            return false;
        }

        Building_ChickenBatteryCage bestTarget = null;
        Building_ChickenBatteryCage bestService = null;
        int bestDist = int.MaxValue;
        foreach (Building_ChickenBatteryCage cage in chicken.Map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            if (!cage.CanAcceptChicken(chicken) || cage.IsForbidden(handler))
            {
                continue;
            }

            // Skip cages whose single handler slot is already reserved (e.g.
            // another handler is currently roping a hen into it). Without this,
            // two handlers can be assigned the same cage and the loser fails
            // its pre-toil reservation with a "Could not reserve" error.
            if (!handler.CanReserve(cage, 1, -1))
            {
                continue;
            }

            Building_ChickenBatteryCage candidateService = FindServiceCage(cage, handler, chicken);
            if (candidateService == null)
            {
                continue;
            }

            // The handler walks to the service cage, so distance is measured
            // there rather than at the accepting cage.
            int dist = chicken.Position.DistanceToSquared(candidateService.Position);
            if (dist < bestDist)
            {
                bestTarget = cage;
                bestService = candidateService;
                standCell = candidateService.FindStandCellForHandler(handler, chicken);
                bestDist = dist;
            }
        }

        target = bestTarget;
        service = bestService;
        return target != null;
    }

    /**
     * The cage in <paramref name="owner"/>'s network a handler should walk to.
     * The owner itself is preferred; otherwise the nearest live member with a
     * free, reachable stand cell that the handler can reserve. Returns null
     * when the whole network is sealed off, in which case neither loading nor
     * unloading can be serviced.
     */
    public static Building_ChickenBatteryCage FindServiceCage(
        Building_ChickenBatteryCage owner,
        Pawn handler,
        Pawn chicken = null)
    {
        if (owner == null || handler == null || owner.Map == null)
        {
            return null;
        }

        if (IsServiceable(owner, handler, chicken))
        {
            return owner;
        }

        Building_ChickenBatteryCage best = null;
        int bestDist = int.MaxValue;
        foreach (Building_ChickenBatteryCage cage in CageNetwork.Cluster(owner))
        {
            if (cage == null || cage == owner || cage.Destroyed)
            {
                continue;
            }

            if (!IsServiceable(cage, handler, chicken))
            {
                continue;
            }

            int dist = owner.Position.DistanceToSquared(cage.Position);
            if (dist < bestDist)
            {
                best = cage;
                bestDist = dist;
            }
        }

        return best;
    }

    /// True when a handler can reserve this cage, stand beside it, and work
    /// from it.
    static bool IsServiceable(Building_ChickenBatteryCage cage, Pawn handler, Pawn chicken = null)
    {
        return !cage.IsForbidden(handler)
            && handler.CanReserve(cage, 1, -1)
            && handler.CanReach(cage, PathEndMode.Touch, Danger.Deadly)
            && cage.FindStandCellForHandler(handler, chicken).IsValid;
    }

    public IntVec3 FindStandCellForHandler(Pawn handler, Pawn chicken = null)
    {
        if (!Spawned || handler == null || Map == null)
        {
            return IntVec3.Invalid;
        }

        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(this))
        {
            if (IsGoodStandCell(cell, handler)
                && (chicken == null || JobDriver_RopeHenToBatteryCage.CanLeadToCell(handler, chicken, cell)))
            {
                return cell;
            }
        }

        return IntVec3.Invalid;
    }

    bool IsGoodStandCell(IntVec3 cell, Pawn handler)
    {
        if (!cell.InBounds(Map) || !cell.Standable(Map))
        {
            return false;
        }

        if (!handler.Map.pawnDestinationReservationManager.CanReserve(cell, handler))
        {
            return false;
        }

        return handler.CanReach(cell, PathEndMode.OnCell, Danger.Deadly);
    }

    /**
     * Serializes a delivered hen's biology and puts her in the cage; her Pawn
     * form is unmade without treating the event as a death. Called at the
     * instant a handler delivers the bird; before this point the bird is a
     * normal spawned Pawn.
     */
    public bool TryAcceptChicken(Pawn chicken)
    {
        return CageHenIntake.PutHenInCage(this, chicken);
    }

    /// Called by <see cref="CageHenIntake.PutHenInCage"/> after the hen's
    /// biology has been captured; appends the record to the housed flock.
    public void AddRecord(CagedChickenRecord record)
    {
        // Credit the current flock's laying before the newcomer joins, so she
        // is not paid for time she spent outside the cage. Accrual runs before
        // the feed is billed for the same reason as in TickRare.
        AccrueEggProduction();

        // Bill the outgoing population before the newcomer joins.
        SettleNutrition();
        chickens.Add(record);
        NotifyFlockSizeChanged();
    }

    /**
     * Marks one exact bird for unloading, identified by its record rather than
     * by a kind. The picker window uses this after the player ticks specific
     * rows; the target survives the list shifting under it because the record
     * object itself is held, not an index.
     */
    public bool RequestUnloadSpecific(CagedChickenRecord record)
    {
        if (record == null || !chickens.Contains(record) || pendingUnloads.Contains(record) || pendingUnloads.Count >= chickens.Count)
        {
            return false;
        }

        pendingUnloads.Add(record);
        return true;
    }

    /// True while this exact record is already queued for unloading, so the
    /// picker can show a bird as already marked.
    public bool IsMarkedForUnload(CagedChickenRecord record)
    {
        return record != null && pendingUnloads.Contains(record);
    }

    public void SetPenSystemEnabled(bool enabled)
    {
        penSystemEnabled = enabled;
    }

    public void ClearPendingUnloads()
    {
        pendingUnloads.Clear();
    }

    /// Resolves the front of the unload queue. Discards a mark whose bird is
    /// no longer housed and stops without losing a mark if the bird could not
    /// be materialized. <paramref name="serviceCage"/> is the network member the
    /// handler actually reached; the bird is placed beside it, which lets an
    /// inaccessible interior cage be unloaded from a reachable neighbour.
    public bool TryUnloadNext(Building_ChickenBatteryCage serviceCage = null)
    {
        while (pendingUnloads.Count > 0)
        {
            // A mark holds the record itself, so it survives the flock list
            // shifting. A record that is no longer housed (e.g. it died of
            // starvation) drops its mark rather than stalling.
            CagedChickenRecord target = pendingUnloads[0];
            int index = target == null ? -1 : chickens.IndexOf(target);
            if (index < 0)
            {
                pendingUnloads.RemoveAt(0);
                continue;
            }

            // Remove this request before settlement reconciles the remaining
            // queue. A death during settlement can satisfy this request too.
            pendingUnloads.RemoveAt(0);

            if (!ReleaseRecordAt(index, serviceCage))
            {
                // Generation failed; keep the record and its mark.
                pendingUnloads.Insert(0, target);
                ReconcilePendingUnloads();
                return false;
            }

            return true;
        }

        return false;
    }

    /// Materializes and releases the record at the given index, placing it
    /// beside <paramref name="serviceCage"/> when the handler serviced the
    /// network from a different member than the one holding the record.
    public bool ReleaseRecordAt(int index, Building_ChickenBatteryCage serviceCage = null)
    {
        if (index < 0 || index >= chickens.Count)
        {
            return false;
        }

        // Credit the departing bird's laying before she is removed, then settle
        // so her share of the store is billed.
        CagedChickenRecord selected = chickens[index];
        AccrueEggProduction();
        SettleNutrition();
        EvaluateMortality(force: true);
        index = chickens.IndexOf(selected);
        if (index < 0)
        {
            // The selected bird died while settling her accrued exposure.
            return true;
        }

        CagedChickenRecord record = chickens[index];
        IntVec3 near = serviceCage != null && serviceCage.Spawned && serviceCage.Map == Map
            ? serviceCage.FindDropCell()
            : FindDropCell();
        Pawn released = CageChickenFactory.Generate(record, Map, near, toxicBuildup);
        if (released == null)
        {
            // The record is retained so the bird is not lost.
            return false;
        }

        chickens.RemoveAt(index);
        ForgetToxicBuildupIfEmpty();
        NotifyFlockSizeChanged();

        // Turn the cluster's intake off: the bird just set down must not be
        // roped straight back into a cage. The player turns it back on with
        // the "Allow" gizmo once the released flock has cleared.
        CageNetwork.DisableIntakeOnRelease(CageNetwork.Cluster(this));

        ReconcilePendingUnloads();
        Messages.Message(
            "ChickenBatteryCage.Message.Released".Translate(released.LabelShortCap),
            released,
            MessageTypeDefOf.TaskCompletion,
            historical: false);
        return true;
    }

    /// Returns false while the chicken def's life stages are unavailable and
    /// the threshold must still be treated as unknown. Callers retry on each
    /// evaluation; the resolved value is cached once found.
    static bool EnsureLifeStageTicks()
    {
        if (adultMinAgeTicksResolved)
        {
            return true;
        }

        long adult = 0;

        // The DefOf only binds once defs are loaded. Until then keep the
        // threshold unresolved and retry rather than caching a degenerate
        // value that would classify every caged bird as an adult.
        ThingDef chickenDef = ChickenBatteryCageDefOf.Chicken?.race;
        List<LifeStageAge> stages = chickenDef?.race?.lifeStageAges;

        if (stages == null)
        {
            if (!warnedMissingChickenDef)
            {
                warnedMissingChickenDef = true;
                Log.WarningOnce(
                    "[ChickenBatteryCage] Chicken pawn kind is unavailable; caged-bird adult/juvenile filters treat every bird as a juvenile until the def resolves.",
                    74129301);
            }
            return false;
        }

        foreach (LifeStageAge stage in stages)
        {
            long ticks = (long)(stage.minAge * GenDate.TicksPerYear);
            if (stage.def != null && stage.def.defName == "AnimalAdult")
            {
                adult = ticks;
            }
        }

        if (adult <= 0 && stages.Count > 0)
        {
            adult = (long)(stages[stages.Count - 1].minAge * GenDate.TicksPerYear);
        }

        adultMinAgeTicks = adult;
        adultMinAgeTicksResolved = true;
        return true;
    }

    /// Resolves the juvenile stage's lower age from the chicken def, the
    /// threshold between a chick and a juvenile. Shares the def-unavailable
    /// fallback with the adult resolver: while unresolved the sentinel keeps
    /// every bird out of the Juvenile band until the def loads.
    static void EnsureJuvenileStageTicks()
    {
        if (juvenileMinAgeTicksResolved)
        {
            return;
        }

        ThingDef chickenDef = ChickenBatteryCageDefOf.Chicken?.race;
        List<LifeStageAge> stages = chickenDef?.race?.lifeStageAges;
        if (stages == null)
        {
            return;
        }

        long juvenile = 0;
        foreach (LifeStageAge stage in stages)
        {
            if (stage.def != null && stage.def.defName == "AnimalJuvenile")
            {
                juvenile = (long)(stage.minAge * GenDate.TicksPerYear);
            }
        }

        if (juvenile <= 0)
        {
            return;
        }

        juvenileMinAgeTicks = juvenile;
        juvenileMinAgeTicksResolved = true;
    }

    /// The chicken's nominal life expectancy, used as the hinge of the natural
    /// mortality curve. Falls back to a sane default until defs are loaded.
    static float ResolveLifeExpectancyYears()
    {
        if (lifeExpectancyResolved)
        {
            return lifeExpectancyYears;
        }

        // The two "race" links are different members on different types:
        // PawnKindDef.race is the species ThingDef, and ThingDef.race is the
        // RaceProperties that actually carries lifeExpectancy. Null-check every
        // link: the DefOf stays unbound until defs finish loading.
        PawnKindDef chickenKind = ChickenBatteryCageDefOf.Chicken;
        ThingDef chickenDef = chickenKind?.race;
        RaceProperties chickenRace = chickenDef?.race;

        if (chickenRace == null || chickenRace.lifeExpectancy <= 0f)
        {
            // Defs are not loaded yet, or the species omits a value; retry on
            // the next evaluation rather than caching a degenerate value. Warn
            // once so the fallback is visible while debugging.
            Log.WarningOnce(
                "[ChickenBatteryCage] Chicken race life expectancy is unavailable; caged-bird mortality falls back to "
                    + CageMortalityMath.DefaultLifeExpectancyYears
                    + " years until the def resolves.",
                74129302);
            return CageMortalityMath.DefaultLifeExpectancyYears;
        }

        lifeExpectancyYears = chickenRace.lifeExpectancy;
        lifeExpectancyResolved = true;
        return lifeExpectancyYears;
    }

    public override void TickRare()
    {
        base.TickRare();

        // Accrue laying before nutrition settles: settlement can drain the
        // shared store to zero, and evaluating production against that emptied
        // pool would erase an interval the flock was really fed. Destroy uses
        // the same ordering.
        EvaluateEggProduction();
        SettleNutrition();
        EvaluateMortality();
        EvaluateDegradation();
    }

    /**
     * An unroofed cage is open to the sky and falls apart: it takes damage on a
     * fixed clock so that, from full health, it fails after about thirty days
     * for wood or steel and sixty days for any other material. A roof covering
     * every occupied cell shelters the cage and stops the damage, but damage
     * already suffered is not undone — the player must repair it. Bad weather
     * rots the exposed cage four times as fast; fair weather does not pause the
     * clock, so it still rots even when the sky is merely clear and dry.
     */
    void EvaluateDegradation()
    {
        if (Destroyed || !Spawned || Map == null || IsFullyRoofed())
        {
            return;
        }

        float exposureDays = CageDegradationMath.ExposureDays(
            CageDegradationMath.IsWoodOrSteel(Stuff?.defName));
        float damage = CageDegradationMath.DamageOverTicks(
            MaxHitPoints,
            exposureDays,
            GenTicks.TickRareInterval,
            CageDegradationMath.WeatherMultiplier(IsBadWeather()));

        degradationDamageCarry += damage;

        int whole = (int)degradationDamageCarry;
        if (whole <= 0)
        {
            return;
        }

        degradationDamageCarry -= whole;
        TakeDamage(new DamageInfo(DamageDefOf.Deterioration, whole));
    }

    /// True while the current weather is one of the game's flagged bad
    /// weathers — rain, fog, snow, a thunderstorm — which rots an unroofed cage
    /// four times as fast.
    bool IsBadWeather()
    {
        WeatherDef weather = Map?.weatherManager?.curWeather;
        return weather != null && weather.isBad;
    }

    /// True while every cell the cage occupies is under a roof. A single bare
    /// cell is enough to expose the whole cage.
    bool IsFullyRoofed()
    {
        foreach (IntVec3 cell in GenAdj.OccupiedRect(this))
        {
            if (!Map.roofGrid.Roofed(cell))
            {
                return false;
            }
        }

        return true;
    }

    /// Days left before this cage, if it stays unroofed, would fail. Used by
    /// the inspection readout so a player can see the exposure clock running.
    float DaysUntilDegradation()
    {
        float exposureDays = CageDegradationMath.ExposureDays(
            CageDegradationMath.IsWoodOrSteel(Stuff?.defName));
        return CageDegradationMath.DaysUntilFailure(
            HitPoints,
            MaxHitPoints,
            exposureDays,
            CageDegradationMath.WeatherMultiplier(IsBadWeather()));
    }

    /// Accrues exposure before nutrition settlement or population changes.
    internal void AccumulateMortality(
        int fromTick, int now, double starvingDaysAtStart, int scale)
    {
        float lifeExpectancy = ResolveLifeExpectancyYears();
        foreach (CagedChickenRecord record in chickens)
        {
            int start = CageMortalityMath.ExposureStartTick(fromTick, record.enteredAtGameTick);
            int ticks = CageTimeScaleMath.ScaleTicks(now - start, scale);
            long offsetTicks = CageTimeScaleMath.ScaleTicks((long)(start - fromTick), scale);
            record.mortalityExposure += CageMortalityMath.CombinedExposureOverTicks(
                record.BiologicalAgeTicksAt(start), lifeExpectancy,
                starvingDaysAtStart + offsetTicks / (double)CagedChickenMath.TicksPerDay,
                ticks);

            // Toxic exposure is integrated over each settlement interval too,
            // so cleaning or recovering mid-window cannot re-rate the whole
            // mortality window from its final severity.
            record.mortalityExposure += CageWasteMath.ToxicExposureOverTicks(
                toxicBuildup, ticks);
        }
    }

    /**
     * Adds the eggs laid since the last settlement. Output is a pure function
     * of elapsed time, the age-derived laying rate, and how well fed the flock
     * is, so no hen ever ticks an egg-production component of her own.
     */
    void EvaluateEggProduction()
    {
        AccrueEggProduction();

        // The box is shared across the network, so any member — even one with
        // no birds of its own — may be the one to notice a whole day's stack
        // is ready. Release after every accrual, regardless of whether this
        // tick credited new time: a batch retained by a failed placement must
        // still be retried on the first settlement, a same-tick pass, or a
        // rewound clock. New production stays gated inside accrual.
        //
        // Only one live member needs to try: the release itself sizes the stack
        // from the whole cluster's laying, sums the whole box, and re-splits the
        // remainder across every member, so having each member repeat it burned
        // a full cluster-wide laying scan per cage per rare tick to find a box
        // the first member had already emptied. Every member ticks on its own
        // rare tick, so the chosen one acts within one rare interval; if it is
        // gone, the next live member takes over on its own tick.
        IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(this);
        if (cluster.Count > 1
            && cluster[0] != this
            && cluster[0] != null
            && !cluster[0].Destroyed)
        {
            return;
        }

        ReleaseEggBatches();
    }

    /// Holds every housed hen at the age she had at the start of a stasis interval.
    internal void FreezeBiologicalAges(int intervalStart, int now)
    {
        if (chickens == null)
        {
            return;
        }

        foreach (CagedChickenRecord record in chickens)
        {
            record.enteredAtGameTick = CageStasisMath.FrozenEntryTick(
                record.enteredAtGameTick,
                intervalStart,
                now);
        }
    }

    /**
     * Advances every housed hen's biological clock by a multiple of the
     * settled interval, then rebases the record on the settled tick. Rebasing
     * keeps the next interval exact and keeps a newcomer from being charged
     * for time before she entered the cage.
     */
    internal void ScaleBiologicalAges(int intervalStart, int now, int scale)
    {
        if (chickens == null || chickens.Count == 0)
        {
            return;
        }

        foreach (CagedChickenRecord record in chickens)
        {
            int start = CageMortalityMath.ExposureStartTick(
                intervalStart, record.enteredAtGameTick);
            long ageAtStart = record.BiologicalAgeTicksAt(start);
            record.biologicalAgeTicksAtEntry = ageAtStart
                + CageTimeScaleMath.ScaleTicks((long)(now - start), scale);
            record.enteredAtGameTick = now;
        }
    }

    /// Marks the egg clock settled without crediting eggs, so a stasis interval
    /// is not laid all at once when the field drops.
    internal void ParkEggClock(int now)
    {
        eggCheckedAtTick = now;
    }

    /**
     * Credits the eggs laid since the last settlement into this cage's own box
     * without placing a stack. Accrual is independent of stack release: the
     * guards below only decide whether new output is credited, and a caller
     * that also wants to release a ready stack does so separately, so a
     * retained batch is never gated behind production guards. Separated from
     * <see cref="EvaluateEggProduction"/> so a terminal change such as
     * destruction can settle accrued output exactly once before spilling it.
     */
    void AccrueEggProduction()
    {
        int now = GenTicks.TicksAbs;
        if (eggCheckedAtTick == 0 || CagedChickenMath.IsImpossibleTick(eggCheckedAtTick, now))
        {
            // First settlement, or a corrupt marker: seed the marker without
            // crediting a bogus interval. The check is wrap-safe so a marker
            // written before the counter wrapped is still a valid past tick.
            eggCheckedAtTick = now;
            return;
        }

        int elapsed = now - eggCheckedAtTick;
        eggCheckedAtTick = now;

        // Nothing to credit for an empty cage, and no reason to resolve the
        // cluster's clock or shared feed for it: it still notices the stack
        // release in EvaluateEggProduction.
        if (elapsed <= 0 || chickens == null || chickens.Count == 0)
        {
            return;
        }

        int scale = CageNetwork.TimeScale(CageNetwork.Cluster(this));
        ApplyEggProductionElapsed(CageTimeScaleMath.ScaleTicks(elapsed, scale));
    }

    /**
     * The pure laying step, shared by the real tick and the dev simulator. It
     * only credits output; releasing a ready stack is the caller's job, so the
     * normal rare tick does not scan the cluster twice for the same accrual.
     */
    void ApplyEggProductionElapsed(int elapsed)
    {
        if (elapsed <= 0 || chickens == null || chickens.Count == 0)
        {
            return;
        }

        ApplyEggProductionElapsed(elapsed, FedTicksWithin(elapsed));
    }

    /**
     * The laying step for a caller that has already resolved the shared fed
     * interval once for the whole cluster. Crediting each member then costs
     * only that member's own laying-rate scan, instead of rescanning the
     * cluster's demand and store for every cage in the step.
     */
    void ApplyEggProductionElapsed(int elapsed, int fedTicks)
    {
        if (elapsed <= 0 || fedTicks <= 0 || chickens == null || chickens.Count == 0)
        {
            return;
        }

        // Hens in stasis do not lay. The egg clock is parked by settlement so
        // the skipped interval is not credited once the field drops.
        if (CageNetwork.StasisActive(CageNetwork.Cluster(this)))
        {
            return;
        }

        float produced = CageEggMath.EggsOverTicks(EggLayingRatePerDay, fedTicks);

        // A multi-year simulation would otherwise bury the map in egg
        // stacks; count the output instead and keep the simulation
        // purely mathematical.
        if (simulating)
        {
            debugEggsProduced += produced;
        }
        else
        {
            eggProgress += produced;
        }
    }

    /**
     * Spits out the eggs the network box has collected, one whole day's stack
     * at a time. The stack is sized to the network's combined daily laying
     * (see <see cref="EggStackSize"/>), so touching cages release a single
     * haulable stack per day rather than one small stack each. Only whole
     * stacks leave the box; the remainder stays and shows up as progress in
     * the inspection readout. If a stack cannot be placed the eggs stay held,
     * so no output is ever lost to a busy map.
     */
    void ReleaseEggBatches()
    {
        IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(this);
        int stack = CageNetwork.EggStackSize(cluster, MinEggsPerStack);
        int batches = CageEggMath.FullBatches(CageNetwork.EggProgress(cluster), stack);
        int released = 0;
        for (int i = 0; i < batches; i++)
        {
            int placed = TryReleaseEggBatch(stack);
            released += placed;
            if (placed < stack)
            {
                // Map was too crowded to place the rest of this batch; keep the
                // eggs in the box and try again on the next settlement.
                break;
            }
        }

        if (released > 0)
        {
            CageNetwork.WithdrawEggs(cluster, released);
        }
    }

    /// Releases one stack of the given size onto the map as a haulable stack.
    /// Returns how many eggs actually landed; the map may take only part of a
    /// split or merged stack. Once placed, any hauler can carry it to a
    /// stockpile like any other egg.
    int TryReleaseEggBatch(int eggs)
    {
        return TryPlaceEggStack(eggs);
    }

    /// Spills whatever whole eggs remain in the box as a smaller stack. Only
    /// used when the cage is going away, so a partial box is not lost.
    void ReleasePartialEggs()
    {
        int held = EggsHeld;
        if (held <= 0)
        {
            return;
        }

        int placed = TryPlaceEggStack(held);
        if (placed > 0)
        {
            eggProgress -= placed;
        }
    }

    /**
     * Where a released egg stack or bird lands. A standable cell the colony
     * can actually reach, so haulers are never sent to an egg on a walled-off
     * or occupied face. The eight neighbours are tried first, then a short
     * radial search.
     */
    public IntVec3 FindDropCell()
    {
        if (!Spawned || Map == null)
        {
            return Position;
        }

        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(this))
        {
            if (IsReachableDropCell(cell))
            {
                return cell;
            }
        }

        if (CellFinder.TryFindRandomCellNear(
                Position, Map, 8, IsReachableDropCell, out IntVec3 found))
        {
            return found;
        }

        return Position;
    }

    bool IsReachableDropCell(IntVec3 cell)
    {
        return cell.InBounds(Map)
            && cell.Standable(Map)
            && Map.reachability.CanReachColony(cell);
    }

    /**
     * Places up to <paramref name="eggs"/> onto the map and returns how many
     * actually landed. GenPlace can split an oversized stack or merge part of
     * one into an existing pile and still report failure, so its return value
     * alone cannot be trusted for accounting. The placedAction callback reports
     * each amount that made it onto the map; the caller deducts exactly that
     * many virtual eggs, and the rest stays in the box for the next settlement.
     */
    int TryPlaceEggStack(int eggs)
    {
        if (eggs <= 0 || !Spawned || Map == null || ChickenBatteryCageDefOf.EggChickenUnfertilized == null)
        {
            return 0;
        }

        Thing eggsThing = ThingMaker.MakeThing(ChickenBatteryCageDefOf.EggChickenUnfertilized);
        eggsThing.stackCount = eggs;
        IntVec3 cell = FindDropCell();

        int placed = 0;
        GenPlace.TryPlaceThing(
            eggsThing,
            cell,
            Map,
            ThingPlaceMode.Near,
            (thing, count) => placed += count);

        // Only the unplaced transient remainder lingers here; anything the map
        // accepted is now spawned output and must not be destroyed.
        if (!eggsThing.Destroyed && !eggsThing.Spawned)
        {
            eggsThing.Destroy();
        }

        return placed;
    }

    /// Rolls accumulated exposure coarsely, or before birds leave the cage.
    void EvaluateMortality(bool force = false)
    {
        int now = GenTicks.TicksAbs;
        if (mortalityCheckedAtTick == 0 || CagedChickenMath.IsImpossibleTick(mortalityCheckedAtTick, now))
        {
            mortalityCheckedAtTick = now;
            if (!force)
            {
                return;
            }
        }

        int elapsed = now - mortalityCheckedAtTick;
        if (!force && elapsed < MortalityEvaluationIntervalTicks)
        {
            return;
        }

        // A held flock does not die of age, hunger, or waste. Leave the
        // exposure where it is so the deferred roll happens once the field
        // drops, instead of being spent while the bank is closed.
        if (CageNetwork.StasisActive(CageNetwork.Cluster(this)))
        {
            return;
        }

        mortalityCheckedAtTick = now;
        ApplyMortalityElapsed(elapsed);
    }

    /// The pure mortality step, shared by the real tick and the dev simulator.
    void ApplyMortalityElapsed(int elapsed)
    {
        if (elapsed <= 0 || chickens == null || chickens.Count == 0)
        {
            return;
        }

        if (CageNetwork.StasisActive(CageNetwork.Cluster(this)))
        {
            return;
        }

        int died = 0;

        // Toxic exposure was folded into each bird's accumulated exposure at
        // settlement, alongside age and starvation, so this roll uses the
        // hazards the flock actually lived through rather than re-rating the
        // whole interval from the final toxicity value.
        for (int i = chickens.Count - 1; i >= 0; i--)
        {
            CagedChickenRecord record = chickens[i];
            float chance = CageMortalityMath.ChanceFromExposure(record.mortalityExposure);
            record.mortalityExposure = 0.0;

            if (!Rand.Chance(chance))
            {
                continue;
            }

            chickens.RemoveAt(i);
            if (!simulating)
            {
                DropCorpse(record);
            }
            died++;
        }

        if (died > 0)
        {
            NotifyFlockSizeChanged();
        }

        ForgetToxicBuildupIfEmpty();

        if (died == 0 || simulating)
        {
            return;
        }

        // A death can leave an unload mark with no bird left to satisfy it.
        // Prune those here so a stale mark cannot keep reporting an
        // unavailable bird, send a handler to an emptied cage, or hold a
        // request slot the survivors could still use.
        ReconcilePendingUnloads();

        // One aggregated notice per evaluation, however many birds were lost,
        // so a bad die-off never floods the message log.
        Messages.Message(
            "ChickenBatteryCage.Message.Mortality".Translate(died),
            MessageTypeDefOf.NegativeEvent,
            historical: false);
    }

    /**
     * Dev-only: advances this cage's whole cluster by the given ticks without
     * waiting for real time, so multi-year feeding, starvation, mortality, and
     * laying behaviour can be exercised in a moment. Touching cages are one
     * giant cage, so the cluster is advanced in lockstep through the same
     * shared feed pool and exposure path the real rare tick uses. Cartons are
     * counted rather than spawned and mortality notices are suppressed,
     * keeping the step mathematical and the map clean.
     */
    public void DebugSimulateTicks(int ticks)
    {
        SimulateClusterTicks(CageNetwork.Cluster(this), ticks);
    }

    /**
     * The cluster-aware simulation body. Every member ages, feeds, lays, and
     * dies against the same clock, matching <see cref="TickRare"/>'s ordering:
     * laying is credited before the shared store is drained, settlement accrues
     * age and starvation exposure for every member at once, and only then is
     * mortality rolled. Settlement is measured from the most recent member
     * settle, so the cluster is billed exactly once per step however many
     * members are advanced.
     */
    static void SimulateClusterTicks(IReadOnlyList<Building_ChickenBatteryCage> cluster, int ticks)
    {
        if (ticks <= 0 || cluster == null || cluster.Count == 0)
        {
            return;
        }

        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!cage.Destroyed)
            {
                cage.simulating = true;
                cage.debugEggsProduced = 0.0;
            }
        }

        try
        {
            int remaining = ticks;
            while (remaining > 0)
            {
                int step = remaining < MortalityEvaluationIntervalTicks
                    ? remaining
                    : MortalityEvaluationIntervalTicks;

                // Credit laying before nutrition settles, exactly as TickRare
                // does: settlement can drain the shared pool to zero, and
                // judging the interval against that emptied pool would erase
                // time the flock was really fed. The fed interval is a cluster
                // aggregate, so resolve it once for the step rather than
                // rescanning the whole cluster for every member.
                int fedTicks = CageNetwork.FedTicksWithin(cluster, step);
                foreach (Building_ChickenBatteryCage cage in cluster)
                {
                    if (!cage.Destroyed)
                    {
                        cage.ApplyEggProductionElapsed(step, fedTicks);
                    }
                }

                // One settle bills the whole cluster: it accrues every member's
                // mortality exposure and drains the shared pool exactly once.
                int now = NextSimulatedTick(cluster, step);
                CageNetwork.SettleCluster(cluster, now);

                foreach (Building_ChickenBatteryCage cage in cluster)
                {
                    if (cage.Destroyed)
                    {
                        continue;
                    }

                    cage.ApplyMortalityElapsed(step);
                    cage.simulationOffsetTicks += step;
                }

                remaining -= step;
            }
        }
        finally
        {
            foreach (Building_ChickenBatteryCage cage in cluster)
            {
                if (!cage.Destroyed)
                {
                    cage.simulating = false;
                    // Drop the simulated clock. A lingering offset would age the
                    // flock into the future during ordinary play and make the
                    // next run bill the whole previous span again.
                    cage.simulationOffsetTicks = 0;
                }
            }
        }

        double eggs = 0.0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            eggs += cage.debugEggsProduced;
        }

        Log.Message(string.Format(
            "[ChickenBatteryCage] Simulated {0} days: {1} birds left, {2} eggs produced.",
            ticks / (float)CagedChickenMath.TicksPerDay,
            CageNetwork.ChickenCount(cluster),
            (long)eggs));
    }

    /// One step's absolute tick, including the run's shared developer-simulation
    /// offset. Every live member carries the same offset, so the first live one
    /// names the cluster's simulated present.
    static int NextSimulatedTick(IReadOnlyList<Building_ChickenBatteryCage> cluster, int step)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!cage.Destroyed)
            {
                return cage.NowTick + step;
            }
        }

        return GenTicks.TicksAbs + step;
    }

    /// Dev-only: simulates whole game days across every cluster on the map.
    public static void DebugSimulateAllCages(Map map, int days)
    {
        if (map == null || days <= 0)
        {
            return;
        }

        int ticks = days * CagedChickenMath.TicksPerDay;
        var simulated = new HashSet<Building_ChickenBatteryCage>();
        foreach (Building_ChickenBatteryCage cage in CageNetwork.Cages(map))
        {
            if (simulated.Contains(cage))
            {
                continue;
            }

            IReadOnlyList<Building_ChickenBatteryCage> cluster = CageNetwork.Cluster(cage);
            foreach (Building_ChickenBatteryCage member in cluster)
            {
                simulated.Add(member);
            }

            SimulateClusterTicks(cluster, ticks);
        }
    }

    /// Materializes a freshly dead chicken from her record and drops the body
    /// on the ground outside the cage, so a virtual flock still leaves real
    /// corpses behind. Failed generation or placement is handed to the map's
    /// recovery component, which retries without reviving the dead bird.
    void DropCorpse(CagedChickenRecord record)
    {
        if (!Spawned || Map == null)
        {
            return;
        }

        // The def declares no fixed interaction spot, so InteractionCell is
        // resolved at runtime to a standable cell beside the cage (or the
        // cage's own cell). That keeps corpses off the footprint without a
        // hard-coded offset blocking odd-shaped cage networks.
        IntVec3 near = InteractionCell.IsValid ? InteractionCell : Position;
        int diedAtTick = GenTicks.TicksAbs;
        Corpse corpse = CageChickenFactory.GenerateCorpse(record, Map, diedAtTick);
        if (corpse != null && GenPlace.TryPlaceThing(corpse, near, Map, ThingPlaceMode.Near))
        {
            return;
        }

        Map.GetComponent<MapComponent_CagedChickenRescue>().PreserveCorpse(
            record, corpse, near, diedAtTick);
    }

    /**
     * Reconciles the unload queue with the surviving flock after one or more
     * deaths or releases. Every mark holds its record directly, so a mark
     * whose bird is no longer housed is dropped before any capacity test, and
     * a dead bird cannot crowd out a living one's mark.
     */
    void ReconcilePendingUnloads()
    {
        CageUnloadMath.Reconcile(pendingUnloads, chickens);
    }
}
