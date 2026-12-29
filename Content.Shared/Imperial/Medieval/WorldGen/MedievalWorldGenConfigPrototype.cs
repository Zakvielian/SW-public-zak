using Robust.Shared.Prototypes;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Pure world generation prototype (Minecraft-style multi-noise terrain, 5-band temperature biomes,
/// strict IslandRadius cap, exact layered coastline, rivers, lakes, MST roads, automatic bridges,
/// YAML-driven per-biome object pools, and .yml POI presets).
/// Completely independent of chunk streaming/sizing settings.
/// </summary>
[Prototype("medievalWorldGenConfig")]
public sealed partial class MedievalWorldGenConfigPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    #region Island Shape & Exact Layered Coastline

    /// <summary>
    /// Strict outer radius of the entire island including beach and coastal water bands.
    /// Land and coastal water are guaranteed to stay inside this circle (orange debug ring).
    /// </summary>
    [DataField]
    public float IslandRadius = 768f;

    /// <summary>
    /// Width of the inland continentalness ramp inside the island perimeter.
    /// </summary>
    [DataField]
    public float IslandCoastWidth = 120f;

    /// <summary>
    /// Gentle continent ellipticity (0 = circular base, 0.10..0.25 = lightly elongated continent tilted by seed).
    /// </summary>
    [DataField]
    public float ContinentEllipticity = 0.12f;

    /// <summary>
    /// Scale-invariant inward carving strength for gentle peninsulas &amp; lobes (0..0.45).
    /// </summary>
    [DataField]
    public float ContinentPeninsulaStrength = 0.14f;

    /// <summary>
    /// Scale-invariant inward carving depth for soft bays (0..0.45).
    /// </summary>
    [DataField]
    public float ContinentBayDepth = 0.10f;

    /// <summary>
    /// Fine coastal cove &amp; headland detail amplitude relative to continent radius (0..0.20).
    /// </summary>
    [DataField]
    public float ContinentDetailAmplitude = 0.05f;

    /// <summary>
    /// Inward coastline warp amplitude (organic bays/peninsulas strictly inside IslandRadius).
    /// </summary>
    [DataField]
    public float IslandWarpAmplitude = 140f;

    [DataField]
    public float IslandWarpFrequency = 0.0022f;

    /// <summary>
    /// Noise frequency used to vary beach width and sand-water width smoothly along the shoreline.
    /// </summary>
    [DataField]
    public float CoastBandNoiseFrequency = 0.03f;

    /// <summary>
    /// 1) Dry continent beach width range (in tiles) inward from the shoreline.
    /// </summary>
    [DataField]
    public int BeachMinTiles = 3;

    [DataField]
    public int BeachMaxTiles = 7;

    /// <summary>
    /// 2) First coastal water tiles along the continent shore using river water (FloorWaterEntity).
    /// </summary>
    [DataField]
    public int CoastSandWaterMinTiles = 2;

    [DataField]
    public int CoastSandWaterMaxTiles = 3;

    /// <summary>
    /// 3) Deep water over seabed tile (sand or FloorCave) after shallow river water.
    /// </summary>
    [DataField]
    public int CoastDeepSeabedTiles = 1;

    /// <summary>
    /// 4) Water over InvisibleFloorSpace (default 2 tiles thick).
    /// </summary>
    [DataField]
    public int CoastShallowsWaterTiles = 2;

    /// <summary>
    /// 5) Empty shallow water rim (InvisibleFloorSpace, no water entity) at the outermost edge of the continent.
    /// </summary>
    [DataField]
    public int CoastShallowsEmptyTiles = 1;

    /// <summary>
    /// Riverbank (river beach) width range (in tiles): sandy on normal/warm biomes, FloorCave on cold biomes.
    /// </summary>
    [DataField]
    public int RiverBeachMinTiles = 1;

    [DataField]
    public int RiverBeachMaxTiles = 2;

    /// <summary>
    /// Width range (in tiles) of shallow river water (FloorWaterEntity) along the edges of a river.
    /// Deeper interior tiles switch to deep water (MedievalWaterDeepDarkEntity).
    /// </summary>
    [DataField]
    public int RiverShallowMinTiles = 2;

    [DataField]
    public int RiverShallowMaxTiles = 3;

    /// <summary>
    /// Lakebank (lake beach) width range (in tiles): sandy on normal/warm biomes, FloorCave on cold biomes.
    /// Defaults match river beach settings.
    /// </summary>
    [DataField]
    public int LakeBeachMinTiles = 1;

    [DataField]
    public int LakeBeachMaxTiles = 2;

    /// <summary>
    /// Width range (in tiles) of shallow water (FloorWaterEntity over sand) along the edges of a lake.
    /// Deeper interior tiles switch to deep water (MedievalWaterDeepDarkEntity over InvisibleFloorSpace).
    /// Defaults match river shallow water settings.
    /// </summary>
    [DataField]
    public int LakeShallowMinTiles = 2;

    [DataField]
    public int LakeShallowMaxTiles = 3;

    #endregion

    #region Biome Region Size & 5 Temperature Bands

    /// <summary>
    /// Minimum approximate diameter (in tiles) of a land biome region (prevents tiny isolated specks).
    /// </summary>
    [DataField]
    public int BiomeMinSizeTiles = 48;

    /// <summary>
    /// Maximum approximate diameter (in tiles) of a land biome region.
    /// </summary>
    [DataField]
    public int BiomeMaxSizeTiles = 160;

    /// <summary>
    /// Width (in tiles) of the soft diffusion/dithering transition zone along biome borders (0 = hard edge).
    /// </summary>
    [DataField]
    public float BiomeDiffusionRadiusTiles = 14f;

    /// <summary>
    /// Mixing intensity (0..1) inside the biome diffusion zone (0 = disabled, 1 = full 50/50 blend at seam).
    /// </summary>
    [DataField]
    public float BiomeDiffusionStrength = 0.85f;

    /// <summary>
    /// Noise frequency controlling patch size inside biome diffusion zones (lower = larger patches, higher = finer dither).
    /// </summary>
    [DataField]
    public float BiomeDiffusionNoiseFrequency = 0.18f;

    [DataField]
    public float ContinentalFrequency = 0.0022f;

    [DataField]
    public float ElevationFrequency = 0.0045f;

    [DataField]
    public int ElevationOctaves = 4;

    /// <summary>
    /// Kept low so temperature bands span large smooth zones (VeryCold -> Cold -> Normal -> Warm -> VeryWarm).
    /// </summary>
    [DataField]
    public float TemperatureFrequency = 0.0011f;

    [DataField]
    public float HumidityFrequency = 0.0018f;

    [DataField]
    public float TempVeryColdMax = -0.58f;

    [DataField]
    public float TempColdMax = -0.18f;

    [DataField]
    public float TempNormalMax = 0.22f;

    [DataField]
    public float TempWarmMax = 0.58f;

    [DataField]
    public float HillsThreshold = 0.36f;

    [DataField]
    public float MountainThreshold = 0.64f;

    #endregion

    #region Rivers & Lakes

    [DataField]
    public bool EnableRivers = true;

    [DataField]
    public bool EnableAuthoredRivers = true;

    [DataField]
    public bool EnableProceduralRiverCapture = true;

    /// <summary>
    /// Number of continuous ocean-to-ocean procedural rivers generated across the continent.
    /// Each river meanders around mountains and static chunks/POIs using coarse-grid routing.
    /// </summary>
    [DataField]
    public int ProceduralRiverCount = 3;

    /// <summary>
    /// Minimum width (in tiles) for both procedural and authored rivers.
    /// </summary>
    [DataField]
    public float RiverMinWidth = 6f;

    /// <summary>
    /// Maximum meandering width (in tiles) for procedural ocean-to-ocean rivers.
    /// </summary>
    [DataField]
    public float RiverMaxWidth = 14f;

    /// <summary>
    /// Controls how strongly procedural rivers curve and meander like real-world rivers (0 = mostly straight, 1 = natural S-bends, 2 = dramatic oxbows).
    /// </summary>
    [DataField]
    public float RiverMeanderStrength = 1.0f;

    /// <summary>
    /// Extra tile clearance kept between rivers (+ river beaches) and static chunks/POIs.
    /// </summary>
    [DataField]
    public float RiverStaticChunkPadding = 3f;

    [DataField]
    public float RiverFrequency = 0.0028f;

    [DataField]
    public float RiverRidgeThreshold = 0.945f;

    [DataField]
    public bool EnableLakes = true;

    [DataField]
    public float LakeFrequency = 0.0055f;

    [DataField]
    public float LakeNoiseThreshold = -0.34f;

    [DataField]
    public float LakeMaxElevation = 0.22f;

    #endregion

    #region Roads & Bridges

    [DataField]
    public bool EnableRoads = true;

    [DataField]
    public bool EnableBridges = true;

    [DataField]
    public float RoadWidth = 3.2f;

    [DataField]
    public float BridgeWidth = 3.6f;

    [DataField]
    public float RoadWarpAmplitude = 18f;

    [DataField]
    public float RoadWarpFrequency = 0.015f;

    [DataField]
    public bool GenerateDefaultRoadLoop = true;

    [DataField]
    public string RoadTile = "FloorDirt";

    [DataField]
    public string RoadEdgeTile = "MedievalFloorStone2";

    /// <summary>
    /// Minimum distance (in 16x16 chunks) between bridges along rivers.
    /// </summary>
    [DataField]
    public float BridgeMinSpacingChunks = 4f;

    /// <summary>
    /// Target average distance (in 16x16 chunks) between bridges along rivers.
    /// </summary>
    [DataField]
    public float BridgeAvgSpacingChunks = 8f;

    /// <summary>
    /// Maximum distance (in 16x16 chunks) between bridges along rivers.
    /// </summary>
    [DataField]
    public float BridgeMaxSpacingChunks = 12f;

    /// <summary>
    /// Maximum allowed bridge deck length (in tiles) across a river to avoid oversized/awkward spans.
    /// </summary>
    [DataField]
    public float BridgeMaxSpanTiles = 28f;

    /// <summary>
    /// Maximum lateral bow/curvature (in tiles) applied to bank-to-bank bridges for variety (0 = strictly straight).
    /// </summary>
    [DataField]
    public float BridgeCurvatureTiles = 1.5f;

    /// <summary>
    /// Probability (0..1) of a road edge using a stone bridge instead of a wooden bridge.
    /// </summary>
    [DataField]
    public float StoneBridgeChance = 0.5f;

    [DataField]
    public string WoodBridgeTile = "FloorWoodLarge";

    [DataField]
    public string WoodBridgeRailing = "WoodRailingScarlatto";

    [DataField]
    public string WoodBridgeOuterCornerRailing = "WoodRailingCornerScarlatto";

    [DataField]
    public string WoodBridgeCornerRailing = "WoodRailingCornerSmallScarlatto";

    [DataField]
    public string StoneBridgeTile = "MedievalFloorStone1";

    [DataField]
    public string StoneBridgeRailing = "StoneRailingScarlatto";

    [DataField]
    public string StoneBridgeOuterCornerRailing = "StoneRailingCornerScarlatto";

    [DataField]
    public string StoneBridgeCornerRailing = "StoneRailingCornerSmallScarlatto";

    /// <summary>
    /// Entity spawned on every bridge tile that has at least one railing or corner post.
    /// </summary>
    [DataField]
    public string BridgeRailingUnderlayEntity = "FloorWaterFakeEntity";

    /// <summary>
    /// Floor tile placed beneath water tiles directly bordering a bridge.
    /// </summary>
    [DataField]
    public string BridgeWaterEdgeTile = "FloorSandDesert";

    #endregion

    #region Per-Biome YAML Definitions

    [DataField]
    public bool EnableFeatures = true;

    /// <summary>
    /// Maps each biome category to its <see cref="MedievalWorldGenBiomePrototype"/> ID.
    /// Allows swapping tiles, water overlays, and allowed spawnable objects purely in YAML.
    /// </summary>
    [DataField]
    public Dictionary<MedievalWorldGenBiome, ProtoId<MedievalWorldGenBiomePrototype>> Biomes = new();

    #endregion

    #region Structure / POI Presets

    [DataField]
    public List<MedievalFixedPoiEntry> FixedPois = new();

    [DataField]
    public List<MedievalRandomPoiRule> RandomPois = new();

    #endregion
}
