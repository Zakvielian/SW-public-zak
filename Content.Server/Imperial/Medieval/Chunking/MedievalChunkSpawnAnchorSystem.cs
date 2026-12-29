using System.Numerics;
using Content.Shared.Imperial.Medieval.Chunking;
using Content.Shared.Physics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.Imperial.Medieval.Chunking;

/// <summary>
/// Spawn Anchor system for spawning entities at arbitrary times into either loaded OR unloaded chunks,
/// with a dedicated clear-spot checker that stays completely independent of any world generator.
/// For ungenerated unloaded Dynamic chunks, raises <see cref="MedievalChunkQuerySpotEvent"/> so any
/// attached generator can answer.
/// </summary>
public sealed class MedievalChunkSpawnAnchorSystem : EntitySystem
{
    [Dependency] private readonly ILogManager _logManager = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly MedievalChunkManagerSystem _chunks = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private ISawmill _sawmill = default!;

    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<MedievalChunkWorldComponent> _worldQuery;

    public override void Initialize()
    {
        base.Initialize();
        _sawmill = _logManager.GetSawmill("medieval.chunking.spawn");
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _worldQuery = GetEntityQuery<MedievalChunkWorldComponent>();

        SubscribeLocalEvent<MedievalChunkWorldComponent, MedievalChunkLoadedEvent>(OnChunkLoaded);
    }

    private void OnChunkLoaded(EntityUid uid, MedievalChunkWorldComponent comp, ref MedievalChunkLoadedEvent args)
    {
        if (!_chunks.TryGetRuntime(args.GridUid, out var runtime) || runtime == null)
            return;

        if (!runtime.Chunks.TryGetValue(args.ChunkCoord, out var chunk) || chunk.PendingSpawns.Count == 0)
            return;

        var pending = new List<MedievalPendingSpawn>(chunk.PendingSpawns);
        chunk.PendingSpawns.Clear();

        for (var i = 0; i < pending.Count; i++)
            ExecuteLoadedSpawn(args.GridUid, comp, runtime, args.ChunkCoord, pending[i]);
    }

    #region Public Spawn Anchor API

    public bool SpawnAtAnchor(
        string anchorId,
        string prototypeId,
        out EntityUid? spawned,
        MedievalChunkSpawnOptions? optionsOverride = null)
    {
        spawned = null;
        if (string.IsNullOrEmpty(anchorId))
            return false;

        var query = EntityQueryEnumerator<MedievalChunkSpawnAnchorComponent, TransformComponent>();
        while (query.MoveNext(out _, out var anchor, out var xform))
        {
            if (anchor.AnchorId != anchorId)
                continue;

            if (xform.GridUid is not { } gridUid)
                return false;

            var opts = optionsOverride ?? new MedievalChunkSpawnOptions
            {
                RequireClearSpot = anchor.RequireClearSpot,
                ClearRadius = anchor.ClearRadius,
                MaxSearchRadiusTiles = anchor.MaxSearchRadiusTiles,
                AllowWater = anchor.AllowWater,
                AnchorId = anchor.AnchorId
            };

            return SpawnAtPosition(gridUid, prototypeId, xform.LocalPosition, out spawned, opts, out _);
        }

        return false;
    }

