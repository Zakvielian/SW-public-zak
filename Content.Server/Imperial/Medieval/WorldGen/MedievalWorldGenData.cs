using System.Numerics;
using Content.Shared.Imperial.Medieval.WorldGen;

namespace Content.Server.Imperial.Medieval.WorldGen;

public readonly record struct MedievalPlannedFeature(
    Vector2i LocalTile,
    string PrototypeId,
    Angle Rotation,
    bool BlocksSpawn,
    bool Anchor = false);

public readonly record struct MedievalRoadEdgeInfo(
    string FromKey,
    string ToKey,
    Vector2 A,
    Vector2 B,
    bool IsManual);

public readonly record struct MedievalRoadSegment(
    Vector2 Start,
    Vector2 End,
    Box2 Bounds,
    MedievalBridgeKind BridgeKind = MedievalBridgeKind.Wood);

/// <summary>
/// Bank-to-bank bridge placement spanning a river along a cardinal axis (East-West or North-South)
/// with optional gentle center-only arch curvature (both bank approaches remain strictly straight).
/// </summary>
public readonly record struct MedievalBridgePlacement(
    int MinTileX,
    int MinTileY,
    int MaxTileX,
    int MaxTileY,
    Vector2 Center,
    Vector2 EntryA,
    Vector2 EntryB,
    bool IsHorizontal,
    MedievalBridgeKind Kind,
    float ArchOffsetTiles,
    Box2 QueryBounds)
{
    public bool ContainsTile(int tx, int ty)
    {
        if (IsHorizontal)
        {
            if (tx < MinTileX || tx > MaxTileX)
                return false;

            var shift = ComputeShift(tx - MinTileX, MaxTileX - MinTileX);
            return ty >= MinTileY + shift && ty <= MaxTileY + shift;
        }
        else
        {
            if (ty < MinTileY || ty > MaxTileY)
                return false;

            var shift = ComputeShift(ty - MinTileY, MaxTileY - MinTileY);
            return tx >= MinTileX + shift && tx <= MaxTileX + shift;
        }
    }

    private int ComputeShift(int offset, int span)
    {
        if (span <= 1 || MathF.Abs(ArchOffsetTiles) < 0.01f)
            return 0;

        // Raised-cosine bell restricted strictly to the middle of the span so both ends stay straight.
        var t = Math.Clamp((float) offset / span, 0f, 1f);
        const float halfWindow = 0.28f;
        var u = (t - 0.5f) / halfWindow;
        if (MathF.Abs(u) >= 1f)
            return 0;

        var bell = 0.5f * (1f + MathF.Cos(u * MathF.PI));
        return (int) MathF.Round(bell * ArchOffsetTiles);
    }
}

public readonly record struct MedievalRiverSegment(
    Vector2 Start,
    Vector2 End,
    float StartHalfWidth,
    float EndHalfWidth,
    Box2 Bounds);

public readonly record struct MedievalWorldGenZone(
    Box2 Bounds,
    bool IsEllipse = false,
    string Name = "")
{
    public bool Contains(Vector2 point)
    {
        if (!Bounds.Contains(point))
            return false;
        if (!IsEllipse)
            return true;

        var rx = Bounds.Width * 0.5f;
        var ry = Bounds.Height * 0.5f;
        if (rx <= 0.001f || ry <= 0.001f)
            return false;

        var cx = (Bounds.Left + Bounds.Right) * 0.5f;
        var cy = (Bounds.Bottom + Bounds.Top) * 0.5f;
        var dx = (point.X - cx) / rx;
        var dy = (point.Y - cy) / ry;
        return dx * dx + dy * dy <= 1f;
    }

    public bool Intersects(Box2 box)
    {
        if (!Bounds.Intersects(box))
            return false;
        if (!IsEllipse)
            return true;

        var rx = Bounds.Width * 0.5f;
        var ry = Bounds.Height * 0.5f;
        if (rx <= 0.001f || ry <= 0.001f)
            return false;

        var cx = (Bounds.Left + Bounds.Right) * 0.5f;
        var cy = (Bounds.Bottom + Bounds.Top) * 0.5f;
        var nearX = Math.Clamp(cx, box.Left, box.Right);
        var nearY = Math.Clamp(cy, box.Bottom, box.Top);
        var dx = (nearX - cx) / rx;
        var dy = (nearY - cy) / ry;
        return dx * dx + dy * dy <= 1f;
    }

    public MedievalWorldGenZone Expanded(float pad)
    {
        var p = new Vector2(pad, pad);
        return new MedievalWorldGenZone(new Box2(Bounds.BottomLeft - p, Bounds.TopRight + p), IsEllipse, Name);
    }
}

public readonly record struct MedievalBridgePointData(
    string Name,
    Vector2 Position,
    MedievalBridgeMarkerKind Kind = MedievalBridgeMarkerKind.Auto);

public readonly record struct MedievalRiverNodeData(
    string GroupId,
    MedievalRiverAnchorRole Role,
    int Order,
    Vector2 Position,
    float Width,
    float CaptureRadius,
    float WarpAmplitude);

public sealed class MedievalPendingChunkSpawn
{
    public readonly Vector2i ChunkCoord;
    public readonly Vector2i TileOrigin;
    public readonly int ChunkSize;
    public readonly List<MedievalPlannedFeature> Features;
    public int NextIndex;
    public int SpawnedCount;
    public bool Cancelled;

