using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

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
    /// Beach width range (in tiles) for unified water obstacles (rivers and painted lakes):
    /// sandy on normal/warm biomes, FloorCave on cold biomes.
    /// </summary>
    [DataField]
    public int RiverBeachMinTiles = 1;

    [DataField]
    public int RiverBeachMaxTiles = 2;

    /// <summary>
    /// Width range (in tiles) of shallow water (FloorWaterEntity) along the edges of water obstacles (rivers &amp; lakes).
    /// Deeper interior tiles switch to deep water (MedievalWaterDeepDarkEntity).
    /// </summary>
    [DataField]
    public int RiverShallowMinTiles = 2;

    [DataField]
    public int RiverShallowMaxTiles = 3;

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

    #region Water Obstacles (Rivers & Painted Lakes)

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
    /// When true, bridges are placed strictly where a road crosses water or at mapper-placed bridge points.
    /// Periodic unprompted river bridges are disabled.
    /// </summary>
    [DataField]
    public bool BridgesOnlyOnRoadsOrMarkers = true;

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

    #region Manual Image Maps (optional PNG layers shared with SPWorldGen)

    /// <summary>
    /// Optional resource path to a grayscale PNG continent mask (e.g. "/WorldGen/Maps/continent_mask.png").
    /// White = land, black = ocean. Coastal bands, rivers, roads, and bridges still generate automatically.
    /// </summary>
    [DataField]
    public string? ContinentMaskPath;

    /// <summary>
    /// Cutoff threshold (0.05..0.95) for treating ContinentMask pixels as land.
    /// </summary>
    [DataField]
    public float ContinentMaskThreshold = 0.5f;

    /// <summary>
    /// Organic domain-warp amplitude (in tiles) applied along ContinentMask edges (0 = exact painted silhouette).
    /// </summary>
    [DataField]
    public float ContinentMaskEdgeWarp = 10f;

    /// <summary>
    /// Optional resource path to a grayscale PNG heightmap (0 = deep basin, 128 = flatland, 255 = high peaks).
    /// </summary>
    [DataField]
    public string? HeightmapPath;

    /// <summary>
    /// Blending factor (0 = pure procedural noise elevation, 1 = pure heightmap image).
    /// </summary>
    [DataField]
    public float HeightmapBlend = 0.85f;

    /// <summary>
    /// Optional resource path to a palette-colored PNG biome map (transparent pixels remain procedural).
    /// </summary>
    [DataField]
    public string? BiomeMapPath;

    /// <summary>
    /// Quick toggle to enable/disable the loaded BiomeMap without clearing its path.
    /// </summary>
    [DataField]
    public bool BiomeMapEnabled = true;

    /// <summary>
    /// Optional resource path to a grayscale PNG river mask (white = river channel, black = empty).
    /// Painted rivers automatically get river beaches, shallow edges, deep centers, and sea exits.
    /// </summary>
    [DataField]
    public string? RiverMaskPath;

    /// <summary>
    /// Cutoff threshold (0.05..0.95) for treating RiverMask pixels as river water.
    /// </summary>
    [DataField]
    public float RiverMaskThreshold = 0.5f;

    /// <summary>
    /// Quick toggle to enable/disable the loaded RiverMask without clearing its path.
    /// </summary>
    [DataField]
    public bool RiverMaskEnabled = true;

    /// <summary>
    /// Optional resource path to a grayscale PNG road mask (white = road, black = empty).
    /// </summary>
    [DataField]
    public string? RoadMaskPath;

    /// <summary>
    /// Cutoff threshold (0.05..0.95) for treating RoadMask pixels as road tiles.
    /// </summary>
    [DataField]
    public float RoadMaskThreshold = 0.5f;

    /// <summary>
    /// Quick toggle to enable/disable the loaded RoadMask without clearing its path.
    /// </summary>
    [DataField]
    public bool RoadMaskEnabled = true;

    /// <summary>
    /// When true, painted RoadMask pixels crossing water (rivers, lakes, coast shallows) automatically become bridges with railings.
    /// </summary>
    [DataField]
    public bool PaintedRoadAutoBridges = true;

    #endregion

    #region Structure / POI Presets & Authoring Zones/Markers

    [DataField]
    public List<MedievalFixedPoiEntry> FixedPois = new();

    [DataField]
    public List<MedievalRandomPoiRule> RandomPois = new();

    /// <summary>
    /// Named static zones (rectangles or ellipses) kept clear of procedural rivers and optionally used as road hubs.
    /// Shared between SPWorldGen and the live server.
    /// </summary>
    [DataField]
    public List<MedievalWorldZoneEntry> StaticZones = new();

    /// <summary>
    /// Dedicated named river-exclusion zones (rectangles or ellipses) that deflect procedural rivers and lakes
    /// without marking the area as a static city or road hub.
    /// </summary>
    [DataField]
    public List<MedievalWorldZoneEntry> RiverExclusionZones = new();

    /// <summary>
    /// Mapper-authored road destination points (hubs) connected by the procedural MST road network.
    /// </summary>
    [DataField]
    public List<MedievalRoadTargetEntry> RoadTargetPoints = new();

    /// <summary>
    /// Explicit manual road connections forced between road target points and/or static zone hubs.
    /// </summary>
    [DataField]
    public List<MedievalRoadLinkEntry> RoadLinks = new();

    /// <summary>
    /// Broken/suppressed road connections that the automatic MST generator must not create.
    /// </summary>
    [DataField]
    public List<MedievalRoadLinkEntry> BlockedRoadLinks = new();

    /// <summary>
    /// Mapper-authored bridge marker points where bridges are placed even without a procedural road edge.
    /// </summary>
    [DataField]
    public List<MedievalBridgePointEntry> BridgePoints = new();

    /// <summary>
    /// Zones auto-filled with hexagonal disk-covering object placements (e.g. ambient music/sound emitters)
    /// so every point inside the zone lies within at least one object's influence radius.
    /// </summary>
    [DataField]
    public List<MedievalCoverageZoneEntry> CoverageZones = new();

    /// <summary>
    /// Multi-layer painted grayscale PNG ambient masks (e.g. ambient music, wind, forest SFX) that support
    /// arbitrary overlapping shapes, exclusive priority groups, layer toggles, and per-emitter disabling.
    /// </summary>
    [DataField]
    public List<MedievalAmbientLayerEntry> AmbientLayers = new();

    /// <summary>
    /// Authored cubic Bezier curves (open or closed loops) that spawn a chosen prototype along their arc length
    /// (e.g. location crossing markers, borders, walls, patrol or ambient lines).
    /// </summary>
    [DataField]
    public List<MedievalSpawnCurveEntry> SpawnCurves = new();

    #endregion
}

