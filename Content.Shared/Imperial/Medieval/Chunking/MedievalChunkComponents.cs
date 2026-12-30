using System.Numerics;
using Robust.Shared.GameStates;

namespace Content.Shared.Imperial.Medieval.Chunking;

/// <summary>
/// Attached to the single shared MapGrid that hosts the seamless chunked world.
/// Pure chunk streaming/partitioning component — has no dependency on any world generator.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalChunkWorldComponent : Component
{
    [DataField, AutoNetworkedField]
    public int ChunkSize = MedievalChunkConstants.DefaultChunkSize;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int LoadRadius = MedievalChunkConstants.DefaultLoadRadius;

    /// <summary>
    /// Chunk load radius for ghosts. Set to -1 to completely disable chunk loading for ghosts.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int GhostLoadRadius = MedievalChunkConstants.DefaultGhostLoadRadius;

    /// <summary>
    /// When true, chunks never unload and ghosts use <see cref="MappingGhostLoadRadius"/>
    /// so mappers can preview generated terrain while authoring Static chunks on a paused map.
    /// Always saved as false on clean gameplay maps via mwgen_savemap.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool MappingMode;

    /// <summary>
    /// Expanded ghost chunk load radius active while <see cref="MappingMode"/> is true.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int MappingGhostLoadRadius = 4;

    /// <summary>
    /// Master toggle for chunk unloading/parking.
    /// Defaults to false: chunks generate progressively on demand (and optionally via background pregen)
    /// and stay loaded permanently, avoiding parking stalls, lost projectiles, and empty-grid edge cases.
    /// Set to true if profiling shows memory/EntityQuery pressure requires dynamic unloading.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool EnableChunkUnload;

    /// <summary>
    /// When true (and <see cref="EnableChunkUnload"/> is false), progressively generates remaining chunks
    /// outward from <see cref="WorldOrigin"/> in the background whenever no player-demand chunks are queued.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool EnableBackgroundPregen = true;

    /// <summary>
    /// Maximum number of chunks generated per tick by background progressive pregen.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public int PregenMaxChunksPerTick = 1;

    /// <summary>
    /// Soft millisecond budget per tick for background progressive pregen.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public float PregenMsBudget = 2.0f;

    /// <summary>
    /// Maximum radius in tiles from <see cref="WorldOrigin"/> for background progressive pregen.
    /// 0 = auto-query world generator bounds (capped at 1280t radius / 2560t diameter to avoid accidental huge maps).
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public float PregenRadius;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float UnloadDelaySeconds = MedievalChunkConstants.DefaultUnloadDelaySeconds;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int MaxChunksLoadedPerTick = MedievalChunkConstants.DefaultMaxLoadsPerTick;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int MaxChunksUnloadedPerTick = MedievalChunkConstants.DefaultMaxUnloadsPerTick;

    /// <summary>
    /// Soft time budget (milliseconds per tick) for loading/generating chunks.
    /// At least 1 chunk is allowed per tick when queued to guarantee progress.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public float MaxLoadMillisecondsPerTick = MedievalChunkConstants.DefaultMaxLoadMsPerTick;

    /// <summary>
    /// Soft time budget (milliseconds per tick) for unloading chunks.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public float MaxUnloadMillisecondsPerTick = MedievalChunkConstants.DefaultMaxUnloadMsPerTick;

    [DataField, AutoNetworkedField]
    public float DemandUpdateInterval = MedievalChunkConstants.DefaultDemandUpdateInterval;

    [DataField, AutoNetworkedField]
    public Vector2 WorldOrigin = Vector2.Zero;

    /// <summary>
    /// Distance from <see cref="WorldOrigin"/> to the physical and visual world border
    /// synced with <see cref="Content.Shared.Salvage.RestrictedRangeComponent"/>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MaxWorldRange = MedievalChunkConstants.DefaultMaxWorldRange;

    [DataField, AutoNetworkedField]
    public bool IsInitialized;

    /// <summary>
    /// Controls whether unloaded chunk entities are parked (preserving exact EntityUid)
    /// or serialized/recreated in memory (lower RAM, allocates new EntityUids).
    /// Defaults to <see cref="MedievalChunkUnloadMode.ParkPreserveUid"/> so external EntityUid references never break.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public MedievalChunkUnloadMode UnloadMode = MedievalChunkUnloadMode.ParkPreserveUid;

    /// <summary>
    /// If true, automatically scans existing tiles/entities on initialization and marks them as Static chunks.
    /// </summary>
    [DataField]
    public bool SliceExistingOnInit = true;

    /// <summary>
    /// Persisted coordinates of Static (mapper-owned) chunks so savemap/reload preserves them
    /// even when <see cref="IsInitialized"/> is already true.
    /// </summary>
    [DataField]
    public List<Vector2i> StaticChunks = new();

    /// <summary>
    /// Dedicated paused holding map used to park entities whose EntityUid must stay alive across chunk unloads.
    /// </summary>
    [DataField]
    public EntityUid? StorageMapUid;

    /// <summary>
    /// Circular physics barrier entity mirroring <see cref="MaxWorldRange"/>.
    /// </summary>
    [DataField]
    public EntityUid? BoundaryEntity;

    [ViewVariables]
    public int StaticChunkCount;

    [ViewVariables]
    public int DynamicChunkCount;

    [ViewVariables]
    public int LoadedChunkCount;

    [ViewVariables]
    public int PendingSpawnCount;
}

