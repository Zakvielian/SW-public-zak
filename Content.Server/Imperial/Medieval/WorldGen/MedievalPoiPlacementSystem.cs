using System.Numerics;
using Content.Server.Decals;
using Content.Shared.Decals;
using Content.Shared.Imperial.Medieval.Chunking;
using Content.Shared.Imperial.Medieval.WorldGen;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Stamps mapper-authored .yml structure/village/city presets directly onto a shared MapGrid,
/// automatically wiring:
/// - Tiles, decals, and entities (with 90°-snapped rotation)
/// - Static chunk protection (via <see cref="MedievalChunkMarkAreaEvent"/>)
/// - Road gate/center hubs
/// - Procedural river exclusion padding around the structure footprint
/// - Any <see cref="MedievalRiverAnchorComponent"/> markers embedded inside the preset
/// </summary>
public sealed class MedievalPoiPlacementSystem : EntitySystem
{
    [Dependency] private readonly ILogManager _logManager = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly DecalSystem _decals = default!;
    [Dependency] private readonly MapLoaderSystem _mapLoader = default!;
    [Dependency] private readonly MedievalWorldGenSystem _worldGen = default!;
    [Dependency] private readonly SharedMapSystem _mapSystem = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private ISawmill _sawmill = default!;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();
        _sawmill = _logManager.GetSawmill("medieval.worldgen.poi");
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    /// <summary>
    /// Populates all <see cref="MedievalWorldGenConfigPrototype.FixedPois"/> and
    /// <see cref="MedievalWorldGenConfigPrototype.RandomPois"/> deterministically using the world seed.
    /// </summary>
    public int PopulateConfiguredPois(EntityUid gridUid)
    {
        if (!_worldGen.TryGetRuntime(gridUid, out var rt) || rt == null)
            return 0;

        var placed = 0;

        // 1. Fixed POIs first (always win their exact coordinates).
        for (var i = 0; i < rt.Config.FixedPois.Count; i++)
        {
            var entry = rt.Config.FixedPois[i];
            if (TrySpawnPreset(gridUid, entry.Preset, entry.Position, entry.RotationDegrees, out _))
                placed++;
        }

        // 2. Deterministic random POI scattering.
        var seed = rt.Generator.Seed;
        for (var ri = 0; ri < rt.Config.RandomPois.Count; ri++)
        {
            var rule = rt.Config.RandomPois[ri];
            if (!_proto.TryIndex<MedievalPoiPresetPrototype>(rule.Preset, out var preset))
            {
                _sawmill.Warning($"Unknown POI preset '{rule.Preset}'.");
                continue;
            }

            var maxDist = rule.MaxDistanceFromOrigin > 0f
                ? rule.MaxDistanceFromOrigin
                : rt.Generator.IslandRadius * 0.85f;
            var minDist = Math.Clamp(rule.MinDistanceFromOrigin, 0f, maxDist);

            for (var n = 0; n < rule.Count; n++)
            {
                var ok = false;
                for (var attempt = 0; attempt < Math.Max(1, rule.MaxAttemptsPerPoi); attempt++)
                {
                    var salt = ri * 10000 + n * 200 + attempt;
                    var angle = MedievalWorldGenerator.Hash01(seed, salt, 1, 701) * MathF.Tau;
                    var rT = MathF.Sqrt(MedievalWorldGenerator.Hash01(seed, salt, 2, 702));
                    var dist = minDist + (maxDist - minDist) * rT;
                    var pos = rt.Generator.WorldOrigin + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * dist;
                    pos = new Vector2(MathF.Floor(pos.X), MathF.Floor(pos.Y));

                    if (!IsValidRandomPosition(rt, preset, pos))
                        continue;

                    var rotDeg = preset.AllowRandomRotation
                        ? (int) (MedievalWorldGenerator.HashU64(seed, salt, 3, 703) % 4UL) * 90f
                        : 0f;

                    if (TrySpawnPreset(gridUid, rule.Preset, pos, rotDeg, out _))
                    {
                        placed++;
                        ok = true;
                        break;
                    }
                }

                if (!ok)
                    _sawmill.Debug($"Could not place random POI '{rule.Preset}' instance #{n + 1} after {rule.MaxAttemptsPerPoi} attempts.");
            }
        }

        return placed;
    }