[Serializable, NetSerializable]
public enum MedievalZoneShape : byte
{
    Rect = 0,
    Ellipse = 1
}

[Serializable, NetSerializable]
public enum MedievalBridgeMarkerKind : byte
{
    Auto = 0,
    Wood = 1,
    Stone = 2
}

[DataDefinition]
public sealed partial class MedievalWorldZoneEntry
{
    [DataField]
    public string Id = string.Empty;

    [DataField]
    public string Name = string.Empty;

    [DataField]
    public MedievalZoneShape Shape = MedievalZoneShape.Rect;

    [DataField]
    public float MinX;

    [DataField]
    public float MinY;

    [DataField]
    public float MaxX;

    [DataField]
    public float MaxY;

    [DataField]
    public bool RegisterHub = true;
}

[DataDefinition]
public sealed partial class MedievalRoadTargetEntry
{
    [DataField]
    public string Id = string.Empty;

    [DataField]
    public string Name = string.Empty;

    [DataField]
    public float X;

    [DataField]
    public float Y;
}

[DataDefinition]
public sealed partial class MedievalRoadLinkEntry
{
    [DataField]
    public string From = string.Empty;

    [DataField]
    public string To = string.Empty;
}

[DataDefinition]
public sealed partial class MedievalBridgePointEntry
{
    [DataField]
    public string Name = string.Empty;

    [DataField]
    public float X;

    [DataField]
    public float Y;

    [DataField]
    public MedievalBridgeMarkerKind Kind = MedievalBridgeMarkerKind.Auto;
}

[DataDefinition]
public sealed partial class MedievalCoverageZoneEntry
{
    [DataField]
    public string Id = string.Empty;

    [DataField]
    public string Name = string.Empty;

    [DataField]
    public string PrototypeId = string.Empty;

    /// <summary>
    /// Influence radius (in tiles) of each placed object (e.g. AmbientSound range).
    /// </summary>
    [DataField]
    public float Radius = 16f;

    /// <summary>
    /// Hex lattice spacing multiplier (1.0 = exact gap-free cover at sqrt(3)*R, smaller = extra overlap).
    /// </summary>
    [DataField]
    public float OverlapFactor = 0.92f;

    [DataField]
    public MedievalZoneShape Shape = MedievalZoneShape.Rect;

    [DataField]
    public float MinX;

    [DataField]
    public float MinY;

    [DataField]
    public float MaxX;

    [DataField]
    public float MaxY;

    [DataField]
    public bool AvoidWater;
}

[DataDefinition]
public sealed partial class MedievalTileCoordEntry
{
    [DataField]
    public int X;

    [DataField]
    public int Y;
}

[DataDefinition]
public sealed partial class MedievalAmbientLayerEntry
{
    [DataField]
    public string Id = string.Empty;

    [DataField]
    public string Name = string.Empty;

    [DataField]
    public string PrototypeId = string.Empty;

    /// <summary>
    /// Influence radius (in tiles) of each placed emitter (e.g. AmbientSound range).
    /// </summary>
    [DataField]
    public float Radius = 16f;

