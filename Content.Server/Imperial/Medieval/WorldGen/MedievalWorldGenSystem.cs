using System.Numerics;
using Content.Shared.Gravity;
using Content.Shared.Imperial.Medieval.CartographerTable;
using Content.Shared.Imperial.Medieval.Chunking;
using Content.Shared.Imperial.Medieval.WorldGen;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Independent Minecraft-inspired procedural world generation system.
/// Can populate any rectangle on any MapGrid directly via <see cref="GenerateArea"/>,
/// and automatically plugs into the chunking system strictly through event subscriptions
/// (<see cref="MedievalChunkPopulateEvent"/>, <see cref="MedievalChunkQuerySpotEvent"/>,
/// <see cref="MedievalChunkStaticAreasUpdatedEvent"/>, and <see cref="MedievalChunkDebugInfoEvent"/>).
/// </summary>
public sealed class MedievalWorldGenSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly ILogManager _logManager = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly ITileDefinitionManager _tileDefs = default!;
    [Dependency] private readonly MedievalSpaceWorldSystem _spaceWorld = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private ISawmill _sawmill = default!;
    private readonly Dictionary<EntityUid, MedievalWorldGenRuntime> _runtimes = new();

    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MedievalWorldGenComponent> _genQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();
        _sawmill = _logManager.GetSawmill("medieval.worldgen");
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _genQuery = GetEntityQuery<MedievalWorldGenComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<MedievalWorldGenComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<MedievalWorldGenComponent, ComponentShutdown>(OnShutdown);

        // Decoupled integration hooks for the independent chunking system.
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkPopulateEvent>(OnChunkPopulate);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkLoadedEvent>(OnChunkLoaded);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkUnloadingEvent>(OnChunkUnloading);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkUnloadedEvent>(OnChunkUnloaded);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkQuerySpotEvent>(OnChunkQuerySpot);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkStaticAreasUpdatedEvent>(OnStaticAreasUpdated);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkDebugInfoEvent>(OnDebugInfo);
        SubscribeLocalEvent<MedievalChunkMetricsColumnsEvent>(OnMetricsColumns);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkMetricsSampleEvent>(OnMetricsSample);
        SubscribeLocalEvent<MedievalCartographerQuerySilhouettesEvent>(OnQueryCartographerSilhouettes);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_runtimes.Count == 0)
            return;

        foreach (var (gridUid, rt) in _runtimes)
        {
            if (rt.PendingSpawns.Count == 0)
                continue;

            if (!_gridQuery.TryGetComponent(gridUid, out var grid))
            {
                rt.PendingSpawns.Clear();
                rt.ActivePendingSpawns.Clear();
                continue;
            }

            // Soft budget per tick spreads heavy river/coast chunks across a few frames with zero 150ms stalls.
            var backlog = rt.PendingSpawns.Count;
            var msBudget = backlog > 12 ? 7.0 : 4.5;
            var maxEntities = backlog > 12 ? 96 : 64;
            var spawnedThisTick = 0;
            var start = _timing.RealTime;

            while (rt.PendingSpawns.Count > 0)
            {
                if (spawnedThisTick >= maxEntities)
                    break;

                if (spawnedThisTick >= 4 && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                    break;

                var job = rt.PendingSpawns.Peek();
                if (job.Cancelled || job.NextIndex >= job.Features.Count)
                {
                    rt.PendingSpawns.Dequeue();
                    if (!job.Cancelled)
                    {
                        rt.ActivePendingSpawns.Remove(job.ChunkCoord);
                        rt.CachedBlockedTiles.Remove((job.TileOrigin, job.ChunkSize));
                    }
                    continue;
                }

                var sliceStart = _timing.RealTime;
                var spawnedSlice = SpawnFeatureSlice(gridUid, grid, rt, job, maxEntities - spawnedThisTick, msBudget - (_timing.RealTime - start).TotalMilliseconds, minCount: spawnedThisTick == 0 ? 4 : 1);
                var sliceMs = (_timing.RealTime - sliceStart).TotalMilliseconds;
                spawnedThisTick += spawnedSlice;
                if (spawnedSlice > 0)
                    rt.RecordGenerateProfile(0, 0, sliceMs);

                if (job.NextIndex >= job.Features.Count)
                {
                    rt.PendingSpawns.Dequeue();
                    rt.ActivePendingSpawns.Remove(job.ChunkCoord);
                    rt.CachedBlockedTiles.Remove((job.TileOrigin, job.ChunkSize));
                }
            }
        }
    }

    private void OnMapInit(EntityUid uid, MedievalWorldGenComponent comp, MapInitEvent args)
    {
        if (comp.Enabled)
            EnsureRuntime(uid, comp);
    }

    private void OnShutdown(EntityUid uid, MedievalWorldGenComponent comp, ComponentShutdown args)
    {
        _runtimes.Remove(uid);
    }

    #region Public Standalone WorldGen API

    /// <summary>
    /// Attaches or reconfigures Minecraft-style procedural world generation on any MapGrid.
    /// Does not require the chunking system to be present.
    /// </summary>
    public bool AttachWorldGen(
        EntityUid gridUid,
        string configProtoId = "MedievalDefaultWorldGen",
        int? seedOverride = null,
        float? islandRadiusOverride = null,
        Vector2? originOverride = null)
    {
        if (!_gridQuery.HasComponent(gridUid))
        {
            _sawmill.Error($"Cannot attach WorldGen to {ToPrettyString(gridUid)}: missing MapGridComponent.");
            return false;
        }

        if (!_proto.TryIndex<MedievalWorldGenConfigPrototype>(configProtoId, out var config))
        {
            _sawmill.Error($"Unknown medievalWorldGenConfig prototype '{configProtoId}'.");
            return false;
        }

        var comp = EnsureComp<MedievalWorldGenComponent>(gridUid);
        comp.ConfigProto = configProtoId;
        comp.Seed = seedOverride ?? comp.Seed;
        comp.WorldOrigin = originOverride ?? comp.WorldOrigin;
        comp.IslandRadius = islandRadiusOverride ?? config.IslandRadius;
        if (comp.CoastSandWaterMinTiles < 0)
            comp.CoastSandWaterMinTiles = config.CoastSandWaterMinTiles;
        if (comp.CoastSandWaterMaxTiles < 0)
            comp.CoastSandWaterMaxTiles = config.CoastSandWaterMaxTiles;
        if (comp.CoastDeepSeabedTiles < 0)
            comp.CoastDeepSeabedTiles = config.CoastDeepSeabedTiles;
        if (comp.CoastShallowsWaterTiles < 0)
            comp.CoastShallowsWaterTiles = config.CoastShallowsWaterTiles;
        if (comp.CoastShallowsEmptyTiles < 0)
            comp.CoastShallowsEmptyTiles = config.CoastShallowsEmptyTiles;
        comp.Enabled = true;

        _spaceWorld.DisableGridAtmosSimulation(gridUid);
        if (_xformQuery.TryGetComponent(gridUid, out var gridXform) && gridXform.MapUid is { } mapUid && gridUid != mapUid)
            MakeGridImmobile(gridUid);

        var generator = CreateGenerator(config, comp);
        var runtime = new MedievalWorldGenRuntime(gridUid, config, generator);
        _runtimes[gridUid] = runtime;

        // Immediately query already-initialized static chunks (if Chunking was set up first).
        var staticEv = new MedievalChunkQueryStaticAreasEvent(gridUid, new List<Vector2>(), new List<Box2>());
        RaiseLocalEvent(gridUid, ref staticEv, broadcast: true);
        if (staticEv.StaticHubPositions.Count > 0 || staticEv.StaticChunkBounds.Count > 0)
        {
            runtime.RoadNodes.Clear();
            for (var i = 0; i < staticEv.StaticHubPositions.Count; i++)
                AddRoadNodeInternal(runtime, staticEv.StaticHubPositions[i]);
            runtime.StaticChunkBounds.Clear();
            runtime.StaticChunkBounds.AddRange(staticEv.StaticChunkBounds);
            runtime.Generator.SetStaticChunkBounds(runtime.StaticChunkBounds);
        }

        RebuildRiversFromAnchors(gridUid);
        runtime.Generator.RebuildRoadNetwork(runtime.RoadNodes);

        Dirty(gridUid, comp);
        _sawmill.Info($"Attached MedievalWorldGen on {ToPrettyString(gridUid)} (config={configProtoId}, seed={comp.Seed}, islandR={comp.IslandRadius}).");
        return true;
    }

    public EntityUid? FindWorldGenGridOnMap(MapId mapId)
    {
        var query = EntityQueryEnumerator<MedievalWorldGenComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.MapID == mapId)
                return uid;
        }

        return null;
    }

    public bool TryGetRuntime(EntityUid gridUid, out MedievalWorldGenRuntime? runtime)
    {
        if (_runtimes.TryGetValue(gridUid, out runtime))
            return true;

        if (_genQuery.TryGetComponent(gridUid, out var comp) && comp.Enabled)
        {
            runtime = EnsureRuntime(gridUid, comp);
            return runtime != null;
        }

        runtime = null;
        return false;
    }

    public MedievalWorldGenTerrainSample? SampleTile(EntityUid gridUid, Vector2i tileIndices)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return null;

        return rt.Generator.SampleTile(tileIndices);
    }

    /// <summary>
    /// Attaches <see cref="MedievalSpaceWorldComponent"/> to a space map (non-lethal breathable atmosphere,
    /// map-wide gravity even over Space/sea, steady ambient lighting with no day/night cycle),
    /// disables Monstermos simulation on the chunked continent grid, and pins the grid immobile.
    /// </summary>
    public void EnsureSpaceWorldEnvironment(EntityUid mapUid, EntityUid gridUid, Color? mapLight = null)
    {
        _spaceWorld.EnsureSpaceWorld(mapUid, gridUid, mapLight);
        MakeGridImmobile(gridUid);
    }

    /// <summary>
    /// Ensures the continent grid cannot move, drift, or rotate, and carries inherent gravity.
    /// </summary>
    public void MakeGridImmobile(EntityUid gridUid)
    {
        var gridGravity = EnsureComp<GravityComponent>(gridUid);
        gridGravity.Enabled = true;
        gridGravity.Inherent = true;
        Dirty(gridUid, gridGravity);

        if (TryComp<PhysicsComponent>(gridUid, out var physics))
        {
            TryComp<FixturesComponent>(gridUid, out var fixtures);
            _physics.SetBodyType(gridUid, BodyType.Static, manager: fixtures, body: physics);
            _physics.SetBodyStatus(gridUid, physics, BodyStatus.OnGround);
            _physics.SetFixedRotation(gridUid, true, manager: fixtures, body: physics);
            _physics.SetLinearVelocity(gridUid, Vector2.Zero, body: physics);
            _physics.SetAngularVelocity(gridUid, 0f, body: physics);
        }
    }

    public void SetBiomeDiffusion(EntityUid gridUid, float radiusTiles, float strength)
    {
        if (!_genQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.BiomeDiffusionRadiusTiles = MathF.Max(0f, radiusTiles);
        comp.BiomeDiffusionStrength = Math.Clamp(strength, 0f, 1f);
        if (_runtimes.TryGetValue(gridUid, out var rt))
        {
            rt.Generator = CreateGenerator(rt.Config, comp);
            rt.Generator.SetStaticChunkBounds(rt.StaticChunkBounds);
            rt.Generator.SetRiverExclusionZones(rt.RiverExclusionZones);
            rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
            rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
            InvalidateRuntimeCaches(rt);
        }

        Dirty(gridUid, comp);
    }

    public void SetIslandRadius(EntityUid gridUid, float islandRadius)
    {
        if (!_genQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.IslandRadius = MathF.Max(32f, islandRadius);
        if (_runtimes.TryGetValue(gridUid, out var rt))
        {
            rt.Generator = CreateGenerator(rt.Config, comp);
            rt.Generator.SetStaticChunkBounds(rt.StaticChunkBounds);
            rt.Generator.SetRiverExclusionZones(rt.RiverExclusionZones);
            rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
            rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
            InvalidateRuntimeCaches(rt);
        }

        Dirty(gridUid, comp);
    }

    public void SetCoastBands(
        EntityUid gridUid,
        int shallowRiverMin,
        int shallowRiverMax,
        int deepSeabed,
        int shallowsWater,
        int shallowsEmpty)
    {
        if (!_genQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.CoastSandWaterMinTiles = Math.Max(0, shallowRiverMin);
        comp.CoastSandWaterMaxTiles = Math.Max(comp.CoastSandWaterMinTiles, shallowRiverMax);
        comp.CoastDeepSeabedTiles = Math.Max(0, deepSeabed);
        comp.CoastShallowsWaterTiles = Math.Max(0, shallowsWater);
        comp.CoastShallowsEmptyTiles = Math.Max(0, shallowsEmpty);
        if (_runtimes.TryGetValue(gridUid, out var rt))
        {
            rt.Generator = CreateGenerator(rt.Config, comp);
            rt.Generator.SetStaticChunkBounds(rt.StaticChunkBounds);
            rt.Generator.SetRiverExclusionZones(rt.RiverExclusionZones);
            rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
            rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
            InvalidateRuntimeCaches(rt);
        }

        Dirty(gridUid, comp);
    }

    public void AddRoadNode(EntityUid gridUid, Vector2 localPos, bool rebuild = true)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        AddRoadNodeInternal(rt, localPos);
        if (rebuild)
        {
            rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
            rt.CachedBlockedTiles.Clear();
        }
    }

    public void RegisterPlacedPoi(EntityUid gridUid, Vector2 center, float radius, Box2 footprintBounds, float riverExclusionPadding)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        rt.PlacedPois.Add((center, radius));
        if (riverExclusionPadding >= 0f)
        {
            var pad = new Vector2(riverExclusionPadding, riverExclusionPadding);
            var expanded = new Box2(footprintBounds.BottomLeft - pad, footprintBounds.TopRight + pad);
            rt.RiverExclusionZones.Add(expanded);
            rt.Generator.SetRiverExclusionZones(rt.RiverExclusionZones);
            rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
        }

        rt.CachedBlockedTiles.Clear();
    }

    /// <summary>
    /// Scans all <see cref="MedievalRiverAnchorComponent"/> entities on the grid (including markers
    /// placed by mappers or stamped inside .yml POI presets) and rebuilds authored rivers +
    /// procedural river captures into End markers.
    /// </summary>
    public int RebuildRiversFromAnchors(EntityUid gridUid)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return 0;

        rt.RiverAnchors.Clear();
        var query = EntityQueryEnumerator<MedievalRiverAnchorComponent, TransformComponent>();
        while (query.MoveNext(out _, out var anchor, out var xform))
        {
            if (xform.GridUid != gridUid)
                continue;

            rt.RiverAnchors.Add(new MedievalRiverNodeData(
                anchor.GroupId,
                anchor.Role,
                anchor.Order,
                xform.LocalPosition,
                anchor.Width,
                anchor.CaptureRadius,
                anchor.WarpAmplitude));
        }

        rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
        InvalidateRuntimeCaches(rt);
        return rt.Generator.RiverSegments.Count;
    }

    public void ClearRiverAnchors(EntityUid gridUid)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        var toDelete = new List<EntityUid>();
        var query = EntityQueryEnumerator<MedievalRiverAnchorComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.GridUid == gridUid)
                toDelete.Add(uid);
        }

        for (var i = 0; i < toDelete.Count; i++)
            QueueDel(toDelete[i]);

        rt.RiverAnchors.Clear();
        rt.Generator.RebuildRiverNetwork(rt.RiverAnchors);
        rt.CachedBlockedTiles.Clear();
    }

    /// <summary>
    /// Directly populates an arbitrary tile rectangle on a MapGrid (usable even without chunking).
    /// </summary>
    public (MedievalWorldGenBiome DominantBiome, int SpawnedEntities) GenerateArea(
        EntityUid gridUid,
        Vector2i tileOrigin,
        int width,
        int height)
    {
        if (!_gridQuery.TryGetComponent(gridUid, out var grid) ||
            !TryGetRuntime(gridUid, out var rt) || rt == null)
        {
            return (MedievalWorldGenBiome.Plains, 0);
        }

        var t0 = _timing.RealTime;
        var (samples, dominant, features) = rt.Generator.GenerateRegionPlan(tileOrigin, width, height);
        var t1 = _timing.RealTime;

        var tiles = rt.TileBatchBuffer;
        tiles.Clear();
        for (var ly = 0; ly < height; ly++)
        {
            for (var lx = 0; lx < width; lx++)
            {
                var sample = samples[ly * width + lx];
                var typeId = ResolveTileTypeId(rt, sample.TileId);
                if (typeId == 0)
                    continue; // Skip setting Space over empty space!

                tiles.Add((new Vector2i(tileOrigin.X + lx, tileOrigin.Y + ly), new Tile(typeId)));
            }
        }

        if (tiles.Count > 0)
            _mapSystem.SetTiles(gridUid, grid, tiles);
        var t2 = _timing.RealTime;

        var spawnedCount = 0;
        for (var i = 0; i < features.Count; i++)
        {
            var feat = features[i];
            if (!rt.ProtoExistsCache.TryGetValue(feat.PrototypeId, out var exists))
            {
                exists = _proto.HasIndex<EntityPrototype>(feat.PrototypeId);
                rt.ProtoExistsCache[feat.PrototypeId] = exists;
            }

            if (!exists)
                continue;

            var localPos = new Vector2(tileOrigin.X + feat.LocalTile.X + 0.5f, tileOrigin.Y + feat.LocalTile.Y + 0.5f);
            var ent = Spawn(feat.PrototypeId, new EntityCoordinates(gridUid, localPos));
            if (_xformQuery.TryGetComponent(ent, out var xform))
            {
                if (feat.Rotation != Angle.Zero)
                    _transform.SetLocalRotation(ent, feat.Rotation, xform);
                if (feat.Anchor && !xform.Anchored)
                    _transform.AnchorEntity((ent, xform), (gridUid, grid));
            }
            spawnedCount++;
        }

        var t3 = _timing.RealTime;
        rt.RecordGenerateProfile(
            (t1 - t0).TotalMilliseconds,
            (t2 - t1).TotalMilliseconds,
            (t3 - t2).TotalMilliseconds);

        return (dominant, spawnedCount);
    }

    private (MedievalWorldGenBiome DominantBiome, int SpawnedEntities) PopulateChunkBudgeted(
        EntityUid gridUid,
        Vector2i chunkCoord,
        Vector2i tileOrigin,
        int chunkSize)
    {
        if (!_gridQuery.TryGetComponent(gridUid, out var grid) ||
            !TryGetRuntime(gridUid, out var rt) || rt == null)
        {
            return (MedievalWorldGenBiome.Plains, 0);
        }

        const int syncThreshold = 24;

        var t0 = _timing.RealTime;
        var (samples, dominant, features) = rt.Generator.GenerateRegionPlan(tileOrigin, chunkSize, chunkSize);
        var t1 = _timing.RealTime;

        var tiles = rt.TileBatchBuffer;
        tiles.Clear();
        for (var ly = 0; ly < chunkSize; ly++)
        {
            for (var lx = 0; lx < chunkSize; lx++)
            {
                var sample = samples[ly * chunkSize + lx];
                var typeId = ResolveTileTypeId(rt, sample.TileId);
                if (typeId == 0)
                    continue;

                tiles.Add((new Vector2i(tileOrigin.X + lx, tileOrigin.Y + ly), new Tile(typeId)));
            }
        }

        if (tiles.Count > 0)
            _mapSystem.SetTiles(gridUid, grid, tiles);
        var t2 = _timing.RealTime;

        // Small chunks spawn synchronously; heavy water/forest chunks prioritize blockers and slice the rest across ticks.
        if (features.Count <= syncThreshold)
        {
            var spawned = 0;
            for (var i = 0; i < features.Count; i++)
            {
                if (TrySpawnPlannedFeature(gridUid, grid, rt, tileOrigin, features[i]))
                    spawned++;
            }

            var t3 = _timing.RealTime;
            rt.RecordGenerateProfile(
                (t1 - t0).TotalMilliseconds,
                (t2 - t1).TotalMilliseconds,
                (t3 - t2).TotalMilliseconds);
            rt.CachedBlockedTiles.Remove((tileOrigin, chunkSize));
            return (dominant, spawned);
        }

        var ordered = new List<MedievalPlannedFeature>(features.Count);
        for (var i = 0; i < features.Count; i++)
        {
            if (features[i].BlocksSpawn || features[i].Anchor)
                ordered.Add(features[i]);
        }

        for (var i = 0; i < features.Count; i++)
        {
            if (!features[i].BlocksSpawn && !features[i].Anchor)
                ordered.Add(features[i]);
        }

        var job = new MedievalPendingChunkSpawn(chunkCoord, tileOrigin, chunkSize, ordered);
        var initialSpawned = SpawnFeatureSlice(gridUid, grid, rt, job, maxCount: syncThreshold, msBudget: 4.0, minCount: 4);
        var t3b = _timing.RealTime;
        rt.RecordGenerateProfile(
            (t1 - t0).TotalMilliseconds,
            (t2 - t1).TotalMilliseconds,
            (t3b - t2).TotalMilliseconds);

        if (job.NextIndex < job.Features.Count)
        {
            rt.ActivePendingSpawns[chunkCoord] = job;
            rt.PendingSpawns.Enqueue(job);
        }
        else
        {
            rt.CachedBlockedTiles.Remove((tileOrigin, chunkSize));
        }

        return (dominant, ordered.Count);
    }

    private int SpawnFeatureSlice(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalWorldGenRuntime rt,
        MedievalPendingChunkSpawn job,
        int maxCount,
        double msBudget,
        int minCount)
    {
        var start = _timing.RealTime;
        var count = 0;

        while (job.NextIndex < job.Features.Count && count < maxCount)
        {
            if (count >= minCount && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                break;

            var feat = job.Features[job.NextIndex++];
            if (TrySpawnPlannedFeature(gridUid, grid, rt, job.TileOrigin, feat))
                job.SpawnedCount++;
            count++;
        }

        return count;
    }

    private bool TrySpawnPlannedFeature(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalWorldGenRuntime rt,
        Vector2i tileOrigin,
        MedievalPlannedFeature feat)
    {
        if (!rt.ProtoExistsCache.TryGetValue(feat.PrototypeId, out var exists))
        {
            exists = _proto.HasIndex<EntityPrototype>(feat.PrototypeId);
            rt.ProtoExistsCache[feat.PrototypeId] = exists;
        }

        if (!exists)
            return false;

        var localPos = new Vector2(tileOrigin.X + feat.LocalTile.X + 0.5f, tileOrigin.Y + feat.LocalTile.Y + 0.5f);
        var ent = Spawn(feat.PrototypeId, new EntityCoordinates(gridUid, localPos));
        if (_xformQuery.TryGetComponent(ent, out var xform))
        {
            if (feat.Rotation != Angle.Zero)
                _transform.SetLocalRotation(ent, feat.Rotation, xform);
            if (feat.Anchor && !xform.Anchored)
                _transform.AnchorEntity((ent, xform), (gridUid, grid));
        }

        return true;
    }

    #endregion

    #region Decoupled Chunking Event Handlers

    private void OnChunkPopulate(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkPopulateEvent args)
    {
        if (!comp.Enabled || args.Handled)
            return;

        var (biome, spawned) = PopulateChunkBudgeted(uid, args.ChunkCoord, args.TileOrigin, args.ChunkSize);
        args.Handled = true;
        args.Tag = biome.ToString();
        args.SpawnedEntityCount = spawned;
    }

    private void OnChunkLoaded(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkLoadedEvent args)
    {
        if (!comp.Enabled || !_runtimes.TryGetValue(uid, out var rt))
            return;

        // Resume any remaining time-sliced features deferred during an early/forced unload.
        if (rt.DeferredSpawns.Remove(args.ChunkCoord, out var deferred) && deferred.NextIndex < deferred.Features.Count)
        {
            deferred.Cancelled = false;
            rt.ActivePendingSpawns[args.ChunkCoord] = deferred;
            rt.PendingSpawns.Enqueue(deferred);
        }
    }

    private void OnChunkUnloading(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkUnloadingEvent args)
    {
        if (!comp.Enabled || !_runtimes.TryGetValue(uid, out var rt))
            return;

        // Postpone normal unloads until time-sliced spawning for this chunk finishes.
        if (rt.ActivePendingSpawns.ContainsKey(args.ChunkCoord))
            args.Cancelled = true;
    }

    private void OnChunkUnloaded(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkUnloadedEvent args)
    {
        if (!comp.Enabled || !_runtimes.TryGetValue(uid, out var rt))
            return;

        // Only reached during a forced unload while still spawning; defer remaining features until next load.
        if (rt.ActivePendingSpawns.Remove(args.ChunkCoord, out var pending))
        {
            pending.Cancelled = true;
            if (pending.NextIndex < pending.Features.Count)
                rt.DeferredSpawns[args.ChunkCoord] = pending;
        }
    }

    private void OnChunkQuerySpot(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkQuerySpotEvent args)
    {
        if (!comp.Enabled || args.Handled)
            return;

        if (!TryGetRuntime(uid, out var rt) || rt == null)
            return;

        var sample = rt.Generator.SampleTile(args.TileIndices);
        args.Handled = true;

        if (sample.IsWater && !args.AllowWater)
        {
            args.IsClear = false;
            args.Reason = $"Unloaded terrain is water ({sample.Biome}).";
            return;
        }

        var origin = new Vector2i(args.ChunkCoord.X * args.ChunkSize, args.ChunkCoord.Y * args.ChunkSize);
        var cacheKey = (origin, args.ChunkSize);
        if (!rt.CachedBlockedTiles.TryGetValue(cacheKey, out var blocked))
        {
            var (_, _, features) = rt.Generator.GenerateRegionPlan(origin, args.ChunkSize, args.ChunkSize);
            blocked = new HashSet<Vector2i>();
            for (var i = 0; i < features.Count; i++)
            {
                if (features[i].BlocksSpawn)
                    blocked.Add(features[i].LocalTile);
            }

            rt.CachedBlockedTiles[cacheKey] = blocked;
        }

        var local = new Vector2i(args.TileIndices.X - origin.X, args.TileIndices.Y - origin.Y);
        if (blocked.Contains(local))
        {
            args.IsClear = false;
            args.Reason = $"Unloaded tile contains a planned feature ({sample.Biome}).";
            return;
        }

        args.IsClear = true;
        args.Reason = $"Clear (unloaded {sample.Biome}).";
    }

    private void OnStaticAreasUpdated(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkStaticAreasUpdatedEvent args)
    {
        if (!comp.Enabled || !TryGetRuntime(uid, out var rt) || rt == null)
            return;

        rt.RoadNodes.Clear();
        for (var i = 0; i < args.StaticHubPositions.Count; i++)
            AddRoadNodeInternal(rt, args.StaticHubPositions[i]);

        rt.StaticChunkBounds.Clear();
        if (args.StaticChunkBounds != null)
            rt.StaticChunkBounds.AddRange(args.StaticChunkBounds);

        rt.Generator.SetStaticChunkBounds(rt.StaticChunkBounds);
        RebuildRiversFromAnchors(uid);
        // Rebuild roads after rivers so extra bridge crossings target the final river network.
        rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
        InvalidateRuntimeCaches(rt);
    }

    private void OnQueryCartographerSilhouettes(ref MedievalCartographerQuerySilhouettesEvent args)
    {
        var query = EntityQueryEnumerator<MedievalWorldGenComponent, TransformComponent>();
        while (query.MoveNext(out var gridUid, out var comp, out var xform))
        {
            if (!comp.Enabled || xform.MapUid != args.MapUid)
                continue;

            if (!TryGetRuntime(gridUid, out var rt) || rt == null)
                continue;

            rt.CachedSilhouetteRects ??= rt.Generator.BuildContinentSilhouetteRects();
            var (worldPos, worldRot) = _transform.GetWorldPositionRotation(gridUid);
            args.Silhouettes.Add(new CartographerGridSilhouetteData
            {
                GridUid = GetNetEntity(gridUid),
                WorldPosition = worldPos,
                WorldRotation = worldRot,
                Version = rt.SilhouetteVersion,
                LocalRects = rt.CachedSilhouetteRects
            });
        }
    }

    private static void InvalidateRuntimeCaches(MedievalWorldGenRuntime rt)
    {
        rt.CachedBlockedTiles.Clear();
        rt.CachedSilhouetteRects = null;
        rt.SilhouetteVersion++;
    }

    private void OnDebugInfo(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkDebugInfoEvent args)
    {
        if (!comp.Enabled || !TryGetRuntime(uid, out var rt) || rt == null)
            return;

        args.ExtraHudLines.Add(
            $"WorldGen | Config: {comp.ConfigProto} | Seed: {comp.Seed} | " +
            $"ContinentR: {comp.IslandRadius:F0} | Diff: {rt.Generator.BiomeDiffusionRadiusTiles:F0}t/{rt.Generator.BiomeDiffusionStrength:F2} | Beach: {rt.Generator.BeachMinTiles}-{rt.Generator.BeachMaxTiles} | " +
            $"Coast: {rt.Generator.CoastSandWaterMinTiles}-{rt.Generator.CoastSandWaterMaxTiles}r+{rt.Generator.CoastDeepSeabedTiles}d+{rt.Generator.CoastShallowsWaterTiles}sw+{rt.Generator.CoastShallowsEmptyTiles}se | " +
            $"RiverB: {rt.Generator.RiverBeachMinTiles}-{rt.Generator.RiverBeachMaxTiles} | RiverW: {rt.Generator.RiverMinWidth:F0}-{rt.Generator.RiverMaxWidth:F0} (Sh:{rt.Generator.RiverShallowMinTiles}-{rt.Generator.RiverShallowMaxTiles}) | " +
            $"LakeB: {rt.Generator.LakeBeachMinTiles}-{rt.Generator.LakeBeachMaxTiles} (Sh:{rt.Generator.LakeShallowMinTiles}-{rt.Generator.LakeShallowMaxTiles}) | " +
            $"Rivers: {rt.Generator.ProceduralRiverCountActive}p/{rt.RiverAnchors.Count}a(Capt:{rt.Generator.CapturedTributaryCount}) | Bridges: {rt.Generator.BridgeCount} ({rt.Generator.BridgeMinSpacingChunks:F0}-{rt.Generator.BridgeAvgSpacingChunks:F0}-{rt.Generator.BridgeMaxSpacingChunks:F0}ch) | StaticExcl: {rt.StaticChunkBounds.Count}");

        if (rt.ProfileCount > 0)
        {
            args.ExtraHudLines.Add(
                $"WorldGenPerf avg/max (n={rt.ProfileCount}) | Plan: {rt.PlanAvgMs:F2}/{rt.PlanMaxMs:F2}ms | " +
                $"SetTiles: {rt.SetTilesAvgMs:F2}/{rt.SetTilesMaxMs:F2}ms | Spawn: {rt.SpawnAvgMs:F2}/{rt.SpawnMaxMs:F2}ms");
        }

        args.ExtraCircles.Add(new MedievalChunkDebugCircle(
            comp.WorldOrigin,
            comp.IslandRadius,
            Color.SandyBrown.WithAlpha(0.75f),
            $"ContinentR={comp.IslandRadius:F0}"));
    }

    private static void OnMetricsColumns(ref MedievalChunkMetricsColumnsEvent args)
    {
        args.Columns.Add("wgen_gen_count");
        args.Columns.Add("wgen_plan_avg_ms");
        args.Columns.Add("wgen_plan_max_ms");
        args.Columns.Add("wgen_tiles_avg_ms");
        args.Columns.Add("wgen_tiles_max_ms");
        args.Columns.Add("wgen_spawn_avg_ms");
        args.Columns.Add("wgen_spawn_max_ms");
    }

    private void OnMetricsSample(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkMetricsSampleEvent args)
    {
        if (!comp.Enabled || !_runtimes.TryGetValue(uid, out var rt))
            return;

        rt.ConsumeGenerateWindow(
            out var count,
            out var planAvg,
            out var planMax,
            out var tilesAvg,
            out var tilesMax,
            out var spawnAvg,
            out var spawnMax);

        args.Values["wgen_gen_count"] = count;
        args.Values["wgen_plan_avg_ms"] = planAvg;
        args.Values["wgen_plan_max_ms"] = planMax;
        args.Values["wgen_tiles_avg_ms"] = tilesAvg;
        args.Values["wgen_tiles_max_ms"] = tilesMax;
        args.Values["wgen_spawn_avg_ms"] = spawnAvg;
        args.Values["wgen_spawn_max_ms"] = spawnMax;
    }

    #endregion

    private MedievalWorldGenRuntime? EnsureRuntime(EntityUid gridUid, MedievalWorldGenComponent comp)
    {
        if (_runtimes.TryGetValue(gridUid, out var existing))
            return existing;

        if (!_proto.TryIndex<MedievalWorldGenConfigPrototype>(comp.ConfigProto, out var config))
            return null;

        var gen = CreateGenerator(config, comp);
        var rt = new MedievalWorldGenRuntime(gridUid, config, gen);
        _runtimes[gridUid] = rt;
        return rt;
    }

    private MedievalWorldGenerator CreateGenerator(MedievalWorldGenConfigPrototype config, MedievalWorldGenComponent comp)
    {
        var biomeProtos = new Dictionary<MedievalWorldGenBiome, MedievalWorldGenBiomePrototype>();
        foreach (var (biome, protoId) in config.Biomes)
        {
            if (_proto.TryIndex(protoId, out var bp))
                biomeProtos[biome] = bp;
            else
                _sawmill.Warning($"Unknown medievalWorldGenBiome prototype '{protoId}' for biome '{biome}'.");
        }

        var sandMin = comp.CoastSandWaterMinTiles >= 0 ? comp.CoastSandWaterMinTiles : config.CoastSandWaterMinTiles;
        var sandMax = comp.CoastSandWaterMaxTiles >= 0 ? comp.CoastSandWaterMaxTiles : config.CoastSandWaterMaxTiles;
        var deepSeabed = comp.CoastDeepSeabedTiles >= 0 ? comp.CoastDeepSeabedTiles : config.CoastDeepSeabedTiles;
        var shallowsWater = comp.CoastShallowsWaterTiles >= 0 ? comp.CoastShallowsWaterTiles : config.CoastShallowsWaterTiles;
        var shallowsEmpty = comp.CoastShallowsEmptyTiles >= 0 ? comp.CoastShallowsEmptyTiles : config.CoastShallowsEmptyTiles;
        var diffusionRadius = comp.BiomeDiffusionRadiusTiles >= 0f ? comp.BiomeDiffusionRadiusTiles : config.BiomeDiffusionRadiusTiles;
        var diffusionStrength = comp.BiomeDiffusionStrength >= 0f ? comp.BiomeDiffusionStrength : config.BiomeDiffusionStrength;

        return new MedievalWorldGenerator(
            config,
            comp.Seed,
            comp.WorldOrigin,
            biomeProtos,
            comp.IslandRadius,
            sandMin,
            sandMax,
            deepSeabed,
            shallowsWater,
            shallowsEmpty,
            diffusionRadius,
            diffusionStrength);
    }

    private static void AddRoadNodeInternal(MedievalWorldGenRuntime runtime, Vector2 localPos)
    {
        for (var i = 0; i < runtime.RoadNodes.Count; i++)
        {
            if (Vector2.DistanceSquared(runtime.RoadNodes[i], localPos) < 32f * 32f)
                return;
        }

        runtime.RoadNodes.Add(localPos);
    }

    private ushort ResolveTileTypeId(MedievalWorldGenRuntime runtime, string tileProtoId)
    {
        if (runtime.TileTypeCache.TryGetValue(tileProtoId, out var cached))
            return cached;

        if (_tileDefs.TryGetDefinition(tileProtoId, out var def))
        {
            runtime.TileTypeCache[tileProtoId] = def.TileId;
            return def.TileId;
        }

        _sawmill.Warning($"Tile prototype '{tileProtoId}' not found; falling back to Space.");
        runtime.TileTypeCache[tileProtoId] = 0;
        return 0;
    }
}
