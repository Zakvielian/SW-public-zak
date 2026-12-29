using System.Numerics;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Preset definition for a mapper-authored .yml building, village, castle, or city
/// that can be stamped directly onto the shared world MapGrid by MedievalPoiPlacementSystem.
/// </summary>
[Prototype("medievalPoiPreset")]
public sealed partial class MedievalPoiPresetPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>
    /// Resource path to a .yml grid or map file (e.g. "/Maps/Imperial/Medieval/Structures/house_01.yml").
    /// </summary>
    [DataField(required: true)]
    public ResPath MapPath = default!;

    /// <summary>
    /// If true, chunks covered by this POI are marked Static so procedural gen never overwrites them.
    /// </summary>
    [DataField]
    public bool MarkAsStatic = true;

    /// <summary>
    /// If true, registers gate offsets (or the POI center) as MST road hubs.
    /// </summary>
    [DataField]
    public bool RegisterAsRoadHub = true;

    /// <summary>
    /// Optional road gate positions relative to the POI's placement origin (before rotation).
    /// </summary>
    [DataField]
    public List<Vector2> RoadGateOffsets = new();

    /// <summary>
    /// Extra padding (in tiles) around the POI footprint where procedural rivers and lakes are suppressed.
    /// Authored mapper rivers still pass through freely.
    /// </summary>
    [DataField]
    public float RiverExclusionPadding = 12f;

    /// <summary>
    /// Allowed land biomes when placed randomly (empty = any non-water land biome).
    /// </summary>
    [DataField]
    public List<MedievalWorldGenBiome> AllowedBiomes = new();

    [DataField]
    public bool AllowWater;

    /// <summary>
    /// Allows random 90-degree snapped rotations during random placement.
    /// </summary>
    [DataField]
    public bool AllowRandomRotation = true;

    /// <summary>
    /// Minimum distance from any other placed POI center when spawned randomly.
    /// </summary>
    [DataField]
    public float MinSpacing = 48f;

    /// <summary>
    /// Fallback footprint radius (tiles) used for spacing/exclusion when pre-checking random placement.
    /// </summary>
    [DataField]
    public float FootprintRadius = 16f;
}

/// <summary>
/// Places a specific POI preset at a fixed world position.
/// </summary>
[DataDefinition]
public sealed partial class MedievalFixedPoiEntry
{
    [DataField(required: true)]
    public ProtoId<MedievalPoiPresetPrototype> Preset;

    [DataField]
    public Vector2 Position = Vector2.Zero;

    /// <summary>
    /// Rotation in degrees (snapped to nearest 90° for clean tile alignment).
    /// </summary>
    [DataField]
    public float RotationDegrees;
}

/// <summary>
/// Scatters instances of a POI preset deterministically across valid biomes using the world seed.
/// </summary>
[DataDefinition]
public sealed partial class MedievalRandomPoiRule
{
    [DataField(required: true)]
    public ProtoId<MedievalPoiPresetPrototype> Preset;

    [DataField]
    public int Count = 1;

    [DataField]
    public float MinDistanceFromOrigin;

    [DataField]
    public float MaxDistanceFromOrigin;

    [DataField]
    public int MaxAttemptsPerPoi = 80;
}