    public MedievalPendingChunkSpawn(
        Vector2i chunkCoord,
        Vector2i tileOrigin,
        int chunkSize,
        List<MedievalPlannedFeature> features)
    {
        ChunkCoord = chunkCoord;
        TileOrigin = tileOrigin;
        ChunkSize = chunkSize;
        Features = features;
    }
}

/// <summary>
/// Server-side runtime state for an initialized <see cref="MedievalWorldGenComponent"/> grid.
/// </summary>
public sealed class MedievalWorldGenRuntime
{
    public readonly EntityUid GridUid;
    public readonly MedievalWorldGenConfigPrototype Config;
    public MedievalWorldGenerator Generator;

    public readonly List<Vector2> RoadNodes = new();
    public readonly List<MedievalRiverNodeData> RiverAnchors = new();
    public readonly List<MedievalBridgePointData> BridgeMarkers = new();
    public readonly List<Box2> StaticChunkBounds = new();
    public readonly List<Box2> RiverExclusionZones = new();
    public readonly List<(Vector2 Center, float Radius)> PlacedPois = new();
    public readonly Dictionary<string, ushort> TileTypeCache = new();
    public readonly Dictionary<string, bool> ProtoExistsCache = new();
    public readonly List<(Vector2i, Robust.Shared.Map.Tile)> TileBatchBuffer = new(256);

    // Time-sliced feature spawning queues so heavy river/coast chunks never stall a single tick.
    public readonly Queue<MedievalPendingChunkSpawn> PendingSpawns = new();
    public readonly Dictionary<Vector2i, MedievalPendingChunkSpawn> ActivePendingSpawns = new();
    public readonly Dictionary<Vector2i, MedievalPendingChunkSpawn> DeferredSpawns = new();

    /// <summary>
    /// Cached blocking feature tiles per ungenerated chunk rectangle (keyed by tileOrigin + size).
    /// </summary>
    public readonly Dictionary<(Vector2i Origin, int Size), HashSet<Vector2i>> CachedBlockedTiles = new();

    /// <summary>
    /// Cached low-resolution RLE silhouette rects for the steering map (includes unloaded chunks).
    /// </summary>
    public int SilhouetteVersion = 1;
    public List<Box2>? CachedSilhouetteRects;

    // Lightweight per-phase EMA/max timing (ms) for profiling GenerateArea without coupling to Chunking.
    public double PlanAvgMs, PlanMaxMs;
    public double SetTilesAvgMs, SetTilesMaxMs;
    public double SpawnAvgMs, SpawnMaxMs;
    public int ProfileCount;

    // Interval window accumulators consumed by CSV telemetry snapshots.
    public int WindowCount;
    public double WindowPlanSumMs, WindowPlanMaxMs;
    public double WindowTilesSumMs, WindowTilesMaxMs;
    public double WindowSpawnSumMs, WindowSpawnMaxMs;

    public void RecordGenerateProfile(double planMs, double setTilesMs, double spawnMs)
    {
        PlanAvgMs = ProfileCount == 0 ? planMs : PlanAvgMs * 0.85 + planMs * 0.15;
        SetTilesAvgMs = ProfileCount == 0 ? setTilesMs : SetTilesAvgMs * 0.85 + setTilesMs * 0.15;
        SpawnAvgMs = ProfileCount == 0 ? spawnMs : SpawnAvgMs * 0.85 + spawnMs * 0.15;
        if (planMs > PlanMaxMs)
            PlanMaxMs = planMs;
        if (setTilesMs > SetTilesMaxMs)
            SetTilesMaxMs = setTilesMs;
        if (spawnMs > SpawnMaxMs)
            SpawnMaxMs = spawnMs;
        ProfileCount++;

        WindowCount++;
        WindowPlanSumMs += planMs;
        WindowTilesSumMs += setTilesMs;
        WindowSpawnSumMs += spawnMs;
        if (planMs > WindowPlanMaxMs)
            WindowPlanMaxMs = planMs;
        if (setTilesMs > WindowTilesMaxMs)
            WindowTilesMaxMs = setTilesMs;
        if (spawnMs > WindowSpawnMaxMs)
            WindowSpawnMaxMs = spawnMs;
    }

    public void ConsumeGenerateWindow(
        out int count,
        out double planAvgMs,
        out double planMaxMs,
        out double tilesAvgMs,
        out double tilesMaxMs,
        out double spawnAvgMs,
        out double spawnMaxMs)
    {
        count = WindowCount;
        planAvgMs = WindowCount > 0 ? WindowPlanSumMs / WindowCount : 0;
        planMaxMs = WindowPlanMaxMs;
        tilesAvgMs = WindowCount > 0 ? WindowTilesSumMs / WindowCount : 0;
        tilesMaxMs = WindowTilesMaxMs;
        spawnAvgMs = WindowCount > 0 ? WindowSpawnSumMs / WindowCount : 0;
        spawnMaxMs = WindowSpawnMaxMs;

        WindowCount = 0;
        WindowPlanSumMs = 0;
        WindowPlanMaxMs = 0;
        WindowTilesSumMs = 0;
        WindowTilesMaxMs = 0;
        WindowSpawnSumMs = 0;
        WindowSpawnMaxMs = 0;
    }

    public MedievalWorldGenRuntime(
        EntityUid gridUid,
        MedievalWorldGenConfigPrototype config,
        MedievalWorldGenerator generator)
    {
        GridUid = gridUid;
        Config = config;
        Generator = generator;
    }
}
