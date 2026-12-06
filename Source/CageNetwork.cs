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
using RimWorld;
using Verse;

namespace BetterRimworlds.ChickenBatteryCage;

/**
 * The flock-level view of the battery cages on a map.
 *
 * Players never micromanage individual cages. Cages that touch — sharing an
 * edge or a corner — form one cluster that behaves as a single giant cage:
 * they report one shared hen count, one shared picker window, one shared feed
 * pool, and one shared set of toggle gizmos. Clusters that do not touch are
 * independent, so a player can run several separate houses.
 *
 * Each cage still owns its own persisted records and feed store; this class
 * discovers the clusters, aggregates them on read, and routes the writes that
 * have to be shared (settling feed, refill requests, toggles, unload marks)
 * back across the members.
 */
public static class CageNetwork
{
    /// How long a discovered cluster layout is reused before being rescanned.
    /// Adjacency rarely changes, so this is coarse on purpose: the expensive
    /// flood fill runs a few times a second at most, not per gizmo.
    const int ClusterCacheTicks = 250;

    static readonly Dictionary<Map, Dictionary<Building_ChickenBatteryCage, List<Building_ChickenBatteryCage>>>
        clusterCache = new Dictionary<Map, Dictionary<Building_ChickenBatteryCage, List<Building_ChickenBatteryCage>>>();

    static readonly Dictionary<Map, int> clusterCacheTick = new Dictionary<Map, int>();

    /// Cached cleaning verdict per cluster. Every member of a cluster shares one
    /// list instance, so a work scan across a packed network measures the pooled
    /// waste and flock once instead of once per member. Entries are dropped
    /// whenever the layout, the pooled waste, or the flock size changes.
    static readonly Dictionary<Map, Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, CageWasteMath.CleaningStatus>>
        cleaningStatusCache = new Dictionary<Map, Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, CageWasteMath.CleaningStatus>>();

    /// Cached time-field membership per cluster. Finding the generators means
    /// walking twelve neighbouring cells for every member, and
    /// <see cref="TimeScale"/> is asked several times per cage per rare tick
    /// (egg accrual, stasis checks, settlement, inspection), so repeating that
    /// scan made it the hot spot of the whole mod. The membership is tied to
    /// the same layout window as the clusters and is dropped whenever a cage or
    /// generator is built, removed, or the layout is rebuilt. Each generator's
    /// power and dial are still read live, so a breakdown or a flicked switch
    /// takes effect at once.
    static readonly Dictionary<Map, Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, List<Building_ChickenStasisGenerator>>>
        generatorCache = new Dictionary<Map, Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, List<Building_ChickenStasisGenerator>>>();

    static readonly List<Building_ChickenBatteryCage> emptyCluster = new List<Building_ChickenBatteryCage>();

    static readonly List<Building_ChickenStasisGenerator> emptyGenerators = new List<Building_ChickenStasisGenerator>();

    /// Every battery cage on the map, regardless of adjacency. Used by the
    /// developer tools and profiler, which deliberately span the whole map.
    public static IEnumerable<Building_ChickenBatteryCage> Cages(Map map)
    {
        if (map == null)
        {
            yield break;
        }

        foreach (Building_ChickenBatteryCage cage in map.listerBuildings.AllBuildingsColonistOfClass<Building_ChickenBatteryCage>())
        {
            yield return cage;
        }
    }

    /// True while the building is still a live member of a cluster.
    static bool Alive(Building_ChickenBatteryCage cage)
    {
        return cage != null && !cage.Destroyed;
    }

    /**
     * Every cage connected to <paramref name="reference"/> by touching,
     * including the reference itself. The result is a cached, read-only view;
     * callers must not mutate it. A destroyed or mapless cage resolves to a
     * singleton so a caller never receives an empty cluster for itself.
     */
    public static IReadOnlyList<Building_ChickenBatteryCage> Cluster(Building_ChickenBatteryCage reference)
    {
        if (reference == null)
        {
            return emptyCluster;
        }

        Map map = reference.Map;
        if (map == null)
        {
            return new List<Building_ChickenBatteryCage> { reference };
        }

        int now = GenTicks.TicksAbs;
        if (!clusterCacheTick.TryGetValue(map, out int cachedAt)
            || CagedChickenMath.IsFutureTick(cachedAt, now)
            || now - cachedAt >= ClusterCacheTicks)
        {
            RebuildClusters(map, now);
        }

        if (clusterCache.TryGetValue(map, out var byCage)
            && byCage.TryGetValue(reference, out var cluster))
        {
            return cluster;
        }

        return new List<Building_ChickenBatteryCage> { reference };
    }