    /// <summary>
    /// Loads a .yml preset (grid or map file) and stamps its tiles, decals, and entities directly
    /// onto <paramref name="targetGridUid"/> at <paramref name="localPosition"/> with 90°-snapped rotation.
    /// </summary>
    public bool TrySpawnPreset(
        EntityUid targetGridUid,
        string presetId,
        Vector2 localPosition,
        float rotationDegrees,
        out Box2 stampedBounds)
    {
        stampedBounds = Box2.UnitCentered;

        if (!_gridQuery.TryGetComponent(targetGridUid, out var targetGrid))
        {
            _sawmill.Error($"Target {ToPrettyString(targetGridUid)} has no MapGridComponent.");
            return false;
        }

        if (!_proto.TryIndex<MedievalPoiPresetPrototype>(presetId, out var preset))
        {
            _sawmill.Error($"Unknown medievalPoiPreset '{presetId}'.");
            return false;
        }

        // Snap placement to integer tiles & 90° steps for clean grid alignment.
        var offsetTile = new Vector2i((int) MathF.Floor(localPosition.X), (int) MathF.Floor(localPosition.Y));
        var offset = new Vector2(offsetTile.X, offsetTile.Y);
        var rotSteps = ((int) MathF.Round(rotationDegrees / 90f) % 4 + 4) % 4;
        var angle = Angle.FromDegrees(rotSteps * 90f);

        var tempMap = _mapSystem.CreateMap(out var tempMapId, runMapInit: false);
        _mapSystem.SetPaused(tempMap, true);

        try
        {
            var opts = new MapLoadOptions { MergeMap = tempMapId };
            if (!_mapLoader.TryLoadGeneric(preset.MapPath, out var result, opts))
            {
                _sawmill.Error($"Failed to load POI preset '{presetId}' from {preset.MapPath}.");
                return false;
            }

            if (result.Grids.Count == 0)
            {
                _sawmill.Error($"POI preset '{presetId}' ({preset.MapPath}) contains no MapGrid.");
                return false;
            }

            var hasBounds = false;
            var minX = float.MaxValue;
            var minY = float.MaxValue;
            var maxX = float.MinValue;
            var maxY = float.MinValue;

            var tileBatch = new List<(Vector2i, Tile)>();
            var childrenToMove = new List<(EntityUid Uid, Vector2 DestPos, Angle DestRot, bool Anchored)>();

            foreach (var srcGridEnt in result.Grids)
            {
                var srcUid = srcGridEnt.Owner;
                var srcGrid = srcGridEnt.Comp;

                // 1. Copy tiles.
                tileBatch.Clear();
                var tileEnum = _mapSystem.GetAllTilesEnumerator(srcUid, srcGrid, ignoreEmpty: true);
                while (tileEnum.MoveNext(out var tileRef))
                {
                    if (tileRef is not { } tr)
                        continue;

                    var rotatedTile = RotateTileIndices(tr.GridIndices, rotSteps);
                    var destTile = offsetTile + rotatedTile;
                    tileBatch.Add((destTile, tr.Tile));

                    hasBounds = true;
                    if (destTile.X < minX) minX = destTile.X;
                    if (destTile.Y < minY) minY = destTile.Y;
                    if (destTile.X + 1 > maxX) maxX = destTile.X + 1;
                    if (destTile.Y + 1 > maxY) maxY = destTile.Y + 1;
                }

                if (tileBatch.Count > 0)
                    _mapSystem.SetTiles(targetGridUid, targetGrid, tileBatch);

                // 2. Copy decals.
                if (TryComp<DecalGridComponent>(srcUid, out var decalGrid))
                {
                    foreach (var chunkPair in decalGrid.ChunkCollection.ChunkCollection)
                    {
                        foreach (var decal in chunkPair.Value.Decals.Values)
                        {
                            var destPos = offset + RotateVec(decal.Coordinates, rotSteps);
                            _decals.TryAddDecal(
                                decal.Id,
                                new EntityCoordinates(targetGridUid, destPos),
                                out _,
                                decal.Color,
                                decal.Angle + angle,
                                decal.ZIndex,
                                decal.Cleanable);
                        }
                    }
                }

                // 3. Gather direct child entities to reparent onto the shared grid (preserves containers & UIDs).
                if (_xformQuery.TryGetComponent(srcUid, out var srcXform))
                {
                    childrenToMove.Clear();
                    var children = srcXform.ChildEnumerator;
                    while (children.MoveNext(out var child))
                    {
                        if (!_xformQuery.TryGetComponent(child, out var cx))
                            continue;

                        var destPos = offset + RotateVec(cx.LocalPosition, rotSteps);
                        var destRot = cx.LocalRotation + angle;
                        childrenToMove.Add((child, destPos, destRot, cx.Anchored));

                        hasBounds = true;
                        if (destPos.X < minX) minX = destPos.X;
                        if (destPos.Y < minY) minY = destPos.Y;
                        if (destPos.X > maxX) maxX = destPos.X;
                        if (destPos.Y > maxY) maxY = destPos.Y;
                    }

                    for (var i = 0; i < childrenToMove.Count; i++)
                    {
                        var item = childrenToMove[i];
                        if (!_xformQuery.TryGetComponent(item.Uid, out var ix))
                            continue;

                        if (item.Anchored)
                            _transform.Unanchor(item.Uid, ix);

                        _transform.SetCoordinates(item.Uid, ix, new EntityCoordinates(targetGridUid, item.DestPos), rotation: item.DestRot);
                        if (item.Anchored)
                            _transform.AnchorEntity((item.Uid, ix), (targetGridUid, targetGrid));
                    }
                }
            }

            if (!hasBounds)
                stampedBounds = new Box2(offset - new Vector2(preset.FootprintRadius), offset + new Vector2(preset.FootprintRadius));
            else
                stampedBounds = new Box2(minX, minY, maxX, maxY);

            // 4. Notify chunking system to protect stamped chunks (decoupled event!).
            if (preset.MarkAsStatic)
            {
                var markEv = new MedievalChunkMarkAreaEvent(targetGridUid, stampedBounds, IsStatic: true, MarkLoaded: true);
                RaiseLocalEvent(targetGridUid, ref markEv, broadcast: true);
            }

            // 5. Register POI center, river exclusion zone, road hubs/gates, and any embedded river markers.
            var center = stampedBounds.Center;
            var radius = MathF.Max(stampedBounds.Width, stampedBounds.Height) * 0.5f;
            _worldGen.RegisterPlacedPoi(targetGridUid, center, radius, stampedBounds, preset.RiverExclusionPadding);

            if (preset.RegisterAsRoadHub)
            {
                if (preset.RoadGateOffsets.Count > 0)
                {
                    for (var i = 0; i < preset.RoadGateOffsets.Count; i++)
                        _worldGen.AddRoadNode(targetGridUid, offset + RotateVec(preset.RoadGateOffsets[i], rotSteps), rebuild: i == preset.RoadGateOffsets.Count - 1);
                }
                else
                {
                    _worldGen.AddRoadNode(targetGridUid, center);
                }
            }

            _worldGen.RebuildRiversFromAnchors(targetGridUid);

            _sawmill.Info($"Stamped POI preset '{presetId}' onto {ToPrettyString(targetGridUid)} at {offset} (rot={rotSteps * 90}°, bounds={stampedBounds}).");
            return true;
        }
        finally
        {
            if (Exists(tempMap) && !Terminating(tempMap))
                QueueDel(tempMap);
        }
    }

