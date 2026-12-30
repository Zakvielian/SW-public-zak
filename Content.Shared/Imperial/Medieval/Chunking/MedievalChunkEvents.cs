using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Imperial.Medieval.Chunking;

#region Chunk Lifecycle & Boundary Events

/// <summary>
/// Raised on the world grid entity when a chunk record is first created.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkCreatedEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    MedievalChunkKind Kind);

/// <summary>
/// Raised on the world grid when an ungenerated <see cref="MedievalChunkKind.Dynamic"/> chunk needs content.
/// External world generation systems subscribe to this event to fill tiles/entities completely independently.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkPopulateEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    Vector2i TileOrigin,
    int ChunkSize)
{
    /// <summary>
    /// Set to true by the generator that populated this chunk.
    /// </summary>
    public bool Handled;

    /// <summary>
    /// Optional label describing the generated chunk (e.g., biome name).
    /// </summary>
    public string Tag = "Empty";

    /// <summary>
    /// Number of entities spawned during population (for debug/stats).
    /// </summary>
    public int SpawnedEntityCount;
}

/// <summary>
/// Raised on the world grid when a clear-spot query targets an ungenerated unloaded Dynamic chunk.
/// External world generation systems can answer without the chunking system knowing about terrain/biomes.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkQuerySpotEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    Vector2i TileIndices,
    int ChunkSize,
    bool AllowWater)
{
    public bool Handled;
    public bool IsClear;
    public string Reason = string.Empty;
}

/// <summary>
/// Raised on the world grid after static chunks/areas are scanned so external systems (e.g., road/river generators)
/// can react to mapper-authored hub positions and static chunk bounds without direct coupling.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkStaticAreasUpdatedEvent(
    EntityUid GridUid,
    IReadOnlyList<Vector2> StaticHubPositions,
    IReadOnlyList<Box2>? StaticChunkBounds = null);

/// <summary>
/// Raised on the world grid by external systems that attach after chunk initialization
/// to query existing static hub positions and static chunk rectangles without direct coupling.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkQueryStaticAreasEvent(
    EntityUid GridUid,
    List<Vector2> StaticHubPositions,
    List<Box2> StaticChunkBounds);

/// <summary>
/// Raised on the world grid to query the recommended progressive pregeneration radius
/// from an attached world generator without coupling Chunking to WorldGen.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkQueryPregenBoundsEvent(EntityUid GridUid)
{
    public bool Handled;
    public float RadiusTiles;
}

/// <summary>
/// Raised by external systems (e.g., POI placement) to tag a chunk rectangle as Static or Dynamic
/// without introducing a hard dependency from Chunking to any generator.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkMarkAreaEvent(
    EntityUid GridUid,
    Box2 LocalBounds,
    bool IsStatic,
    bool MarkLoaded = true);

/// <summary>
/// Raised on the world grid when building a debug overlay snapshot, allowing independent systems
/// (e.g., WorldGen) to attach extra summary text or guide circles (e.g., IslandRadius).
/// </summary>
[ByRefEvent]
public record struct MedievalChunkDebugInfoEvent(
    EntityUid GridUid,
    List<string> ExtraHudLines,
    List<MedievalChunkDebugCircle> ExtraCircles);

/// <summary>
/// Broadcast once when CSV metrics recording starts so external systems can register extra column names
/// without coupling Chunking to any world generator.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkMetricsColumnsEvent(List<string> Columns);

/// <summary>
/// Raised on each metrics sample interval so external systems can fill their registered column values.
/// Values represent the delta/window since the previous sample where applicable.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkMetricsSampleEvent(
    EntityUid? GridUid,
    Dictionary<string, double> Values);

/// <summary>
/// Raised by external systems (e.g., ranged weapons, ship cannons, spells) to request temporary
/// low-priority chunk loading along a world-space ray ahead of a fast projectile, rate-limited per source.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkRequestLineEvent(
    EntityUid? SourceEntity,
    MapId MapId,
    Vector2 WorldOrigin,
    Vector2 WorldDirection,
    int ChunksAhead = 2,
    float HoldSeconds = 8f,
    float SourceCooldownSeconds = 1f);

/// <summary>
/// Raised just after a chunk finishes loading tiles, decals, and entities onto the live grid.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkLoadedEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    MedievalChunkKind Kind,
    string Tag,
    MedievalChunkBorderMask LoadedNeighbors);

/// <summary>
/// Raised before a chunk is unloaded. Set <see cref="Cancelled"/> to true to postpone unloading.
/// </summary>
[ByRefEvent]
public record struct MedievalChunkUnloadingEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    MedievalChunkKind Kind,
    bool Cancelled = false);

/// <summary>
/// Raised after a chunk has been captured into memory and removed from the live grid.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkUnloadedEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    MedievalChunkKind Kind,
    int SavedEntityCount,
    int SavedDecalCount);

/// <summary>
/// Raised on both the moving entity and the world grid when an entity crosses a chunk boundary.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkEntityCrossedBoundaryEvent(
    EntityUid Entity,
    EntityUid GridUid,
    Vector2i FromChunk,
    Vector2i ToChunk,
    MedievalChunkKind ToChunkKind,
    string ToChunkTag);

/// <summary>
/// Raised on the world grid whenever a chunk's cardinal loaded-neighbor bitmask changes.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkBorderCrossedEvent(
    EntityUid GridUid,
    Vector2i ChunkCoord,
    MedievalChunkBorderMask OldMask,
    MedievalChunkBorderMask NewMask);

/// <summary>
/// Raised on the world grid when a queued or immediate spawn anchor request spawns an entity.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalChunkSpawnAnchorFulfilledEvent(
    EntityUid GridUid,
    EntityUid SpawnedEntity,
    Vector2i ChunkCoord,
    string? AnchorId,
    string PrototypeId);

#endregion

#region Admin Debug Overlay Network Events

[Serializable, NetSerializable]
public sealed class MedievalChunkDebugToggleEvent : EntityEventArgs
{
    public bool Enabled;

    public MedievalChunkDebugToggleEvent(bool enabled)
    {
        Enabled = enabled;
    }
}

[Serializable, NetSerializable]
public sealed class MedievalChunkDebugSnapshotMessage : EntityEventArgs
{
    public NetEntity GridUid;
    public int ChunkSize;
    public Vector2 WorldOrigin;
    public float MaxWorldRange;
    public int StaticCount;
    public int DynamicCount;
    public int LoadedCount;
    public int PendingSpawnCount;
    public List<string> ExtraHudLines = new();
    public List<MedievalChunkDebugCircle> ExtraCircles = new();
    public List<MedievalChunkDebugEntry> Chunks = new();
}

#endregion
