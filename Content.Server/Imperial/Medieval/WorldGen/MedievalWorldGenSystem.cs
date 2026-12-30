using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Content.Server.Imperial.Medieval.Chunking;
using Content.Shared.Gravity;
using Content.Shared.Imperial.Medieval.CartographerTable;
using Content.Shared.Imperial.Medieval.Chunking;
using Content.Shared.Imperial.Medieval.WorldGen;
using Content.Shared.Salvage;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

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
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly ITileDefinitionManager _tileDefs = default!;
    [Dependency] private readonly MedievalChunkManagerSystem _chunks = default!;
    [Dependency] private readonly MedievalSpaceWorldSystem _spaceWorld = default!;
    [Dependency] private readonly MapLoaderSystem _mapLoader = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private ISawmill _sawmill = default!;
    private readonly Dictionary<EntityUid, MedievalWorldGenRuntime> _runtimes = new();
    private readonly Dictionary<EntityUid, MedievalWorldBakeJob> _bakeJobs = new();
    private readonly List<EntityUid> _bakeKeyBuffer = new();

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
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkQueryPregenBoundsEvent>(OnChunkQueryPregenBounds);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkStaticAreasUpdatedEvent>(OnStaticAreasUpdated);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkDebugInfoEvent>(OnDebugInfo);
        SubscribeLocalEvent<MedievalChunkMetricsColumnsEvent>(OnMetricsColumns);
        SubscribeLocalEvent<MedievalWorldGenComponent, MedievalChunkMetricsSampleEvent>(OnMetricsSample);
        SubscribeLocalEvent<MedievalCartographerQuerySilhouettesEvent>(OnQueryCartographerSilhouettes);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_bakeJobs.Count > 0)
            UpdateBakeJobs();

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
        if (!comp.Enabled)
            return;

        var alreadyLoaded = _runtimes.ContainsKey(uid);
        var rt = EnsureRuntime(uid, comp);
        if (rt != null && alreadyLoaded)
            SyncRuntimeFromMap(uid, rt);
    }

    private void SyncRuntimeFromMap(EntityUid gridUid, MedievalWorldGenRuntime runtime)
    {
        var staticEv = new MedievalChunkQueryStaticAreasEvent(gridUid, new List<Vector2>(), new List<Box2>());
        RaiseLocalEvent(gridUid, ref staticEv, broadcast: true);
        runtime.RoadNodes.Clear();
        for (var i = 0; i < staticEv.StaticHubPositions.Count; i++)
            AddRoadNodeInternal(runtime, staticEv.StaticHubPositions[i]);
        runtime.StaticChunkBounds.Clear();
        runtime.StaticChunkBounds.AddRange(staticEv.StaticChunkBounds);
        runtime.Generator.SetStaticChunkBounds(runtime.StaticChunkBounds);

        RebuildRiversFromAnchors(gridUid);
        RebuildBridgeMarkers(gridUid);
    }

    /// <summary>
    /// Rebuilds the generator (reloading fresh PNG layers from disk and applying an optional new seed)
    /// and re-syncs all static chunks, river anchors, and bridge markers.
    /// </summary>
    public bool RegenerateWorld(EntityUid gridUid, int? seedOverride = null)
    {
        if (!_genQuery.TryGetComponent(gridUid, out var comp))
            return false;

        if (!_proto.TryIndex<MedievalWorldGenConfigPrototype>(comp.ConfigProto, out var config))
            return false;

        if (seedOverride is { } newSeed)
            comp.Seed = newSeed;

        var gen = CreateGenerator(config, comp);
        var rt = new MedievalWorldGenRuntime(gridUid, config, gen);
        _runtimes[gridUid] = rt;

        SyncRuntimeFromMap(gridUid, rt);
        Dirty(gridUid, comp);
        return true;
    }

    private void OnShutdown(EntityUid uid, MedievalWorldGenComponent comp, ComponentShutdown args)
    {
        _runtimes.Remove(uid);
        _bakeJobs.Remove(uid);
    }

    #region Standalone Full-World Baking (No WorldGen / No Chunking)

    private sealed class MedievalWorldBakeJob
    {
        public EntityUid GridUid;
        public EntityUid MapUid;
        public ResPath ResPath;
        public int ChunkSize;
        public float RadiusTiles;
        public bool StripWorldGen;
        public List<Vector2i> Chunks = new();
        public int NextIndex;
        public int GeneratedChunks;
        public int SkippedChunks;
        public int SpawnedEntities;
        public int LastLoggedPercent = -10;
        public TimeSpan StartedAt;
        public bool WasChunkWorldInitialized;
        public bool WasChunkPreGenEnabled;
        public bool WasChunkMappingMode;
    }

    public bool TryStartBake(
        EntityUid gridUid,
        ResPath resPath,
        float radiusOverride,
        bool stripWorldGen,
        out string message)
    {
        if (_bakeJobs.ContainsKey(gridUid))
        {
            message = "A bake job is already running on this grid. Wait for completion or run 'mwgen_bake cancel'.";
            return false;
        }

        if (!_genQuery.TryGetComponent(gridUid, out var genComp) || !_gridQuery.TryGetComponent(gridUid, out _))
        {
            message = "Missing MedievalWorldGenComponent or MapGridComponent on grid.";
            return false;
        }

        if (!_xformQuery.TryGetComponent(gridUid, out var gridXform) || gridXform.MapUid is not { } mapUid)
        {
            message = "Grid is not parented to a valid map.";
            return false;
        }

        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
        {
            message = "Failed to initialize MedievalWorldGen runtime.";
            return false;
        }

        var radius = radiusOverride > 0f ? radiusOverride : MathF.Max(64f, genComp.IslandRadius + 48f);
        var chunkComp = CompOrNull<MedievalChunkWorldComponent>(gridUid);
        var chunkSize = Math.Max(4, chunkComp?.ChunkSize ?? MedievalChunkConstants.DefaultChunkSize);
        var radChunks = (int) MathF.Ceiling(radius / chunkSize);
        var originChunk = MedievalChunkConstants.WorldToChunk(genComp.WorldOrigin, chunkSize);
        var maxDistSq = (radius + chunkSize * 0.75f) * (radius + chunkSize * 0.75f);

        var candidates = new List<(Vector2i Coord, float DistSq)>();
        var skipped = 0;

        for (var cy = originChunk.Y - radChunks; cy <= originChunk.Y + radChunks; cy++)
        {
            for (var cx = originChunk.X - radChunks; cx <= originChunk.X + radChunks; cx++)
            {
                var coord = new Vector2i(cx, cy);
                var center = MedievalChunkConstants.ChunkToLocalCenter(coord, chunkSize);
                var distSq = Vector2.DistanceSquared(center, genComp.WorldOrigin);
                if (distSq > maxDistSq)
                    continue;

                if (chunkComp != null && _chunks.IsChunkLoaded(gridUid, coord))
                {
                    skipped++;
                    continue;
                }

                candidates.Add((coord, distSq));
            }
        }

        candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
        var chunkList = new List<Vector2i>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
            chunkList.Add(candidates[i].Coord);

        var job = new MedievalWorldBakeJob
        {
            GridUid = gridUid,
            MapUid = mapUid,
            ResPath = resPath.ToRootedPath(),
            ChunkSize = chunkSize,
            RadiusTiles = radius,
            StripWorldGen = stripWorldGen,
            Chunks = chunkList,
            SkippedChunks = skipped,
            StartedAt = _timing.RealTime
        };

        if (chunkComp != null)
        {
            // Temporarily pause chunk streaming so nothing duplicates or unloads while baking.
            job.WasChunkWorldInitialized = chunkComp.IsInitialized;
            job.WasChunkPreGenEnabled = chunkComp.EnableBackgroundPregen;
            job.WasChunkMappingMode = chunkComp.MappingMode;
            chunkComp.EnableBackgroundPregen = false;
            chunkComp.MappingMode = false;
            chunkComp.IsInitialized = false;
            Dirty(gridUid, chunkComp);
        }

        _bakeJobs[gridUid] = job;
        message = $"Started standalone bake to '{job.ResPath}': {chunkList.Count} chunks to generate ({skipped} already loaded/static kept), radius={radius:F0}t (diameter≈{radius * 2f:F0}t), stripWorldGen={stripWorldGen}. Progress logs every 10% to server console.";
        _sawmill.Info(message);
        if (radius > 1024f)
            _sawmill.Warning($"Large bake radius ({radius:F0}t -> diameter {radius * 2f:F0}t): expect a very large YAML file and high RAM usage.");
        return true;
    }

    public bool CancelBake(EntityUid gridUid, out string message)
    {
        if (!_bakeJobs.Remove(gridUid, out var job))
        {
            message = "No bake job is currently running on this grid.";
            return false;
        }

        if (TryComp<MedievalChunkWorldComponent>(gridUid, out var chunkComp))
        {
            chunkComp.IsInitialized = job.WasChunkWorldInitialized;
            chunkComp.EnableBackgroundPregen = job.WasChunkPreGenEnabled;
            chunkComp.MappingMode = job.WasChunkMappingMode;
            Dirty(gridUid, chunkComp);
        }

        message = $"Cancelled bake job at {job.NextIndex}/{job.Chunks.Count} chunks (generated chunks remain on the live grid).";
        _sawmill.Info(message);
        return true;
    }

    private void UpdateBakeJobs()
    {
        _bakeKeyBuffer.Clear();
        foreach (var k in _bakeJobs.Keys)
            _bakeKeyBuffer.Add(k);

        for (var kIdx = 0; kIdx < _bakeKeyBuffer.Count; kIdx++)
        {
            var gridUid = _bakeKeyBuffer[kIdx];
            if (!_bakeJobs.TryGetValue(gridUid, out var job))
                continue;

            if (!Exists(gridUid) || !Exists(job.MapUid) || !_gridQuery.TryGetComponent(gridUid, out var grid) || !_runtimes.TryGetValue(gridUid, out var rt))
            {
                _bakeJobs.Remove(gridUid);
                _sawmill.Error($"Bake aborted: grid {gridUid} or runtime disappeared.");
                continue;
            }

            // 1. Drain any leftover deferred spawns from earlier MappingMode preview.
            if (rt.PendingSpawns.Count > 0)
            {
                var drainStart = _timing.RealTime;
                var drained = 0;
                while (rt.PendingSpawns.Count > 0 && drained < 256 && (_timing.RealTime - drainStart).TotalMilliseconds < 16.0)
                {
                    var pending = rt.PendingSpawns.Peek();
                    if (pending.Cancelled || pending.NextIndex >= pending.Features.Count)
                    {
                        rt.PendingSpawns.Dequeue();
                        if (!pending.Cancelled)
                        {
                            rt.ActivePendingSpawns.Remove(pending.ChunkCoord);
                            rt.CachedBlockedTiles.Remove((pending.TileOrigin, pending.ChunkSize));
                        }
                        continue;
                    }

                    drained += SpawnFeatureSlice(gridUid, grid, rt, pending, 256 - drained, 16.0 - (_timing.RealTime - drainStart).TotalMilliseconds, minCount: 16);
                    if (pending.NextIndex >= pending.Features.Count)
                    {
                        rt.PendingSpawns.Dequeue();
                        rt.ActivePendingSpawns.Remove(pending.ChunkCoord);
                        rt.CachedBlockedTiles.Remove((pending.TileOrigin, pending.ChunkSize));
                    }
                }
                continue;
            }

            // 2. Generate queued chunks synchronously per-chunk, budgeted across ticks so the server never times out.
            var start = _timing.RealTime;
            var chunksThisTick = 0;
            while (job.NextIndex < job.Chunks.Count && chunksThisTick < 16)
            {
                if (chunksThisTick > 0 && (_timing.RealTime - start).TotalMilliseconds >= 15.0)
                    break;

                var coord = job.Chunks[job.NextIndex++];
                var origin = MedievalChunkConstants.ChunkToTileOrigin(coord, job.ChunkSize);
                var (_, spawned) = GenerateArea(gridUid, origin, job.ChunkSize, job.ChunkSize);
                job.GeneratedChunks++;
                job.SpawnedEntities += spawned;
                chunksThisTick++;
            }

            if (job.Chunks.Count > 0)
            {
                var pct = (int) ((long) job.NextIndex * 100 / job.Chunks.Count);
                if (pct >= job.LastLoggedPercent + 10 || job.NextIndex >= job.Chunks.Count)
                {
                    job.LastLoggedPercent = (pct / 10) * 10;
                    _sawmill.Info($"Bake progress: {job.NextIndex}/{job.Chunks.Count} ({pct}%), spawned={job.SpawnedEntities}, elapsed={(_timing.RealTime - job.StartedAt).TotalSeconds:F1}s");
                }
            }

            if (job.NextIndex < job.Chunks.Count)
                continue;

            // 3. Finalize and save standalone YAML map.
            _bakeJobs.Remove(gridUid);
            FinalizeBake(job);
        }
    }

    private void FinalizeBake(MedievalWorldBakeJob job)
    {
        var gridUid = job.GridUid;
        var mapUid = job.MapUid;

        // Clean runtime-only boundary & storage entities while keeping vanilla MapLight/MapAtmosphere/Gravity/RestrictedRange.
        if (TryComp<MedievalChunkWorldComponent>(gridUid, out var chunkComp))
        {
            if (chunkComp.BoundaryEntity is { } boundary && Exists(boundary))
                Del(boundary);
            if (chunkComp.StorageMapUid is { } storage && Exists(storage))
                Del(storage);
            chunkComp.BoundaryEntity = null;
            chunkComp.StorageMapUid = null;
        }

        if (TryComp<RestrictedRangeComponent>(mapUid, out var restricted))
        {
            restricted.BoundaryEntity = EntityUid.Invalid;
            Dirty(mapUid, restricted);
        }

        if (job.StripWorldGen)
        {
            var toDelete = new List<EntityUid>();
            var toStripLoaders = new List<EntityUid>();
            var toStripProtected = new List<EntityUid>();
            var toStripAnchors = new List<EntityUid>();
            var toStripAgents = new List<EntityUid>();

            var areaEnum = AllEntityQuery<MedievalChunkStaticAreaComponent, TransformComponent>();
            while (areaEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toDelete.Add(uid);
            }

            var riverEnum = AllEntityQuery<MedievalRiverAnchorComponent, TransformComponent>();
            while (riverEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toDelete.Add(uid);
            }

            var bridgeEnum = AllEntityQuery<MedievalBridgeMarkerComponent, TransformComponent>();
            while (bridgeEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toDelete.Add(uid);
            }

            var loaderEnum = AllEntityQuery<MedievalChunkLoaderComponent, TransformComponent>();
            while (loaderEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toStripLoaders.Add(uid);
            }

            var protEnum = AllEntityQuery<MedievalChunkProtectedComponent, TransformComponent>();
            while (protEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toStripProtected.Add(uid);
            }

            var anchorEnum = AllEntityQuery<MedievalChunkSpawnAnchorComponent, TransformComponent>();
            while (anchorEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toStripAnchors.Add(uid);
            }

            var agentEnum = AllEntityQuery<MedievalChunkBoundaryAgentComponent, TransformComponent>();
            while (agentEnum.MoveNext(out var uid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    toStripAgents.Add(uid);
            }

            for (var i = 0; i < toDelete.Count; i++)
            {
                if (Exists(toDelete[i]))
                    Del(toDelete[i]);
            }

            for (var i = 0; i < toStripLoaders.Count; i++)
                RemComp<MedievalChunkLoaderComponent>(toStripLoaders[i]);
            for (var i = 0; i < toStripProtected.Count; i++)
                RemComp<MedievalChunkProtectedComponent>(toStripProtected[i]);
            for (var i = 0; i < toStripAnchors.Count; i++)
                RemComp<MedievalChunkSpawnAnchorComponent>(toStripAnchors[i]);
            for (var i = 0; i < toStripAgents.Count; i++)
                RemComp<MedievalChunkBoundaryAgentComponent>(toStripAgents[i]);

            // Remove any stray MedievalWorldAnchorTile left over from earlier savemap/regen runs.
            var clearedAnchorTiles = 0;
            if (_gridQuery.TryGetComponent(gridUid, out var grid) &&
                _tileDefs.TryGetDefinition("MedievalWorldAnchorTile", out var anchorDef))
            {
                var anchorCoords = new List<(Vector2i, Tile)>();
                var hasOtherTile = false;
                var tileEnum = _mapSystem.GetAllTilesEnumerator(gridUid, grid, ignoreEmpty: true);
                while (tileEnum.MoveNext(out var tileRef))
                {
                    if (tileRef is not { } tr)
                        continue;

                    if (tr.Tile.TypeId == anchorDef.TileId)
                        anchorCoords.Add((tr.GridIndices, Tile.Empty));
                    else
                        hasOtherTile = true;
                }

                if (hasOtherTile && anchorCoords.Count > 0)
                {
                    _mapSystem.SetTiles(gridUid, grid, anchorCoords);
                    clearedAnchorTiles = anchorCoords.Count;
                }
            }

            RemComp<MedievalWorldGenComponent>(gridUid);
            RemComp<MedievalChunkWorldComponent>(gridUid);
            RemComp<MedievalSpaceWorldComponent>(mapUid);

            _sawmill.Info($"Stripped WorldGen/Chunking data (markersDeleted={toDelete.Count}, loaders={toStripLoaders.Count}, protected={toStripProtected.Count}, anchors={toStripAnchors.Count}, agents={toStripAgents.Count}, anchorTiles={clearedAnchorTiles}).");
        }
        else if (TryComp<MedievalChunkWorldComponent>(gridUid, out var keepComp))
        {
            keepComp.IsInitialized = job.WasChunkWorldInitialized;
            keepComp.EnableBackgroundPregen = false;
            keepComp.MappingMode = false;
            keepComp.SliceExistingOnInit = false;
            Dirty(gridUid, keepComp);
        }

        var ok = _mapLoader.TrySaveMap(mapUid, job.ResPath);
        var elapsed = (_timing.RealTime - job.StartedAt).TotalSeconds;
        if (ok)
        {
            _sawmill.Info($"Bake COMPLETE! Saved standalone map to UserData '{job.ResPath}' (generated={job.GeneratedChunks}, skipped={job.SkippedChunks}, entities={job.SpawnedEntities}, stripWorldGen={job.StripWorldGen}, elapsed={elapsed:F1}s).");
        }
        else
        {
            _sawmill.Error($"Bake TrySaveMap FAILED for '{job.ResPath}' after {elapsed:F1}s!");
        }
    }

    #endregion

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

        SyncRuntimeFromMap(gridUid, runtime);

        Dirty(gridUid, comp);
        _sawmill.Info($"Attached MedievalWorldGen on {ToPrettyString(gridUid)} (config={configProtoId}, seed={comp.Seed}, islandR={comp.IslandRadius}).");
        return true;
    }

    public EntityUid? FindWorldGenGridOnMap(MapId mapId)
    {
        var query = AllEntityQuery<MedievalWorldGenComponent, TransformComponent>();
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
            rt.Generator.SetBridgeMarkers(rt.BridgeMarkers);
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
            rt.Generator.SetBridgeMarkers(rt.BridgeMarkers);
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
            rt.Generator.SetBridgeMarkers(rt.BridgeMarkers);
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
        var query = AllEntityQuery<MedievalRiverAnchorComponent, TransformComponent>();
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

    public int RebuildBridgeMarkers(EntityUid gridUid)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return 0;

        rt.BridgeMarkers.Clear();
        var query = AllEntityQuery<MedievalBridgeMarkerComponent, TransformComponent>();
        while (query.MoveNext(out _, out var marker, out var xform))
        {
            if (xform.GridUid != gridUid)
                continue;

            rt.BridgeMarkers.Add(new MedievalBridgePointData(marker.Name, xform.LocalPosition, marker.Kind));
        }

        rt.Generator.SetBridgeMarkers(rt.BridgeMarkers);
        rt.Generator.RebuildRoadNetwork(rt.RoadNodes);
        InvalidateRuntimeCaches(rt);
        return rt.Generator.BridgeCount;
    }

    public void ClearRiverAnchors(EntityUid gridUid)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        var toDelete = new List<EntityUid>();
        var query = AllEntityQuery<MedievalRiverAnchorComponent, TransformComponent>();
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

    private void OnChunkQueryPregenBounds(EntityUid uid, MedievalWorldGenComponent comp, ref MedievalChunkQueryPregenBoundsEvent args)
    {
        if (!comp.Enabled || args.Handled)
            return;

        args.Handled = true;
        args.RadiusTiles = MathF.Max(64f, comp.IslandRadius + 48f);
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
        RebuildBridgeMarkers(uid);
    }

    private void OnQueryCartographerSilhouettes(ref MedievalCartographerQuerySilhouettesEvent args)
    {
        var query = AllEntityQuery<MedievalWorldGenComponent, TransformComponent>();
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
            $"WaterB: {rt.Generator.RiverBeachMinTiles}-{rt.Generator.RiverBeachMaxTiles} | RiverW: {rt.Generator.RiverMinWidth:F0}-{rt.Generator.RiverMaxWidth:F0} (Sh:{rt.Generator.RiverShallowMinTiles}-{rt.Generator.RiverShallowMaxTiles}) | " +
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
        SyncRuntimeFromMap(gridUid, rt);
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

        var editorMeta = TryLoadEditorMeta();
        SyncCustomBiomePalette(editorMeta?.CustomBiomeSlots);
        var roadTypes = BuildRoadTypeList(editorMeta?.RoadTypes);

        var imageMaps = MedievalWorldGenImageLoader.LoadFromResources(_res, config, _sawmill, roadTypes);

        var gen = new MedievalWorldGenerator(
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
            diffusionStrength,
            imageMaps);

        if (roadTypes.Count > 0)
            gen.SetRoadTypes(roadTypes);

        if (editorMeta != null)
        {
            var hasRotations = editorMeta.ZoneRotations != null && editorMeta.ZoneRotations.Count > 0;
            if (hasRotations)
                gen.SetEditorZoneRotations(editorMeta.ZoneRotations);

            if (editorMeta.BridgeOverrides != null && editorMeta.BridgeOverrides.Count > 0)
            {
                var ovs = new List<MedievalBridgeOverrideData>(editorMeta.BridgeOverrides.Count);
                foreach (var bo in editorMeta.BridgeOverrides)
                {
                    if (bo == null || string.IsNullOrWhiteSpace(bo.Id))
                        continue;
                    ovs.Add(new MedievalBridgeOverrideData(
                        bo.Id.Trim(),
                        bo.X,
                        bo.Y,
                        bo.Disabled,
                        string.IsNullOrWhiteSpace(bo.Kind) ? "Auto" : bo.Kind.Trim(),
                        string.IsNullOrWhiteSpace(bo.Orientation) ? "Auto" : bo.Orientation.Trim(),
                        bo.WidthTiles,
                        bo.ArchOffsetTiles,
                        bo.RotationDegrees));
                }
                gen.SetBridgeOverrides(ovs);
            }

            if (hasRotations)
            {
                gen.RebuildRiverNetwork(Array.Empty<MedievalRiverNodeData>());
                gen.RebuildCoveragePlacements();
            }

            if (hasRotations || roadTypes.Count > 0 || (editorMeta.BridgeOverrides != null && editorMeta.BridgeOverrides.Count > 0))
                gen.RebuildRoadNetwork(Array.Empty<Vector2>());
        }

        return gen;
    }

    private sealed class EditorMetaFile
    {
        public List<EditorCustomBiomeSlot>? CustomBiomeSlots { get; set; }
        public List<EditorBridgeOverride>? BridgeOverrides { get; set; }
        public List<EditorRoadType>? RoadTypes { get; set; }
        public Dictionary<string, float>? ZoneRotations { get; set; }
    }

    private sealed class EditorRoadType
    {
        public string? Id { get; set; }
        public byte ByteId { get; set; }
        public string? Name { get; set; }
        public string? Tile { get; set; }
        public string? EdgeTile { get; set; }
        public string? ColorHex { get; set; }
        public string? BridgeKind { get; set; }
    }

    private static List<MedievalRoadTypeData> BuildRoadTypeList(List<EditorRoadType>? raw)
    {
        var list = new List<MedievalRoadTypeData>();
        if (raw == null || raw.Count == 0)
            return list;

        foreach (var rt in raw)
        {
            if (rt == null || string.IsNullOrWhiteSpace(rt.Id) || rt.ByteId == 0 || rt.ByteId == byte.MaxValue)
                continue;
            byte r = 140, g = 98, b = 57;
            var h = (rt.ColorHex ?? string.Empty).Trim().TrimStart('#');
            if (h.Length == 3)
                h = $"{h[0]}{h[0]}{h[1]}{h[1]}{h[2]}{h[2]}";
            if (h.Length == 6 &&
                byte.TryParse(h.AsSpan(0, 2), NumberStyles.HexNumber, null, out var pr) &&
                byte.TryParse(h.AsSpan(2, 2), NumberStyles.HexNumber, null, out var pg) &&
                byte.TryParse(h.AsSpan(4, 2), NumberStyles.HexNumber, null, out var pb))
            {
                r = pr; g = pg; b = pb;
            }
            list.Add(new MedievalRoadTypeData(
                rt.Id.Trim(),
                rt.ByteId,
                rt.Name ?? string.Empty,
                string.IsNullOrWhiteSpace(rt.Tile) ? "FloorDirt" : rt.Tile.Trim(),
                rt.EdgeTile?.Trim() ?? string.Empty,
                string.IsNullOrWhiteSpace(rt.ColorHex) ? "#8c6239" : rt.ColorHex.Trim(),
                r, g, b,
                string.IsNullOrWhiteSpace(rt.BridgeKind) ? "Auto" : rt.BridgeKind.Trim()));
        }
        return list;
    }

    private sealed class EditorCustomBiomeSlot
    {
        public string? Id { get; set; }
        public byte ByteId { get; set; }
        public string? Label { get; set; }
        public string? Hex { get; set; }
    }

    private sealed class EditorBridgeOverride
    {
        public string? Id { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public bool Disabled { get; set; }
        public string? Kind { get; set; }
        public string? Orientation { get; set; }
        public int WidthTiles { get; set; }
        public float? ArchOffsetTiles { get; set; }
        public float RotationDegrees { get; set; }
    }

    private EditorMetaFile? TryLoadEditorMeta()
    {
        var path = new ResPath("/Prototypes/Imperial/Medieval/WorldGen/editor_meta.json");
        if (!_res.TryContentFileRead(path, out var stream))
            return null;

        try
        {
            using (stream)
            {
                return JsonSerializer.Deserialize<EditorMetaFile>(stream, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
        }
        catch (Exception ex)
        {
            _sawmill.Warning($"Failed to parse {path}: {ex.Message}");
            return null;
        }
    }

    private static void SyncCustomBiomePalette(List<EditorCustomBiomeSlot>? slots)
    {
        if (slots == null || slots.Count == 0)
        {
            MedievalWorldGenImageMaps.CustomBiomePalette = Array.Empty<MedievalBiomePaletteEntry>();
            return;
        }

        var list = new List<MedievalBiomePaletteEntry>(slots.Count);
        foreach (var s in slots)
        {
            if (string.IsNullOrWhiteSpace(s.Id) || s.ByteId < 16 || s.ByteId >= byte.MaxValue)
                continue;
            byte r = 91, g = 227, b = 157;
            var h = (s.Hex ?? string.Empty).Trim().TrimStart('#');
            if (h.Length == 3)
                h = $"{h[0]}{h[0]}{h[1]}{h[1]}{h[2]}{h[2]}";
            if (h.Length == 6 &&
                byte.TryParse(h.AsSpan(0, 2), NumberStyles.HexNumber, null, out var pr) &&
                byte.TryParse(h.AsSpan(2, 2), NumberStyles.HexNumber, null, out var pg) &&
                byte.TryParse(h.AsSpan(4, 2), NumberStyles.HexNumber, null, out var pb))
            {
                r = pr; g = pg; b = pb;
            }
            list.Add(new MedievalBiomePaletteEntry(
                (MedievalWorldGenBiome) s.ByteId,
                r, g, b,
                string.IsNullOrWhiteSpace(s.Hex) ? "#5be39d" : s.Hex.Trim(),
                string.IsNullOrWhiteSpace(s.Label) ? s.Id.Trim() : s.Label.Trim()));
        }

        MedievalWorldGenImageMaps.CustomBiomePalette = list.ToArray();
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