    private bool IsValidRandomPosition(MedievalWorldGenRuntime rt, MedievalPoiPresetPrototype preset, Vector2 pos)
    {
        for (var i = 0; i < rt.PlacedPois.Count; i++)
        {
            var other = rt.PlacedPois[i];
            var minDist = MathF.Max(preset.MinSpacing, other.Radius + preset.FootprintRadius);
            if (Vector2.DistanceSquared(pos, other.Center) < minDist * minDist)
                return false;
        }

        // Sample center and 4 corners of footprint to ensure dry valid biome.
        var r = MathF.Max(4f, preset.FootprintRadius * 0.65f);
        ReadOnlySpan<Vector2> probes =
        [
            pos,
            pos + new Vector2(r, 0),
            pos + new Vector2(-r, 0),
            pos + new Vector2(0, r),
            pos + new Vector2(0, -r)
        ];

        for (var i = 0; i < probes.Length; i++)
        {
            var tile = new Vector2i((int) MathF.Floor(probes[i].X), (int) MathF.Floor(probes[i].Y));
            var sample = rt.Generator.SampleTile(tile);

            if (sample.IsWater && !preset.AllowWater)
                return false;

            if (i == 0 && preset.AllowedBiomes.Count > 0 && !preset.AllowedBiomes.Contains(sample.Biome))
                return false;
        }

        return true;
    }

    private static Vector2i RotateTileIndices(Vector2i tile, int rotSteps)
    {
        return rotSteps switch
        {
            1 => new Vector2i(-tile.Y - 1, tile.X),
            2 => new Vector2i(-tile.X - 1, -tile.Y - 1),
            3 => new Vector2i(tile.Y, -tile.X - 1),
            _ => tile
        };
    }

    private static Vector2 RotateVec(Vector2 v, int rotSteps)
    {
        return rotSteps switch
        {
            1 => new Vector2(-v.Y, v.X),
            2 => new Vector2(-v.X, -v.Y),
            3 => new Vector2(v.Y, -v.X),
            _ => v
        };
    }
}
