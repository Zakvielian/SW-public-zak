using System.Numerics;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Decals;
using Content.Shared.Decals;
using Content.Shared.Ghost;
using Content.Shared.Imperial.Medieval.Chunking;
using Content.Shared.Mind.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Physics;
using Content.Shared.Salvage;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.Imperial.Medieval.Chunking;

/// <summary>
/// Pure server system managing a single shared MapGrid divided into chunks (default 16x16,
/// aligned 1:1 with RobustToolbox MapGrid chunks).
///
/// Completely decoupled from world generation:
/// - Static chunks are captured from mapper-authored tiles/entities/areas.
/// - Dynamic chunks emit <see cref="MedievalChunkPopulateEvent"/> so any external generator can fill them.
/// - Static area updates emit <see cref="MedievalChunkStaticAreasUpdatedEvent"/>.
/// - Debug overlay snapshots emit <see cref="MedievalChunkDebugInfoEvent"/>.
///
/// Works standalone on handcrafted maps OR paired with MedievalWorldGenSystem (or any custom generator).
/// </summary>
public sealed class MedievalChunkManagerSystem : EntitySystem
{
    private const int DebugUnloadedChunkRange = 12;
    private const string AnchorTileId = "MedievalWorldAnchorTile";
    private const float AutoPregenMaxRadiusTiles = 1280f;

    [Dependency] private readonly IDependencyCollection _deps = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly ILogManager _logManager = default!;
    [Dependency] private readonly ITileDefinitionManager _tileDefs = default!;
    [Dependency] private readonly AtmosphereSystem _atmos = default!;
    [Dependency] private readonly DecalSystem _decals = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly FixtureSystem _fixtures = default!;
    [Dependency] private readonly MapLoaderSystem _mapLoader = default!;
    [Dependency] private readonly MetaDataSystem _metaData = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private ISawmill _sawmill = default!;

    private readonly Dictionary<EntityUid, MedievalChunkWorldRuntime> _worlds = new();
    private readonly HashSet<EntityUid> _knownWorldGrids = new();
    private readonly Dictionary<ICommonSession, EntityUid?> _debugSubscribers = new();
    private readonly List<Vector2i> _tempCoords = new();
    private readonly Dictionary<Vector2i, float> _demandBuffer = new();
    private readonly HashSet<EntityUid> _unloadLookupBuffer = new();

    private EntityQuery<ActorComponent> _actorQuery;
    private EntityQuery<GhostComponent> _ghostQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MedievalChunkLoaderComponent> _loaderQuery;
    private EntityQuery<MedievalChunkProtectedComponent> _protectedQuery;
    private EntityQuery<MedievalChunkSpawnAnchorComponent> _anchorQuery;
    private EntityQuery<MedievalChunkWorldComponent> _worldQuery;
    private EntityQuery<MindContainerComponent> _mindQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _sawmill = _logManager.GetSawmill("medieval.chunking");