    /// <summary>
    /// Hex lattice spacing multiplier (1.0 = gap-free cover at sqrt(3)*R, smaller = extra overlap).
    /// </summary>
    [DataField]
    public float OverlapFactor = 0.92f;

    /// <summary>
    /// Optional resource path to a grayscale PNG ambient mask (e.g. "/WorldGen/Maps/world_ambient_forest.png").
    /// </summary>
    [DataField]
    public string? MaskPath;

    /// <summary>
    /// Cutoff threshold (0.05..0.95) for treating ambient mask pixels as active.
    /// </summary>
    [DataField]
    public float Threshold = 0.5f;

    /// <summary>
    /// Tint color (hex) shown in SPWorldGen for this ambient layer.
    /// </summary>
    [DataField]
    public string ColorHex = "#5be39d";

    /// <summary>
    /// Quick toggle to enable/disable spawning this entire ambient prototype without deleting its mask.
    /// </summary>
    [DataField]
    public bool Enabled = true;

    [DataField]
    public bool AvoidWater;

    /// <summary>
    /// Optional overlap group (case-insensitive). Empty = stacks freely with all other layers.
    /// Non-empty (e.g. "music") = higher Priority suppresses lower Priority layers where masks overlap.
    /// </summary>
    [DataField]
    public string ExclusiveGroup = string.Empty;

    /// <summary>
    /// Priority inside <see cref="ExclusiveGroup"/> (higher wins; ties broken by layer list order).
    /// </summary>
    [DataField]
    public int Priority;

    /// <summary>
    /// Specific emitter tile coordinates manually disabled by mappers in SPWorldGen.
    /// </summary>
    [DataField]
    public List<MedievalTileCoordEntry> DisabledEmitters = new();
}

[DataDefinition]
public sealed partial class MedievalCurveNodeEntry
{
    [DataField]
    public float X;

    [DataField]
    public float Y;

    /// <summary>
    /// Incoming cubic Bezier handle offset relative to (X, Y).
    /// </summary>
    [DataField]
    public float InDx;

    [DataField]
    public float InDy;

    /// <summary>
    /// Outgoing cubic Bezier handle offset relative to (X, Y).
    /// </summary>
    [DataField]
    public float OutDx;

    [DataField]
    public float OutDy;

    /// <summary>
    /// When true, dragging one handle in SPWorldGen keeps the opposite handle collinear (smooth corner).
    /// </summary>
    [DataField]
    public bool Smooth = true;
}

[DataDefinition]
public sealed partial class MedievalSpawnCurveVariantEntry
{
    [DataField]
    public string PrototypeId = string.Empty;

    /// <summary>
    /// Relative spawn frequency/weight among variants along this curve.
    /// </summary>
    [DataField]
    public float Weight = 1f;
}

[DataDefinition]
public sealed partial class MedievalSpawnCurveEntry
{
    [DataField]
    public string Id = string.Empty;

    [DataField]
    public string Name = string.Empty;

    /// <summary>
    /// "Spawn" = spaced weighted prototype variants along the curve with optional offsets.
    /// "LocationLine" = single prototype placed continuously on every 4-connected tile along the curve.
    /// </summary>
    [DataField]
    public string Kind = "Spawn";

    [DataField]
    public string PrototypeId = string.Empty;

    /// <summary>
    /// Optional weighted prototype variants (used when Kind == "Spawn"; supersedes PrototypeId if non-empty).
    /// </summary>
    [DataField]
    public List<MedievalSpawnCurveVariantEntry> Variants = new();

    /// <summary>
    /// Distance (in tiles) between spawned prototypes along curve arc length (Kind == "Spawn").
    /// </summary>
    [DataField]
    public float Spacing = 4f;

    /// <summary>
    /// Random jitter (+/- tiles) applied to spacing along the curve (Kind == "Spawn").
    /// </summary>
    [DataField]
    public float SpacingJitter;

    /// <summary>
    /// Constant perpendicular offset (in tiles) from the curve centerline (Kind == "Spawn").
    /// </summary>
    [DataField]
    public float LateralOffset;

    /// <summary>
    /// Random perpendicular spread (+/- tiles) around LateralOffset (Kind == "Spawn").
    /// </summary>
    [DataField]
    public float LateralSpread;

    /// <summary>
    /// When true, connects the last node back to the first node to form a closed loop.
    /// </summary>
    [DataField]
    public bool Closed;

    /// <summary>
    /// Kept for YAML compatibility; rotation is disabled (always spawns upright at 0 deg).
    /// </summary>
    [DataField]
    public bool AlignToTangent;

    /// <summary>
    /// Kept for YAML compatibility; rotation is disabled (always spawns upright at 0 deg).
    /// </summary>
    [DataField]
    public float RotationOffsetDegrees;

    [DataField]
    public bool Enabled = true;

    [DataField]
    public bool AvoidWater;

    [DataField]
    public bool BlocksSpawn;

    [DataField]
    public string ColorHex = "#ff9f43";

    [DataField]
    public List<MedievalCurveNodeEntry> Nodes = new();
}