/// <summary>
/// Attach to bases, beacons, ships, carts, or quest objects so they keep surrounding chunks loaded.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalChunkLoaderComponent : Component
{
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int RadiusInChunks = 2;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool Enabled = true;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int Priority = 1;
}

/// <summary>
/// Marks a handcrafted mapper region on the grid so its intersecting chunks are tagged as Static
/// and reported to listeners via <see cref="MedievalChunkStaticAreasUpdatedEvent"/>.
/// </summary>
[RegisterComponent]
public sealed partial class MedievalChunkStaticAreaComponent : Component
{
    /// <summary>
    /// Half-extents (in tiles) around this entity's position to mark as Static.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public Vector2i HalfExtents = new(16, 16);

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public string? AreaName;

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public bool ReportAsHub = true;
}

/// <summary>
/// Protects an entity from ever being destroyed or serialized out during chunk unload.
/// </summary>
[RegisterComponent]
public sealed partial class MedievalChunkProtectedComponent : Component
{
    /// <summary>
    /// If true, keeps the entity's containing chunk forcibly loaded.
    /// If false, parks the entity safely onto the paused holding map while keeping its exact EntityUid.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public bool KeepChunkLoaded;

    /// <summary>
    /// If true, preserves the exact EntityUid by parking on the paused storage map instead of serializing.
    /// </summary>
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public bool PreserveEntityUid = true;
}

/// <summary>
/// Placed by mappers or dynamically by systems to spawn entities at any time, even while the chunk is unloaded.
/// </summary>
[RegisterComponent]
public sealed partial class MedievalChunkSpawnAnchorComponent : Component
{
    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public string AnchorId = string.Empty;

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public bool RequireClearSpot = true;

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public float ClearRadius = 0.75f;

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public int MaxSearchRadiusTiles = 8;

    [DataField, ViewVariables(VVAccess.ReadWrite)]
    public bool AllowWater;
}

/// <summary>
/// Tracks when an entity (NPC, ship, cart, player) moves from one chunk to another and emits
/// <see cref="MedievalChunkEntityCrossedBoundaryEvent"/>.
/// </summary>
[RegisterComponent]
public sealed partial class MedievalChunkBoundaryAgentComponent : Component
{
    [ViewVariables]
    public Vector2i LastChunkCoord;

    [ViewVariables]
    public bool HasLastChunk;
}
