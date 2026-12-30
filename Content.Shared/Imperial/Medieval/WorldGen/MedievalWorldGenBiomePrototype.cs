using Robust.Shared.Prototypes;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Single weighted tile variation inside a biome (allows any number of floor tile variants with individual frequencies).
/// </summary>
[DataDefinition]
public sealed partial class MedievalBiomeTileVariant
{
    [DataField(required: true)]
    public string Tile = "FloorPlanetGrass";

    /// <summary>
    /// Frequency (0..1) relative to the biome's base tile. If the sum across all variants exceeds 1.0,
    /// chances are normalized automatically as relative weights.
    /// </summary>
    [DataField]
    public float Chance = 0.25f;
}

/// <summary>
/// Defines a single configurable environment object rule for a biome (trees, rocks, bushes, cacti, ruins, etc.).
/// </summary>
[DataDefinition]
public sealed partial class MedievalBiomeFeatureRule
{
    [DataField]
    public string Id = string.Empty;

    [DataField(required: true)]
    public List<string> Prototypes = new();

    [DataField]
    public float Chance = 0.05f;

    /// <summary>
    /// Seamless cross-chunk spacing grid size (1 = per-tile scatter, 3 = at most 1 per 3x3 cell across chunk borders).
    /// </summary>
    [DataField]
    public int CellSize = 3;

    [DataField]
    public bool BlocksSpawn = true;

    [DataField]
    public bool RandomRotation = true;

    [DataField]
    public int Salt = 1;
}

/// <summary>
/// All underwater/shallow transition layers owned by a single unified Beach biome prototype,
/// keeping normal and rocky beaches self-contained instead of splitting into 4 separate biomes.
/// </summary>
[DataDefinition]
public sealed partial class MedievalBeachLayersConfig
{
    /// <summary>
    /// First 2-3 water tiles along the continent shore: uses river water (FloorWaterEntity) over sand/cave.
    /// </summary>
    [DataField]
    public string ShallowRiverTile = "FloorDesert";

    [DataField]
    public string? ShallowRiverEntity = "FloorWaterEntity";

    /// <summary>
    /// Deep water layer always sits over the shallow water tile (InvisibleFloorSpace).
    /// </summary>
    [DataField]
    public string DeepWaterTile = "InvisibleFloorSpace";

    [DataField]
    public string? DeepWaterEntity = "MedievalWaterDeepDarkEntity";

    /// <summary>
    /// Shallow water layer with invisible water floor tile (default 2 tiles thick).
    /// </summary>
    [DataField]
    public string ShallowsWaterTile = "InvisibleFloorSpace";

    [DataField]
    public string? ShallowsWaterEntity = "MedievalWaterDeepDarkEntity";

    /// <summary>
    /// Outermost empty shallow rim on the very edge of the continent before open sea (Space).
    /// </summary>
    [DataField]
    public string ShallowsEmptyTile = "InvisibleFloorSpace";

    [DataField]
    public string? ShallowsEmptyEntity;
}

/// <summary>
/// YAML prototype defining tiles, optional water overlay entity, optional beach transition layers,
/// and spawnable environment objects for a single biome.
/// </summary>
[Prototype("medievalWorldGenBiome")]
public sealed partial class MedievalWorldGenBiomePrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField(required: true)]
    public string Tile = "FloorPlanetGrass";

    [DataField]
    public string? VariantTile;

    [DataField]
    public float VariantChance = 0.35f;

    /// <summary>
    /// Optional list of multiple tile variations with individual frequencies.
    /// When non-empty, supersedes <see cref="VariantTile"/> / <see cref="VariantChance"/>.
    /// </summary>
    [DataField]
    public List<MedievalBiomeTileVariant> TileVariants = new();

    [DataField]
    public string? WaterEntity;

    /// <summary>
    /// Optional tile placed beneath <see cref="DeepWaterEntity"/> (defaults to InvisibleFloorSpace).
    /// </summary>
    [DataField]
    public string? DeepWaterTile;

    /// <summary>
    /// Optional deeper water overlay used toward the center of rivers/lakes.
    /// </summary>
    [DataField]
    public string? DeepWaterEntity;

    [DataField]
    public bool IsWater;

    [DataField]
    public MedievalTemperatureBand TemperatureBand = MedievalTemperatureBand.Normal;

    /// <summary>
    /// Present on Beach / RockyBeach prototypes to define all coastal water layers in one place.
    /// </summary>
    [DataField]
    public MedievalBeachLayersConfig? BeachLayers;

    [DataField]
    public List<MedievalBiomeFeatureRule> Features = new();
}
