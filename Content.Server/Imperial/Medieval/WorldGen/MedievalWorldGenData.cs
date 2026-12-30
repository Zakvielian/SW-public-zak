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

public sealed record MedievalRoadTypeData(
    string Id,
    byte ByteId,
    string Name,
    string Tile,
    string EdgeTile = "",
    string ColorHex = "#8c6239",
    byte R = 140,
    byte G = 98,
    byte B = 57,
    string BridgeKind = "Auto");

public sealed record MedievalBridgeOverrideData(
    string Id,
    float AnchorX,
    float AnchorY,
    bool Disabled = false,
    string Kind = "Auto",
    string Orientation = "Auto",
    int WidthTiles = 0,
    float? ArchOffsetTiles = null,
    float RotationDegrees = 0f);

/// <summary>
/// Bank-to-bank bridge placement spanning a river along a cardinal axis (East-West or North-South)
/// with optional gentle center-only arch curvature and mapper rotation/override support.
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
    Box2 QueryBounds,
    float RotationDegrees = 0f,
    int WidthTiles = 0,
    string OverrideId = "",
    float OrigCenterX = 0f,
    float OrigCenterY = 0f)
{
    public bool ContainsTile(int tx, int ty)
    {
        if (MathF.Abs(RotationDegrees) <= 0.05f)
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

        // Inverse-rotate tile center into the bridge's unrotated local frame to prevent gaps at diagonal angles.
        var rad = -RotationDegrees * (MathF.PI / 180f);
        var cos = MathF.Cos(rad);
        var sin = MathF.Sin(rad);
        var dx = tx + 0.5f - Center.X;
        var dy = ty + 0.5f - Center.Y;
        var lx = Center.X + dx * cos - dy * sin;
        var ly = Center.Y + dx * sin + dy * cos;

        if (IsHorizontal)
        {
            if (lx < MinTileX || lx > MaxTileX + 1f)
                return false;

            var shift = ComputeShiftFloat(lx - MinTileX - 0.5f, MaxTileX - MinTileX);
            return ly >= MinTileY + shift && ly <= MaxTileY + 1f + shift;
        }
        else
        {
            if (ly < MinTileY || ly > MaxTileY + 1f)
                return false;

            var shift = ComputeShiftFloat(ly - MinTileY - 0.5f, MaxTileY - MinTileY);
            return lx >= MinTileX + shift && lx <= MaxTileX + 1f + shift;
        }
    }

    private int ComputeShift(int offset, int span)
    {
        return (int) MathF.Round(ComputeShiftFloat(offset, span));
    }

    private float ComputeShiftFloat(float offset, int span)
    {
        if (span <= 1 || MathF.Abs(ArchOffsetTiles) < 0.01f)
            return 0f;

        // Raised-cosine bell restricted strictly to the middle of the span so both ends stay straight.
        var t = Math.Clamp(offset / span, 0f, 1f);
        const float halfWindow = 0.28f;
        var u = (t - 0.5f) / halfWindow;
        if (MathF.Abs(u) >= 1f)
            return 0f;

        var bell = 0.5f * (1f + MathF.Cos(u * MathF.PI));
        return bell * ArchOffsetTiles;
    }

    public static Vector2 RotatePoint(Vector2 pt, Vector2 center, float degrees)
    {
        if (MathF.Abs(degrees) <= 0.05f)
            return pt;
        var rad = degrees * (MathF.PI / 180f);
        var cos = MathF.Cos(rad);
        var sin = MathF.Sin(rad);
        var dx = pt.X - center.X;
        var dy = pt.Y - center.Y;
        return new Vector2(center.X + dx * cos - dy * sin, center.Y + dx * sin + dy * cos);
    }

    public static Box2 ComputeRotatedAabb(Box2 localBox, Vector2 center, float degrees)
    {
        if (MathF.Abs(degrees) <= 0.05f)
            return localBox;
        var c0 = RotatePoint(new Vector2(localBox.Left, localBox.Bottom), center, degrees);
        var c1 = RotatePoint(new Vector2(localBox.Right, localBox.Bottom), center, degrees);
        var c2 = RotatePoint(new Vector2(localBox.Right, localBox.Top), center, degrees);
        var c3 = RotatePoint(new Vector2(localBox.Left, localBox.Top), center, degrees);
        var min = Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3));
        var max = Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3));
        return new Box2(min, max);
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
    string Name = "",
    float RotationDegrees = 0f)
{
    public Box2 GetWorldAabb()
    {
        return MedievalBridgePlacement.ComputeRotatedAabb(Bounds, Bounds.Center, RotationDegrees);
    }

    public bool Contains(Vector2 point)
    {
        var p = MathF.Abs(RotationDegrees) > 0.05f
            ? MedievalBridgePlacement.RotatePoint(point, Bounds.Center, -RotationDegrees)
            : point;

        if (!Bounds.Contains(p))
            return false;
        if (!IsEllipse)
            return true;

        var rx = Bounds.Width * 0.5f;
        var ry = Bounds.Height * 0.5f;
        if (rx <= 0.001f || ry <= 0.001f)
            return false;

        var cx = (Bounds.Left + Bounds.Right) * 0.5f;
        var cy = (Bounds.Bottom + Bounds.Top) * 0.5f;
        var dx = (p.X - cx) / rx;
        var dy = (p.Y - cy) / ry;
        return dx * dx + dy * dy <= 1f;
    }

    public bool Intersects(Box2 box)
    {
        if (MathF.Abs(RotationDegrees) <= 0.05f)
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

        // Exact world-AABB rejection, then separating-axis test on the zone's local axes.
        var center = Bounds.Center;
        var worldAabb = GetWorldAabb();
        if (!worldAabb.Intersects(box))
            return false;

        var rad = -RotationDegrees * (MathF.PI / 180f);
        var cos = MathF.Cos(rad);
        var sin = MathF.Sin(rad);
        Vector2 ToLocal(float x, float y)
        {
            var dx = x - center.X;
            var dy = y - center.Y;
            return new Vector2(center.X + dx * cos - dy * sin, center.Y + dx * sin + dy * cos);
        }

        var b0 = ToLocal(box.Left, box.Bottom);
        var b1 = ToLocal(box.Right, box.Bottom);
        var b2 = ToLocal(box.Right, box.Top);
        var b3 = ToLocal(box.Left, box.Top);
        var lMin = Vector2.Min(Vector2.Min(b0, b1), Vector2.Min(b2, b3));
        var lMax = Vector2.Max(Vector2.Max(b0, b1), Vector2.Max(b2, b3));
        var localBox = new Box2(lMin, lMax);
        if (!Bounds.Intersects(localBox))
            return false;

        if (!IsEllipse)
            return true;

        // Conservative ellipse check in local frame (accepts if local AABB of box hits ellipse).
        var erx = Bounds.Width * 0.5f;
        var ery = Bounds.Height * 0.5f;
        if (erx <= 0.001f || ery <= 0.001f)
            return false;
        var enx = Math.Clamp(center.X, localBox.Left, localBox.Right);
        var eny = Math.Clamp(center.Y, localBox.Bottom, localBox.Top);
        var edx = (enx - center.X) / erx;
        var edy = (eny - center.Y) / ery;
        return edx * edx + edy * edy <= 1f;
    }

    public MedievalWorldGenZone Expanded(float pad)
    {
        var p = new Vector2(pad, pad);
        return new MedievalWorldGenZone(new Box2(Bounds.BottomLeft - p, Bounds.TopRight + p), IsEllipse, Name, RotationDegrees);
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