    public bool SpawnAtPosition(
        EntityUid gridUid,
        string prototypeId,
        Vector2 targetLocalPos,
        out EntityUid? spawned,
        MedievalChunkSpawnOptions options,
        out string status)
    {
        spawned = null;

        if (!_proto.HasIndex<EntityPrototype>(prototypeId))
        {
            status = $"Unknown entity prototype '{prototypeId}'.";
            return false;
        }

        if (!_worldQuery.TryGetComponent(gridUid, out var comp) ||
            !_chunks.TryGetRuntime(gridUid, out var runtime) || runtime == null)
        {
            status = "Target grid is not an initialized Medieval chunk world.";
            return false;
        }

        var chunkCoord = MedievalChunkConstants.WorldToChunk(targetLocalPos, comp.ChunkSize);
        var chunk = _chunks.GetOrCreateChunk(runtime, gridUid, chunkCoord);

        if (runtime.LoadedChunks.Contains(chunkCoord))
        {
            var req = BuildRequest(prototypeId, targetLocalPos, options);
            spawned = ExecuteLoadedSpawn(gridUid, comp, runtime, chunkCoord, req);
            status = spawned != null ? "Spawned in loaded chunk." : "No clear spot found in loaded chunk.";
            return spawned != null;
        }

        if (options.SpawnImmediatelyIfUnloaded)
        {
            var clearPos = targetLocalPos;
            if (options.RequireClearSpot &&
                !TryFindClearSpot(gridUid, targetLocalPos, options.MaxSearchRadiusTiles, options.ClearRadius, options.AllowWater, out clearPos, out var reason))
            {
                status = $"Unloaded clear-spot check failed: {reason}";
                return false;
            }

            if (!_chunks.ForceLoadChunk(gridUid, chunkCoord, pin: false))
            {
                status = $"Failed to force-load chunk {chunkCoord}.";
                return false;
            }

            var req = BuildRequest(prototypeId, clearPos, options);
            spawned = ExecuteLoadedSpawn(gridUid, comp, runtime, chunkCoord, req);
            status = spawned != null
                ? $"Force-loaded chunk {chunkCoord} and spawned immediately."
                : $"Chunk {chunkCoord} loaded, but no clear spot found.";
            return spawned != null;
        }

        if (options.RequireClearSpot)
        {
            if (!TryFindClearSpot(gridUid, targetLocalPos, options.MaxSearchRadiusTiles, options.ClearRadius, options.AllowWater, out var validatedPos, out var reason))
            {
                status = $"Queued spawn rejected by unloaded clear-spot check: {reason}";
                return false;
            }

            targetLocalPos = validatedPos;
        }

        chunk.PendingSpawns.Add(BuildRequest(prototypeId, targetLocalPos, options));
        comp.PendingSpawnCount++;
        status = $"Queued spawn in unloaded chunk {chunkCoord} at ({targetLocalPos.X:F1}, {targetLocalPos.Y:F1}).";
        return true;
    }

    public bool TryFindClearSpot(
        EntityUid gridUid,
        Vector2 targetLocalPos,
        int maxSearchRadiusTiles,
        float clearRadius,
        bool allowWater,
        out Vector2 resultLocalPos,
        out string reason)
    {
        resultLocalPos = targetLocalPos;

        if (!_worldQuery.TryGetComponent(gridUid, out var comp) ||
            !_chunks.TryGetRuntime(gridUid, out var runtime) || runtime == null ||
            !_gridQuery.TryGetComponent(gridUid, out var grid))
        {
            reason = "Grid is not an initialized chunk world.";
            return false;
        }

        var originTile = new Vector2i((int) MathF.Floor(targetLocalPos.X), (int) MathF.Floor(targetLocalPos.Y));
        var radius = Math.Max(0, maxSearchRadiusTiles);

        for (var r = 0; r <= radius; r++)
        {
            for (var dy = -r; dy <= r; dy++)
            {
                for (var dx = -r; dx <= r; dx++)
                {
                    if (r > 0 && Math.Abs(dx) != r && Math.Abs(dy) != r)
                        continue;

                    var candidateTile = new Vector2i(originTile.X + dx, originTile.Y + dy);
                    var candidatePos = new Vector2(candidateTile.X + 0.5f, candidateTile.Y + 0.5f);

                    if (IsSpotClear(gridUid, grid, comp, runtime, candidateTile, candidatePos, clearRadius, allowWater, out _))
                    {
                        resultLocalPos = candidatePos;
                        reason = r == 0 ? "Target tile is clear." : $"Found clear tile at offset ({dx}, {dy}).";
                        return true;
                    }
                }
            }
        }

        reason = $"No clear spot found within {radius} tiles of ({originTile.X}, {originTile.Y}).";
        return false;
    }

