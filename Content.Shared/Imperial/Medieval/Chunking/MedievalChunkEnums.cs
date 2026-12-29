using System.Numerics;
using Robust.Shared.Serialization;

namespace Content.Shared.Imperial.Medieval.Chunking;

/// <summary>
/// Distinguishes mapper-authored persistent chunks from dynamically populated chunks.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalChunkKind : byte
{
    /// <summary>
    /// Dynamically created chunk. Populated via <see cref="MedievalChunkPopulateEvent"/>
    /// if an external world generator system is attached.
    /// </summary>
    Dynamic = 0,

    /// <summary>
    /// Authored by mappers (.yml / static region). Never passed to <see cref="MedievalChunkPopulateEvent"/>.
    /// In-round edits are still preserved in memory for the duration of the round.
    /// </summary>
    Static = 1
}

/// <summary>
/// Controls how entities inside an unloaded chunk are stored in memory for the round.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalChunkUnloadMode : byte
{
    /// <summary>
    /// Parks entities onto the paused holding map (at their original local coordinates).
    /// Preserves exact EntityUid and all runtime component state with zero serialization churn.
    /// </summary>
    ParkPreserveUid = 0,

    /// <summary>
    /// Serializes normal entities with EntitySerializer and recreates them on load.
    /// Lower memory footprint for disposable props, but allocates new EntityUids on reload.
    /// Protected/container entities still fall back to parking.
    /// </summary>
    SerializeInMemory = 1
}

/// <summary>
/// Lifecycle state of a chunk in memory.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalChunkState : byte
{
    Unloaded = 0,
    Queued = 1,
    Loaded = 2,
    PendingUnload = 3
}

/// <summary>
/// Bitmask indicating which cardinal neighbors of a chunk are currently loaded.
/// Useful for atmos, power, NPC steering, and border rendering.
/// </summary>
[Flags]
public enum MedievalChunkBorderMask : byte
{
    None = 0,
    North = 1 << 0,
    South = 1 << 1,
    East = 1 << 2,
    West = 1 << 3,
    All = North | South | East | West
}

/// <summary>
/// Compact debug snapshot of a single chunk sent to admins who enabled the chunk overlay.
/// </summary>
[Serializable, NetSerializable]
public readonly record struct MedievalChunkDebugEntry(
    Vector2i Coord,
    MedievalChunkKind Kind,
    MedievalChunkState State,
    string Tag,
    bool IsPinned,
    bool HasLoader,
    bool IsDirty,
    int EntityCount,
    int PendingSpawns,
    float UnloadTimer,
    MedievalChunkBorderMask LoadedNeighbors);

/// <summary>
/// Optional debug circle pushed by external systems (e.g., IslandRadius from WorldGen)
/// via <see cref="MedievalChunkDebugInfoEvent"/>.
/// </summary>
[Serializable, NetSerializable]
public readonly record struct MedievalChunkDebugCircle(
    Vector2 Center,
    float Radius,
    Color Color,
    string Label);