    /**
     * The clock multiplier a powered generator imposes on the cluster.
     *
     * No powered generator means ordinary game time. When several generators
     * touch one network they do not stack: the fastest field wins, which lets
     * any one machine raise the whole house without the others fighting it.
     */
    public static int TimeScale(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        if (cluster == null || cluster.Count == 0)
        {
            return CageTimeScaleMath.NormalScale;
        }

        bool any = false;
        int scale = CageTimeScaleMath.MinScale;
        foreach (Building_ChickenStasisGenerator generator in GeneratorsTouching(cluster))
        {
            if (!generator.IsFieldOn)
            {
                continue;
            }

            any = true;
            int candidate = generator.TimeScale;
            if (candidate > scale)
            {
                scale = candidate;
            }
        }

        return any ? scale : CageTimeScaleMath.NormalScale;
    }

    /**
     * The stasis generators that touch any member of the cluster. Discovered
     * once per cluster layout rather than on every <see cref="TimeScale"/> call;
     * a generator that can reach two members by a corner is listed once.
     */
    static List<Building_ChickenStasisGenerator> GeneratorsTouching(
        IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        Map map = cluster[0]?.Map;
        if (map == null)
        {
            for (int i = 1; i < cluster.Count; i++)
            {
                Building_ChickenBatteryCage cage = cluster[i];
                if (cage != null && !cage.Destroyed && cage.Map != null)
                {
                    map = cage.Map;
                    break;
                }
            }
        }

        if (map == null)
        {
            return emptyGenerators;
        }

        if (generatorCache.TryGetValue(map, out var byCluster)
            && byCluster.TryGetValue(cluster, out List<Building_ChickenStasisGenerator> cached))
        {
            return cached;
        }

        var found = new List<Building_ChickenStasisGenerator>();
        var seen = new HashSet<Building_ChickenStasisGenerator>();
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage) || cage.Map == null)
            {
                continue;
            }

            foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(cage))
            {
                if (!cell.InBounds(map))
                {
                    continue;
                }

                foreach (Thing thing in cell.GetThingList(map))
                {
                    if (thing is Building_ChickenStasisGenerator generator
                        && !generator.Destroyed
                        && seen.Add(generator))
                    {
                        found.Add(generator);
                    }
                }
            }
        }

        if (!generatorCache.TryGetValue(map, out byCluster))
        {
            byCluster = new Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, List<Building_ChickenStasisGenerator>>();
            generatorCache[map] = byCluster;
        }

        byCluster[cluster] = found;
        return found;
    }

    /**
     * True when a powered generator set to 0x touches any cage in the cluster.
     * One generator holds the whole connected network: every hen stops aging,
     * eating, laying, and producing waste until the field drops.
     */
    public static bool StasisActive(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return TimeScale(cluster) == CageTimeScaleMath.StasisScale;
    }

    /**
     * Settles every connected network this generator touches at the old clock
     * before its dial moves. A generator can touch more than one network by a
     * corner, so each distinct cluster is billed exactly once.
     */
    public static void SettleAttachedNetworks(Building_ChickenStasisGenerator generator)
    {
        if (generator == null || !generator.Spawned || generator.Map == null)
        {
            return;
        }

        int now = GenTicks.TicksAbs;
        var settled = new HashSet<Building_ChickenBatteryCage>();
        foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(generator))
        {
            if (!cell.InBounds(generator.Map))
            {
                continue;
            }

            foreach (Thing thing in cell.GetThingList(generator.Map))
            {
                if (!(thing is Building_ChickenBatteryCage cage)
                    || cage.Destroyed
                    || settled.Contains(cage))
                {
                    continue;
                }

                IReadOnlyList<Building_ChickenBatteryCage> cluster = Cluster(cage);
                SettleCluster(cluster, now);
                foreach (Building_ChickenBatteryCage member in cluster)
                {
                    if (Alive(member))
                    {
                        settled.Add(member);
                        member.SettleEggProduction();
                    }
                }
            }
        }
    }

    /**
     * Floods the map's cages into connected components once, so every later
     * lookup is a dictionary hit instead of a fresh adjacency scan.
     */
    static void RebuildClusters(Map map, int now)
    {
        PruneDeadMaps();

        // The rebuild replaces every cluster instance, so verdicts and
        // generator lists remembered against the old instances go with them.
        cleaningStatusCache.Remove(map);
        generatorCache.Remove(map);

        var byCage = new Dictionary<Building_ChickenBatteryCage, List<Building_ChickenBatteryCage>>();
        var all = new List<Building_ChickenBatteryCage>(Cages(map));
        var assigned = new HashSet<Building_ChickenBatteryCage>();
        var queue = new Queue<Building_ChickenBatteryCage>();

        foreach (Building_ChickenBatteryCage start in all)
        {
            if (assigned.Contains(start))
            {
                continue;
            }

            var component = new List<Building_ChickenBatteryCage>();
            queue.Clear();
            queue.Enqueue(start);
            assigned.Add(start);

            while (queue.Count > 0)
            {
                Building_ChickenBatteryCage cage = queue.Dequeue();
                component.Add(cage);

                foreach (IntVec3 cell in GenAdj.CellsAdjacent8Way(cage))
                {
                    if (!cell.InBounds(map))
                    {
                        continue;
                    }

                    foreach (Thing thing in cell.GetThingList(map))
                    {
                        if (thing is Building_ChickenBatteryCage other
                            && !assigned.Contains(other))
                        {
                            assigned.Add(other);
                            queue.Enqueue(other);
                        }
                    }
                }
            }

            foreach (Building_ChickenBatteryCage cage in component)
            {
                byCage[cage] = component;
            }
        }

        clusterCache[map] = byCage;
        clusterCacheTick[map] = now;
    }

    /// Drops the cached cluster layout for a map, so a cage just built or
    /// removed is reflected at once instead of after the cache window.
    public static void Invalidate(Map map)
    {
        if (map == null)
        {
            return;
        }

        clusterCache.Remove(map);
        clusterCacheTick.Remove(map);
        cleaningStatusCache.Remove(map);
        generatorCache.Remove(map);
    }

    /**
     * Drops a map's remembered cleaning verdicts. Every change to a cluster's
     * pooled waste or flock size must call this, or the work giver acts on a
     * stale answer until the layout cache expires.
     */
    public static void InvalidateCleaning(Map map)
    {
        if (map == null)
        {
            return;
        }

        cleaningStatusCache.Remove(map);
    }

    /// Drops a cluster's remembered verdict through whichever member still
    /// knows its map, for callers that only hold the cluster itself.
    static void InvalidateCleaning(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        if (cluster == null)
        {
            return;
        }

        for (int i = 0; i < cluster.Count; i++)
        {
            Map map = cluster[i]?.Map;
            if (map != null)
            {
                InvalidateCleaning(map);
                return;
            }
        }
    }

    /// Drops cluster caches for maps that have gone away, so static state does
    /// not accumulate across saves and new games.
    static void PruneDeadMaps()
    {
        if (clusterCache.Count == 0)
        {
            return;
        }

        List<Map> stale = null;
        foreach (Map map in clusterCache.Keys)
        {
            if (!Find.Maps.Contains(map))
            {
                (stale ??= new List<Map>()).Add(map);
            }
        }

        if (stale == null)
        {
            return;
        }

        foreach (Map map in stale)
        {
            clusterCache.Remove(map);
            clusterCacheTick.Remove(map);
            cleaningStatusCache.Remove(map);
            generatorCache.Remove(map);
        }
    }

    // ---- Aggregates over one cluster -------------------------------------

    public static int TotalCapacity(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int total = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += Building_ChickenBatteryCage.ChickenCapacity;
            }
        }
        return total;
    }

    public static int ChickenCount(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int total = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.ChickenCount;
            }
        }
        return total;
    }

    public static int PendingUnloadCount(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int total = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.PendingUnloadCount;
            }
        }
        return total;
    }

    public static bool HasPendingUnload(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return PendingUnloadCount(cluster) > 0;
    }

    public static float LayingRatePerDay(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.EggLayingRatePerDay;
            }
        }
        return total;
    }

    /// The number of eggs in one released stack: a whole day of the network's
    /// combined laying, floored to whole eggs and never below
    /// <paramref name="minimum"/>. Every member of a cluster reports the same
    /// size because the box they fill is shared.
    public static int EggStackSize(IReadOnlyList<Building_ChickenBatteryCage> cluster, int minimum)
    {
        return CageEggMath.EggsPerStack(LayingRatePerDay(cluster), minimum);
    }

    // ---- The shared feed pool --------------------------------------------

    /// Feed held across the whole cluster, treated as one pool.
    public static float StoredNutrition(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.StoredNutrition;
            }
        }
        return total;
    }

    /// Summed daily demand of every live member of the cluster, since the feed
    /// store — and therefore the fed interval — is shared.
    public static float DemandPerDay(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.NutritionDemandPerDay;
            }
        }
        return total;
    }

    /**
     * How many ticks of an elapsed interval the flock was actually fed.
     *
     * Laying is gated by access to feed, and the store is shared across the
     * cluster, so an interval only earns eggs up to the point the pooled store
     * covers the whole flock's demand. A store that runs dry partway through
     * the interval stops earning there, instead of paying for the whole span.
     * Returns the whole interval when feed is ample (or the flock has no
     * demand).
     *
     * The result is a cluster aggregate, identical for every member. A caller
     * crediting a whole cluster for one interval must resolve it once here
     * rather than rescanning the cluster per cage.
     */
    public static int FedTicksWithin(IReadOnlyList<Building_ChickenBatteryCage> cluster, int elapsed)
    {
        float demandPerDay = DemandPerDay(cluster);
        if (demandPerDay <= 0f)
        {
            return elapsed;
        }

        float stored = StoredNutrition(cluster);
        if (stored <= 0f)
        {
            return 0;
        }

        double fedDays = stored / demandPerDay;
        long covered = (long)(fedDays * CagedChickenMath.TicksPerDay);
        if (covered >= elapsed)
        {
            return elapsed;
        }

        return (int)covered;
    }

    /// Combined storage of every member, so a cluster buffers more feed than
    /// any single cage without changing the per-cage capacity rule.
    public static float NutritionCapacity(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.NutritionCapacity;
            }
        }
        return total;
    }

    public static float NutritionSpace(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float stored = StoredNutrition(cluster);
        float capacity = NutritionCapacity(cluster);
        return stored >= capacity ? 0f : capacity - stored;
    }

    /// Longest any member has gone without feed. Members settle together, so
    /// this is normally the single shared starvation clock.
    public static float StarvingDays(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int worst = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage) && cage.StarvingTicks > worst)
            {
                worst = cage.StarvingTicks;
            }
        }
        return worst / (float)CagedChickenMath.TicksPerDay;
    }

    public static CageNutritionState NutritionState(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CageNutritionMath.Classify(
            StoredNutrition(cluster),
            ChickenCount(cluster),
            CageNutritionMath.DefaultNutritionPerChickenPerDay,
            StarvingDays(cluster));
    }

    public static int EggsHeld(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int total = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.EggsHeld;
            }
        }
        return total;
    }

    public static float EggProgress(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.EggProgress;
            }
        }
        return total;
    }

    /**
     * Removes <paramref name="amount"/> of eggs from the cluster's shared box
     * after a stack has been placed. Survivors scale their own fractional
     * progress down in proportion, so the remainder is spread across the
     * network rather than stranded on the cage that happened to place the
     * stack. The amount is clamped so the box never goes negative.
     */
    public static void WithdrawEggs(IReadOnlyList<Building_ChickenBatteryCage> cluster, float amount)
    {
        if (amount <= 0f)
        {
            return;
        }

        int count = cluster.Count;
        var stored = new float[count];
        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            stored[i] = Alive(cluster[i]) ? cluster[i].EggProgress : 0f;
        }

        float remaining = EggProgress(cluster) - amount;
        if (remaining < 0f)
        {
            remaining = 0f;
        }

        CageClusterMath.ScaleToTotal(remaining, stored, result);

        for (int i = 0; i < count; i++)
        {
            if (Alive(cluster[i]))
            {
                cluster[i].SetEggProgress(result[i]);
            }
        }
    }

    /**
     * Settles the whole cluster's feed once, however many members ask. The
     * elapsed time is measured from the most recent settle by any member, so
     * the first member to tick does the work and the rest see no time pass.
     * Accrues each bird's mortality exposure before writing the shared
     * starving clock and per-member stores.
     * Every live member contributes its birds' demand; the cage runs whether
     * or not it is roofed.
     * A powered time-field generator attached to the cluster multiplies that
     * work: 0x freezes it completely, while 1x is ordinary time and higher
     * settings bill age, feed, eggs, waste, and toxic buildup on the same
     * accelerated clock.
     */
    public static void SettleCluster(IReadOnlyList<Building_ChickenBatteryCage> cluster, int now)
    {
        int last = 0;
        bool anySettled = false;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            // Compare with a wrapping subtraction so the most recent settle is
            // found correctly after the game-tick counter wraps negative.
            int settledAt = cage.NutritionSettledAtTick;
            if (!anySettled || CagedChickenMath.IsAfter(settledAt, last))
            {
                last = settledAt;
                anySettled = true;
            }
        }

        if (!anySettled || last == 0 || CagedChickenMath.IsImpossibleTick(last, now))
        {
            SetSettledAt(cluster, now);
            return;
        }

        int elapsed = now - last;
        SetSettledAt(cluster, now);
        if (elapsed <= 0)
        {
            return;
        }

        // The developer simulator drives its own temporary clock. Applying the
        // field's multiplier on top of that would rewrite entry ticks against a
        // clock that is about to be discarded, so a running field is treated as
        // ordinary time there. Stasis still wins: it has no time to scale.
        bool simulating = AnySimulating(cluster);
        int scale = TimeScale(cluster);
        if (simulating && scale > CageTimeScaleMath.StasisScale)
        {
            scale = CageTimeScaleMath.NormalScale;
        }

        // The field is at 0x for this whole interval. Hold every hen at the age
        // she had when the interval began, and do not bill feed, eggs, manure,
        // or toxic buildup. The developer simulator must not rewrite entry
        // ticks: it previews on a temporary clock and then discards that clock.
        if (scale == CageTimeScaleMath.StasisScale)
        {
            if (!simulating)
            {
                foreach (Building_ChickenBatteryCage cage in cluster)
                {
                    if (Alive(cage))
                    {
                        cage.FreezeBiologicalAges(last, now);
                        cage.ParkEggClock(now);
                    }
                }
            }

            return;
        }

        int scaledElapsed = CageTimeScaleMath.ScaleTicks(elapsed, scale);
        if (scaledElapsed <= 0)
        {
            return;
        }

        float stored = StoredNutrition(cluster);
        int birds = ChickenCount(cluster);

        // Waste is read before it accrues so the toxicity step integrates from
        // the density the flock actually began the interval with.
        float wasteAtStart = WastePacks(cluster);

        // A negative starting duration represents the feed still available.
        // Once that duration reaches zero, the empty-store clock begins.
        double starvingDaysAtStart = CageMortalityMath.StarvingDaysAtStart(
            WorstStarvingTicks(cluster), stored, birds,
            CageNutritionMath.DefaultNutritionPerChickenPerDay);

        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.AccumulateMortality(last, now, starvingDaysAtStart, scale);
            }
        }

        int starving = CageNutritionMath.StarvingTicksAfter(
            WorstStarvingTicks(cluster),
            stored,
            birds,
            CageNutritionMath.DefaultNutritionPerChickenPerDay,
            scaledElapsed);

        float remaining = CageNutritionMath.RemainingAfter(
            stored,
            birds,
            CageNutritionMath.DefaultNutritionPerChickenPerDay,
            scaledElapsed);

        WriteNutrition(cluster, remaining, starving);

        // Manure is billed to each cage's own flock over the same elapsed
        // interval, so a member is never counted twice, and the flock's virtual
        // Toxic Buildup is advanced from the pooled waste density. The daily
        // production roll is seeded from the cluster, so every member gets the
        // same rate and the cluster moves as one flock.
        AccrueManure(cluster, last, scaledElapsed);
        UpdateToxicBuildup(cluster, wasteAtStart, birds, scaledElapsed);

        // Fast-forward also moves the birds' biological clocks. Rebase each
        // record at the settled tick so the next interval starts from the age
        // the flock actually reached, and a mid-interval newcomer is never
        // charged for time before she was caged.
        if (!simulating && scale != CageTimeScaleMath.NormalScale)
        {
            foreach (Building_ChickenBatteryCage cage in cluster)
            {
                if (Alive(cage))
                {
                    cage.ScaleBiologicalAges(last, now, scale);
                }
            }
        }
    }

    static bool AnySimulating(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage) && cage.IsSimulating)
            {
                return true;
            }
        }

        return false;
    }

    static int WorstStarvingTicks(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        int worst = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage) && cage.StarvingTicks > worst)
            {
                worst = cage.StarvingTicks;
            }
        }
        return worst;
    }

    static void SetSettledAt(IReadOnlyList<Building_ChickenBatteryCage> cluster, int now)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.NutritionSettledAtTick = now;
            }
        }
    }

    /**
     * Adds feed to the cluster's shared pool, refusing anything over the
     * combined capacity, and spreads the result across the members. Returns
     * how much was actually accepted.
     */
    public static float AddNutrition(IReadOnlyList<Building_ChickenBatteryCage> cluster, float amount)
    {
        if (amount <= 0f)
        {
            return 0f;
        }

        // Preserve mortality exposure before incoming feed resets starvation.
        SettleCluster(cluster, GenTicks.TicksAbs);

        float space = NutritionSpace(cluster);
        if (space <= 0f)
        {
            return 0f;
        }

        float accepted = amount < space ? amount : space;
        WriteStored(cluster, StoredNutrition(cluster) + accepted);
        ClearStarving(cluster);
        return accepted;
    }

    /// Clears the cluster's refill request so haulers stop topping up a pool
    /// that is effectively full. The low-water mark re-arms it on the next dip.
    public static void ClearFeedRequest(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.FeedTopUpRequested = false;
            }
        }
    }

    /// Feed has arrived, so the flock is no longer starving. Restart the shared
    /// clock instead of carrying the old deficit into the next settlement.
    static void ClearStarving(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.StarvingTicks = 0;
            }
        }
    }

    /// Spreads an aggregate store over the members' own stores, leaving each
    /// member's starvation clock untouched.
    static void WriteStored(IReadOnlyList<Building_ChickenBatteryCage> cluster, float totalStored)
    {
        int count = cluster.Count;
        if (count == 0)
        {
            return;
        }

        var capacities = new float[count];
        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            capacities[i] = Alive(cluster[i]) ? cluster[i].NutritionCapacity : 0f;
        }

        CageClusterMath.Distribute(totalStored, capacities, result);

        for (int i = 0; i < count; i++)
        {
            if (Alive(cluster[i]))
            {
                cluster[i].SetStoredNutrition(result[i]);
            }
        }
    }

    /// Spreads both the store and the shared starvation clock.
    static void WriteNutrition(IReadOnlyList<Building_ChickenBatteryCage> cluster, float totalStored, int starvingTicks)
    {
        WriteStored(cluster, totalStored);

        // Refill hysteresis: once the pool dips below the low-water mark the
        // cluster keeps asking for feed until it is full, so haulers make one
        // burst of deliveries instead of trickling in every time a unit is
        // eaten. The request is written to every member so each can answer the
        // feeding work giver from its own cheap persisted flag.
        float capacity = NutritionCapacity(cluster);
        bool requested = FeedTopUpRequested(cluster);
        if (capacity <= 0f || totalStored >= capacity)
        {
            requested = false;
        }
        else if (totalStored < capacity * Building_ChickenBatteryCage.FeedLowWaterFraction)
        {
            requested = true;
        }

        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.StarvingTicks = starvingTicks;
                cage.FeedTopUpRequested = requested;
            }
        }
    }

    // ---- Manure, cleaning, and virtual Toxic Buildup ---------------------

    /// Pack-equivalents of manure pooled across the whole cluster.
    public static float WastePacks(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float total = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                total += cage.WastePacks;
            }
        }
        return total;
    }

    /// The waste gauge's full mark for the cluster, scaled to the flock size.
    public static float WasteCapacity(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CageWasteMath.CapacityPacks(ChickenCount(cluster));
    }

    /// Pack-equivalents at which a cleaner is asked to visit the cluster. This
    /// is now a reference daily output for the inspect panel; the actual visit
    /// is scheduled by the 24-hour countdown.
    public static float CleaningThresholdPacks(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CageWasteMath.CleaningThresholdPacks(ChickenCount(cluster));
    }

    /// The oldest cleaning tick among the cluster's live members. Because every
    /// service stamps the whole cluster, the members normally agree; when a
    /// cage joins with an older clock, the cluster does not escape the cleaning
    /// it already owed.
    public static int CleanedAtTick(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        bool any = false;
        int oldest = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            if (!any || CagedChickenMath.IsAfter(oldest, cage.CleanedAtTick))
            {
                oldest = cage.CleanedAtTick;
                any = true;
            }
        }

        return oldest;
    }

    /// Ticks elapsed since the cluster was last cleaned, clamped at zero for a
    /// future-dated or corrupt marker.
    public static int TicksSinceCleaning(IReadOnlyList<Building_ChickenBatteryCage> cluster, int now)
    {
        if (cluster == null || cluster.Count == 0)
        {
            return 0;
        }

        int elapsed = now - CleanedAtTick(cluster);
        return elapsed < 0 ? 0 : elapsed;
    }

    /// Stamps the whole cluster as cleaned, restarting the 24-hour countdown.
    public static void MarkCleaned(IReadOnlyList<Building_ChickenBatteryCage> cluster, int now)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.CleanedAtTickValue = now;
            }
        }

        InvalidateCleaning(cluster);
    }

    /// The highest virtual Toxic Buildup severity any member carries. Members
    /// are kept in step, so this is the flock's severity.
    public static float ToxicBuildup(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float worst = 0f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage) && cage.ToxicBuildup > worst)
            {
                worst = cage.ToxicBuildup;
            }
        }
        return worst;
    }

    /// How dirty the cluster is, for the work giver and the inspection readout.
    public static CageWasteMath.CleaningStatus CleaningStatus(
        IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CageWasteMath.ClassifyCleaning(
            WastePacks(cluster),
            ChickenCount(cluster),
            TicksSinceCleaning(cluster, GenTicks.TicksAbs));
    }

    /**
     * The cluster's cleaning verdict, remembered per layout so a work scan
     * across a packed network measures the pooled waste and flock once instead
     * of once per member.
     *
     * Callers must pass a <see cref="Cluster"/> result: that is the one instance
     * every member of the cluster receives, and it is the cache key. The entry
     * is dropped when the layout is rebuilt or the pooled waste or flock size
     * changes, so a stale verdict is never served.
     */
    public static CageWasteMath.CleaningStatus CleaningStatus(
        Map map,
        IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        if (map == null || cluster == null || cluster.Count == 0)
        {
            return CageWasteMath.CleaningStatus.Clean;
        }

        if (cleaningStatusCache.TryGetValue(map, out var byCluster)
            && byCluster.TryGetValue(cluster, out CageWasteMath.CleaningStatus cached))
        {
            return cached;
        }

        CageWasteMath.CleaningStatus status = CleaningStatus(cluster);
        if (!cleaningStatusCache.TryGetValue(map, out byCluster))
        {
            byCluster = new Dictionary<IReadOnlyList<Building_ChickenBatteryCage>, CageWasteMath.CleaningStatus>();
            cleaningStatusCache[map] = byCluster;
        }

        byCluster[cluster] = status;
        return status;
    }

    public static bool NeedsCleaning(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CleaningStatus(cluster) != CageWasteMath.CleaningStatus.Clean;
    }

    /// Cached form of <see cref="NeedsCleaning(IReadOnlyList{Building_ChickenBatteryCage})"/>
    /// for callers that hold the cage's map.
    public static bool NeedsCleaning(
        Map map,
        IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        return CleaningStatus(map, cluster) != CageWasteMath.CleaningStatus.Clean;
    }

    /**
     * Removes <paramref name="amount"/> of manure from the cluster after a
     * cleaning. Survivors scale their own stored waste down in proportion, so
     * the fractional remainder is spread across the network rather than
     * stranded on one member, exactly as the egg box is withdrawn.
     */
    public static void WithdrawWaste(IReadOnlyList<Building_ChickenBatteryCage> cluster, float amount)
    {
        if (amount <= 0f)
        {
            return;
        }

        int count = cluster.Count;
        var stored = new float[count];
        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            stored[i] = Alive(cluster[i]) ? cluster[i].WastePacks : 0f;
        }

        float remaining = WastePacks(cluster) - amount;
        if (remaining < 0f)
        {
            remaining = 0f;
        }

        CageClusterMath.ScaleToTotal(remaining, stored, result);

        for (int i = 0; i < count; i++)
        {
            if (Alive(cluster[i]))
            {
                cluster[i].WastePacksValue = result[i];
            }
        }
    }

    /// Bills each member's own flock for the elapsed interval. A cage with no
    /// birds accrues nothing, so summing the members is never double counting.
    static void AccrueManure(IReadOnlyList<Building_ChickenBatteryCage> cluster, int startTick, int elapsed)
    {
        uint seed = ManureSeed(cluster);
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.AccrueManure(startTick, elapsed, seed);
            }
        }

        InvalidateCleaning(cluster);
    }

    /// A stable identity for the cluster's daily production roll. The lowest
    /// live thing ID is used so every member agrees and the choice survives a
    /// reload even if the cluster list is rebuilt.
    static uint ManureSeed(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        bool any = false;
        int best = 0;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            if (!any || cage.thingIDNumber < best)
            {
                best = cage.thingIDNumber;
                any = true;
            }
        }

        return any ? (uint)best : 0u;
    }

    /// Advances the flock's virtual Toxic Buildup from the pooled density and
    /// writes the single result back to every member, the same way the shared
    /// starvation clock is mirrored.
    static void UpdateToxicBuildup(
        IReadOnlyList<Building_ChickenBatteryCage> cluster,
        float wasteAtStart,
        int birds,
        int elapsed)
    {
        if (elapsed <= 0)
        {
            return;
        }

        float current = ToxicBuildup(cluster);
        float updated = CageWasteMath.ToxicBuildupAfter(
            current,
            wasteAtStart,
            birds,
            elapsed,
            CageWasteMath.LethalSeverity);

        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.ToxicBuildupValue = updated;
            }
        }
    }

    /// True while any member still carries an outstanding refill request.
    static bool FeedTopUpRequested(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage) && cage.FeedTopUpRequested)
            {
                return true;
            }
        }
        return false;
    }

    // ---- Toggles, marks, and routing -------------------------------------

    /// True only when every cage in the cluster allows feeding; the toggle reads
    /// this so a partially disabled cluster shows as off.
    // When networks join, retain the strictest admission policy.
    public static float MaximumIntakeAgeYears(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        float maximum = -1f;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            float value = cage.MaximumIntakeAgeYears;
            if (value >= 0f && (maximum < 0f || value < maximum))
            {
                maximum = value;
            }
        }
        return maximum;
    }

    public static void SetMaximumIntakeAgeYears(IReadOnlyList<Building_ChickenBatteryCage> cluster, float years)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            cage.SetMaximumIntakeAgeYears(years);
        }
    }

    public static bool FeedAllowed(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        bool any = false;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            any = true;
            if (!cage.FeedAllowed)
            {
                return false;
            }
        }
        return any;
    }

    public static void SetFeedAllowed(IReadOnlyList<Building_ChickenBatteryCage> cluster, bool allowed)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.SetFeedAllowed(allowed);
            }
        }
    }

    /// The feed selector shared by a cluster. Like the feed store, the choice
    /// belongs to the whole network, so one stable member (lowest thing ID)
    /// holds the effective list and every food check reads it.
    public static ThingFilter FeedFilter(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        Building_ChickenBatteryCage leader = null;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            if (leader == null || cage.thingIDNumber < leader.thingIDNumber)
            {
                leader = cage;
            }
        }

        return leader?.FeedFilter;
    }

    /// Copies the cluster's effective selector onto every member. Called when a
    /// cage joins and before one leaves, so a cage that outlives the leader
    /// keeps the player's choice.
    public static void CopyFeedFilterAcross(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        ThingFilter source = FeedFilter(cluster);
        if (source == null)
        {
            return;
        }

        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.CopyFeedFilterFrom(source);
            }
        }
    }

    /// True only when every cage in the cluster has its pen system on; the
    /// gizmo reads this so a partial cluster shows as off.
    public static bool PenSystemEnabled(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        bool any = false;
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (!Alive(cage))
            {
                continue;
            }

            any = true;
            if (!cage.PenSystemEnabled)
            {
                return false;
            }
        }
        return any;
    }

    public static void SetPenSystemEnabled(IReadOnlyList<Building_ChickenBatteryCage> cluster, bool enabled)
    {
        foreach (Building_ChickenBatteryCage cage in cluster)
        {
            if (Alive(cage))
            {
                cage.SetPenSystemEnabled(enabled);
            }
        }
    }

    /**
     * Cuts off automatic intake for every live member of a cluster that just
     * put live birds back on the map, so handlers do not rope the freed
     * chickens straight back into a cage. The player turns intake back on with
     * the "Pen system" gizmo. Every live-release path funnels through here:
     * manual unloads, cage destruction, and the deferred rescue releases.
     *
     * Only the releasing cluster is affected. If that network is gone and an
     * unrelated cage is still accepting, the freed bird can still be roped
     * there; that is a deliberate limit of a cluster-level cutoff, kept instead
     * of per-bird memory or disabling every cage on the map.
     */
    public static void DisableIntakeOnRelease(IReadOnlyList<Building_ChickenBatteryCage> cluster)
    {
        SetPenSystemEnabled(cluster, false);
    }
}