    public bool IsSpotClear(
        EntityUid gridUid,
        MapGridComponent grid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        Vector2i tileIndices,
        Vector2 localPos,
        float clearRadius,
        bool allowWater,
        out string reason)
    {
        var chunkCoord = MedievalChunkConstants.TileToChunk(tileIndices, comp.ChunkSize);

        // Live loaded chunk check.
        if (runtime.LoadedChunks.Contains(chunkCoord))
        {
            if (!_mapSystem.TryGetTileRef(gridUid, grid, tileIndices, out var tileRef) || tileRef.Tile.IsEmpty)
            {
                if (!allowWater)
                {
                    reason = "Tile is empty/space.";
                    return false;
                }
            }

            var checkRadius = MathF.Max(0.25f, clearRadius);
            var coords = new EntityCoordinates(gridUid, localPos);
            var intersecting = _lookup.GetEntitiesInRange(coords, checkRadius, LookupFlags.Static | LookupFlags.Dynamic);

            foreach (var ent in intersecting)
            {
                if (ent == comp.BoundaryEntity)
                    continue;

                if (!allowWater && IsWaterEntity(ent))
                {
                    reason = "Tile contains water.";
                    return false;
                }

                if (_physicsQuery.TryGetComponent(ent, out var phys) &&
                    phys.CanCollide &&
                    phys.Hard &&
                    (phys.CollisionLayer & (int) (CollisionGroup.Impassable | CollisionGroup.HighImpassable)) != 0)
                {
                    reason = $"Blocked by solid entity {ToPrettyString(ent)}.";
                    return false;
                }
            }

            reason = "Clear (live).";
            return true;
        }

        // Saved unloaded chunk check (uses chunk snapshot data only).
        var chunk = _chunks.GetOrCreateChunk(runtime, gridUid, chunkCoord);
        if (chunk.IsGenerated && chunk.SavedTiles != null && chunk.SavedTiles.Length == comp.ChunkSize * comp.ChunkSize)
        {
            var local = MedievalChunkConstants.ToLocalTile(tileIndices, comp.ChunkSize);
            var savedTile = chunk.SavedTiles[MedievalChunkConstants.LocalTileIndex(local.X, local.Y, comp.ChunkSize)];
            if (savedTile.IsEmpty && !allowWater)
            {
                reason = "Saved unloaded tile is empty/space.";
                return false;
            }

            if (chunk.SavedBlockedLocalTiles != null && chunk.SavedBlockedLocalTiles.Contains(local))
            {
                reason = "Saved unloaded tile contains a solid collider.";
                return false;
            }

            reason = "Clear (saved unloaded).";
            return true;
        }

        // Ungenerated unloaded Dynamic chunk: query any independent world generator via event.
        if (chunk.Kind == MedievalChunkKind.Dynamic)
        {
            var queryEv = new MedievalChunkQuerySpotEvent(gridUid, chunkCoord, tileIndices, comp.ChunkSize, allowWater);
            RaiseLocalEvent(gridUid, ref queryEv, broadcast: true);
            if (queryEv.Handled)
            {
                reason = queryEv.Reason;
                return queryEv.IsClear;
            }
        }

        reason = allowWater ? "Clear (no generator attached)." : "Unloaded chunk has no generated tiles or generator.";
        return allowWater;
    }

    #endregion

    private static MedievalPendingSpawn BuildRequest(string protoId, Vector2 targetPos, MedievalChunkSpawnOptions options)
    {
        return new MedievalPendingSpawn
        {
            PrototypeId = protoId,
            TargetLocalPos = targetPos,
            Rotation = options.Rotation,
            RequireClearSpot = options.RequireClearSpot,
            ClearRadius = options.ClearRadius,
            MaxSearchRadiusTiles = options.MaxSearchRadiusTiles,
            AllowWater = options.AllowWater,
            AnchorId = options.AnchorId,
            OnSpawned = options.OnSpawned
        };
    }

    private EntityUid? ExecuteLoadedSpawn(
        EntityUid gridUid,
        MedievalChunkWorldComponent comp,
        MedievalChunkWorldRuntime runtime,
        Vector2i chunkCoord,
        MedievalPendingSpawn req)
    {
        var spawnPos = req.TargetLocalPos;
        if (req.RequireClearSpot)
        {
            if (!TryFindClearSpot(gridUid, req.TargetLocalPos, req.MaxSearchRadiusTiles, req.ClearRadius, req.AllowWater, out var clearPos, out var reason))
            {
                _sawmill.Warning($"Skipping spawn of '{req.PrototypeId}' in chunk {chunkCoord}: {reason}");
                return null;
            }

            spawnPos = clearPos;
        }

        var ent = Spawn(req.PrototypeId, new EntityCoordinates(gridUid, spawnPos));
        _transform.SetLocalRotation(ent, req.Rotation);

        if (runtime.Chunks.TryGetValue(chunkCoord, out var chunk))
            chunk.IsDirty = true;

        req.OnSpawned?.Invoke(ent);

        var ev = new MedievalChunkSpawnAnchorFulfilledEvent(gridUid, ent, chunkCoord, req.AnchorId, req.PrototypeId);
        RaiseLocalEvent(gridUid, ref ev, broadcast: true);
        return ent;
    }

    private bool IsWaterEntity(EntityUid uid)
    {
        var meta = MetaData(uid);
        if (meta.EntityPrototype == null)
            return false;

        return meta.EntityPrototype.ID.Contains("Water", StringComparison.OrdinalIgnoreCase);
    }
}