        _actorQuery = GetEntityQuery<ActorComponent>();
        _ghostQuery = GetEntityQuery<GhostComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _loaderQuery = GetEntityQuery<MedievalChunkLoaderComponent>();
        _protectedQuery = GetEntityQuery<MedievalChunkProtectedComponent>();
        _anchorQuery = GetEntityQuery<MedievalChunkSpawnAnchorComponent>();
        _worldQuery = GetEntityQuery<MedievalChunkWorldComponent>();
        _mindQuery = GetEntityQuery<MindContainerComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<MedievalChunkWorldComponent, ComponentStartup>(OnWorldStartup);
        SubscribeLocalEvent<MedievalChunkWorldComponent, MapInitEvent>(OnWorldMapInit);
        SubscribeLocalEvent<MedievalChunkWorldComponent, ComponentShutdown>(OnWorldShutdown);
        SubscribeLocalEvent<MedievalChunkWorldComponent, MedievalChunkMarkAreaEvent>(OnMarkArea);
        SubscribeLocalEvent<MedievalChunkWorldComponent, MedievalChunkQueryStaticAreasEvent>(OnQueryStaticAreas);
        SubscribeLocalEvent<MedievalChunkRequestLineEvent>(OnRequestLine);
        SubscribeLocalEvent<PlayerDetachedEvent>(OnPlayerDetached);
    }

    private void OnWorldStartup(EntityUid uid, MedievalChunkWorldComponent comp, ComponentStartup args)
    {
        _knownWorldGrids.Add(uid);
    }

    private void OnWorldMapInit(EntityUid uid, MedievalChunkWorldComponent comp, MapInitEvent args)
    {
        if (comp.IsInitialized)
        {
            var rt = EnsureRuntime(uid);
            if (rt != null)
                RestoreStaticChunksFromState(uid, comp, rt);
            return;
        }

        InitializeWorld(uid, comp.ChunkSize, comp.MaxWorldRange, comp.SliceExistingOnInit);
    }

    private void EnsureStorageMap(EntityUid gridUid, MedievalChunkWorldComponent comp)
    {
        if (comp.StorageMapUid is { } existing && Exists(existing))
            return;

        var storageMap = _mapSystem.CreateMap(out _, runMapInit: false);
        _metaData.SetEntityName(storageMap, $"MedievalChunkStorage ({ToPrettyString(gridUid)})");
        _mapSystem.SetPaused(storageMap, true);
        comp.StorageMapUid = storageMap;
    }

    private void RestoreStaticChunksFromState(EntityUid gridUid, MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime rt)
    {
        if (comp.EnableChunkUnload)
            EnsureStorageMap(gridUid, comp);

        EnsureWorldBoundary(gridUid, comp);

        rt.StaticChunkCoords.Clear();
        rt.StaticHubPositions.Clear();

        for (var i = 0; i < comp.StaticChunks.Count; i++)
        {
            var coord = comp.StaticChunks[i];
            if (!rt.StaticChunkCoords.Contains(coord))
                rt.StaticChunkCoords.Add(coord);
            var chunk = GetOrCreateChunk(rt, gridUid, coord, MedievalChunkKind.Static);
            chunk.Kind = MedievalChunkKind.Static;
            chunk.Tag = "Static";
            chunk.IsGenerated = true;
            chunk.State = MedievalChunkState.Loaded;
            rt.LoadedChunks.Add(coord);
        }

        var areaEnum = AllEntityQuery<MedievalChunkStaticAreaComponent, TransformComponent>();
        while (areaEnum.MoveNext(out _, out var area, out var ax))
        {
            if (ax.GridUid != gridUid)
                continue;

            var centerTile = new Vector2i((int) MathF.Floor(ax.LocalPosition.X), (int) MathF.Floor(ax.LocalPosition.Y));
            var minChunk = MedievalChunkConstants.TileToChunk(centerTile - area.HalfExtents, comp.ChunkSize);
            var maxChunk = MedievalChunkConstants.TileToChunk(centerTile + area.HalfExtents, comp.ChunkSize);
            for (var cy = minChunk.Y; cy <= maxChunk.Y; cy++)
            {
                for (var cx = minChunk.X; cx <= maxChunk.X; cx++)
                {
                    var coord = new Vector2i(cx, cy);
                    if (!rt.StaticChunkCoords.Contains(coord))
                        rt.StaticChunkCoords.Add(coord);
                    var chunk = GetOrCreateChunk(rt, gridUid, coord, MedievalChunkKind.Static);
                    chunk.Kind = MedievalChunkKind.Static;
                    chunk.Tag = "Static";
                    chunk.IsGenerated = true;
                    chunk.State = MedievalChunkState.Loaded;
                    rt.LoadedChunks.Add(coord);
                }
            }

            if (area.ReportAsHub)
                AddStaticHub(rt, ax.LocalPosition);
        }

        if (rt.StaticHubPositions.Count == 0 && rt.StaticChunkCoords.Count > 0)
            AddClusterHubPositions(rt, comp.ChunkSize);

        foreach (var coord in rt.LoadedChunks)
            UpdateNeighborMask(rt, coord);

        SyncStaticChunksToComponent(comp, rt);
        UpdateCounters(comp, rt);
        Dirty(gridUid, comp);
        RaiseStaticAreasUpdated(gridUid, rt, comp.ChunkSize);
    }

    private static void SyncStaticChunksToComponent(MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime rt)
    {
        comp.StaticChunks.Clear();
        comp.StaticChunks.AddRange(rt.StaticChunkCoords);
    }

    private void OnWorldShutdown(EntityUid uid, MedievalChunkWorldComponent comp, ComponentShutdown args)
    {
        if (comp.StorageMapUid is { } storage && Exists(storage) && !Terminating(storage))
            QueueDel(storage);

        if (comp.BoundaryEntity is { } boundary && Exists(boundary) && !Terminating(boundary))
            QueueDel(boundary);

        _worlds.Remove(uid);
        _knownWorldGrids.Remove(uid);
    }

    private void OnPlayerDetached(PlayerDetachedEvent args)
    {
        _debugSubscribers.Remove(args.Player);
    }

    private void OnMarkArea(EntityUid uid, MedievalChunkWorldComponent comp, ref MedievalChunkMarkAreaEvent args)
    {
        if (!TryGetRuntime(uid, out var rt) || rt == null)
            return;

        var minTile = new Vector2i((int) MathF.Floor(args.LocalBounds.Left), (int) MathF.Floor(args.LocalBounds.Bottom));
        var maxTile = new Vector2i((int) MathF.Floor(args.LocalBounds.Right), (int) MathF.Floor(args.LocalBounds.Top));
        var minChunk = MedievalChunkConstants.TileToChunk(minTile, comp.ChunkSize);
        var maxChunk = MedievalChunkConstants.TileToChunk(maxTile, comp.ChunkSize);

        var changedStatic = false;
        for (var cy = minChunk.Y; cy <= maxChunk.Y; cy++)
        {
            for (var cx = minChunk.X; cx <= maxChunk.X; cx++)
            {
                var coord = new Vector2i(cx, cy);
                var chunk = GetOrCreateChunk(rt, uid, coord, args.IsStatic ? MedievalChunkKind.Static : MedievalChunkKind.Dynamic);
                var wasStatic = chunk.Kind == MedievalChunkKind.Static;
                chunk.Kind = args.IsStatic ? MedievalChunkKind.Static : MedievalChunkKind.Dynamic;
                if (args.IsStatic)
                {
                    if (!rt.StaticChunkCoords.Contains(coord))
                        rt.StaticChunkCoords.Add(coord);
                    chunk.Tag = "Static";
                    chunk.IsGenerated = true;
                    if (!wasStatic)
                        changedStatic = true;
                }
                else
                {
                    if (rt.StaticChunkCoords.Remove(coord) || wasStatic)
                        changedStatic = true;
                }

                if (args.MarkLoaded)
                {
                    chunk.State = MedievalChunkState.Loaded;
                    chunk.IsGenerated = true;
                    rt.LoadedChunks.Add(coord);
                    UpdateNeighborMask(rt, coord);
                }
            }
        }

        UpdateCounters(comp, rt);
        if (changedStatic)
        {
            if (args.IsStatic)
                RefreshStaticHubs(uid, rt, comp.ChunkSize);
            SyncStaticChunksToComponent(comp, rt);
            Dirty(uid, comp);
            RaiseStaticAreasUpdated(uid, rt, comp.ChunkSize);
        }
    }

    private void RefreshStaticHubs(EntityUid gridUid, MedievalChunkWorldRuntime rt, int chunkSize)
    {
        rt.StaticHubPositions.Clear();
        var areaEnum = AllEntityQuery<MedievalChunkStaticAreaComponent, TransformComponent>();
        while (areaEnum.MoveNext(out _, out var area, out var ax))
        {
            if (ax.GridUid == gridUid && area.ReportAsHub)
                AddStaticHub(rt, ax.LocalPosition);
        }

        if (rt.StaticHubPositions.Count == 0 && rt.StaticChunkCoords.Count > 0)
            AddClusterHubPositions(rt, chunkSize);
    }

    private void OnQueryStaticAreas(EntityUid uid, MedievalChunkWorldComponent comp, ref MedievalChunkQueryStaticAreasEvent args)
    {
        if (!TryGetRuntime(uid, out var rt) || rt == null)
            return;

        args.StaticHubPositions.AddRange(rt.StaticHubPositions);
        AppendStaticChunkBounds(rt, comp.ChunkSize, args.StaticChunkBounds);
    }

    private void RaiseStaticAreasUpdated(EntityUid gridUid, MedievalChunkWorldRuntime runtime, int chunkSize)
    {
        var bounds = new List<Box2>(runtime.StaticChunkCoords.Count);
        AppendStaticChunkBounds(runtime, chunkSize, bounds);
        var updatedEv = new MedievalChunkStaticAreasUpdatedEvent(gridUid, runtime.StaticHubPositions, bounds);
        RaiseLocalEvent(gridUid, ref updatedEv, broadcast: true);
    }

    private static void AppendStaticChunkBounds(MedievalChunkWorldRuntime runtime, int chunkSize, List<Box2> target)
    {
        foreach (var coord in runtime.StaticChunkCoords)
        {
            var minX = coord.X * chunkSize;
            var minY = coord.Y * chunkSize;
            target.Add(new Box2(minX, minY, minX + chunkSize, minY + chunkSize));
        }
    }

    #region Public World Initialization & Boundary API

    /// <summary>
    /// Initializes a single shared MapGrid as a seamless chunked world.
    /// Does not attach or require any procedural world generator.
    /// </summary>
    public bool InitializeWorld(
        EntityUid gridUid,
        int chunkSize = MedievalChunkConstants.DefaultChunkSize,
        float? maxWorldRangeOverride = null,
        bool sliceExistingMap = true,
        bool forceReset = false)
    {
        if (!_gridQuery.HasComponent(gridUid))
        {
            _sawmill.Error($"Cannot initialize chunk world on {ToPrettyString(gridUid)}: missing MapGridComponent.");
            return false;
        }

        var comp = EnsureComp<MedievalChunkWorldComponent>(gridUid);
        if (comp.IsInitialized && _worlds.ContainsKey(gridUid) && !forceReset)
        {
            // Prevent accidental wiping of runtime.Chunks which would leave orphan tiles on the grid.
            _sawmill.Warning($"Chunk world on {ToPrettyString(gridUid)} is already initialized. Pass forceReset=true to reset.");
            if (maxWorldRangeOverride is { } r)
                SetMaxWorldRange(gridUid, r, comp);
            if (sliceExistingMap)
                CaptureStaticChunks(gridUid, _worlds[gridUid], comp);
            return true;
        }

        comp.ChunkSize = Math.Max(4, chunkSize);
        comp.MaxWorldRange = MathF.Max(comp.ChunkSize * 2f, maxWorldRangeOverride ?? comp.MaxWorldRange);
        comp.SliceExistingOnInit = sliceExistingMap;

        if (comp.EnableChunkUnload)
            EnsureStorageMap(gridUid, comp);

        var runtime = new MedievalChunkWorldRuntime(gridUid);
        _worlds[gridUid] = runtime;

        EnsureWorldBoundary(gridUid, comp);
        comp.IsInitialized = true;

        if (sliceExistingMap)
            CaptureStaticChunks(gridUid, runtime, comp);

        UpdateCounters(comp, runtime);
        Dirty(gridUid, comp);

        runtime.DemandTimer = comp.DemandUpdateInterval;
        _sawmill.Info(
            $"Initialized Medieval chunk world on {ToPrettyString(gridUid)} (chunkSize={comp.ChunkSize}, maxR={comp.MaxWorldRange}, static={comp.StaticChunkCount}).");
        return true;
    }

    /// <summary>
    /// Reuses the project's planet boundary system (RestrictedRangeComponent):
    /// - Sets RestrictedRangeComponent on the map entity so StencilOverlay.RestrictedRange draws the border shader.
    /// - Spawns a smooth 64-segment circular ChainShape physics barrier matching MaxWorldRange.
    /// </summary>
    public void EnsureWorldBoundary(EntityUid gridUid, MedievalChunkWorldComponent? comp = null)
    {
        if (!Resolve(gridUid, ref comp))
            return;

        if (!_xformQuery.TryGetComponent(gridUid, out var gridXform) || gridXform.MapUid is not { } mapUid)
            return;

        var restricted = EnsureComp<RestrictedRangeComponent>(mapUid);
        restricted.Origin = comp.WorldOrigin;
        restricted.Range = comp.MaxWorldRange;
        Dirty(mapUid, restricted);

        if (comp.BoundaryEntity is { } oldBoundary && Exists(oldBoundary))
            QueueDel(oldBoundary);

        if (restricted.BoundaryEntity != EntityUid.Invalid && Exists(restricted.BoundaryEntity))
        {
            QueueDel(restricted.BoundaryEntity);
            restricted.BoundaryEntity = EntityUid.Invalid;
        }

        var boundaryUid = Spawn(null, new EntityCoordinates(gridUid, comp.WorldOrigin));
        _metaData.SetEntityName(boundaryUid, "MedievalWorldBoundary");
        var physics = AddComp<PhysicsComponent>(boundaryUid);
        var chain = new ChainShape();
        var radius = comp.MaxWorldRange + 0.25f;
        // Build vertices manually: ChainShape.CreateLoop(pos, radius, outer, count) multiplies radius * count and stackallocs!
        var segments = Math.Clamp(
            (int) MathF.Ceiling(MathF.Tau * radius / 128f),
            MedievalChunkConstants.BoundaryCircleSegments,
            256);
        var arcLength = MathF.Tau / segments;
        var vertices = new Vector2[segments];
        for (var i = 0; i < segments; i++)
        {
            // CW winding matches outer: false (blocks entities from leaving the inside of the boundary).
            var angle = -arcLength * i;
            vertices[i] = new Vector2(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
        }

        chain.CreateLoop(vertices);
        _fixtures.TryCreateFixture(
            boundaryUid,
            chain,
            "medieval-world-boundary",
            collisionLayer: (int) (CollisionGroup.HighImpassable | CollisionGroup.Impassable | CollisionGroup.LowImpassable),
            body: physics);
        _physics.WakeBody(boundaryUid, body: physics);
        AddComp<BoundaryComponent>(boundaryUid);

        comp.BoundaryEntity = boundaryUid;
        restricted.BoundaryEntity = boundaryUid;
        Dirty(mapUid, restricted);
    }

    public void SetMaxWorldRange(EntityUid gridUid, float newRange, MedievalChunkWorldComponent? comp = null)
    {
        if (!Resolve(gridUid, ref comp))
            return;

        comp.MaxWorldRange = MathF.Max(comp.ChunkSize * 2f, newRange);
        EnsureWorldBoundary(gridUid, comp);
        Dirty(gridUid, comp);
    }

    /// <summary>
    /// Scans all handcrafted tiles, entities, and MedievalChunkStaticArea markers on the grid,
    /// tagging intersecting chunks as Static and raising <see cref="MedievalChunkStaticAreasUpdatedEvent"/>
    /// so external systems (like a road generator) can react independently.
    /// </summary>
    public int CaptureStaticChunks(EntityUid gridUid, MedievalChunkWorldRuntime? runtime = null, MedievalChunkWorldComponent? comp = null)
    {
        if (!Resolve(gridUid, ref comp) || !_gridQuery.TryGetComponent(gridUid, out var grid))
            return 0;

        runtime ??= EnsureRuntime(gridUid);
        if (runtime == null)
            return 0;

        var discovered = new HashSet<Vector2i>();
        runtime.StaticHubPositions.Clear();

        var tileEnum = _mapSystem.GetAllTilesEnumerator(gridUid, grid, ignoreEmpty: true);
        while (tileEnum.MoveNext(out var tileRef))
        {
            if (tileRef is not { } tr)
                continue;

            discovered.Add(MedievalChunkConstants.TileToChunk(tr.GridIndices, comp.ChunkSize));
        }

        if (_xformQuery.TryGetComponent(gridUid, out var gridXform))
        {
            var children = gridXform.ChildEnumerator;
            while (children.MoveNext(out var child))
            {
                if (child == comp.BoundaryEntity)
                    continue;

                if (!_xformQuery.TryGetComponent(child, out var cx))
                    continue;

                discovered.Add(MedievalChunkConstants.WorldToChunk(cx.LocalPosition, comp.ChunkSize));
            }
        }

        var areaEnum = AllEntityQuery<MedievalChunkStaticAreaComponent, TransformComponent>();
        while (areaEnum.MoveNext(out _, out var area, out var ax))
        {
            if (ax.GridUid != gridUid)
                continue;

            var centerTile = new Vector2i((int) MathF.Floor(ax.LocalPosition.X), (int) MathF.Floor(ax.LocalPosition.Y));
            var minChunk = MedievalChunkConstants.TileToChunk(centerTile - area.HalfExtents, comp.ChunkSize);
            var maxChunk = MedievalChunkConstants.TileToChunk(centerTile + area.HalfExtents, comp.ChunkSize);

            for (var cy = minChunk.Y; cy <= maxChunk.Y; cy++)
            {
                for (var cx = minChunk.X; cx <= maxChunk.X; cx++)
                    discovered.Add(new Vector2i(cx, cy));
            }

            if (area.ReportAsHub)
                AddStaticHub(runtime, ax.LocalPosition);
        }

        var newlyTagged = 0;
        foreach (var coord in discovered)
        {
            var chunk = GetOrCreateChunk(runtime, gridUid, coord, MedievalChunkKind.Static);
            if (chunk.Kind != MedievalChunkKind.Static)
            {
                chunk.Kind = MedievalChunkKind.Static;
                chunk.Tag = "Static";
                newlyTagged++;
            }
            else if (!runtime.StaticChunkCoords.Contains(coord))
            {
                newlyTagged++;
            }

            if (!runtime.StaticChunkCoords.Contains(coord))
                runtime.StaticChunkCoords.Add(coord);

            chunk.IsGenerated = true;
            chunk.State = MedievalChunkState.Loaded;
            runtime.LoadedChunks.Add(coord);
        }

        if (runtime.StaticHubPositions.Count == 0 && runtime.StaticChunkCoords.Count > 0)
            AddClusterHubPositions(runtime, comp.ChunkSize);

        SyncStaticChunksToComponent(comp, runtime);
        Dirty(gridUid, comp);
        RaiseStaticAreasUpdated(gridUid, runtime, comp.ChunkSize);

        foreach (var coord in runtime.LoadedChunks)
            UpdateNeighborMask(runtime, coord);

        UpdateCounters(comp, runtime);
        return newlyTagged;
    }

    private void AddClusterHubPositions(MedievalChunkWorldRuntime runtime, int chunkSize)
    {
        var unvisited = new HashSet<Vector2i>(runtime.StaticChunkCoords);
        var queue = new Queue<Vector2i>();

        while (unvisited.Count > 0)
        {
            var seed = default(Vector2i);
            foreach (var c in unvisited)
            {
                seed = c;
                break;
            }

            unvisited.Remove(seed);
            queue.Enqueue(seed);
            var sum = Vector2.Zero;
            var count = 0;

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                sum += MedievalChunkConstants.ChunkToLocalCenter(cur, chunkSize);
                count++;

                ReadOnlySpan<Vector2i> dirs =
                [
                    new(1, 0), new(-1, 0), new(0, 1), new(0, -1)
                ];

                foreach (var d in dirs)
                {
                    var next = cur + d;
                    if (unvisited.Remove(next))
                        queue.Enqueue(next);
                }
            }

            if (count > 0)
                AddStaticHub(runtime, sum / count);
        }
    }

    private static void AddStaticHub(MedievalChunkWorldRuntime runtime, Vector2 localPos)
    {
        for (var i = 0; i < runtime.StaticHubPositions.Count; i++)
        {
            if (Vector2.DistanceSquared(runtime.StaticHubPositions[i], localPos) < 32f * 32f)
                return;
        }

        runtime.StaticHubPositions.Add(localPos);
    }

    #endregion

    #region Public Query & Admin Control API

    public bool TryGetRuntime(EntityUid gridUid, out MedievalChunkWorldRuntime? runtime)
    {
        if (_worlds.TryGetValue(gridUid, out runtime))
            return true;

        if (_worldQuery.TryGetComponent(gridUid, out var comp) && comp.IsInitialized)
        {
            runtime = EnsureRuntime(gridUid);
            return runtime != null;
        }

        runtime = null;
        return false;
    }

    public EntityUid? FindWorldGridOnMap(MapId mapId)
    {
        var query = AllEntityQuery<MedievalChunkWorldComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.MapID == mapId)
                return uid;
        }

        return null;
    }

    public bool IsChunkLoaded(EntityUid gridUid, Vector2i coord)
    {
        return _worlds.TryGetValue(gridUid, out var rt) && rt.LoadedChunks.Contains(coord);
    }

    public MedievalChunkInfo? GetChunkInfo(EntityUid gridUid, Vector2i coord)
    {
        if (!_worlds.TryGetValue(gridUid, out var rt) || !rt.Chunks.TryGetValue(coord, out var c))
            return null;

        return new MedievalChunkInfo(
            c.Coord,
            c.Kind,
            c.State,
            c.Tag,
            c.IsGenerated,
            c.IsDirty,
            c.IsPinned,
            c.HasActiveLoader,
            c.SavedEntityCount,
            c.SavedDecals.Count,
            c.PendingSpawns.Count,
            GetRemainingUnloadSeconds(rt, c),
            c.LoadedNeighbors);
    }

    public MedievalChunkData GetOrCreateChunk(
        MedievalChunkWorldRuntime runtime,
        EntityUid gridUid,
        Vector2i coord,
        MedievalChunkKind defaultKind = MedievalChunkKind.Dynamic)
    {
        if (runtime.Chunks.TryGetValue(coord, out var existing))
            return existing;

        var chunk = new MedievalChunkData(coord, defaultKind);
        runtime.Chunks[coord] = chunk;

        var ev = new MedievalChunkCreatedEvent(gridUid, coord, defaultKind);
        RaiseLocalEvent(gridUid, ref ev, broadcast: true);
        return chunk;
    }

    public void SetChunkPinned(EntityUid gridUid, Vector2i coord, bool pinned)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        var chunk = GetOrCreateChunk(rt, gridUid, coord);
        chunk.IsPinned = pinned;
        if (pinned)
        {
            rt.PinnedChunks.Add(coord);
            EnqueueLoad(rt, chunk);
        }
        else
        {
            rt.PinnedChunks.Remove(coord);
        }
    }

    public void SetChunkStatic(EntityUid gridUid, Vector2i coord, bool isStatic)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return;

        var chunk = GetOrCreateChunk(rt, gridUid, coord, isStatic ? MedievalChunkKind.Static : MedievalChunkKind.Dynamic);
        var wasStatic = chunk.Kind == MedievalChunkKind.Static;
        chunk.Kind = isStatic ? MedievalChunkKind.Static : MedievalChunkKind.Dynamic;

        if (isStatic)
        {
            if (!rt.StaticChunkCoords.Contains(coord))
                rt.StaticChunkCoords.Add(coord);
            chunk.IsGenerated = true;
            chunk.Tag = "Static";
        }
        else
        {
            rt.StaticChunkCoords.Remove(coord);
            if (chunk.Tag == "Static")
                chunk.Tag = "Dynamic";
        }

        if (_worldQuery.TryGetComponent(gridUid, out var comp))
        {
            SyncStaticChunksToComponent(comp, rt);
            UpdateCounters(comp, rt);
            Dirty(gridUid, comp);
            if (wasStatic != isStatic)
                RaiseStaticAreasUpdated(gridUid, rt, comp.ChunkSize);
        }
    }

    /// <summary>
    /// Clears all non-Static (Dynamic) chunks (tiles, parked/serialized data, and non-protected entities)
    /// while leaving every Static chunk completely untouched so the generator can be restarted cleanly.
    /// </summary>
    public int ResetDynamicChunks(EntityUid gridUid, bool deleteImmediately = false)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null ||
            !_worldQuery.TryGetComponent(gridUid, out var comp) ||
            !_gridQuery.TryGetComponent(gridUid, out var grid))
        {
            return 0;
        }

        var chunkSize = comp.ChunkSize;
        var dynamicCoords = new List<Vector2i>();
        foreach (var (coord, chunk) in rt.Chunks)
        {
            if (chunk.Kind == MedievalChunkKind.Static)
                continue;
            dynamicCoords.Add(coord);
        }

        var tilesToClear = new List<(Vector2i, Tile)>();
        var toDelete = new List<EntityUid>();

        for (var i = 0; i < dynamicCoords.Count; i++)
        {
            var coord = dynamicCoords[i];
            if (!rt.Chunks.TryGetValue(coord, out var chunk))
                continue;

            var localBounds = MedievalChunkConstants.ChunkToLocalBounds(coord, chunkSize);

            if (rt.LoadedChunks.Contains(coord))
            {
                _unloadLookupBuffer.Clear();
                _lookup.GetLocalEntitiesIntersecting(gridUid, localBounds, _unloadLookupBuffer, LookupFlags.Uncontained);
                foreach (var child in _unloadLookupBuffer)
                {
                    if (child == comp.BoundaryEntity || !_xformQuery.TryGetComponent(child, out var cx) || cx.ParentUid != gridUid)
                        continue;
                    if (!localBounds.Contains(cx.LocalPosition))
                        continue;
                    if (BlocksChunkUnload(child) || ShouldParkInsteadOfSerialize(child) || HasComp<MedievalChunkStaticAreaComponent>(child))
                        continue;
                    // Also keep any mapper markers (river anchors, bridge markers, etc.) intact.
                    if (TryComp<MetaDataComponent>(child, out var meta) &&
                        (meta.EntityName.StartsWith("RiverAnchor:", StringComparison.Ordinal) ||
                         meta.EntityName.StartsWith("BridgeMarker:", StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    toDelete.Add(child);
                }

                var tileEnum = _mapSystem.GetTilesEnumerator(gridUid, grid, localBounds, ignoreEmpty: true);
                while (tileEnum.MoveNext(out var tileRef))
                    tilesToClear.Add((tileRef.GridIndices, Tile.Empty));

                if (HasComp<DecalGridComponent>(gridUid))
                {
                    var decals = _decals.GetDecalsIntersecting(gridUid, localBounds);
                    foreach (var (decalId, _) in decals)
                        _decals.RemoveDecal(gridUid, decalId);
                }
            }

            // Delete parked entities that belonged to this dynamic chunk.
            for (var pi = 0; pi < chunk.ParkedEntities.Count; pi++)
            {
                var pEnt = chunk.ParkedEntities[pi].Uid;
                if (Exists(pEnt) && !Terminating(pEnt) && !BlocksChunkUnload(pEnt) && !ShouldParkInsteadOfSerialize(pEnt))
                    toDelete.Add(pEnt);
            }

            rt.LoadedChunks.Remove(coord);
            rt.PendingUnloadChunks.Remove(coord);
            rt.Chunks.Remove(coord);
        }

        EnsureGridNotEmptyAfterClear(gridUid, grid, tilesToClear);
        if (tilesToClear.Count > 0)
            _mapSystem.SetTiles(gridUid, grid, tilesToClear);
        else if (!HasAnyNonEmptyTile(gridUid, grid) && _tileDefs.TryGetDefinition(AnchorTileId, out var anchorDef))
            _mapSystem.SetTile(gridUid, grid, Vector2i.Zero, new Tile(anchorDef.TileId));

        for (var i = 0; i < toDelete.Count; i++)
        {
            var ent = toDelete[i];
            if (!Exists(ent) || Terminating(ent))
                continue;

            if (deleteImmediately)
                Del(ent);
            else
                QueueDel(ent);
        }

        rt.LoadQueue.Clear();
        rt.ResetPregen();
        UpdateCounters(comp, rt);
        Dirty(gridUid, comp);
        rt.DemandTimer = comp.DemandUpdateInterval;
        return dynamicCoords.Count;
    }

    public void SetChunkUnloadEnabled(EntityUid gridUid, bool enabled)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null || !_worldQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.EnableChunkUnload = enabled;
        if (enabled)
            EnsureStorageMap(gridUid, comp);
        else
            CancelAllPendingUnloads(rt);

        rt.DemandTimer = comp.DemandUpdateInterval;
        Dirty(gridUid, comp);
    }

    public void ConfigureBackgroundPregen(EntityUid gridUid, bool enabled, float? radiusTiles = null)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null || !_worldQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.EnableBackgroundPregen = enabled;
        if (radiusTiles is { } r)
        {
            comp.PregenRadius = MathF.Max(0f, r);
            rt.ResetPregen();
        }

        Dirty(gridUid, comp);
    }

    private static void CancelAllPendingUnloads(MedievalChunkWorldRuntime rt)
    {
        foreach (var coord in rt.PendingUnloadChunks)
        {
            if (rt.Chunks.TryGetValue(coord, out var ch) && ch.State == MedievalChunkState.PendingUnload)
            {
                ch.State = MedievalChunkState.Loaded;
                ch.UnloadGeneration++;
            }
        }
        rt.PendingUnloadChunks.Clear();
        rt.PendingUnloadQueue.Clear();
    }

    public void SetMappingMode(EntityUid gridUid, bool enabled, int? ghostLoadRadius = null)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null || !_worldQuery.TryGetComponent(gridUid, out var comp))
            return;

        comp.MappingMode = enabled;
        if (ghostLoadRadius is { } gr)
            comp.MappingGhostLoadRadius = Math.Clamp(gr, 0, 12);

        if (enabled)
            CancelAllPendingUnloads(rt);

        rt.DemandTimer = comp.DemandUpdateInterval;
        Dirty(gridUid, comp);
    }

    public bool ForceLoadChunk(EntityUid gridUid, Vector2i coord, bool pin = false)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return false;

        if (!_worldQuery.TryGetComponent(gridUid, out var comp))
            return false;

        var chunk = GetOrCreateChunk(rt, gridUid, coord);
        if (pin)
        {
            chunk.IsPinned = true;
            rt.PinnedChunks.Add(coord);
        }

        return LoadChunkNow(gridUid, comp, rt, chunk);
    }

    public bool ForceUnloadChunk(EntityUid gridUid, Vector2i coord, bool ignorePin = false)
    {
        if (!TryGetRuntime(gridUid, out var rt) || rt == null)
            return false;

        if (!_worldQuery.TryGetComponent(gridUid, out var comp))
            return false;

        if (!rt.Chunks.TryGetValue(coord, out var chunk))
            return false;

        if (ignorePin)
        {
            chunk.IsPinned = false;
            rt.PinnedChunks.Remove(coord);
        }

        return UnloadChunkNow(gridUid, comp, rt, chunk, force: true);
    }

    public void ToggleDebugOverlay(ICommonSession session, EntityUid? targetGrid = null)
    {
        SetDebugOverlay(session, !_debugSubscribers.ContainsKey(session), targetGrid);
    }

    public void SetDebugOverlay(ICommonSession session, bool enabled, EntityUid? targetGrid = null)
    {
        if (!enabled)
        {
            _debugSubscribers.Remove(session);
            RaiseNetworkEvent(new MedievalChunkDebugToggleEvent(false), session);
            return;
        }

        _debugSubscribers[session] = targetGrid;
        RaiseNetworkEvent(new MedievalChunkDebugToggleEvent(true), session);
    }

    #endregion

    #region Main Update Loop (Budgeted Streaming + Boundary Tracking)

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_worlds.Count == 0 && _knownWorldGrids.Count == 0)
            return;

        if (_worlds.Count > 0)
            UpdateBoundaryAgents();

        var worldEnum = AllEntityQuery<MedievalChunkWorldComponent>();
        while (worldEnum.MoveNext(out var gridUid, out var comp))
        {
            if (!comp.IsInitialized)
                continue;

            // Only MappingMode maps keep streaming/generating while paused; normal paused maps stay frozen.
            if (!comp.MappingMode && Paused(gridUid))
                continue;

            var hadRuntime = _worlds.TryGetValue(gridUid, out var runtime);
            runtime ??= EnsureRuntime(gridUid);
            if (runtime == null)
                continue;

            if (!hadRuntime)
                RestoreStaticChunksFromState(gridUid, comp, runtime);

            runtime.ElapsedClock += frameTime;
            runtime.DemandTimer += frameTime;
            if (runtime.DemandTimer >= comp.DemandUpdateInterval)
            {
                var dt = runtime.DemandTimer;
                runtime.DemandTimer = 0f;
                EvaluateDemand(gridUid, comp, runtime, dt);
            }

            TickPendingUnloads(gridUid, comp, runtime);
            TickActiveParking(gridUid, comp, runtime);
            ProcessLoadQueue(gridUid, comp, runtime);
            TickActiveUnparking(gridUid, comp, runtime);
            TickBackgroundPregen(gridUid, comp, runtime);
            UpdateCounters(comp, runtime);

            if (_debugSubscribers.Count > 0)
            {
                runtime.DebugSyncTimer += frameTime;
                if (runtime.DebugSyncTimer >= MedievalChunkConstants.DefaultDebugSyncInterval)
                {
                    runtime.DebugSyncTimer = 0f;
                    SendDebugSnapshots(gridUid, comp, runtime);
                }
            }
        }
    }

    private void EvaluateDemand(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        float deltaTime)
    {
        _demandBuffer.Clear();
        runtime.NextDemandPositions.Clear();
        var gridMapUid = _xformQuery.GetComponent(gridUid).MapUid;
        var safeDt = MathF.Max(0.01f, deltaTime);

        // 1. Players with Mind/Actor (and ghosts with their own radius) + narrow forward velocity lookahead.
        var mindEnum = AllEntityQuery<MindContainerComponent, TransformComponent>();
        while (mindEnum.MoveNext(out var uid, out var mind, out var xform))
        {
            if (!mind.HasMind && !_actorQuery.HasComponent(uid))
                continue;

            if (xform.MapUid != gridMapUid)
                continue;

            var localPos = ToGridLocalPos(gridUid, xform);
            var center = MedievalChunkConstants.WorldToChunk(localPos, comp.ChunkSize);
            var radius = _ghostQuery.HasComponent(uid)
                ? (comp.MappingMode ? comp.MappingGhostLoadRadius : comp.GhostLoadRadius)
                : comp.LoadRadius;
            if (radius < 0)
                continue;

            MarkDemandSquare(center, radius, comp);
            runtime.NextDemandPositions[uid] = localPos;

            if (runtime.LastDemandPositions.TryGetValue(uid, out var prevPos))
                MarkMovementLookahead(localPos, prevPos, safeDt, radius, comp);
        }

        // Swap position maps with zero allocations and automatic pruning of detached entities.
        (runtime.LastDemandPositions, runtime.NextDemandPositions) = (runtime.NextDemandPositions, runtime.LastDemandPositions);
        runtime.NextDemandPositions.Clear();

        // 2. ChunkLoader anchors (bases, beacons, carts, ships, quest objects).
        var loaderEnum = AllEntityQuery<MedievalChunkLoaderComponent, TransformComponent>();
        while (loaderEnum.MoveNext(out _, out var loader, out var xform))
        {
            if (!loader.Enabled)
                continue;

            if (xform.MapUid != gridMapUid)
                continue;

            var localPos = ToGridLocalPos(gridUid, xform);
            var center = MedievalChunkConstants.WorldToChunk(localPos, comp.ChunkSize);
            MarkDemandSquare(center, Math.Max(0, loader.RadiusInChunks), comp);
        }

        // 3. Protected entities that require their chunk to stay loaded.
        var protEnum = AllEntityQuery<MedievalChunkProtectedComponent, TransformComponent>();
        while (protEnum.MoveNext(out _, out var prot, out var xform))
        {
            if (!prot.KeepChunkLoaded || xform.GridUid != gridUid)
                continue;

            var center = MedievalChunkConstants.WorldToChunk(xform.LocalPosition, comp.ChunkSize);
            RecordDemand(center, 0f);
        }

        // 4. Pinned chunks.
        foreach (var pinned in runtime.PinnedChunks)
            RecordDemand(pinned, -1f);

        // 5. Temporary ray-requested chunks (low priority so ground beneath players always loads first).
        if (runtime.TemporaryDemandDeadlines.Count > 0)
        {
            runtime.TempExpiredBuffer.Clear();
            foreach (var (coord, deadline) in runtime.TemporaryDemandDeadlines)
            {
                if (deadline <= runtime.ElapsedClock)
                    runtime.TempExpiredBuffer.Add(coord);
                else
                    RecordDemand(coord, 100f);
            }

            for (var i = 0; i < runtime.TempExpiredBuffer.Count; i++)
                runtime.TemporaryDemandDeadlines.Remove(runtime.TempExpiredBuffer[i]);
            runtime.TempExpiredBuffer.Clear();
        }

        if (runtime.SourceLineCooldowns.Count > 128)
        {
            runtime.CooldownExpiredBuffer.Clear();
            foreach (var (src, nextAllowed) in runtime.SourceLineCooldowns)
            {
                if (nextAllowed <= runtime.ElapsedClock)
                    runtime.CooldownExpiredBuffer.Add(src);
            }

            for (var i = 0; i < runtime.CooldownExpiredBuffer.Count; i++)
                runtime.SourceLineCooldowns.Remove(runtime.CooldownExpiredBuffer[i]);
            runtime.CooldownExpiredBuffer.Clear();
        }

        // O(active) reset instead of scanning every chunk ever visited.
        foreach (var activeCoord in runtime.ActiveLoaderChunks)
        {
            if (runtime.Chunks.TryGetValue(activeCoord, out var activeChunk))
                activeChunk.HasActiveLoader = false;
        }

        runtime.ActiveLoaderChunks.Clear();
        runtime.QueueSortBuffer.Clear();

        foreach (var (coord, distSq) in _demandBuffer)
        {
            var chunk = GetOrCreateChunk(runtime, gridUid, coord);
            chunk.HasActiveLoader = true;
            runtime.ActiveLoaderChunks.Add(coord);

            if (chunk.State == MedievalChunkState.PendingUnload)
            {
                chunk.State = MedievalChunkState.Loaded;
                CancelPendingUnload(runtime, chunk);
                if (chunk.IsParking)
                    AbortParkingToLoaded(gridUid, runtime, chunk);
            }
            else if (chunk.State == MedievalChunkState.Unloaded)
            {
                runtime.QueueSortBuffer.Add((coord, distSq));
            }
        }

        // Enqueue closest chunks first so the tile right under the player always loads immediately.
        if (runtime.QueueSortBuffer.Count > 1)
            runtime.QueueSortBuffer.Sort(static (a, b) => a.PriorityDistSq.CompareTo(b.PriorityDistSq));

        for (var i = 0; i < runtime.QueueSortBuffer.Count; i++)
        {
            var coord = runtime.QueueSortBuffer[i].Coord;
            if (runtime.Chunks.TryGetValue(coord, out var chunk))
                EnqueueLoad(runtime, chunk);
        }

        runtime.QueueSortBuffer.Clear();

        if (comp.MappingMode || !comp.EnableChunkUnload)
            return;

        _tempCoords.Clear();
        foreach (var coord in runtime.LoadedChunks)
        {
            if (!_demandBuffer.ContainsKey(coord))
                _tempCoords.Add(coord);
        }

        foreach (var coord in _tempCoords)
        {
            if (!runtime.Chunks.TryGetValue(coord, out var chunk) || chunk.IsPinned)
                continue;

            if (chunk.State == MedievalChunkState.Loaded)
            {
                SchedulePendingUnload(runtime, chunk, comp.UnloadDelaySeconds);
            }
        }
    }

    private void OnRequestLine(ref MedievalChunkRequestLineEvent args)
    {
        if (args.MapId == MapId.Nullspace || args.ChunksAhead <= 0 || args.WorldDirection.LengthSquared() <= 0.0001f)
            return;

        if (FindWorldGridOnMap(args.MapId) is not { } gridUid ||
            !_worlds.TryGetValue(gridUid, out var runtime) ||
            !_worldQuery.TryGetComponent(gridUid, out var comp) ||
            !comp.IsInitialized)
        {
            return;
        }

        if (args.SourceEntity is { } source && args.SourceCooldownSeconds > 0f)
        {
            if (runtime.SourceLineCooldowns.TryGetValue(source, out var nextAllowed) && runtime.ElapsedClock < nextAllowed)
                return;

            runtime.SourceLineCooldowns[source] = runtime.ElapsedClock + args.SourceCooldownSeconds;
        }

        var invMatrix = _transform.GetInvWorldMatrix(gridUid);
        var localOrigin = Vector2.Transform(args.WorldOrigin, invMatrix);
        var localDir = Vector2.TransformNormal(args.WorldDirection, invMatrix);
        if (localDir.LengthSquared() <= 0.0001f)
            return;

        var chunkSize = comp.ChunkSize;
        var startPos = localOrigin / chunkSize;
        var cx = (int) MathF.Floor(startPos.X);
        var cy = (int) MathF.Floor(startPos.Y);
        var dir = Vector2.Normalize(localDir);

        var stepX = dir.X > 0f ? 1 : (dir.X < 0f ? -1 : 0);
        var stepY = dir.Y > 0f ? 1 : (dir.Y < 0f ? -1 : 0);
        var tDeltaX = stepX != 0 ? MathF.Abs(1f / dir.X) : float.PositiveInfinity;
        var tDeltaY = stepY != 0 ? MathF.Abs(1f / dir.Y) : float.PositiveInfinity;
        var nextBoundaryX = stepX > 0 ? cx + 1f : cx;
        var nextBoundaryY = stepY > 0 ? cy + 1f : cy;
        var tMaxX = stepX != 0 ? (nextBoundaryX - startPos.X) / dir.X : float.PositiveInfinity;
        var tMaxY = stepY != 0 ? (nextBoundaryY - startPos.Y) / dir.Y : float.PositiveInfinity;

        var startChunk = new Vector2i(cx, cy);
        var baseRadius = Math.Max(0, comp.LoadRadius);
        var maxChunkRadius = (int) MathF.Ceiling(comp.MaxWorldRange / chunkSize) + 1;
        var maxSteps = (baseRadius + args.ChunksAhead) * 2 + 4;
        var deadline = runtime.ElapsedClock + MathF.Max(0.5f, args.HoldSeconds);
        var added = 0;

        for (var s = 0; s < maxSteps && added < args.ChunksAhead; s++)
        {
            if (tMaxX < tMaxY)
            {
                cx += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                cy += stepY;
                tMaxY += tDeltaY;
            }

            // Skip chunks already inside the shooter's normal load square so all requested chunks extend beyond it.
            if (Math.Abs(cx - startChunk.X) <= baseRadius && Math.Abs(cy - startChunk.Y) <= baseRadius)
                continue;

            var coord = new Vector2i(cx, cy);
            var chunkCenter = MedievalChunkConstants.ChunkToLocalCenter(coord, chunkSize);
            if (Vector2.Distance(chunkCenter, comp.WorldOrigin) > comp.MaxWorldRange + chunkSize * 1.15f)
                break;

            if (Math.Abs(cx) > maxChunkRadius + 2 || Math.Abs(cy) > maxChunkRadius + 2)
                break;

            if (!runtime.TemporaryDemandDeadlines.TryGetValue(coord, out var existing) || deadline > existing)
                runtime.TemporaryDemandDeadlines[coord] = deadline;
            added++;
        }

        // Evaluate demand immediately on the next tick so fast projectiles don't wait for the timer.
        if (added > 0)
            runtime.DemandTimer = MathF.Max(runtime.DemandTimer, comp.DemandUpdateInterval);
    }

    private void RecordDemand(Vector2i coord, float priorityDistSq)
    {
        if (!_demandBuffer.TryGetValue(coord, out var existing) || priorityDistSq < existing)
            _demandBuffer[coord] = priorityDistSq;
    }

    private void MarkMovementLookahead(
        Vector2 localPos,
        Vector2 prevPos,
        float deltaTime,
        int baseRadius,
        MedievalChunkWorldComponent comp)
    {
        var delta = localPos - prevPos;
        var distSq = delta.LengthSquared();
        // Ignore tiny jitter and large teleports.
        if (distSq < 0.04f || distSq > 64f * 64f)
            return;

        var dist = MathF.Sqrt(distSq);
        var speed = dist / deltaTime;
        if (speed < 1.5f)
            return;

        var dir = delta / dist;
        var chunkSize = comp.ChunkSize;
        var playerChunk = MedievalChunkConstants.WorldToChunk(localPos, chunkSize);
        var sideRadius = Math.Min(1, baseRadius);
        var basePriority = (baseRadius + 1) * (baseRadius + 1) + 4f;
        var maxChunkRadius = (int) MathF.Ceiling(comp.MaxWorldRange / chunkSize) + 1;

        // Walking players get strictly 1 row ahead; fast movers (e.g., admin ghost / mounts) get 2-3 rows ahead
        // so chunks finish spawning off-screen before reaching the viewport edge.
        var leadRows = speed > 14f ? 3 : (speed > 6.5f ? 2 : 1);
        var isDiagonal = MathF.Abs(dir.X) > 0.35f && MathF.Abs(dir.Y) > 0.35f;

        if (!isDiagonal)
        {
            var isHorizontal = MathF.Abs(dir.X) >= MathF.Abs(dir.Y);
            var forwardStep = isHorizontal
                ? new Vector2i(dir.X >= 0f ? 1 : -1, 0)
                : new Vector2i(0, dir.Y >= 0f ? 1 : -1);
            var sideStep = isHorizontal ? new Vector2i(0, 1) : new Vector2i(1, 0);

            for (var row = 1; row <= leadRows; row++)
            {
                var frontCenter = playerChunk + forwardStep * (baseRadius + row);
                var rowPrio = basePriority + (row - 1) * 6f;
                for (var side = -sideRadius; side <= sideRadius; side++)
                {
                    var coord = frontCenter + sideStep * side;
                    TryRecordDemand(coord, rowPrio + MathF.Abs(side), maxChunkRadius, comp);
                }
            }

            return;
        }

        // Diagonal movement: load a symmetric L-shaped wedge covering the leading corner and both front edges.
        var sx = dir.X >= 0f ? 1 : -1;
        var sy = dir.Y >= 0f ? 1 : -1;
        var flankSpan = baseRadius + 1;

        for (var row = 1; row <= leadRows; row++)
        {
            var d = baseRadius + row;
            var rowPrio = basePriority + (row - 1) * 6f;
            TryRecordDemand(new Vector2i(playerChunk.X + sx * d, playerChunk.Y + sy * d), rowPrio, maxChunkRadius, comp);

            for (var offset = 1; offset <= flankSpan; offset++)
            {
                var stepBack = d - offset;
                if (stepBack < 0)
                    break;

                TryRecordDemand(new Vector2i(playerChunk.X + sx * d, playerChunk.Y + sy * stepBack), rowPrio + offset * 0.5f, maxChunkRadius, comp);
                TryRecordDemand(new Vector2i(playerChunk.X + sx * stepBack, playerChunk.Y + sy * d), rowPrio + offset * 0.5f, maxChunkRadius, comp);
            }
        }
    }

    private void MarkDemandSquare(Vector2i center, int radius, MedievalChunkWorldComponent comp, float priorityBias = 0f)
    {
        if (radius < 0)
            return;

        var maxChunkRadius = (int) MathF.Ceiling(comp.MaxWorldRange / comp.ChunkSize) + 1;
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var coord = new Vector2i(center.X + dx, center.Y + dy);
                TryRecordDemand(coord, dx * dx + dy * dy + priorityBias, maxChunkRadius, comp);
            }
        }
    }

    private void TryRecordDemand(Vector2i coord, float priority, int maxChunkRadius, MedievalChunkWorldComponent comp)
    {
        var chunkCenter = MedievalChunkConstants.ChunkToLocalCenter(coord, comp.ChunkSize);
        if (Vector2.Distance(chunkCenter, comp.WorldOrigin) > comp.MaxWorldRange + comp.ChunkSize * 1.15f)
            return;

        if (Math.Abs(coord.X) > maxChunkRadius + 2 || Math.Abs(coord.Y) > maxChunkRadius + 2)
            return;

        RecordDemand(coord, priority);
    }

    private void EnqueueLoad(MedievalChunkWorldRuntime runtime, MedievalChunkData chunk)
    {
        if (chunk.State != MedievalChunkState.Unloaded)
            return;

        if (!runtime.LoadQueueSet.Add(chunk.Coord))
            return;

        chunk.State = MedievalChunkState.Queued;
        runtime.LoadQueue.Enqueue(chunk.Coord);
    }

    private void ProcessLoadQueue(EntityUid gridUid, MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime runtime)
    {
        var loadedThisTick = 0;
        var baseBudget = Math.Max(1, comp.MaxChunksLoadedPerTick);
        var baseMsBudget = MathF.Max(0.25f, comp.MaxLoadMillisecondsPerTick);
        var backlog = runtime.LoadQueue.Count;
        if (backlog > runtime.MaxLoadQueueDepth)
            runtime.MaxLoadQueueDepth = backlog;
        // Scale throughput smoothly only when a backlog builds up (e.g. round start or 200 scattered runners).
        var budget = backlog > 16 ? Math.Min(baseBudget * 3, baseBudget + backlog / 8) : baseBudget;
        var msBudget = backlog > 16 ? baseMsBudget * 2f : baseMsBudget;
        var startTime = _timing.RealTime;

        while (loadedThisTick < budget && runtime.LoadQueue.Count > 0)
        {
            // Soft millisecond budget: always allow at least 1 chunk per tick for guaranteed progress.
            if (loadedThisTick > 0 && (_timing.RealTime - startTime).TotalMilliseconds >= msBudget)
                break;

            var coord = runtime.LoadQueue.Dequeue();
            runtime.LoadQueueSet.Remove(coord);

            if (!runtime.Chunks.TryGetValue(coord, out var chunk))
                continue;

            if (chunk.State != MedievalChunkState.Queued)
                continue;

            if (!chunk.HasActiveLoader && !chunk.IsPinned)
            {
                chunk.State = MedievalChunkState.Unloaded;
                continue;
            }

            if (LoadChunkNow(gridUid, comp, runtime, chunk))
                loadedThisTick++;
        }
    }

    private void TickPendingUnloads(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime)
    {
        if (comp.MappingMode || !comp.EnableChunkUnload || runtime.PendingUnloadQueue.Count == 0)
            return;

        // O(1) early exit when the earliest pending deadline has not expired yet.
        if (!runtime.PendingUnloadQueue.TryPeek(out _, out var earliestDeadline) || earliestDeadline > runtime.ElapsedClock)
            return;

        var unloadedThisTick = 0;
        var baseBudget = Math.Max(1, comp.MaxChunksUnloadedPerTick);
        var baseMsBudget = MathF.Max(0.25f, comp.MaxUnloadMillisecondsPerTick);
        var backlog = runtime.PendingUnloadChunks.Count;
        if (backlog > runtime.MaxUnloadQueueDepth)
            runtime.MaxUnloadQueueDepth = backlog;
        var budget = backlog > 40 ? baseBudget * 2 : baseBudget;
        var msBudget = backlog > 40 ? baseMsBudget * 2f : baseMsBudget;
        var startTime = _timing.RealTime;

        while (runtime.PendingUnloadQueue.TryPeek(out var entry, out var deadline) && deadline <= runtime.ElapsedClock)
        {
            if (unloadedThisTick >= budget)
                break;

            if (unloadedThisTick > 0 && (_timing.RealTime - startTime).TotalMilliseconds >= msBudget)
                break;

            runtime.PendingUnloadQueue.Dequeue();

            if (!runtime.Chunks.TryGetValue(entry.Coord, out var chunk))
            {
                runtime.PendingUnloadChunks.Remove(entry.Coord);
                continue;
            }

            // Lazy skip of invalidated entries (re-demanded, pinned, or rescheduled chunks).
            if (entry.Gen != chunk.UnloadGeneration ||
                chunk.HasActiveLoader ||
                chunk.IsPinned ||
                chunk.State != MedievalChunkState.PendingUnload)
            {
                continue;
            }

            if (UnloadChunkNow(gridUid, comp, runtime, chunk, force: false))
                unloadedThisTick++;
            else
                SchedulePendingUnload(runtime, chunk, 5f);
        }
    }

    private static void SchedulePendingUnload(MedievalChunkWorldRuntime runtime, MedievalChunkData chunk, float delaySeconds)
    {
        chunk.State = MedievalChunkState.PendingUnload;
        chunk.UnloadGeneration++;
        chunk.UnloadDeadline = runtime.ElapsedClock + MathF.Max(0f, delaySeconds);
        runtime.PendingUnloadChunks.Add(chunk.Coord);
        runtime.PendingUnloadQueue.Enqueue((chunk.Coord, chunk.UnloadGeneration), chunk.UnloadDeadline);
    }

    private static void CancelPendingUnload(MedievalChunkWorldRuntime runtime, MedievalChunkData chunk)
    {
        chunk.UnloadGeneration++;
        chunk.UnloadDeadline = 0f;
        runtime.PendingUnloadChunks.Remove(chunk.Coord);
    }

    private static float GetRemainingUnloadSeconds(MedievalChunkWorldRuntime runtime, MedievalChunkData chunk)
    {
        if (chunk.State != MedievalChunkState.PendingUnload)
            return 0f;

        return MathF.Max(0f, chunk.UnloadDeadline - runtime.ElapsedClock);
    }

    private void UpdateBoundaryAgents()
    {
        var agentEnum = EntityQueryEnumerator<MedievalChunkBoundaryAgentComponent, TransformComponent>();
        while (agentEnum.MoveNext(out var uid, out var agent, out var xform))
        {
            if (xform.GridUid is not { } gridUid || !_worlds.TryGetValue(gridUid, out var runtime))
                continue;

            if (!_worldQuery.TryGetComponent(gridUid, out var comp))
                continue;

            var chunkCoord = MedievalChunkConstants.WorldToChunk(xform.LocalPosition, comp.ChunkSize);
            if (!agent.HasLastChunk)
            {
                agent.LastChunkCoord = chunkCoord;
                agent.HasLastChunk = true;
                continue;
            }

            if (agent.LastChunkCoord == chunkCoord)
                continue;

            var from = agent.LastChunkCoord;
            agent.LastChunkCoord = chunkCoord;

            var chunk = GetOrCreateChunk(runtime, gridUid, chunkCoord);
            var ev = new MedievalChunkEntityCrossedBoundaryEvent(uid, gridUid, from, chunkCoord, chunk.Kind, chunk.Tag);
            RaiseLocalEvent(uid, ref ev);
            RaiseLocalEvent(gridUid, ref ev, broadcast: true);
        }
    }

    #endregion

    #region Chunk Load / Populate / Unload Core

    private bool LoadChunkNow(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        MedievalChunkData chunk)
    {
        if (!_gridQuery.TryGetComponent(gridUid, out var grid))
            return false;

        if (chunk.State == MedievalChunkState.Loaded || chunk.State == MedievalChunkState.PendingUnload)
        {
            chunk.State = MedievalChunkState.Loaded;
            CancelPendingUnload(runtime, chunk);
            if (chunk.IsParking)
                AbortParkingToLoaded(gridUid, runtime, chunk);
            return false;
        }

        var startTime = _timing.RealTime;
        var scanStart = _timing.RealTime;
        var chunkSize = comp.ChunkSize;
        var origin = MedievalChunkConstants.ChunkToTileOrigin(chunk.Coord, chunkSize);

        if (!chunk.IsGenerated)
        {
            if (chunk.Kind == MedievalChunkKind.Dynamic)
            {
                // Delegate population completely via event — Chunking works even if no generator listens!
                var popStart = _timing.RealTime;
                var popEv = new MedievalChunkPopulateEvent(gridUid, chunk.Coord, origin, chunkSize);
                RaiseLocalEvent(gridUid, ref popEv, broadcast: true);
                runtime.PopulateStats.Record((_timing.RealTime - popStart).TotalMilliseconds);
                if (popEv.Handled)
                {
                    chunk.Tag = popEv.Tag;
                    chunk.SavedEntityCount = popEv.SpawnedEntityCount;
                }
                else
                {
                    chunk.Tag = "Empty";
                }
            }
            else
            {
                chunk.Tag = "Static";
            }

            chunk.IsGenerated = true;
        }
        else
        {
            RestoreSavedChunk(gridUid, grid, runtime, chunk, origin, chunkSize);
        }

        chunk.State = MedievalChunkState.Loaded;
        CancelPendingUnload(runtime, chunk);
        chunk.SavedBlockedLocalTiles?.Clear();
        runtime.LoadedChunks.Add(chunk.Coord);

        UpdateNeighborsOnBorderChange(gridUid, runtime, chunk.Coord);
        InvalidateChunkEdgeAtmos(gridUid, chunk.Coord, chunkSize);

        var loadedEv = new MedievalChunkLoadedEvent(
            gridUid,
            chunk.Coord,
            chunk.Kind,
            chunk.Tag,
            chunk.LoadedNeighbors);
        RaiseLocalEvent(gridUid, ref loadedEv, broadcast: true);

        var ms = (_timing.RealTime - startTime).TotalMilliseconds;
        if (ms > 6.0)
            _sawmill.Debug($"Loaded chunk {chunk.Coord} ({chunk.Kind}/{chunk.Tag}) in {ms:F2}ms.");

        return true;
    }

    private void RestoreSavedChunk(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalChunkWorldRuntime runtime,
        MedievalChunkData chunk,
        Vector2i origin,
        int chunkSize)
    {
        if (chunk.SavedTiles != null && chunk.SavedTiles.Length == chunkSize * chunkSize)
        {
            var tilesStart = _timing.RealTime;
            var tiles = runtime.RestoreTilesBuffer;
            tiles.Clear();
            for (var ly = 0; ly < chunkSize; ly++)
            {
                for (var lx = 0; lx < chunkSize; lx++)
                {
                    var idx = MedievalChunkConstants.LocalTileIndex(lx, ly, chunkSize);
                    var tile = chunk.SavedTiles[idx];
                    if (tile.IsEmpty)
                        continue;

                    tiles.Add((new Vector2i(origin.X + lx, origin.Y + ly), tile));
                }
            }

            if (tiles.Count > 0)
                _mapSystem.SetTiles(gridUid, grid, tiles);
            runtime.RestoreTilesStats.Record((_timing.RealTime - tilesStart).TotalMilliseconds);
        }

        var unparkStart = _timing.RealTime;
        var hadEntitiesOrDecals = chunk.SavedDecals.Count > 0 || chunk.ParkedEntities.Count > 0 || chunk.SerializedEntities != null;

        if (chunk.SavedDecals.Count > 0)
        {
            for (var i = 0; i < chunk.SavedDecals.Count; i++)
            {
                var d = chunk.SavedDecals[i];
                _decals.TryAddDecal(d.Id, new EntityCoordinates(gridUid, d.LocalPosition), out _, d.Color, d.Rotation, d.ZIndex, d.Cleanable);
            }

            chunk.SavedDecals.Clear();
        }

        if (chunk.ParkedEntities.Count > 0)
        {
            const int syncUnparkThreshold = 20;
            if (chunk.ParkedEntities.Count <= syncUnparkThreshold)
            {
                for (var i = chunk.ParkedEntities.Count - 1; i >= 0; i--)
                    UnparkSingleEntity(gridUid, grid, chunk.ParkedEntities[i]);

                chunk.ParkedEntities.Clear();
            }
            else
            {
                UnparkEntitySlice(gridUid, grid, chunk, maxCount: 24, msBudget: 3.5, minCount: 4);
                if (chunk.ParkedEntities.Count > 0 && !runtime.ActiveUnparkingChunks.Contains(chunk.Coord))
                    runtime.ActiveUnparkingChunks.Add(chunk.Coord);
            }
        }

        if (chunk.SerializedEntities != null)
        {
            try
            {
                var deserializer = new EntityDeserializer(
                    _deps,
                    chunk.SerializedEntities,
                    DeserializationOptions.Default);

                if (deserializer.TryProcessData())
                {
                    deserializer.CreateEntities();

                    foreach (var orphanId in deserializer.Result.Orphans)
                    {
                        if (!Exists(orphanId))
                            continue;

                        if (_xformQuery.TryGetComponent(orphanId, out var ox))
                        {
                            var savedPos = ox.LocalPosition;
                            var savedRot = ox.LocalRotation;
                            var wasAnchored = ox.Anchored;
                            _transform.SetCoordinates(orphanId, ox, new EntityCoordinates(gridUid, savedPos), rotation: savedRot);
                            if (wasAnchored)
                                _transform.AnchorEntity((orphanId, ox), (gridUid, grid));
                        }
                    }

                    deserializer.StartEntities();
                }
            }
            catch (Exception e)
            {
                _sawmill.Error($"Failed to deserialize entities for chunk {chunk.Coord}: {e}");
            }

            chunk.SerializedEntities = null;
        }

        if (hadEntitiesOrDecals)
            runtime.UnparkStats.Record((_timing.RealTime - unparkStart).TotalMilliseconds);
    }

    private bool UnloadChunkNow(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        MedievalChunkData chunk,
        bool force)
    {
        if (!_gridQuery.TryGetComponent(gridUid, out var grid))
            return false;

        if (!runtime.LoadedChunks.Contains(chunk.Coord))
            return false;

        if (chunk.IsParking)
        {
            if (!force)
                return false;

            FlushParkingChunk(gridUid, grid, comp, runtime, chunk);
            return true;
        }

        // Wait for any active time-sliced unparking on this chunk to finish before unloading it again.
        if (!force && chunk.ParkedEntities.Count > 0)
            return false;

        var unloadingEv = new MedievalChunkUnloadingEvent(gridUid, chunk.Coord, chunk.Kind);
        RaiseLocalEvent(gridUid, ref unloadingEv, broadcast: true);
        if (unloadingEv.Cancelled && !force)
            return false;

        var scanStart = _timing.RealTime;
        var chunkSize = comp.ChunkSize;
        var origin = MedievalChunkConstants.ChunkToTileOrigin(chunk.Coord, chunkSize);
        var localBounds = MedievalChunkConstants.ChunkToLocalBounds(chunk.Coord, chunkSize);

        var toSerialize = runtime.UnloadSerializeBuffer;
        var toPark = runtime.UnloadParkBuffer;
        var blockedTiles = runtime.UnloadBlockedTilesBuffer;
        toSerialize.Clear();
        toPark.Clear();
        blockedTiles.Clear();

        // Broadphase R-tree query instead of iterating every child on the entire MapGrid!
        _unloadLookupBuffer.Clear();
        _lookup.GetLocalEntitiesIntersecting(gridUid, localBounds, _unloadLookupBuffer, LookupFlags.Uncontained);

        foreach (var child in _unloadLookupBuffer)
        {
            if (child == comp.BoundaryEntity)
                continue;

            if (!_xformQuery.TryGetComponent(child, out var cx) || cx.ParentUid != gridUid)
                continue;

            if (!localBounds.Contains(cx.LocalPosition))
                continue;

            // Record solid blocking tiles for unloaded spawn-anchor clear-spot checks.
            if (_physicsQuery.TryGetComponent(child, out var phys) &&
                phys.CanCollide &&
                phys.Hard &&
                (phys.CollisionLayer & (int) (CollisionGroup.Impassable | CollisionGroup.HighImpassable)) != 0)
            {
                var lx = (int) MathF.Floor(cx.LocalPosition.X) - origin.X;
                var ly = (int) MathF.Floor(cx.LocalPosition.Y) - origin.Y;
                if (lx >= 0 && lx < chunkSize && ly >= 0 && ly < chunkSize)
                    blockedTiles.Add(new Vector2i(lx, ly));
            }

            if (BlocksChunkUnload(child))
            {
                if (!force)
                    return false;

                toPark.Add(child);
                continue;
            }

            if (comp.UnloadMode == MedievalChunkUnloadMode.ParkPreserveUid || ShouldParkInsteadOfSerialize(child))
                toPark.Add(child);
            else
                toSerialize.Add(child);
        }

        if (blockedTiles.Count > 0)
        {
            chunk.SavedBlockedLocalTiles ??= new HashSet<Vector2i>(blockedTiles.Count);
            chunk.SavedBlockedLocalTiles.Clear();
            foreach (var bt in blockedTiles)
                chunk.SavedBlockedLocalTiles.Add(bt);
        }
        else
        {
            chunk.SavedBlockedLocalTiles?.Clear();
        }

        var tileCount = chunkSize * chunkSize;
        var savedTiles = chunk.SavedTiles;
        if (savedTiles == null || savedTiles.Length != tileCount)
            savedTiles = new Tile[tileCount];
        else
            Array.Clear(savedTiles, 0, tileCount);

        var tilesToClear = runtime.UnloadTilesToClearBuffer;
        tilesToClear.Clear();
        var tileEnum = _mapSystem.GetTilesEnumerator(gridUid, grid, localBounds, ignoreEmpty: true);
        while (tileEnum.MoveNext(out var tileRef))
        {
            var lx = tileRef.X - origin.X;
            var ly = tileRef.Y - origin.Y;
            if (lx < 0 || lx >= chunkSize || ly < 0 || ly >= chunkSize)
                continue;

            savedTiles[MedievalChunkConstants.LocalTileIndex(lx, ly, chunkSize)] = tileRef.Tile;
            tilesToClear.Add((tileRef.GridIndices, Tile.Empty));
        }

        chunk.SavedTiles = savedTiles;

        chunk.SavedDecals.Clear();
        if (HasComp<DecalGridComponent>(gridUid))
        {
            var decals = _decals.GetDecalsIntersecting(gridUid, localBounds);
            foreach (var (decalId, decal) in decals)
            {
                chunk.SavedDecals.Add(new MedievalSavedDecal(
                    decal.Id,
                    decal.Coordinates,
                    decal.Color,
                    decal.Angle,
                    decal.ZIndex,
                    decal.Cleanable));
                _decals.RemoveDecal(gridUid, decalId);
            }
        }

        chunk.ParkedEntities.Clear();
        chunk.PendingParkEntities.Clear();
        chunk.PendingSerializedCount = 0;
        runtime.UnloadScanStats.Record((_timing.RealTime - scanStart).TotalMilliseconds);
        var parkStart = _timing.RealTime;

        var savedEntitiesCount = 0;
        chunk.SerializedEntities = null;
        if (toSerialize.Count > 0)
        {
            try
            {
                var opts = SerializationOptions.Default with
                {
                    MissingEntityBehaviour = MissingEntityBehaviour.Ignore,
                    EntityExceptionBehaviour = EntityExceptionBehaviour.IgnoreEntityAndChildren,
                    ErrorOnOrphan = false,
                    LogAutoInclude = null,
                    ExpectPreInit = false
                };

                var (data, _) = _mapLoader.SerializeEntitiesRecursive(toSerialize, opts);
                chunk.SerializedEntities = data;
                savedEntitiesCount += toSerialize.Count;

                foreach (var uid in toSerialize)
                {
                    if (Exists(uid) && !Terminating(uid))
                        QueueDel(uid);
                }
            }
            catch (Exception e)
            {
                _sawmill.Error($"Serialization failed for chunk {chunk.Coord}; falling back to holding map parking: {e}");
                foreach (var uid in toSerialize)
                    toPark.Add(uid);
            }
        }

        const int syncParkThreshold = 20;
        if (!force && toPark.Count > syncParkThreshold && comp.StorageMapUid is { } asyncStorage && Exists(asyncStorage))
        {
            chunk.PendingSerializedCount = savedEntitiesCount;
            chunk.PendingParkEntities.AddRange(toPark);
            chunk.IsParking = true;
            if (!runtime.ActiveParkingChunks.Contains(chunk.Coord))
                runtime.ActiveParkingChunks.Add(chunk.Coord);

            ParkEntitySlice(gridUid, asyncStorage, chunk, maxCount: 24, msBudget: 3.5, minCount: 4);
            runtime.ParkStats.Record((_timing.RealTime - parkStart).TotalMilliseconds);

            if (chunk.PendingParkEntities.Count == 0)
                FinalizeChunkUnload(gridUid, grid, comp, runtime, chunk, tilesToClear);

            return true;
        }

        if (toPark.Count > 0 && comp.StorageMapUid is { } storageMap && Exists(storageMap))
        {
            for (var i = 0; i < toPark.Count; i++)
                ParkSingleEntity(gridUid, storageMap, chunk, toPark[i]);
        }

        chunk.PendingSerializedCount = savedEntitiesCount;
        FinalizeChunkUnload(gridUid, grid, comp, runtime, chunk, tilesToClear);
        runtime.ParkStats.Record((_timing.RealTime - parkStart).TotalMilliseconds);
        return true;
    }

    private void TickActiveParking(EntityUid gridUid, MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime runtime)
    {
        if (!comp.EnableChunkUnload || runtime.ActiveParkingChunks.Count == 0)
            return;

        if (!_gridQuery.TryGetComponent(gridUid, out var grid) || comp.StorageMapUid is not { } storageMap || !Exists(storageMap))
            return;

        var backlog = runtime.ActiveParkingChunks.Count;
        var msBudget = backlog > 8 ? 6.0 : 3.5;
        var maxEntities = backlog > 8 ? 96 : 48;
        var movedThisTick = 0;
        var start = _timing.RealTime;

        runtime.SliceWorkBuffer.Clear();
        runtime.SliceWorkBuffer.AddRange(runtime.ActiveParkingChunks);

        for (var i = 0; i < runtime.SliceWorkBuffer.Count; i++)
        {
            if (movedThisTick >= maxEntities)
                break;

            if (movedThisTick >= 4 && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                break;

            var coord = runtime.SliceWorkBuffer[i];
            if (!runtime.Chunks.TryGetValue(coord, out var chunk) || !chunk.IsParking)
            {
                runtime.ActiveParkingChunks.Remove(coord);
                continue;
            }

            if (chunk.HasActiveLoader || chunk.IsPinned)
            {
                AbortParkingToLoaded(gridUid, runtime, chunk);
                continue;
            }

            var sliceStart = _timing.RealTime;
            var remainingMs = msBudget - (_timing.RealTime - start).TotalMilliseconds;
            var moved = ParkEntitySlice(gridUid, storageMap, chunk, maxEntities - movedThisTick, remainingMs, movedThisTick == 0 ? 4 : 1);
            var sliceMs = (_timing.RealTime - sliceStart).TotalMilliseconds;
            movedThisTick += moved;
            if (moved > 0)
                runtime.ParkStats.Record(sliceMs);

            if (chunk.PendingParkEntities.Count == 0)
            {
                var tilesToClear = BuildTilesToClearFromSaved(runtime, comp.ChunkSize, chunk);
                FinalizeChunkUnload(gridUid, grid, comp, runtime, chunk, tilesToClear);
            }
        }
    }

    private void TickActiveUnparking(EntityUid gridUid, MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime runtime)
    {
        if (runtime.ActiveUnparkingChunks.Count == 0)
            return;

        if (!_gridQuery.TryGetComponent(gridUid, out var grid))
            return;

        var backlog = runtime.ActiveUnparkingChunks.Count;
        var msBudget = backlog > 8 ? 6.0 : 3.5;
        var maxEntities = backlog > 8 ? 96 : 48;
        var movedThisTick = 0;
        var start = _timing.RealTime;

        runtime.SliceWorkBuffer.Clear();
        runtime.SliceWorkBuffer.AddRange(runtime.ActiveUnparkingChunks);

        for (var i = 0; i < runtime.SliceWorkBuffer.Count; i++)
        {
            if (movedThisTick >= maxEntities)
                break;

            if (movedThisTick >= 4 && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                break;

            var coord = runtime.SliceWorkBuffer[i];
            if (!runtime.Chunks.TryGetValue(coord, out var chunk) || chunk.IsParking || chunk.ParkedEntities.Count == 0)
            {
                runtime.ActiveUnparkingChunks.Remove(coord);
                continue;
            }

            var sliceStart = _timing.RealTime;
            var remainingMs = msBudget - (_timing.RealTime - start).TotalMilliseconds;
            var moved = UnparkEntitySlice(gridUid, grid, chunk, maxEntities - movedThisTick, remainingMs, movedThisTick == 0 ? 4 : 1);
            var sliceMs = (_timing.RealTime - sliceStart).TotalMilliseconds;
            movedThisTick += moved;
            if (moved > 0)
                runtime.UnparkStats.Record(sliceMs);

            if (chunk.ParkedEntities.Count == 0)
                runtime.ActiveUnparkingChunks.Remove(coord);
        }
    }

    private void FlushParkingChunk(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        MedievalChunkData chunk)
    {
        if (comp.StorageMapUid is { } storageMap && Exists(storageMap))
        {
            for (var i = chunk.PendingParkEntities.Count - 1; i >= 0; i--)
                ParkSingleEntity(gridUid, storageMap, chunk, chunk.PendingParkEntities[i]);
        }

        chunk.PendingParkEntities.Clear();
        var tilesToClear = BuildTilesToClearFromSaved(runtime, comp.ChunkSize, chunk);
        FinalizeChunkUnload(gridUid, grid, comp, runtime, chunk, tilesToClear);
    }

    private void AbortParkingToLoaded(EntityUid gridUid, MedievalChunkWorldRuntime runtime, MedievalChunkData chunk)
    {
        chunk.PendingParkEntities.Clear();
        chunk.IsParking = false;
        runtime.ActiveParkingChunks.Remove(chunk.Coord);

        if (!_gridQuery.TryGetComponent(gridUid, out var grid))
            return;

        // Tiles were not cleared during async parking; only restore decals, serialized entities, and parked subset.
        if (chunk.SavedDecals.Count > 0)
        {
            for (var i = 0; i < chunk.SavedDecals.Count; i++)
            {
                var d = chunk.SavedDecals[i];
                _decals.TryAddDecal(d.Id, new EntityCoordinates(gridUid, d.LocalPosition), out _, d.Color, d.Rotation, d.ZIndex, d.Cleanable);
            }

            chunk.SavedDecals.Clear();
        }

        if (chunk.SerializedEntities != null)
        {
            try
            {
                var deserializer = new EntityDeserializer(_deps, chunk.SerializedEntities, DeserializationOptions.Default);
                if (deserializer.TryProcessData())
                {
                    deserializer.CreateEntities();
                    foreach (var orphanId in deserializer.Result.Orphans)
                    {
                        if (!Exists(orphanId) || !_xformQuery.TryGetComponent(orphanId, out var ox))
                            continue;

                        var savedPos = ox.LocalPosition;
                        var savedRot = ox.LocalRotation;
                        var wasAnchored = ox.Anchored;
                        _transform.SetCoordinates(orphanId, ox, new EntityCoordinates(gridUid, savedPos), rotation: savedRot);
                        if (wasAnchored)
                            _transform.AnchorEntity((orphanId, ox), (gridUid, grid));
                    }

                    deserializer.StartEntities();
                }
            }
            catch (Exception e)
            {
                _sawmill.Error($"Failed to restore serialized entities while aborting park for chunk {chunk.Coord}: {e}");
            }

            chunk.SerializedEntities = null;
        }

        chunk.PendingSerializedCount = 0;
        if (chunk.ParkedEntities.Count > 0 && !runtime.ActiveUnparkingChunks.Contains(chunk.Coord))
            runtime.ActiveUnparkingChunks.Add(chunk.Coord);
    }

    private int ParkEntitySlice(
        EntityUid gridUid,
        EntityUid storageMap,
        MedievalChunkData chunk,
        int maxCount,
        double msBudget,
        int minCount)
    {
        var start = _timing.RealTime;
        var count = 0;

        while (chunk.PendingParkEntities.Count > 0 && count < maxCount)
        {
            if (count >= minCount && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                break;

            var last = chunk.PendingParkEntities.Count - 1;
            var uid = chunk.PendingParkEntities[last];
            chunk.PendingParkEntities.RemoveAt(last);
            ParkSingleEntity(gridUid, storageMap, chunk, uid);
            count++;
        }

        return count;
    }

    private void ParkSingleEntity(EntityUid gridUid, EntityUid storageMap, MedievalChunkData chunk, EntityUid uid)
    {
        if (!Exists(uid) || Terminating(uid) || !_xformQuery.TryGetComponent(uid, out var px) || px.ParentUid != gridUid)
            return;

        chunk.ParkedEntities.Add(new MedievalParkedEntity(uid, px.LocalPosition, px.LocalRotation, px.Anchored));
        // Keep BodyType.Static when parking anchored entities (default setPhysics: true turns every parked
        // water/tree/rock into a BodyType.Dynamic body and leaks it into the global Physics AwakeBodies list!).
        if (px.Anchored)
            _transform.Unanchor(uid, px, setPhysics: false);

        // Park at original LocalPosition on the paused holding map to prevent broadphase pile-up at (0,0).
        _transform.SetCoordinates(uid, px, new EntityCoordinates(storageMap, px.LocalPosition));

        // Ensure parked dynamic entities also leave the global AwakeBodies list (HandleMapChange does not remove them).
        if (_physicsQuery.TryGetComponent(uid, out var body) && body.Awake)
            _physics.SetAwake((uid, body), false);
    }

    private int UnparkEntitySlice(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalChunkData chunk,
        int maxCount,
        double msBudget,
        int minCount)
    {
        var start = _timing.RealTime;
        var count = 0;

        while (chunk.ParkedEntities.Count > 0 && count < maxCount)
        {
            if (count >= minCount && (_timing.RealTime - start).TotalMilliseconds >= msBudget)
                break;

            var last = chunk.ParkedEntities.Count - 1;
            var parked = chunk.ParkedEntities[last];
            chunk.ParkedEntities.RemoveAt(last);
            UnparkSingleEntity(gridUid, grid, parked);
            count++;
        }

        return count;
    }

    private void UnparkSingleEntity(EntityUid gridUid, MapGridComponent grid, MedievalParkedEntity parked)
    {
        if (!Exists(parked.Uid) || Terminating(parked.Uid))
            return;

        _transform.SetCoordinates(parked.Uid, new EntityCoordinates(gridUid, parked.LocalPosition));
        _transform.SetLocalRotation(parked.Uid, parked.LocalRotation);
        if (parked.Anchored && _xformQuery.TryGetComponent(parked.Uid, out var px))
            _transform.AnchorEntity((parked.Uid, px), (gridUid, grid));
    }

    private List<(Vector2i, Tile)> BuildTilesToClearFromSaved(MedievalChunkWorldRuntime runtime, int chunkSize, MedievalChunkData chunk)
    {
        var tiles = runtime.UnloadTilesToClearBuffer;
        tiles.Clear();
        if (chunk.SavedTiles == null || chunk.SavedTiles.Length != chunkSize * chunkSize)
            return tiles;

        var origin = MedievalChunkConstants.ChunkToTileOrigin(chunk.Coord, chunkSize);
        for (var ly = 0; ly < chunkSize; ly++)
        {
            for (var lx = 0; lx < chunkSize; lx++)
            {
                if (!chunk.SavedTiles[MedievalChunkConstants.LocalTileIndex(lx, ly, chunkSize)].IsEmpty)
                    tiles.Add((new Vector2i(origin.X + lx, origin.Y + ly), Tile.Empty));
            }
        }

        return tiles;
    }

    private bool HasAnyNonEmptyTile(EntityUid gridUid, MapGridComponent grid)
    {
        var tileEnum = _mapSystem.GetAllTilesEnumerator(gridUid, grid, ignoreEmpty: true);
        return tileEnum.MoveNext(out _);
    }

    private void EnsureGridNotEmptyAfterClear(EntityUid gridUid, MapGridComponent grid, List<(Vector2i, Tile)> tilesToClear)
    {
        if (tilesToClear.Count == 0)
            return;

        var clearedSet = new HashSet<Vector2i>(tilesToClear.Count);
        for (var i = 0; i < tilesToClear.Count; i++)
            clearedSet.Add(tilesToClear[i].Item1);

        var tileEnum = _mapSystem.GetAllTilesEnumerator(gridUid, grid, ignoreEmpty: true);
        while (tileEnum.MoveNext(out var tileRef))
        {
            if (tileRef is { } tr && !clearedSet.Contains(tr.GridIndices))
                return;
        }

        if (!_tileDefs.TryGetDefinition(AnchorTileId, out var def))
        {
            _sawmill.Warning($"Missing anchor tile '{AnchorTileId}'; clearing all tiles may delete grid {ToPrettyString(gridUid)}!");
            return;
        }

        // Keep one invisible non-colliding tile so MapSystem.HandleGridEmpty never deletes the continent grid.
        var anchorTile = new Tile(def.TileId);
        for (var i = 0; i < tilesToClear.Count; i++)
        {
            if (tilesToClear[i].Item1 == Vector2i.Zero)
            {
                tilesToClear[i] = (Vector2i.Zero, anchorTile);
                return;
            }
        }

        tilesToClear.Add((Vector2i.Zero, anchorTile));
    }

    private void FinalizeChunkUnload(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        MedievalChunkData chunk,
        List<(Vector2i, Tile)> tilesToClear)
    {
        if (tilesToClear.Count > 0)
        {
            if (runtime.StaticChunkCoords.Count == 0 || runtime.LoadedChunks.Count <= 4)
                EnsureGridNotEmptyAfterClear(gridUid, grid, tilesToClear);
            _mapSystem.SetTiles(gridUid, grid, tilesToClear);
        }

        chunk.IsParking = false;
        chunk.PendingParkEntities.Clear();
        runtime.ActiveParkingChunks.Remove(chunk.Coord);
        runtime.ActiveUnparkingChunks.Remove(chunk.Coord);

        var savedEntitiesCount = chunk.ParkedEntities.Count + chunk.PendingSerializedCount;
        chunk.PendingSerializedCount = 0;
        chunk.SavedEntityCount = savedEntitiesCount;
        chunk.IsGenerated = true;
        chunk.IsDirty = true;
        chunk.State = MedievalChunkState.Unloaded;
        CancelPendingUnload(runtime, chunk);

        runtime.LoadedChunks.Remove(chunk.Coord);

        UpdateNeighborsOnBorderChange(gridUid, runtime, chunk.Coord);
        InvalidateChunkEdgeAtmos(gridUid, chunk.Coord, comp.ChunkSize);

        var unloadedEv = new MedievalChunkUnloadedEvent(
            gridUid,
            chunk.Coord,
            chunk.Kind,
            savedEntitiesCount,
            chunk.SavedDecals.Count);
        RaiseLocalEvent(gridUid, ref unloadedEv, broadcast: true);
    }

    private bool BlocksChunkUnload(EntityUid uid)
    {
        if (_mindQuery.TryGetComponent(uid, out var mind) && mind.HasMind)
            return true;

        if (_actorQuery.HasComponent(uid) || _ghostQuery.HasComponent(uid))
            return true;

        if (_loaderQuery.TryGetComponent(uid, out var loader) && loader.Enabled)
            return true;

        if (_protectedQuery.TryGetComponent(uid, out var prot) && prot.KeepChunkLoaded)
            return true;

        if (_anchorQuery.HasComponent(uid))
            return true;

        return false;
    }

    private bool ShouldParkInsteadOfSerialize(EntityUid uid)
    {
        if (_protectedQuery.TryGetComponent(uid, out var prot) && prot.PreserveEntityUid)
            return true;

        if (_containers.IsEntityInContainer(uid))
            return true;

        return HasProtectedDescendant(uid);
    }

    private bool HasProtectedDescendant(EntityUid root)
    {
        if (!_xformQuery.TryGetComponent(root, out var xform) || xform.ChildCount == 0)
            return false;

        var stack = new Stack<EntityUid>();
        var children = xform.ChildEnumerator;
        while (children.MoveNext(out var child))
            stack.Push(child);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (BlocksChunkUnload(cur) || _protectedQuery.HasComponent(cur))
                return true;

            if (_xformQuery.TryGetComponent(cur, out var cx) && cx.ChildCount > 0)
            {
                var sub = cx.ChildEnumerator;
                while (sub.MoveNext(out var subChild))
                    stack.Push(subChild);
            }
        }

        return false;
    }

    #endregion

    #region Boundary Neighbors, Atmos & Helpers

    private void UpdateNeighborsOnBorderChange(EntityUid gridUid, MedievalChunkWorldRuntime runtime, Vector2i center)
    {
        ReadOnlySpan<Vector2i> coords =
        [
            center,
            center + new Vector2i(0, 1),
            center + new Vector2i(0, -1),
            center + new Vector2i(1, 0),
            center + new Vector2i(-1, 0)
        ];

        foreach (var c in coords)
        {
            if (!runtime.Chunks.TryGetValue(c, out var chunk))
                continue;

            var oldMask = chunk.LoadedNeighbors;
            var newMask = UpdateNeighborMask(runtime, c);
            if (oldMask != newMask)
            {
                var ev = new MedievalChunkBorderCrossedEvent(gridUid, c, oldMask, newMask);
                RaiseLocalEvent(gridUid, ref ev, broadcast: true);
            }
        }
    }

    private static MedievalChunkBorderMask UpdateNeighborMask(MedievalChunkWorldRuntime runtime, Vector2i coord)
    {
        var mask = MedievalChunkBorderMask.None;
        if (runtime.LoadedChunks.Contains(coord + new Vector2i(0, 1)))
            mask |= MedievalChunkBorderMask.North;
        if (runtime.LoadedChunks.Contains(coord + new Vector2i(0, -1)))
            mask |= MedievalChunkBorderMask.South;
        if (runtime.LoadedChunks.Contains(coord + new Vector2i(1, 0)))
            mask |= MedievalChunkBorderMask.East;
        if (runtime.LoadedChunks.Contains(coord + new Vector2i(-1, 0)))
            mask |= MedievalChunkBorderMask.West;

        if (runtime.Chunks.TryGetValue(coord, out var chunk))
            chunk.LoadedNeighbors = mask;

        return mask;
    }

    private void InvalidateChunkEdgeAtmos(EntityUid gridUid, Vector2i coord, int chunkSize)
    {
        if (!HasComp<GridAtmosphereComponent>(gridUid))
            return;

        var origin = MedievalChunkConstants.ChunkToTileOrigin(coord, chunkSize);
        for (var i = 0; i < chunkSize; i++)
        {
            _atmos.InvalidateTile(gridUid, new Vector2i(origin.X + i, origin.Y));
            _atmos.InvalidateTile(gridUid, new Vector2i(origin.X + i, origin.Y + chunkSize - 1));
            _atmos.InvalidateTile(gridUid, new Vector2i(origin.X, origin.Y + i));
            _atmos.InvalidateTile(gridUid, new Vector2i(origin.X + chunkSize - 1, origin.Y + i));
        }
    }

    private Vector2 ToGridLocalPos(EntityUid gridUid, TransformComponent xform)
    {
        if (xform.GridUid == gridUid)
            return xform.LocalPosition;

        var worldPos = _transform.GetWorldPosition(xform);
        return Vector2.Transform(worldPos, _transform.GetInvWorldMatrix(gridUid));
    }

    private MedievalChunkWorldRuntime? EnsureRuntime(EntityUid gridUid)
    {
        if (_worlds.TryGetValue(gridUid, out var existing))
            return existing;

        var rt = new MedievalChunkWorldRuntime(gridUid);
        _worlds[gridUid] = rt;
        return rt;
    }

    private void TickBackgroundPregen(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime)
    {
        if (comp.MappingMode ||
            comp.EnableChunkUnload ||
            !comp.EnableBackgroundPregen ||
            runtime.PregenComplete ||
            runtime.LoadQueue.Count > 0 ||
            Paused(gridUid))
        {
            return;
        }

        if (!runtime.PregenInitialized)
        {
            runtime.PregenInitialized = true;
            var radius = comp.PregenRadius;
            if (radius <= 0f)
            {
                var boundsEv = new MedievalChunkQueryPregenBoundsEvent(gridUid);
                RaiseLocalEvent(gridUid, ref boundsEv, broadcast: true);
                if (!boundsEv.Handled)
                {
                    runtime.PregenComplete = true;
                    return;
                }

                radius = boundsEv.RadiusTiles;
                if (radius > AutoPregenMaxRadiusTiles)
                {
                    runtime.PregenEffectiveRadius = radius;
                    runtime.PregenSkippedOversized = true;
                    runtime.PregenComplete = true;
                    _sawmill.Warning(
                        $"Skipping auto background pregen on {ToPrettyString(gridUid)} because radius {radius:F0}t > {AutoPregenMaxRadiusTiles:F0}t (diameter > {AutoPregenMaxRadiusTiles * 2f:F0}t). Chunks will still load progressively on demand without unloading. Use 'mchunk_pregen {radius:F0}' to force.");
                    return;
                }
            }

            if (radius <= 0f)
            {
                runtime.PregenComplete = true;
                return;
            }

            runtime.PregenEffectiveRadius = radius;
            var chunkSize = Math.Max(1, comp.ChunkSize);
            var maxRange = MathF.Min(radius, comp.MaxWorldRange);
            var radChunks = (int) MathF.Ceiling(maxRange / chunkSize);
            var originChunk = MedievalChunkConstants.WorldToChunk(comp.WorldOrigin, chunkSize);
            var maxDistSq = (maxRange + chunkSize * 0.75f) * (maxRange + chunkSize * 0.75f);
            var candidates = new List<(Vector2i Coord, float DistSq)>();

            for (var cy = originChunk.Y - radChunks; cy <= originChunk.Y + radChunks; cy++)
            {
                for (var cx = originChunk.X - radChunks; cx <= originChunk.X + radChunks; cx++)
                {
                    var coord = new Vector2i(cx, cy);
                    if (runtime.LoadedChunks.Contains(coord))
                        continue;

                    var center = MedievalChunkConstants.ChunkToLocalCenter(coord, chunkSize);
                    var distSq = Vector2.DistanceSquared(center, comp.WorldOrigin);
                    if (distSq > maxDistSq)
                        continue;

                    candidates.Add((coord, distSq));
                }
            }

            candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
            runtime.PregenQueue.Clear();
            runtime.PregenQueue.Capacity = Math.Max(runtime.PregenQueue.Capacity, candidates.Count);
            for (var i = 0; i < candidates.Count; i++)
                runtime.PregenQueue.Add(candidates[i].Coord);
            runtime.PregenIndex = 0;

            if (runtime.PregenQueue.Count == 0)
            {
                runtime.PregenComplete = true;
                return;
            }

            _sawmill.Info(
                $"Started progressive background pregen on {ToPrettyString(gridUid)}: {runtime.PregenQueue.Count} chunks (radius={maxRange:F0}t, max {Math.Max(1, comp.PregenMaxChunksPerTick)}/tick, {comp.PregenMsBudget:F1}ms).");
        }

        var maxChunks = Math.Max(1, comp.PregenMaxChunksPerTick);
        var msBudget = MathF.Max(0.25f, comp.PregenMsBudget);
        var generated = 0;
        var startTime = _timing.RealTime;

        while (generated < maxChunks && runtime.PregenIndex < runtime.PregenQueue.Count)
        {
            if (generated > 0 && (_timing.RealTime - startTime).TotalMilliseconds >= msBudget)
                break;

            var coord = runtime.PregenQueue[runtime.PregenIndex++];
            var chunk = GetOrCreateChunk(runtime, gridUid, coord);
            if (chunk.State != MedievalChunkState.Unloaded || chunk.IsGenerated || chunk.Kind == MedievalChunkKind.Static)
                continue;

            if (LoadChunkNow(gridUid, comp, runtime, chunk))
                generated++;
        }

        if (runtime.PregenIndex >= runtime.PregenQueue.Count && !runtime.PregenComplete)
        {
            runtime.PregenComplete = true;
            _sawmill.Info($"Finished progressive background pregen on {ToPrettyString(gridUid)} ({runtime.PregenQueue.Count} chunks).");
        }
    }

    private static void UpdateCounters(MedievalChunkWorldComponent comp, MedievalChunkWorldRuntime runtime)
    {
        var staticCount = 0;
        var dynamicCount = 0;
        var pendingSpawns = 0;

        foreach (var chunk in runtime.Chunks.Values)
        {
            if (chunk.Kind == MedievalChunkKind.Static)
                staticCount++;
            else
                dynamicCount++;

            pendingSpawns += chunk.PendingSpawns.Count;
        }

        comp.StaticChunkCount = staticCount;
        comp.DynamicChunkCount = dynamicCount;
        comp.LoadedChunkCount = runtime.LoadedChunks.Count;
        comp.PendingSpawnCount = pendingSpawns;
    }

    public string GetProfilingSummary(EntityUid gridUid)
    {
        if (!_worlds.TryGetValue(gridUid, out var rt))
            return "Perf: no runtime";

        var unloadStatus = _worldQuery.TryGetComponent(gridUid, out var comp) && comp.EnableChunkUnload ? "ON" : "OFF";
        var pregenStatus = comp == null || !comp.EnableBackgroundPregen || comp.EnableChunkUnload
            ? "off"
            : rt.PregenSkippedOversized
                ? $"skip({rt.PregenEffectiveRadius:F0}t)"
                : rt.PregenComplete
                    ? (rt.PregenQueue.Count > 0 ? $"done({rt.PregenQueue.Count})" : "idle")
                    : $"{rt.PregenIndex}/{rt.PregenQueue.Count}";

        return $"Perf avg/max | {rt.PopulateStats.Format("Pop")} | {rt.RestoreTilesStats.Format("RTile")} | " +
               $"{rt.UnparkStats.Format("Unpark")} | {rt.UnloadScanStats.Format("Scan")} | {rt.ParkStats.Format("Park")} | " +
               $"Q(L/U): {rt.LoadQueue.Count}(max {rt.MaxLoadQueueDepth})/{rt.PendingUnloadChunks.Count}(max {rt.MaxUnloadQueueDepth}) | " +
               $"Unload:{unloadStatus} | Pregen:{pregenStatus}";
    }

    public void ResetProfiling(EntityUid gridUid)
    {
        if (_worlds.TryGetValue(gridUid, out var rt))
            rt.ResetProfiling();
    }

    public bool TryConsumeMetricsSnapshot(EntityUid? preferredGrid, out MedievalChunkMetricsSnapshot snapshot)
    {
        EntityUid targetGrid = default;
        MedievalChunkWorldRuntime? rt = null;

        if (preferredGrid is { } pref && _worlds.TryGetValue(pref, out var prefRt))
        {
            targetGrid = pref;
            rt = prefRt;
        }
        else
        {
            foreach (var (uid, candidate) in _worlds)
            {
                targetGrid = uid;
                rt = candidate;
                break;
            }
        }

        if (rt == null || !_worldQuery.TryGetComponent(targetGrid, out var comp))
        {
            snapshot = default;
            return false;
        }

        rt.PopulateStats.ConsumeWindow(out var popCount, out var popAvg, out var popMax);
        rt.RestoreTilesStats.ConsumeWindow(out var rTileCount, out var rTileAvg, out var rTileMax);
        rt.UnparkStats.ConsumeWindow(out var unparkCount, out var unparkAvg, out var unparkMax);
        rt.UnloadScanStats.ConsumeWindow(out var scanCount, out var scanAvg, out var scanMax);
        rt.ParkStats.ConsumeWindow(out var parkCount, out var parkAvg, out var parkMax);

        snapshot = new MedievalChunkMetricsSnapshot(
            targetGrid,
            comp.StaticChunkCount,
            comp.DynamicChunkCount,
            rt.LoadedChunks.Count,
            rt.PendingUnloadChunks.Count,
            rt.PendingUnloadQueue.Count,
            rt.LoadQueue.Count,
            comp.PendingSpawnCount,
            rt.MaxLoadQueueDepth,
            rt.MaxUnloadQueueDepth,
            popCount,
            popAvg,
            popMax,
            rTileCount,
            rTileAvg,
            rTileMax,
            unparkCount,
            unparkAvg,
            unparkMax,
            scanCount,
            scanAvg,
            scanMax,
            parkCount,
            parkAvg,
            parkMax);
        return true;
    }

    private void SendDebugSnapshots(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime)
    {
        var extraLines = new List<string> { GetProfilingSummary(gridUid) };
        var extraCircles = new List<MedievalChunkDebugCircle>();
        var infoEv = new MedievalChunkDebugInfoEvent(gridUid, extraLines, extraCircles);
        RaiseLocalEvent(gridUid, ref infoEv, broadcast: true);

        var gridMapUid = _xformQuery.GetComponent(gridUid).MapUid;
        foreach (var (session, targetGrid) in _debugSubscribers)
        {
            if (targetGrid != null && targetGrid != gridUid)
                continue;

            Vector2i? viewerChunk = null;
            if (session.AttachedEntity is { } attached && _xformQuery.TryGetComponent(attached, out var ax))
            {
                if (targetGrid == null && ax.MapUid != gridMapUid)
                    continue;

                var localPos = ToGridLocalPos(gridUid, ax);
                viewerChunk = MedievalChunkConstants.WorldToChunk(localPos, comp.ChunkSize);
            }

            var msg = new MedievalChunkDebugSnapshotMessage
            {
                GridUid = GetNetEntity(gridUid),
                ChunkSize = comp.ChunkSize,
                WorldOrigin = comp.WorldOrigin,
                MaxWorldRange = comp.MaxWorldRange,
                StaticCount = comp.StaticChunkCount,
                DynamicCount = comp.DynamicChunkCount,
                LoadedCount = comp.LoadedChunkCount,
                PendingSpawnCount = comp.PendingSpawnCount,
                ExtraHudLines = extraLines,
                ExtraCircles = extraCircles,
                Chunks = new List<MedievalChunkDebugEntry>()
            };

            foreach (var c in runtime.Chunks.Values)
            {
                // Always send active/pinned/pending chunks; cull distant unloaded 16x16 chunks to stay lightweight.
                if (c.State == MedievalChunkState.Unloaded && !c.IsPinned && c.PendingSpawns.Count == 0 && viewerChunk is { } vc)
                {
                    if (Math.Abs(c.Coord.X - vc.X) > DebugUnloadedChunkRange ||
                        Math.Abs(c.Coord.Y - vc.Y) > DebugUnloadedChunkRange)
                    {
                        continue;
                    }
                }

                msg.Chunks.Add(new MedievalChunkDebugEntry(
                    c.Coord,
                    c.Kind,
                    c.State,
                    c.Tag,
                    c.IsPinned,
                    c.HasActiveLoader,
                    c.IsDirty,
                    c.SavedEntityCount,
                    c.PendingSpawns.Count,
                    GetRemainingUnloadSeconds(runtime, c),
                    c.LoadedNeighbors));
            }

            RaiseNetworkEvent(msg, session);
        }
    }

    #endregion
}
