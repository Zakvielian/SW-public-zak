using System.Numerics;
using Content.Shared.Imperial.Medieval.WorldGen;
using Robust.Shared.Noise;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Independent deterministic Minecraft-inspired procedural world generator using FastNoiseLite:
/// - Strict IslandRadius outer cap (inward-warped shoreline: land + all coastal water ALWAYS stay inside the orange circle).
/// - Unified Beach (normal sand) &amp; RockyBeach (cold FloorCave) prototypes owning all continent coastal layers:
///   1) Dry beach (BeachMinTiles..BeachMaxTiles, default 3..7 tiles)
///   2) River water over sand/cave (CoastSandWaterMinTiles..CoastSandWaterMaxTiles, default 2..3 tiles)
///   3) Deep water over sand/cave seabed (CoastDeepSeabedTiles, default 1 tile)
///   4) Deep water over InvisibleFloorSpace (CoastShallowsWaterTiles, default 2 tiles)
///   5) Empty shallow InvisibleFloorSpace rim at continent edge (CoastShallowsEmptyTiles, default 1 tile)
///   6) Open ocean / Space (zero water entities)
/// - Jittered Voronoi biome regions enforcing BiomeMinSizeTiles..BiomeMaxSizeTiles (no tiny isolated biome specks).
/// - 5 smooth continuous temperature bands (VeryCold -&gt; Cold -&gt; Normal -&gt; Warm -&gt; VeryWarm).
/// - Rivers are continuous ocean-to-ocean routed paths (or mapper-authored Start/Waypoint/End paths)
///   that meander around mountains, static chunks, and POIs without cutting off abruptly.
///   All rivers enforce RiverMinWidth (default 4 tiles), have temperature-dependent river beaches (1..2 tiles),
///   shallow river water (FloorWaterEntity) over sand (FloorDesert), and deep water (MedievalWaterDeepDarkEntity)
///   over shallow tile (InvisibleFloorSpace). Where a river crosses the continent beach into the sea,
///   it overrides the beach with pure deep water over InvisibleFloorSpace.
/// </summary>
public sealed class MedievalWorldGenerator
{
    public readonly MedievalWorldGenConfigPrototype Config;
    public readonly MedievalWorldGenImageMaps? ImageMaps;
    public readonly int Seed;
    public readonly Vector2 WorldOrigin;
    public readonly float IslandRadius;

    public readonly int BeachMinTiles;
    public readonly int BeachMaxTiles;
    public readonly int CoastSandWaterMinTiles;
    public readonly int CoastSandWaterMaxTiles;
    public readonly int CoastDeepSeabedTiles;
    public readonly int CoastShallowsWaterTiles;
    public readonly int CoastShallowsEmptyTiles;

    public readonly int RiverBeachMinTiles;
    public readonly int RiverBeachMaxTiles;
    public readonly int RiverShallowMinTiles;
    public readonly int RiverShallowMaxTiles;
    public readonly float RiverMinWidth;
    public readonly float RiverMaxWidth;
    public readonly float RiverMeanderStrength;
    public readonly float BridgeMinSpacingChunks;
    public readonly float BridgeAvgSpacingChunks;
    public readonly float BridgeMaxSpacingChunks;
    public readonly float BridgeMaxSpanTiles;
    public readonly float BridgeCurvatureTiles;

    private const float BridgeSpacingTilesPerChunk = 16f;

    public readonly int BiomeMinSizeTiles;
    public readonly int BiomeMaxSizeTiles;
    public readonly float BiomeDiffusionRadiusTiles;
    public readonly float BiomeDiffusionStrength;
    public readonly float BiomeDiffusionNoiseFrequency;
    private readonly float _biomeCellSize;
    private readonly float _biomeCellJitter;
    private readonly float _biomeWarpAmp;

    public int MaxOuterWaterBand =>
        CoastSandWaterMaxTiles + CoastDeepSeabedTiles + CoastShallowsWaterTiles + CoastShallowsEmptyTiles;
    private int CoastHaloPad => Math.Clamp(Math.Max(BeachMaxTiles, MaxOuterWaterBand), 0, 14);
    private int WaterHaloPad => Math.Clamp(Math.Max(RiverBeachMaxTiles, RiverShallowMaxTiles + 1), 0, 12);
    private readonly float _maxLandRadius;
    private readonly float _safeInnerRadius;
    private readonly float _continentCos;
    private readonly float _continentSin;
    private readonly float _continentEllipticity;
    private readonly float _continentPeninsulaStrength;
    private readonly float _continentBayDepth;
    private readonly float _continentDetailAmplitude;

    private readonly FastNoiseLite _shapeWarpX;
    private readonly FastNoiseLite _shapeWarpY;
    private readonly FastNoiseLite _continentLobeNoise;
    private readonly FastNoiseLite _continentBayNoise;
    private readonly FastNoiseLite _continentDetailNoise;
    private readonly FastNoiseLite _coastBandNoise;
    private readonly FastNoiseLite _biomeWarpX;
    private readonly FastNoiseLite _biomeWarpY;
    private readonly FastNoiseLite _biomeDiffusionNoise;
    private readonly FastNoiseLite _continentalNoise;
    private readonly FastNoiseLite _elevationNoise;
    private readonly FastNoiseLite _temperatureNoise;
    private readonly FastNoiseLite _humidityNoise;
    private readonly FastNoiseLite _riverNoise;
    private readonly FastNoiseLite _riverMeanderNoise;
    private readonly FastNoiseLite _roadWarpNoise;

    private readonly Dictionary<MedievalWorldGenBiome, MedievalWorldGenBiomePrototype> _biomes = new();
    private readonly List<MedievalRoadSegment> _roadSegments = new();
    private readonly List<MedievalRoadEdgeInfo> _roadEdges = new();
    private readonly List<MedievalBridgePlacement> _bridges = new();
    private readonly List<MedievalBridgeOverrideData> _bridgeOverrides = new();
    private readonly List<MedievalRoadTypeData> _roadTypes = new();
    private readonly Dictionary<byte, MedievalRoadTypeData> _roadTypeByByte = new();
    private readonly Dictionary<string, float> _editorZoneRotations = new(StringComparer.Ordinal);
    private readonly Dictionary<Vector2i, MedievalBridgeKind> _paintedBridgeKinds = new();
    private readonly List<MedievalWorldGenZone> _configStaticZones = new();
    private readonly List<MedievalWorldGenZone> _runtimeStaticZones = new();
    private readonly List<MedievalWorldGenZone> _staticChunkZones = new();
    private readonly List<MedievalWorldGenZone> _configRiverExclusions = new();
    private readonly List<MedievalWorldGenZone> _runtimeRiverExclusions = new();
    private readonly List<MedievalWorldGenZone> _riverExclusionZoneShapes = new();
    private readonly List<Box2> _riverExclusionZones = new();
    private readonly List<MedievalBridgePointData> _runtimeBridgeMarkers = new();
    private readonly List<List<MedievalRiverSegment>> _procRiverGroups = new();
    private readonly List<MedievalRiverSegment> _procRiverSegments = new();
    private readonly List<MedievalRiverSegment> _authoredRiverSegments = new();
    private readonly List<MedievalRiverSegment> _riverSegments = new();
    private readonly List<MedievalRiverNodeData> _cachedAnchors = new();
    private readonly List<(MedievalCoverageZoneEntry Zone, List<Vector2i> Points)> _coveragePlacements = new();
    private readonly List<(MedievalAmbientLayerEntry Layer, List<Vector2i> ActivePoints, List<Vector2i> SuppressedPoints, List<Vector2i> DisabledPoints)> _ambientPlacements = new();
    private readonly List<(MedievalSpawnCurveEntry Curve, List<(Vector2i Tile, string Proto)> Points)> _spawnCurvePlacements = new();

    public IReadOnlyList<MedievalRoadSegment> RoadSegments => _roadSegments;
    public IReadOnlyList<MedievalRoadEdgeInfo> RoadEdges => _roadEdges;
    public IReadOnlyList<MedievalBridgePlacement> Bridges => _bridges;
    public IReadOnlyList<MedievalRiverSegment> RiverSegments => _riverSegments;
    public IReadOnlyList<Box2> RiverExclusionZones => _riverExclusionZones;
    public IReadOnlyList<MedievalWorldGenZone> StaticChunkZones => _staticChunkZones;
    public IReadOnlyList<MedievalWorldGenZone> RiverExclusionZoneShapes => _riverExclusionZoneShapes;
    public IReadOnlyList<(MedievalCoverageZoneEntry Zone, List<Vector2i> Points)> CoveragePlacements => _coveragePlacements;
    public IReadOnlyList<(MedievalAmbientLayerEntry Layer, List<Vector2i> ActivePoints, List<Vector2i> SuppressedPoints, List<Vector2i> DisabledPoints)> AmbientPlacements => _ambientPlacements;
    public IReadOnlyList<(MedievalSpawnCurveEntry Curve, List<(Vector2i Tile, string Proto)> Points)> SpawnCurvePlacements => _spawnCurvePlacements;
    public int ProceduralRiverCountActive => _procRiverGroups.Count;
    public int BridgeCount => _bridges.Count;
    public int CapturedTributaryCount { get; private set; }

    public MedievalWorldGenerator(
        MedievalWorldGenConfigPrototype config,
        int seed,
        Vector2 worldOrigin,
        IReadOnlyDictionary<MedievalWorldGenBiome, MedievalWorldGenBiomePrototype> biomeProtos,
        float? islandRadiusOverride = null,
        int? coastSandWaterMinOverride = null,
        int? coastSandWaterMaxOverride = null,
        int? coastDeepSeabedOverride = null,
        int? coastShallowsWaterOverride = null,
        int? coastShallowsEmptyOverride = null,
        float? biomeDiffusionRadiusOverride = null,
        float? biomeDiffusionStrengthOverride = null,
        MedievalWorldGenImageMaps? imageMaps = null)
    {
        Config = config;
        ImageMaps = imageMaps;
        Seed = seed;
        WorldOrigin = worldOrigin;
        IslandRadius = MathF.Max(24f, islandRadiusOverride ?? config.IslandRadius);

        BeachMinTiles = Math.Max(0, config.BeachMinTiles);
        BeachMaxTiles = Math.Max(BeachMinTiles, config.BeachMaxTiles);
        CoastSandWaterMinTiles = Math.Max(0, coastSandWaterMinOverride ?? config.CoastSandWaterMinTiles);
        CoastSandWaterMaxTiles = Math.Max(CoastSandWaterMinTiles, coastSandWaterMaxOverride ?? config.CoastSandWaterMaxTiles);
        CoastDeepSeabedTiles = Math.Max(0, coastDeepSeabedOverride ?? config.CoastDeepSeabedTiles);
        CoastShallowsWaterTiles = Math.Max(0, coastShallowsWaterOverride ?? config.CoastShallowsWaterTiles);
        CoastShallowsEmptyTiles = Math.Max(0, coastShallowsEmptyOverride ?? config.CoastShallowsEmptyTiles);

        RiverBeachMinTiles = Math.Max(0, config.RiverBeachMinTiles);
        RiverBeachMaxTiles = Math.Max(RiverBeachMinTiles, config.RiverBeachMaxTiles);
        RiverShallowMinTiles = Math.Max(0, config.RiverShallowMinTiles);
        RiverShallowMaxTiles = Math.Max(RiverShallowMinTiles, config.RiverShallowMaxTiles);
        RiverMinWidth = MathF.Max(4f, config.RiverMinWidth);
        RiverMaxWidth = MathF.Max(RiverMinWidth, config.RiverMaxWidth);
        RiverMeanderStrength = Math.Clamp(config.RiverMeanderStrength, 0f, 2f);
        BridgeMinSpacingChunks = MathF.Max(1f, config.BridgeMinSpacingChunks);
        BridgeMaxSpacingChunks = MathF.Max(BridgeMinSpacingChunks, config.BridgeMaxSpacingChunks);
        BridgeAvgSpacingChunks = Math.Clamp(config.BridgeAvgSpacingChunks, BridgeMinSpacingChunks, BridgeMaxSpacingChunks);
        BridgeMaxSpanTiles = MathF.Max(8f, config.BridgeMaxSpanTiles);
        BridgeCurvatureTiles = MathF.Max(0f, config.BridgeCurvatureTiles);

        BiomeMinSizeTiles = Math.Max(8, config.BiomeMinSizeTiles);
        BiomeMaxSizeTiles = Math.Max(BiomeMinSizeTiles, config.BiomeMaxSizeTiles);
        BiomeDiffusionRadiusTiles = MathF.Max(0f, biomeDiffusionRadiusOverride ?? config.BiomeDiffusionRadiusTiles);
        BiomeDiffusionStrength = Math.Clamp(biomeDiffusionStrengthOverride ?? config.BiomeDiffusionStrength, 0f, 1f);
        BiomeDiffusionNoiseFrequency = Math.Clamp(config.BiomeDiffusionNoiseFrequency, 0.01f, 2f);
        _biomeCellSize = MathF.Max(8f, (BiomeMinSizeTiles + BiomeMaxSizeTiles) * 0.5f);
        _biomeCellJitter = Math.Clamp((BiomeMaxSizeTiles - BiomeMinSizeTiles) / (2f * MathF.Max(1f, BiomeMinSizeTiles + BiomeMaxSizeTiles)), 0.05f, 0.30f);
        _biomeWarpAmp = BiomeMinSizeTiles * 0.25f;

        _maxLandRadius = MathF.Max(12f, IslandRadius - MaxOuterWaterBand - 1f);
        var continentAngle = Hash01(seed, 1, 2, 313) * MathF.Tau;
        _continentCos = MathF.Cos(continentAngle);
        _continentSin = MathF.Sin(continentAngle);
        _continentEllipticity = Math.Clamp(config.ContinentEllipticity, 0f, 0.55f);
        _continentPeninsulaStrength = Math.Clamp(config.ContinentPeninsulaStrength, 0f, 0.55f);
        _continentBayDepth = Math.Clamp(config.ContinentBayDepth, 0f, 0.60f);
        _continentDetailAmplitude = Math.Clamp(config.ContinentDetailAmplitude, 0f, 0.25f);
        var maxCarve = Math.Clamp(_continentPeninsulaStrength + _continentBayDepth + _continentDetailAmplitude, 0f, 0.45f);
        _safeInnerRadius = imageMaps?.HasContinentMask == true
            ? 0f
            : _maxLandRadius * (1f - _continentEllipticity) * (1f - maxCarve);

        foreach (var (k, v) in biomeProtos)
            _biomes[k] = v;

        // Scale-invariant shape noises work identically on small test continents (R=220) and huge worlds (R=768+).
        var invR = 1f / MathF.Max(32f, _maxLandRadius);
        _shapeWarpX = CreateFbm(seed + 101, 1.0f * invR, 2);
        _shapeWarpY = CreateFbm(seed + 109, 1.0f * invR, 2);
        _continentLobeNoise = CreateFbm(seed + 113, 1.4f * invR, 3);
        _continentBayNoise = CreateFbm(seed + 127, 2.2f * invR, 2);
        _continentDetailNoise = CreateFbm(seed + 137, 5.5f * invR, 2);
        _coastBandNoise = CreateFbm(seed + 151, config.CoastBandNoiseFrequency, 2);
        _biomeWarpX = CreateFbm(seed + 211, 1f / MathF.Max(32f, _biomeCellSize * 1.1f), 2);
        _biomeWarpY = CreateFbm(seed + 223, 1f / MathF.Max(32f, _biomeCellSize * 1.1f), 2);
        _biomeDiffusionNoise = CreateFbm(seed + 241, BiomeDiffusionNoiseFrequency, 2);
        _continentalNoise = CreateFbm(seed + 303, config.ContinentalFrequency, 3);
        _elevationNoise = CreateFbm(seed + 404, config.ElevationFrequency, Math.Max(1, config.ElevationOctaves));
        _temperatureNoise = CreateFbm(seed + 505, config.TemperatureFrequency, 2);
        _humidityNoise = CreateFbm(seed + 606, config.HumidityFrequency, 2);
        _riverNoise = CreateFbm(seed + 707, config.RiverFrequency, 3);
        _riverMeanderNoise = CreateFbm(seed + 719, 4.2f * invR, 3);
        _roadWarpNoise = CreateFbm(seed + 909, config.RoadWarpFrequency, 2);

        // Load authored static zones and dedicated river-exclusion zones directly from config prototype.
        for (var i = 0; i < config.StaticZones.Count; i++)
        {
            var z = config.StaticZones[i];
            if (TryCreateZone(z, out var zone))
                _configStaticZones.Add(zone);
        }

        for (var i = 0; i < config.RiverExclusionZones.Count; i++)
        {
            var z = config.RiverExclusionZones[i];
            if (TryCreateZone(z, out var zone))
                _configRiverExclusions.Add(zone);
        }

        RebuildMergedZones();

        // Build rivers first so road generation can route bridges at every road-river crossing.
        RebuildProceduralRivers();
        MergeRiverSegments();
        RebuildRoadNetwork(Array.Empty<Vector2>());
        RebuildCoveragePlacements();
        RebuildAmbientPlacements();
        RebuildSpawnCurvePlacements();
    }

    public void RebuildCoveragePlacements()
    {
        _coveragePlacements.Clear();
        for (var i = 0; i < Config.CoverageZones.Count; i++)
        {
            var cz = Config.CoverageZones[i];
            var rot = ResolveCoverageRotation(cz, i);
            Func<Vector2i, bool>? isBlocked = cz.AvoidWater ? IsTileWaterForCoverage : null;
            var pts = ComputeCoveragePlacements(cz, isBlocked, rot);
            _coveragePlacements.Add((cz, pts));
        }
    }

    private float ResolveCoverageRotation(MedievalCoverageZoneEntry cz, int index)
    {
        if (!string.IsNullOrWhiteSpace(cz.Id) && _editorZoneRotations.TryGetValue(cz.Id.Trim(), out var rById))
            return rById;
        if (!string.IsNullOrWhiteSpace(cz.Name) && _editorZoneRotations.TryGetValue($"cov:{cz.Name.Trim()}", out var rByName))
            return rByName;
        if (_editorZoneRotations.TryGetValue($"cov:{index}", out var rByIdx))
            return rByIdx;
        return 0f;
    }

    private float ResolveZoneRotation(MedievalWorldZoneEntry entry, string prefix, int index)
    {
        if (!string.IsNullOrWhiteSpace(entry.Id) && _editorZoneRotations.TryGetValue(entry.Id.Trim(), out var rById))
            return rById;
        if (!string.IsNullOrWhiteSpace(entry.Name) && _editorZoneRotations.TryGetValue($"{prefix}:{entry.Name.Trim()}", out var rByName))
            return rByName;
        if (_editorZoneRotations.TryGetValue($"{prefix}:{index}", out var rByIdx))
            return rByIdx;
        return 0f;
    }

    public void SetEditorZoneRotations(IReadOnlyDictionary<string, float>? rotations)
    {
        _editorZoneRotations.Clear();
        if (rotations != null)
        {
            foreach (var (k, v) in rotations)
            {
                if (!string.IsNullOrWhiteSpace(k) && MathF.Abs(v) > 0.05f)
                    _editorZoneRotations[k.Trim()] = v;
            }
        }

        _configStaticZones.Clear();
        for (var i = 0; i < Config.StaticZones.Count; i++)
        {
            var z = Config.StaticZones[i];
            if (TryCreateZone(z, out var zone, ResolveZoneRotation(z, "zone", i)))
                _configStaticZones.Add(zone);
        }

        _configRiverExclusions.Clear();
        for (var i = 0; i < Config.RiverExclusionZones.Count; i++)
        {
            var z = Config.RiverExclusionZones[i];
            if (TryCreateZone(z, out var zone, ResolveZoneRotation(z, "excl", i)))
                _configRiverExclusions.Add(zone);
        }

        RebuildMergedZones();
    }

    public void SetBridgeOverrides(IReadOnlyList<MedievalBridgeOverrideData>? overrides)
    {
        _bridgeOverrides.Clear();
        if (overrides != null)
            _bridgeOverrides.AddRange(overrides);
    }

    public void SetRoadTypes(IReadOnlyList<MedievalRoadTypeData>? roadTypes)
    {
        _roadTypes.Clear();
        _roadTypeByByte.Clear();
        if (roadTypes == null)
            return;

        for (var i = 0; i < roadTypes.Count; i++)
        {
            var rt = roadTypes[i];
            if (rt.ByteId == 0 || rt.ByteId == byte.MaxValue)
                continue;
            _roadTypes.Add(rt);
            _roadTypeByByte[rt.ByteId] = rt;
        }
    }

    /// <summary>
    /// Computes deterministic world-anchored hexagonal disk-covering emitter positions for every painted
    /// ambient layer mask, enforcing <c>Enabled</c>, <c>AvoidWater</c>, <c>DisabledEmitters</c>, and
    /// <c>ExclusiveGroup</c>/<c>Priority</c> overlap suppression.
    /// </summary>
    public void RebuildAmbientPlacements()
    {
        _ambientPlacements.Clear();
        if (Config.AmbientLayers.Count == 0)
            return;

        const int maxPerLayer = 2000;
        var radius = _maxLandRadius;
        if (radius <= 0.1f)
            return;

        // Precompute active exclusive layers once for fast overlap suppression checks.
        var activeLayers = new List<(int Index, MedievalAmbientLayerEntry Layer, string Group, float Threshold)>();
        if (ImageMaps?.AmbientMasks != null)
        {
            for (var i = 0; i < Config.AmbientLayers.Count; i++)
            {
                var l = Config.AmbientLayers[i];
                if (!l.Enabled || string.IsNullOrWhiteSpace(l.Id) || !ImageMaps.HasAmbientMask(l.Id))
                    continue;
                var grp = (l.ExclusiveGroup ?? string.Empty).Trim();
                if (grp.Length > 0)
                    activeLayers.Add((i, l, grp, Math.Clamp(l.Threshold, 0.05f, 0.95f)));
            }
        }

        for (var i = 0; i < Config.AmbientLayers.Count; i++)
        {
            var layer = Config.AmbientLayers[i];
            var activePts = new List<Vector2i>();
            var suppressedPts = new List<Vector2i>();
            var disabledPts = new List<Vector2i>();

            if (!layer.Enabled ||
                string.IsNullOrWhiteSpace(layer.Id) ||
                ImageMaps?.AmbientMasks == null ||
                !ImageMaps.AmbientMasks.TryGetValue(layer.Id, out var mask) ||
                mask.Data.Length == 0 || mask.Width <= 0 || mask.Height <= 0)
            {
                _ambientPlacements.Add((layer, activePts, suppressedPts, disabledPts));
                continue;
            }

            var thr = Math.Clamp(layer.Threshold, 0.05f, 0.95f);
            var thrByte = Math.Max(1, (int) MathF.Floor(thr * 255f) - 1);
            var w = mask.Width;
            var h = mask.Height;
            var data = mask.Data;

            var minPxX = w;
            var maxPxX = -1;
            var minPxY = h;
            var maxPxY = -1;
            for (var py = 0; py < h; py++)
            {
                var row = py * w;
                for (var px = 0; px < w; px++)
                {
                    if (data[row + px] < thrByte)
                        continue;
                    if (px < minPxX) minPxX = px;
                    if (px > maxPxX) maxPxX = px;
                    if (py < minPxY) minPxY = py;
                    if (py > maxPxY) maxPxY = py;
                }
            }

            if (maxPxX < minPxX || maxPxY < minPxY)
            {
                _ambientPlacements.Add((layer, activePts, suppressedPts, disabledPts));
                continue;
            }

            // Convert mask bbox (row 0 = +Y / North) to world space padded by 1 texel for bilinear edges.
            var invW = 1f / Math.Max(1, w - 1);
            var invH = 1f / Math.Max(1, h - 1);
            var uMin = Math.Max(0, minPxX - 1) * invW;
            var uMax = Math.Min(w - 1, maxPxX + 1) * invW;
            var vMin = Math.Max(0, minPxY - 1) * invH;
            var vMax = Math.Min(h - 1, maxPxY + 1) * invH;

            var minWX = WorldOrigin.X + (uMin - 0.5f) * 2f * radius;
            var maxWX = WorldOrigin.X + (uMax - 0.5f) * 2f * radius;
            var maxWY = WorldOrigin.Y + (0.5f - vMin) * 2f * radius;
            var minWY = WorldOrigin.Y + (0.5f - vMax) * 2f * radius;

            var disabledSet = new HashSet<(int X, int Y)>();
            for (var di = 0; di < layer.DisabledEmitters.Count; di++)
            {
                var de = layer.DisabledEmitters[di];
                disabledSet.Add((de.X, de.Y));
            }

            var myGroup = (layer.ExclusiveGroup ?? string.Empty).Trim();
            List<(MedievalAmbientLayerEntry Layer, float Threshold)>? higherCompetitors = null;
            if (myGroup.Length > 0)
            {
                for (var oi = 0; oi < activeLayers.Count; oi++)
                {
                    var other = activeLayers[oi];
                    if (other.Index == i || !string.Equals(other.Group, myGroup, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Higher Priority wins; ties broken by earlier layer index.
                    if (other.Layer.Priority > layer.Priority ||
                        (other.Layer.Priority == layer.Priority && other.Index < i))
                    {
                        higherCompetitors ??= new List<(MedievalAmbientLayerEntry, float)>();
                        higherCompetitors.Add((other.Layer, other.Threshold));
                    }
                }
            }

            var r = MathF.Max(1f, layer.Radius);
            var overlap = Math.Clamp(layer.OverlapFactor, 0.45f, 1.6f);
            var dx = MathF.Sqrt(3f) * r * overlap;
            var dy = 1.5f * r * overlap;

            // World-anchored hex grid so painting new areas does not shift existing emitter dots.
            var rowStart = (int) MathF.Floor(minWY / dy) - 1;
            var rowEnd = (int) MathF.Ceiling(maxWY / dy) + 1;
            var totalFound = 0;

            for (var rowIdx = rowStart; rowIdx <= rowEnd && totalFound < maxPerLayer; rowIdx++)
            {
                var cy = rowIdx * dy;
                var xShift = (rowIdx & 1) != 0 ? dx * 0.5f : 0f;
                var colStart = (int) MathF.Floor((minWX - xShift) / dx) - 1;
                var colEnd = (int) MathF.Ceiling((maxWX - xShift) / dx) + 1;

                for (var colIdx = colStart; colIdx <= colEnd && totalFound < maxPerLayer; colIdx++)
                {
                    var cx = colIdx * dx + xShift;
                    var pt = new Vector2i((int) MathF.Floor(cx), (int) MathF.Floor(cy));
                    var rel = new Vector2(pt.X + 0.5f, pt.Y + 0.5f) - WorldOrigin;
                    if (ImageMaps.SampleAmbientMask01(layer.Id, rel, radius) < thr)
                        continue;
                    if (layer.AvoidWater && IsTileWaterForCoverage(pt))
                        continue;

                    totalFound++;
                    if (disabledSet.Contains((pt.X, pt.Y)))
                    {
                        disabledPts.Add(pt);
                        continue;
                    }

                    var isSuppressed = false;
                    if (higherCompetitors != null)
                    {
                        for (var ci = 0; ci < higherCompetitors.Count; ci++)
                        {
                            var comp = higherCompetitors[ci];
                            if (ImageMaps.SampleAmbientMask01(comp.Layer.Id, rel, radius) >= comp.Threshold)
                            {
                                isSuppressed = true;
                                break;
                            }
                        }
                    }

                    if (isSuppressed)
                        suppressedPts.Add(pt);
                    else
                        activePts.Add(pt);
                }
            }

            _ambientPlacements.Add((layer, activePts, suppressedPts, disabledPts));
        }
    }

    public void RebuildSpawnCurvePlacements()
    {
        _spawnCurvePlacements.Clear();
        for (var i = 0; i < Config.SpawnCurves.Count; i++)
        {
            var curve = Config.SpawnCurves[i];
            if (!curve.Enabled || curve.Nodes.Count < 2)
            {
                _spawnCurvePlacements.Add((curve, new List<(Vector2i, string)>()));
                continue;
            }
            var pts = ComputeSpawnCurvePlacements(curve, Seed, curve.AvoidWater ? IsTileWaterForCoverage : null);
            _spawnCurvePlacements.Add((curve, pts));
        }
    }

    /// <summary>
    /// Samples upright (unrotated) prototype spawn positions along an open or closed cubic Bezier curve:
    /// - Kind == "LocationLine": single prototype placed continuously on every 4-connected tile with zero gaps.
    /// - Kind == "Spawn": weighted prototype variants spaced along arc length with optional spacing jitter and lateral offsets.
    /// </summary>
    public static List<(Vector2i Tile, string Proto)> ComputeSpawnCurvePlacements(
        MedievalSpawnCurveEntry curve,
        int seed = 0,
        Func<Vector2i, bool>? isBlocked = null)
    {
        var result = new List<(Vector2i Tile, string Proto)>();
        var nodes = curve.Nodes;
        var n = nodes.Count;
        if (n < 2)
            return result;

        var isLocationLine = string.Equals(curve.Kind, "LocationLine", StringComparison.OrdinalIgnoreCase);
        var segCount = curve.Closed ? n : n - 1;

        if (isLocationLine)
        {
            const int maxLineTiles = 4000;
            var proto = (curve.PrototypeId ?? string.Empty).Trim();
            var seenLine = new HashSet<(int X, int Y)>();
            var hasPrev = false;
            var prevX = 0;
            var prevY = 0;

            void AddLineTile(int tx, int ty)
            {
                if (result.Count >= maxLineTiles)
                    return;
                if (!seenLine.Add((tx, ty)))
                    return;
                var tile = new Vector2i(tx, ty);
                if (isBlocked != null && isBlocked(tile))
                    return;
                result.Add((tile, proto));
            }

            void EmitLine4Connected(int x0, int y0, int x1, int y1)
            {
                // 4-connected supercover step: diagonal moves always insert a cardinal bridge tile
                // so players cannot squeeze diagonally through a location boundary line.
                var x = x0;
                var y = y0;
                var dx = Math.Abs(x1 - x0);
                var dy = Math.Abs(y1 - y0);
                var sx = x0 < x1 ? 1 : -1;
                var sy = y0 < y1 ? 1 : -1;
                var err = dx - dy;

                AddLineTile(x, y);
                while ((x != x1 || y != y1) && result.Count < maxLineTiles)
                {
                    var e2 = err * 2;
                    if (e2 > -dy && e2 < dx)
                    {
                        // About to step diagonally: emit a cardinal tile first to guarantee 4-connectivity.
                        AddLineTile(x + sx, y);
                        err -= dy;
                        x += sx;
                        err += dx;
                        y += sy;
                        AddLineTile(x, y);
                    }
                    else if (e2 > -dy)
                    {
                        err -= dy;
                        x += sx;
                        AddLineTile(x, y);
                    }
                    else
                    {
                        err += dx;
                        y += sy;
                        AddLineTile(x, y);
                    }
                }
            }

            for (var si = 0; si < segCount && result.Count < maxLineTiles; si++)
            {
                var a = nodes[si];
                var b = nodes[(si + 1) % n];
                var p0 = new Vector2(a.X, a.Y);
                var p1 = new Vector2(a.X + a.OutDx, a.Y + a.OutDy);
                var p2 = new Vector2(b.X + b.InDx, b.Y + b.InDy);
                var p3 = new Vector2(b.X, b.Y);
                var approx = Vector2.Distance(p0, p1) + Vector2.Distance(p1, p2) + Vector2.Distance(p2, p3);
                var steps = Math.Clamp((int) MathF.Ceiling(approx * 2f), 16, 400);

                for (var k = si == 0 ? 0 : 1; k <= steps && result.Count < maxLineTiles; k++)
                {
                    var t = (float) k / steps;
                    var mt = 1f - t;
                    var pt = mt * mt * mt * p0 +
                             3f * mt * mt * t * p1 +
                             3f * mt * t * t * p2 +
                             t * t * t * p3;
                    var tx = (int) MathF.Floor(pt.X);
                    var ty = (int) MathF.Floor(pt.Y);
                    if (!hasPrev)
                    {
                        AddLineTile(tx, ty);
                        hasPrev = true;
                    }
                    else if (tx != prevX || ty != prevY)
                    {
                        EmitLine4Connected(prevX, prevY, tx, ty);
                    }
                    prevX = tx;
                    prevY = ty;
                }
            }

            return result;
        }

        // Kind == "Spawn": build weighted prototype variant list.
        var variants = new List<(string Proto, float Weight)>();
        var totalWeight = 0f;
        for (var vi = 0; vi < curve.Variants.Count; vi++)
        {
            var v = curve.Variants[vi];
            if (string.IsNullOrWhiteSpace(v.PrototypeId) || v.Weight <= 0f)
                continue;
            variants.Add((v.PrototypeId.Trim(), v.Weight));
            totalWeight += v.Weight;
        }

        if (variants.Count == 0 && !string.IsNullOrWhiteSpace(curve.PrototypeId))
        {
            variants.Add((curve.PrototypeId.Trim(), 1f));
            totalWeight = 1f;
        }

        const int maxPerCurve = 2000;
        var polyPts = new List<Vector2>();
        var polyLen = new List<float>();
        var totalLen = 0f;

        for (var si = 0; si < segCount; si++)
        {
            var a = nodes[si];
            var b = nodes[(si + 1) % n];
            var p0 = new Vector2(a.X, a.Y);
            var p1 = new Vector2(a.X + a.OutDx, a.Y + a.OutDy);
            var p2 = new Vector2(b.X + b.InDx, b.Y + b.InDy);
            var p3 = new Vector2(b.X, b.Y);
            var approx = Vector2.Distance(p0, p1) + Vector2.Distance(p1, p2) + Vector2.Distance(p2, p3);
            var steps = Math.Clamp((int) MathF.Ceiling(approx / 2f), 12, 96);

            for (var k = si == 0 ? 0 : 1; k <= steps; k++)
            {
                var t = (float) k / steps;
                var mt = 1f - t;
                var pt = mt * mt * mt * p0 +
                         3f * mt * mt * t * p1 +
                         3f * mt * t * t * p2 +
                         t * t * t * p3;
                if (polyPts.Count > 0)
                    totalLen += Vector2.Distance(polyPts[^1], pt);
                polyPts.Add(pt);
                polyLen.Add(totalLen);
            }
        }

        if (polyPts.Count == 0)
            return result;

        var spacing = MathF.Max(0.5f, curve.Spacing);
        var spacingJitter = MathF.Max(0f, curve.SpacingJitter);
        var latOffset = curve.LateralOffset;
        var latSpread = MathF.Max(0f, curve.LateralSpread);
        var curveSalt = (curve.Id ?? curve.Name ?? string.Empty).GetHashCode();
        var seen = new HashSet<(int X, int Y)>();

        string PickProto(int tx, int ty, int idx)
        {
            if (variants.Count == 0)
                return string.Empty;
            if (variants.Count == 1)
                return variants[0].Proto;
            var roll = Hash01(seed, tx, ty, curveSalt + idx * 17) * totalWeight;
            var acc = 0f;
            for (var vi = 0; vi < variants.Count; vi++)
            {
                acc += variants[vi].Weight;
                if (roll <= acc)
                    return variants[vi].Proto;
            }
            return variants[^1].Proto;
        }

        void EmitAtDist(float dist, int ptIdx)
        {
            if (result.Count >= maxPerCurve)
                return;

            var clampedDist = curve.Closed && totalLen > 0.001f
                ? ((dist % totalLen) + totalLen) % totalLen
                : Math.Clamp(dist, 0f, totalLen);

            var hi = polyLen.BinarySearch(clampedDist);
            Vector2 pos;
            Vector2 tan;
            if (hi >= 0)
            {
                pos = polyPts[hi];
                var prev = polyPts[Math.Max(0, hi - 1)];
                var next = polyPts[Math.Min(polyPts.Count - 1, hi + 1)];
                tan = next - prev;
            }
            else
            {
                var idx = Math.Clamp(~hi, 1, polyPts.Count - 1);
                var l0 = polyLen[idx - 1];
                var l1 = polyLen[idx];
                var frac = l1 - l0 > 0.0001f ? (clampedDist - l0) / (l1 - l0) : 0f;
                pos = Vector2.Lerp(polyPts[idx - 1], polyPts[idx], frac);
                tan = polyPts[idx] - polyPts[idx - 1];
            }

            if (latOffset != 0f || latSpread > 0f)
            {
                var tLen = tan.Length();
                if (tLen > 0.0001f)
                {
                    var nx = -tan.Y / tLen;
                    var ny = tan.X / tLen;
                    var jitterLat = latSpread > 0f ? (Hash01(seed, ptIdx, 41, curveSalt) * 2f - 1f) * latSpread : 0f;
                    pos += new Vector2(nx, ny) * (latOffset + jitterLat);
                }
            }

            var tile = new Vector2i((int) MathF.Floor(pos.X), (int) MathF.Floor(pos.Y));
            if (!seen.Add((tile.X, tile.Y)))
                return;
            if (isBlocked != null && isBlocked(tile))
                return;

            result.Add((tile, PickProto(tile.X, tile.Y, ptIdx)));
        }

        if (totalLen < 0.5f)
        {
            EmitAtDist(0f, 0);
            return result;
        }

        if (curve.Closed)
        {
            var count = Math.Clamp((int) MathF.Round(totalLen / spacing), 1, maxPerCurve);
            var effStep = totalLen / count;
            for (var k = 0; k < count; k++)
            {
                var dJit = spacingJitter > 0f ? (Hash01(seed, k, 19, curveSalt) * 2f - 1f) * spacingJitter : 0f;
                EmitAtDist(k * effStep + dJit, k);
            }
        }
        else
        {
            var lastD = 0f;
            var k = 0;
            for (var d = 0f; d <= totalLen && result.Count < maxPerCurve; d += spacing)
            {
                var dJit = spacingJitter > 0f ? (Hash01(seed, k, 19, curveSalt) * 2f - 1f) * spacingJitter : 0f;
                EmitAtDist(d + dJit, k++);
                lastD = d;
            }

            if (totalLen - lastD >= spacing * 0.45f && result.Count < maxPerCurve)
                EmitAtDist(totalLen, k);
        }

        return result;
    }

    private bool IsTileWaterForCoverage(Vector2i tile)
    {
        var cont = ComputeCoastAndContinentalness(tile).Cont;
        if (cont < 0f)
            return true;
        return IsRiverChannelAt(tile, _riverSegments);
    }

    /// <summary>
    /// Computes near-minimal hexagonal disk-covering emitter positions so disks of radius <c>zone.Radius</c>
    /// fully cover the rectangular or elliptical <paramref name="zone"/> with minimal overlap and zero dead gaps.
    /// </summary>
    public static List<Vector2i> ComputeCoveragePlacements(
        MedievalCoverageZoneEntry zone,
        Func<Vector2i, bool>? isBlocked = null,
        float rotationDegrees = 0f)
    {
        var result = new List<Vector2i>();
        var minX = MathF.Min(zone.MinX, zone.MaxX);
        var maxX = MathF.Max(zone.MinX, zone.MaxX);
        var minY = MathF.Min(zone.MinY, zone.MaxY);
        var maxY = MathF.Max(zone.MinY, zone.MaxY);
        var w = maxX - minX;
        var h = maxY - minY;
        var r = MathF.Max(1f, zone.Radius);
        if (w < 1f || h < 1f)
            return result;

        var isEllipse = zone.Shape == MedievalZoneShape.Ellipse;
        var cx = (minX + maxX) * 0.5f;
        var cy = (minY + maxY) * 0.5f;
        var rx = w * 0.5f;
        var ry = h * 0.5f;
        var center = new Vector2(cx, cy);
        var shape = new MedievalWorldGenZone(new Box2(minX, minY, maxX, maxY), isEllipse, zone.Name ?? string.Empty, rotationDegrees);

        // Single centered emitter covers the whole zone if it already fits inside one circle.
        var maxExtent = isEllipse ? MathF.Max(rx, ry) : MathF.Sqrt(rx * rx + ry * ry);
        if (maxExtent <= r * 0.99f)
        {
            var single = new Vector2i((int) MathF.Floor(cx), (int) MathF.Floor(cy));
            if (isBlocked == null || !isBlocked(single))
                result.Add(single);
            else if (TryFindNearbyDryTile(single, r * 0.8f, shape, isBlocked, out var dry))
                result.Add(dry);
            return result;
        }

        // Build verification sample grid inside the zone (~28-40 samples across longest side).
        var sampleStep = Math.Clamp(MathF.Max(w, h) / 28f, 1.5f, MathF.Max(2f, r * 0.35f));
        var samplePts = new List<Vector2>();
        for (var sy = minY + sampleStep * 0.5f; sy <= maxY; sy += sampleStep)
        {
            for (var sx = minX + sampleStep * 0.5f; sx <= maxX; sx += sampleStep)
            {
                var p = new Vector2(sx, sy);
                if (!unrotatedShapeContains(p))
                    continue;
                var wp = MedievalBridgePlacement.RotatePoint(p, center, rotationDegrees);
                if (isBlocked != null && isBlocked(new Vector2i((int) MathF.Floor(wp.X), (int) MathF.Floor(wp.Y))))
                    continue;
                samplePts.Add(wp);
            }
        }

        bool unrotatedShapeContains(Vector2 lp)
        {
            if (!isEllipse) return true;
            var dx = (lp.X - cx) / rx;
            var dy = (lp.Y - cy) / ry;
            return dx * dx + dy * dy <= 1f;
        }

        if (samplePts.Count == 0)
            samplePts.Add(new Vector2(cx, cy));

        // Optimal hexagonal disk-covering lattice:
        // At overlap = 1.0, neighbor distance sqrt(3)*R covers 100% of the plane with zero dead gaps.
        var overlap = Math.Clamp(zone.OverlapFactor, 0.45f, 1.6f);
        var dx = MathF.Max(1.5f, MathF.Sqrt(3f) * r * overlap);
        var dy = MathF.Max(1.5f, 1.5f * r * overlap);
        var rSq = r * r;

        var candidates = new List<(Vector2 Pos, bool Inside)>();
        var halfRows = (int) MathF.Ceiling((ry + r) / dy) + 1;
        var halfCols = (int) MathF.Ceiling((rx + r) / dx) + 1;
        // Safety cap for huge zones with tiny radii so editor stays responsive.
        const int maxCandidates = 2500;

        for (var row = -halfRows; row <= halfRows && candidates.Count < maxCandidates; row++)
        {
            var lpy = cy + row * dy;
            var xOff = (Math.Abs(row) & 1) == 1 ? dx * 0.5f : 0f;
            for (var col = -halfCols; col <= halfCols && candidates.Count < maxCandidates; col++)
            {
                var lpx = cx + col * dx + xOff;
                var lp = new Vector2(lpx, lpy);
                var p = MedievalBridgePlacement.RotatePoint(lp, center, rotationDegrees);
                var inside = shape.Contains(p);
                if (!inside)
                {
                    // Skip outside candidates that don't actually cover any sample inside the zone.
                    var nearX = Math.Clamp(lpx, minX, maxX);
                    var nearY = Math.Clamp(lpy, minY, maxY);
                    if (Vector2.DistanceSquared(lp, new Vector2(nearX, nearY)) > rSq)
                        continue;
                }

                if (isBlocked != null && isBlocked(new Vector2i((int) MathF.Floor(p.X), (int) MathF.Floor(p.Y))))
                    continue;

                var coversAny = false;
                for (var si = 0; si < samplePts.Count; si++)
                {
                    if (Vector2.DistanceSquared(p, samplePts[si]) <= rSq)
                    {
                        coversAny = true;
                        break;
                    }
                }

                if (coversAny)
                    candidates.Add((p, inside));
            }
        }

        // Compute coverage counts to greedily prune redundant outside emitters first.
        var coverCount = new int[samplePts.Count];
        for (var ci = 0; ci < candidates.Count; ci++)
        {
            var cp = candidates[ci].Pos;
            for (var si = 0; si < samplePts.Count; si++)
            {
                if (Vector2.DistanceSquared(cp, samplePts[si]) <= rSq)
                    coverCount[si]++;
            }
        }

        var keep = new bool[candidates.Count];
        Array.Fill(keep, true);
        // Prune outside candidates first, then redundant interior ones if spacing is very tight.
        for (var pass = 0; pass < 2; pass++)
        {
            var pruneInside = pass == 1;
            for (var ci = 0; ci < candidates.Count; ci++)
            {
                if (!keep[ci] || candidates[ci].Inside != pruneInside)
                    continue;

                var canRemove = true;
                var cp = candidates[ci].Pos;
                for (var si = 0; si < samplePts.Count; si++)
                {
                    if (Vector2.DistanceSquared(cp, samplePts[si]) <= rSq && coverCount[si] <= 1)
                    {
                        canRemove = false;
                        break;
                    }
                }

                if (!canRemove)
                    continue;

                keep[ci] = false;
                for (var si = 0; si < samplePts.Count; si++)
                {
                    if (Vector2.DistanceSquared(cp, samplePts[si]) <= rSq)
                        coverCount[si]--;
                }
            }
        }

        var placedSet = new HashSet<Vector2i>();
        for (var ci = 0; ci < candidates.Count; ci++)
        {
            if (!keep[ci])
                continue;
            var tile = new Vector2i((int) MathF.Floor(candidates[ci].Pos.X), (int) MathF.Floor(candidates[ci].Pos.Y));
            if (placedSet.Add(tile))
                result.Add(tile);
        }

        // Gap-fill pass: guarantee 100% coverage even along tricky ellipse edges or around water holes.
        const int maxExtra = 128;
        for (var extra = 0; extra < maxExtra && result.Count < 600; extra++)
        {
            var firstUncovered = -1;
            for (var si = 0; si < samplePts.Count; si++)
            {
                if (coverCount[si] == 0)
                {
                    firstUncovered = si;
                    break;
                }
            }

            if (firstUncovered == -1)
                break;

            var up = samplePts[firstUncovered];
            var tile = new Vector2i((int) MathF.Floor(up.X), (int) MathF.Floor(up.Y));
            if (isBlocked != null && isBlocked(tile) && !TryFindNearbyDryTile(tile, r * 0.85f, shape, isBlocked, out tile))
            {
                coverCount[firstUncovered] = -1;
                continue;
            }

            if (placedSet.Add(tile))
                result.Add(tile);

            var tp = new Vector2(tile.X + 0.5f, tile.Y + 0.5f);
            var progressed = false;
            for (var si = 0; si < samplePts.Count; si++)
            {
                if (coverCount[si] == 0 && Vector2.DistanceSquared(tp, samplePts[si]) <= rSq)
                {
                    coverCount[si] = 1;
                    progressed = true;
                }
            }

            if (!progressed)
                coverCount[firstUncovered] = -1;
        }

        return result;
    }

    private static bool TryFindNearbyDryTile(
        Vector2i center,
        float maxRadius,
        MedievalWorldGenZone zone,
        Func<Vector2i, bool> isBlocked,
        out Vector2i found)
    {
        var maxR = Math.Max(1, (int) MathF.Ceiling(maxRadius));
        for (var r = 1; r <= maxR; r += Math.Max(1, maxR / 8))
        {
            for (var i = 0; i < 12; i++)
            {
                var ang = (MathF.Tau * i) / 12f;
                var tx = center.X + (int) MathF.Round(MathF.Cos(ang) * r);
                var ty = center.Y + (int) MathF.Round(MathF.Sin(ang) * r);
                var cand = new Vector2i(tx, ty);
                if (!zone.Contains(new Vector2(tx + 0.5f, ty + 0.5f)))
                    continue;
                if (!isBlocked(cand))
                {
                    found = cand;
                    return true;
                }
            }
        }

        found = center;
        return false;
    }

    private static bool TryCreateZone(MedievalWorldZoneEntry entry, out MedievalWorldGenZone zone, float rotationDegrees = 0f)
    {
        var minX = MathF.Min(entry.MinX, entry.MaxX);
        var maxX = MathF.Max(entry.MinX, entry.MaxX);
        var minY = MathF.Min(entry.MinY, entry.MaxY);
        var maxY = MathF.Max(entry.MinY, entry.MaxY);
        if (maxX - minX < 1f || maxY - minY < 1f)
        {
            zone = default;
            return false;
        }

        zone = new MedievalWorldGenZone(
            new Box2(minX, minY, maxX, maxY),
            entry.Shape == MedievalZoneShape.Ellipse,
            entry.Name ?? string.Empty,
            rotationDegrees);
        return true;
    }

    private void RebuildMergedZones()
    {
        _staticChunkZones.Clear();
        _staticChunkZones.AddRange(_configStaticZones);
        _staticChunkZones.AddRange(_runtimeStaticZones);

        _riverExclusionZoneShapes.Clear();
        _riverExclusionZoneShapes.AddRange(_configRiverExclusions);
        _riverExclusionZoneShapes.AddRange(_runtimeRiverExclusions);

        _riverExclusionZones.Clear();
        for (var i = 0; i < _riverExclusionZoneShapes.Count; i++)
            _riverExclusionZones.Add(_riverExclusionZoneShapes[i].GetWorldAabb());
    }

    public bool IsInsideStaticOrExclusionZone(Vector2 worldPos)
    {
        return IsInsideAnyZone(worldPos, _staticChunkZones) || IsInsideAnyZone(worldPos, _riverExclusionZoneShapes);
    }

    public bool IsRiverChannelAtWorldPos(Vector2 worldPos)
    {
        var tile = new Vector2i((int) MathF.Floor(worldPos.X), (int) MathF.Floor(worldPos.Y));
        return IsRiverChannelAt(tile, _riverSegments);
    }

    private static FastNoiseLite CreateFbm(int seed, float frequency, int octaves)
    {
        var noise = new FastNoiseLite(seed);
        noise.SetNoiseType(FastNoiseLite.NoiseType.OpenSimplex2);
        noise.SetFractalType(FastNoiseLite.FractalType.FBm);
        noise.SetFrequency(frequency);
        noise.SetFractalOctaves(octaves);
        noise.SetFractalLacunarity(2.0f);
        noise.SetFractalGain(0.5f);
        return noise;
    }

    #region Roads, Rivers & Exclusion Zones

    public void RebuildRoadNetwork(IReadOnlyList<Vector2> hubNodes)
    {
        _roadSegments.Clear();
        _roadEdges.Clear();
        _bridges.Clear();

        var obstacles = BuildObstacleList(1f);

        // 1) Collect hub nodes (runtime static hubs + YAML static zones with RegisterHub + explicit RoadTargetPoints).
        var nodes = new List<(Vector2 Pos, string Key)>();
        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < hubNodes.Count; i++)
            AddDistinctKeyedNode(nodes, keyToIndex, hubNodes[i], string.Empty, 4f);

        for (var i = 0; i < Config.StaticZones.Count; i++)
        {
            var sz = Config.StaticZones[i];
            if (!sz.RegisterHub)
                continue;
            var center = new Vector2((sz.MinX + sz.MaxX) * 0.5f, (sz.MinY + sz.MaxY) * 0.5f);
            var key = !string.IsNullOrWhiteSpace(sz.Id)
                ? sz.Id.Trim()
                : (!string.IsNullOrWhiteSpace(sz.Name) ? $"zone:{sz.Name.Trim()}" : $"zone:{i}");
            AddDistinctKeyedNode(nodes, keyToIndex, center, key, 2f);
        }

        for (var i = 0; i < Config.RoadTargetPoints.Count; i++)
        {
            var rt = Config.RoadTargetPoints[i];
            var key = !string.IsNullOrWhiteSpace(rt.Id)
                ? rt.Id.Trim()
                : (!string.IsNullOrWhiteSpace(rt.Name) ? $"rt:{rt.Name.Trim()}" : $"rt:{i}");
            AddDistinctKeyedNode(nodes, keyToIndex, new Vector2(rt.X, rt.Y), key, 1f);
        }

        var edges = new List<MedievalRoadEdgeInfo>();
        if (Config.EnableRoads && nodes.Count >= 2 && Config.RoadLinks.Count > 0)
        {
            var addedPairs = new HashSet<(int, int)>();

            // Strictly honor explicit mapper-authored road links only (no automatic MST/loop linking).
            for (var i = 0; i < Config.RoadLinks.Count; i++)
            {
                var link = Config.RoadLinks[i];
                if (string.IsNullOrWhiteSpace(link.From) || string.IsNullOrWhiteSpace(link.To))
                    continue;
                if (!keyToIndex.TryGetValue(link.From.Trim(), out var ia) ||
                    !keyToIndex.TryGetValue(link.To.Trim(), out var ib) ||
                    ia == ib)
                    continue;

                var idxPair = ia < ib ? (ia, ib) : (ib, ia);
                if (!addedPairs.Add(idxPair))
                    continue;

                edges.Add(new MedievalRoadEdgeInfo(nodes[ia].Key, nodes[ib].Key, nodes[ia].Pos, nodes[ib].Pos, IsManual: true));
            }
        }

        _roadEdges.AddRange(edges);

        // 2) For every road edge crossing a river (including multiple crossings on winding rivers),
        //    place a clean straight cardinal bridge (or snap to an existing nearby bridge).
        var minSpacingTiles = BridgeMinSpacingChunks * BridgeSpacingTilesPerChunk;
        var pad = MathF.Max(Config.RoadWidth, Config.BridgeWidth) + 2f;

        for (var edgeIdx = 0; edgeIdx < edges.Count; edgeIdx++)
        {
            var a = edges[edgeIdx].A;
            var b = edges[edgeIdx].B;
            var edgeKind = Hash01(Seed, edgeIdx, 41, 881) < Config.StoneBridgeChance
                ? MedievalBridgeKind.Stone
                : MedievalBridgeKind.Wood;

            var hasRiverMask = Config.RiverMaskEnabled && ImageMaps?.HasRiverMask == true;
            if (Config.EnableBridges && (_riverSegments.Count > 0 || hasRiverMask))
            {
                var hits = FindAllLineWaterCrossings(a, b, 14f);
                if (hits.Count > 0)
                {
                    var cur = a;
                    for (var hi = 0; hi < hits.Count; hi++)
                    {
                        var (hit, riverDir) = hits[hi];
                        MedievalBridgePlacement? bridge = null;
                        if (TryFindNearestBridge(hit, MathF.Min(minSpacingTiles, 28f), out var nearby))
                        {
                            bridge = nearby;
                        }
                        else if (TryBuildCleanBridge(hit, riverDir, edgeIdx * 17 + hi * 31, obstacles, MathF.Min(minSpacingTiles, 20f), out var built))
                        {
                            _bridges.Add(built);
                            bridge = built;
                        }

                        if (bridge is { } br)
                        {
                            var dCur1 = Vector2.DistanceSquared(cur, br.EntryA);
                            var dCur2 = Vector2.DistanceSquared(cur, br.EntryB);
                            var entryForCur = dCur1 <= dCur2 ? br.EntryA : br.EntryB;
                            var exitTowardB = dCur1 <= dCur2 ? br.EntryB : br.EntryA;

                            AddRoadPolyline(cur, entryForCur, pad, br.Kind);
                            cur = exitTowardB;
                            edgeKind = br.Kind;
                        }
                    }

                    AddRoadPolyline(cur, b, pad, edgeKind);
                    continue;
                }
            }

            AddRoadPolyline(a, b, pad, edgeKind);
        }

        // 2b) Place explicit mapper-authored bridge markers (YAML Config.BridgePoints + runtime markers).
        if (Config.EnableBridges)
        {
            for (var i = 0; i < Config.BridgePoints.Count; i++)
            {
                var bp = Config.BridgePoints[i];
                TryBuildBridgeAtMarker(new Vector2(bp.X, bp.Y), bp.Kind, 2000 + i * 29);
            }

            for (var i = 0; i < _runtimeBridgeMarkers.Count; i++)
            {
                var bm = _runtimeBridgeMarkers[i];
                TryBuildBridgeAtMarker(bm.Position, bm.Kind, 4000 + i * 37);
            }
        }

        // 3) Optional legacy periodic bridges along procedural rivers (disabled when BridgesOnlyOnRoadsOrMarkers = true).
        if (Config.EnableBridges && !Config.BridgesOnlyOnRoadsOrMarkers)
            PopulateSpacedRiverBridges(obstacles, minSpacingTiles);

        // 3b) Apply mapper-authored per-bridge overrides (material, orientation, width, arch, rotation, disable).
        ApplyBridgeOverrides();

        // 4) Cluster painted-road-over-water crossings so every single bridge is 100% Wood OR 100% Stone (no seam splits).
        RebuildPaintedBridgeClusters();
    }

    private void RebuildPaintedBridgeClusters()
    {
        _paintedBridgeKinds.Clear();
        if (!Config.EnableBridges || !Config.PaintedRoadAutoBridges || !Config.RoadMaskEnabled || ImageMaps?.HasRoadMask != true)
            return;

        const int cellSize = 4;
        var roadThr = Math.Clamp(Config.RoadMaskThreshold, 0.05f, 0.95f);
        var riverThr = Math.Clamp(Config.RiverMaskThreshold, 0.05f, 0.95f);
        var hasRiverMask = Config.RiverMaskEnabled && ImageMaps.HasRiverMask;
        var minCell = (int) MathF.Floor(-_maxLandRadius / cellSize);
        var maxCell = (int) MathF.Ceiling(_maxLandRadius / cellSize);

        var bridgeCells = new HashSet<Vector2i>();
        for (var cy = minCell; cy <= maxCell; cy++)
        {
            for (var cx = minCell; cx <= maxCell; cx++)
            {
                var tx = cx * cellSize + cellSize / 2;
                var ty = cy * cellSize + cellSize / 2;
                var rel = new Vector2(tx + 0.5f, ty + 0.5f);
                if (ImageMaps.SampleRoadMask01(rel, _maxLandRadius) < roadThr)
                    continue;

                var tile = new Vector2i(tx, ty);
                var isWaterCell = IsTileWaterForCoverage(tile) ||
                                  (hasRiverMask && ImageMaps.SampleRiverMask01(rel, _maxLandRadius) >= riverThr);
                if (isWaterCell)
                    bridgeCells.Add(new Vector2i(cx, cy));
            }
        }

        if (bridgeCells.Count == 0)
            return;

        var visited = new HashSet<Vector2i>();
        var queue = new Queue<Vector2i>();
        var component = new List<Vector2i>();

        foreach (var start in bridgeCells)
        {
            if (!visited.Add(start))
                continue;

            component.Clear();
            queue.Clear();
            queue.Enqueue(start);
            var minX = start.X;
            var minY = start.Y;
            var maxX = start.X;
            var maxY = start.Y;

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                component.Add(cur);
                if (cur.X < minX || (cur.X == minX && cur.Y < minY))
                {
                    minX = cur.X;
                    minY = cur.Y;
                }
                if (cur.X > maxX) maxX = cur.X;
                if (cur.Y > maxY) maxY = cur.Y;

                for (var oy = -1; oy <= 1; oy++)
                {
                    for (var ox = -1; ox <= 1; ox++)
                    {
                        if (ox == 0 && oy == 0)
                            continue;
                        var nb = new Vector2i(cur.X + ox, cur.Y + oy);
                        if (bridgeCells.Contains(nb) && visited.Add(nb))
                            queue.Enqueue(nb);
                    }
                }
            }

            // Honor an explicit Wood/Stone bridge marker inside/near this painted crossing if present.
            MedievalBridgeKind? forcedKind = null;
            var bounds = new Box2(minX * cellSize - 12f, minY * cellSize - 12f, (maxX + 1) * cellSize + 12f, (maxY + 1) * cellSize + 12f);
            for (var i = 0; i < Config.BridgePoints.Count; i++)
            {
                var bp = Config.BridgePoints[i];
                if (bounds.Contains(new Vector2(bp.X, bp.Y)))
                {
                    if (bp.Kind == MedievalBridgeMarkerKind.Stone)
                        forcedKind = MedievalBridgeKind.Stone;
                    else if (bp.Kind == MedievalBridgeMarkerKind.Wood)
                        forcedKind = MedievalBridgeKind.Wood;
                }
            }

            // Otherwise honor the painted road type's preferred bridge material (e.g. Stone road -> Stone bridge).
            if (forcedKind == null && _roadTypeByByte.Count > 0)
            {
                int stoneVotes = 0, woodVotes = 0;
                for (var ci = 0; ci < component.Count; ci++)
                {
                    var cell = component[ci];
                    var rel = new Vector2(cell.X * cellSize + cellSize * 0.5f + 0.5f, cell.Y * cellSize + cellSize * 0.5f + 0.5f);
                    if (ImageMaps.TrySampleRoadTypeRaw(rel, _maxLandRadius, out var rtByte) &&
                        _roadTypeByByte.TryGetValue(rtByte, out var rt))
                    {
                        if (string.Equals(rt.BridgeKind, "Stone", StringComparison.OrdinalIgnoreCase))
                            stoneVotes++;
                        else if (string.Equals(rt.BridgeKind, "Wood", StringComparison.OrdinalIgnoreCase))
                            woodVotes++;
                    }
                }
                if (stoneVotes > woodVotes)
                    forcedKind = MedievalBridgeKind.Stone;
                else if (woodVotes > stoneVotes)
                    forcedKind = MedievalBridgeKind.Wood;
            }

            var kind = forcedKind ?? (Hash01(Seed, minX, minY, 443) < Config.StoneBridgeChance
                ? MedievalBridgeKind.Stone
                : MedievalBridgeKind.Wood);

            for (var i = 0; i < component.Count; i++)
                _paintedBridgeKinds[component[i]] = kind;
        }
    }

    private MedievalBridgeKind ResolvePaintedBridgeKind(Vector2i tile)
    {
        var cell = new Vector2i(tile.X >> 2, tile.Y >> 2);
        if (_paintedBridgeKinds.TryGetValue(cell, out var kind))
            return kind;

        for (var oy = -1; oy <= 1; oy++)
        {
            for (var ox = -1; ox <= 1; ox++)
            {
                if (ox == 0 && oy == 0)
                    continue;
                if (_paintedBridgeKinds.TryGetValue(new Vector2i(cell.X + ox, cell.Y + oy), out var nbKind))
                    return nbKind;
            }
        }

        // Single consistent fallback if an isolated 1-tile painted bridge missed every cell center.
        return Config.StoneBridgeChance >= 0.5f ? MedievalBridgeKind.Stone : MedievalBridgeKind.Wood;
    }

    private static (string, string) MakeEdgePair(string a, string b)
    {
        return string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
    }

    private static void AddDistinctKeyedNode(
        List<(Vector2 Pos, string Key)> target,
        Dictionary<string, int> keyToIndex,
        Vector2 pt,
        string key,
        float minDist)
    {
        if (!string.IsNullOrEmpty(key) && keyToIndex.ContainsKey(key))
            return;

        var minSq = minDist * minDist;
        for (var i = 0; i < target.Count; i++)
        {
            if (Vector2.DistanceSquared(target[i].Pos, pt) < minSq)
            {
                // Preserve an explicit key if a runtime unnamed hub already sits at the same coordinate.
                if (!string.IsNullOrEmpty(key) && string.IsNullOrEmpty(target[i].Key))
                {
                    target[i] = (target[i].Pos, key);
                    keyToIndex[key] = i;
                }
                return;
            }
        }

        var idx = target.Count;
        target.Add((pt, key));
        if (!string.IsNullOrEmpty(key))
            keyToIndex[key] = idx;
    }

    private void TryBuildBridgeAtMarker(Vector2 pos, MedievalBridgeMarkerKind markerKind, int salt)
    {
        if (TryFindNearestBridge(pos, 6f, out _))
            return;

        // Find closest river segment tangent (within 64 tiles); otherwise infer perpendicular axis from wet neighbors.
        var tangent = Vector2.UnitX;
        var bestDistSq = 64f * 64f;
        var foundRiver = false;
        var center = pos;

        for (var i = 0; i < _riverSegments.Count; i++)
        {
            var seg = _riverSegments[i];
            var ab = seg.End - seg.Start;
            var lenSq = ab.LengthSquared();
            var t = lenSq <= 0.0001f ? 0f : Math.Clamp(Vector2.Dot(pos - seg.Start, ab) / lenSq, 0f, 1f);
            var proj = seg.Start + ab * t;
            var dSq = Vector2.DistanceSquared(pos, proj);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                tangent = lenSq > 0.0001f ? Vector2.Normalize(ab) : Vector2.UnitX;
                if (dSq <= 18f * 18f)
                    center = proj;
                foundRiver = true;
            }
        }

        if (!foundRiver)
        {
            var cx = (int) MathF.Floor(pos.X);
            var cy = (int) MathF.Floor(pos.Y);
            var wetX = 0;
            var wetY = 0;
            for (var d = -12; d <= 12; d++)
            {
                if (IsTileWetForBridge(new Vector2i(cx + d, cy))) wetX++;
                if (IsTileWetForBridge(new Vector2i(cx, cy + d))) wetY++;
            }

            tangent = wetX <= wetY ? Vector2.UnitY : Vector2.UnitX;
        }

        MedievalBridgeKind? forcedKind = markerKind switch
        {
            MedievalBridgeMarkerKind.Wood => MedievalBridgeKind.Wood,
            MedievalBridgeMarkerKind.Stone => MedievalBridgeKind.Stone,
            _ => null
        };

        var emptyObstacles = new List<MedievalWorldGenZone>(0);
        if (TryBuildCleanBridge(center, tangent, salt, emptyObstacles, minSpacingTiles: 6f, out var built, ignoreMinSpacing: true, forcedKind: forcedKind))
            _bridges.Add(built);
    }

    private bool IsTileWetForBridge(Vector2i tile)
    {
        var cont = ComputeCoastAndContinentalness(tile).Cont;
        if (cont < 0.04f)
            return false;
        return IsRiverChannelAt(tile, _riverSegments);
    }

    private void AddRoadPolyline(Vector2 a, Vector2 b, float pad, MedievalBridgeKind bridgeKind)
    {
        var dist = Vector2.Distance(a, b);
        if (dist < 1f)
            return;

        var dir = (b - a) / dist;
        var perp = new Vector2(-dir.Y, dir.X);
        var steps = Math.Max(4, (int) MathF.Ceiling(dist / 24f));

        var prev = a;
        for (var s = 1; s <= steps; s++)
        {
            var t = (float) s / steps;
            var basePt = Vector2.Lerp(a, b, t);
            var envelope = MathF.Sin(t * MathF.PI);
            var wobble = _roadWarpNoise.GetNoise(basePt.X, basePt.Y) * Config.RoadWarpAmplitude * envelope;
            var next = s == steps ? b : basePt + perp * wobble;

            var min = Vector2.Min(prev, next) - new Vector2(pad, pad);
            var max = Vector2.Max(prev, next) + new Vector2(pad, pad);
            _roadSegments.Add(new MedievalRoadSegment(prev, next, new Box2(min, max), bridgeKind));
            prev = next;
        }
    }

    private void PopulateSpacedRiverBridges(List<MedievalWorldGenZone> obstacles, float minSpacingTiles)
    {
        ReadOnlySpan<float> slideOffsets = [0f, 10f, -10f, 20f, -20f, 30f, -30f];

        for (var gi = 0; gi < _procRiverGroups.Count; gi++)
        {
            var group = _procRiverGroups[gi];
            if (group.Count == 0)
                continue;

            var cumLen = new float[group.Count + 1];
            for (var i = 0; i < group.Count; i++)
                cumLen[i + 1] = cumLen[i] + Vector2.Distance(group[i].Start, group[i].End);

            var totalLen = cumLen[^1];
            if (totalLen < minSpacingTiles)
                continue;

            var stepIdx = 0;
            var targetArc = SampleBridgeSpacingTiles(gi, stepIdx++) * 0.6f;

            while (targetArc < totalLen - 20f)
            {
                var placed = false;
                for (var oi = 0; oi < slideOffsets.Length; oi++)
                {
                    var sampleArc = Math.Clamp(targetArc + slideOffsets[oi], 12f, totalLen - 12f);
                    if (!SamplePointAlongRiver(group, cumLen, sampleArc, out var pos, out var tangent))
                        continue;

                    if (TryFindNearestBridge(pos, minSpacingTiles, out _))
                        continue;

                    if (TryBuildCleanBridge(pos, tangent, gi * 97 + stepIdx * 13 + oi, obstacles, minSpacingTiles, out var bridge))
                    {
                        _bridges.Add(bridge);
                        targetArc = sampleArc + SampleBridgeSpacingTiles(gi, stepIdx++);
                        placed = true;
                        break;
                    }
                }

                if (!placed)
                    targetArc += MathF.Max(24f, minSpacingTiles * 0.5f);
            }
        }
    }

    private float SampleBridgeSpacingTiles(int saltA, int saltB)
    {
        // Triangular distribution centered on BridgeAvgSpacingChunks within [min, max].
        var u = (Hash01(Seed, saltA, saltB, 941) + Hash01(Seed, saltA, saltB, 947)) * 0.5f;
        var chunks = u < 0.5f
            ? BridgeMinSpacingChunks + (BridgeAvgSpacingChunks - BridgeMinSpacingChunks) * (u * 2f)
            : BridgeAvgSpacingChunks + (BridgeMaxSpacingChunks - BridgeAvgSpacingChunks) * ((u - 0.5f) * 2f);
        return chunks * BridgeSpacingTilesPerChunk;
    }

    private static bool SamplePointAlongRiver(
        List<MedievalRiverSegment> group,
        float[] cumLen,
        float arc,
        out Vector2 pos,
        out Vector2 tangent)
    {
        pos = Vector2.Zero;
        tangent = Vector2.UnitX;

        for (var i = 0; i < group.Count; i++)
        {
            if (arc > cumLen[i + 1] && i < group.Count - 1)
                continue;

            var segLen = MathF.Max(0.001f, cumLen[i + 1] - cumLen[i]);
            var t = Math.Clamp((arc - cumLen[i]) / segLen, 0f, 1f);
            pos = Vector2.Lerp(group[i].Start, group[i].End, t);

            // Smooth tangent over neighboring segments so bridge orientation ignores micro-kinks.
            var startIdx = Math.Max(0, i - 2);
            var endIdx = Math.Min(group.Count - 1, i + 2);
            var dir = group[endIdx].End - group[startIdx].Start;
            if (dir.LengthSquared() < 0.01f)
                dir = group[i].End - group[i].Start;
            if (dir.LengthSquared() < 0.0001f)
                return false;

            tangent = Vector2.Normalize(dir);
            return true;
        }

        return false;
    }

    private bool TryFindNearestBridge(Vector2 point, float maxDist, out MedievalBridgePlacement nearest)
    {
        var maxSq = maxDist * maxDist;
        var bestSq = float.MaxValue;
        nearest = default;
        var found = false;

        for (var i = 0; i < _bridges.Count; i++)
        {
            var dSq = Vector2.DistanceSquared(point, _bridges[i].Center);
            if (dSq < maxSq && dSq < bestSq)
            {
                bestSq = dSq;
                nearest = _bridges[i];
                found = true;
            }
        }

        return found;
    }

    private bool TryBuildCleanBridge(
        Vector2 center,
        Vector2 riverTangent,
        int salt,
        List<MedievalWorldGenZone> obstacles,
        float minSpacingTiles,
        out MedievalBridgePlacement bridge,
        bool ignoreMinSpacing = false,
        MedievalBridgeKind? forcedKind = null)
    {
        bridge = default;

        var cx = (int) MathF.Floor(center.X);
        var cy = (int) MathF.Floor(center.Y);

        // Reject ocean coasts and beaches — bridges only cross inland rivers cleanly.
        if (ComputeCoastAndContinentalness(new Vector2i(cx, cy)).Cont < 0.08f)
            return false;

        if (!ignoreMinSpacing && TryFindNearestBridge(center, minSpacingTiles, out _))
            return false;

        // Perpendicular normal snapped to exact cardinal axis (East-West or North-South) for zero stair-steps!
        var normal = new Vector2(-riverTangent.Y, riverTangent.X);
        var preferredHoriz = MathF.Abs(normal.X) >= MathF.Abs(normal.Y);

        var deckWidth = Math.Max(3, (int) MathF.Round(Config.BridgeWidth));
        var kind = forcedKind ?? (Hash01(Seed, cx, cy, 881 + salt) < Config.StoneBridgeChance
            ? MedievalBridgeKind.Stone
            : MedievalBridgeKind.Wood);

        // Try preferred cardinal axis first; if a painted/curving crossing spans too wide on that axis, try the orthogonal axis.
        if (TryBuildBridgeOnAxis(cx, cy, preferredHoriz, deckWidth, salt, obstacles, kind, out bridge))
            return true;

        return TryBuildBridgeOnAxis(cx, cy, !preferredHoriz, deckWidth, salt, obstacles, kind, out bridge);
    }

    private bool TryBuildBridgeOnAxis(
        int cx,
        int cy,
        bool isHorizontal,
        int deckWidth,
        int salt,
        List<MedievalWorldGenZone> obstacles,
        MedievalBridgeKind kind,
        out MedievalBridgePlacement bridge)
    {
        bridge = default;
        deckWidth = Math.Max(2, deckWidth);
        var halfNeg = deckWidth / 2;
        var halfPos = deckWidth - halfNeg - 1;
        var maxHalfSpan = Math.Max(4, (int) MathF.Floor((BridgeMaxSpanTiles - 2f) * 0.5f));

        // Walk both directions along the bridge axis across the full deck width until both ends hit dry land.
        var negEnd = 0;
        var posEnd = 0;
        var wetSlices = 0;

        if (IsBridgeSliceWet(cx, cy, 0, isHorizontal, halfNeg, halfPos, out var centerHitsCoast))
            wetSlices++;
        if (centerHitsCoast)
            return false;

        var foundNegDry = false;
        for (var s = -1; s >= -maxHalfSpan; s--)
        {
            if (IsBridgeSliceWet(cx, cy, s, isHorizontal, halfNeg, halfPos, out var hitsCoast))
            {
                if (hitsCoast)
                    return false;
                wetSlices++;
                negEnd = s;
            }
            else
            {
                negEnd = s; // Lands solidly on dry bank.
                foundNegDry = true;
                break;
            }
        }

        var foundPosDry = false;
        for (var s = 1; s <= maxHalfSpan; s++)
        {
            if (IsBridgeSliceWet(cx, cy, s, isHorizontal, halfNeg, halfPos, out var hitsCoast))
            {
                if (hitsCoast)
                    return false;
                wetSlices++;
                posEnd = s;
            }
            else
            {
                posEnd = s;
                foundPosDry = true;
                break;
            }
        }

        if (!foundNegDry || !foundPosDry || wetSlices < 2)
            return false;

        // Extend 1 extra tile onto dry land at both ends so entrances sit cleanly clear of water/railings.
        var minS = negEnd - 1;
        var maxS = posEnd + 1;
        var spanLen = maxS - minS + 1;
        if (spanLen > BridgeMaxSpanTiles)
            return false;

        int minX, minY, maxX, maxY;
        Vector2 entryA, entryB;
        if (isHorizontal)
        {
            minX = cx + minS;
            maxX = cx + maxS;
            minY = cy - halfNeg;
            maxY = cy + halfPos;
            entryA = new Vector2(minX + 0.5f, (minY + maxY + 1) * 0.5f);
            entryB = new Vector2(maxX + 0.5f, (minY + maxY + 1) * 0.5f);
        }
        else
        {
            minX = cx - halfNeg;
            maxX = cx + halfPos;
            minY = cy + minS;
            maxY = cy + maxS;
            entryA = new Vector2((minX + maxX + 1) * 0.5f, minY + 0.5f);
            entryB = new Vector2((minX + maxX + 1) * 0.5f, maxY + 0.5f);
        }

        // Optional gentle center-only arch for longer bridges (<= 8 water tiles stay strictly straight; ends stay flush).
        var archOffset = 0f;
        if (BridgeCurvatureTiles > 0.05f && wetSlices > 8)
        {
            var shapeRoll = Hash01(Seed, cx, cy, 887 + salt);
            if (shapeRoll >= 0.25f)
            {
                var mag = (0.55f + 0.45f * Hash01(Seed, cx, cy, 891 + salt)) * BridgeCurvatureTiles;
                mag = MathF.Min(mag, spanLen * 0.18f);
                var sign = Hash01(Seed, cx, cy, 893 + salt) < 0.5f ? -1f : 1f;
                archOffset = mag * sign;
            }
        }

        var curvePad = (int) MathF.Ceiling(MathF.Abs(archOffset));
        var deckBounds = isHorizontal
            ? new Box2(minX, minY - curvePad, maxX + 1, maxY + 1 + curvePad)
            : new Box2(minX - curvePad, minY, maxX + 1 + curvePad, maxY + 1);
        for (var i = 0; i < obstacles.Count; i++)
        {
            if (obstacles[i].Intersects(deckBounds))
                return false;
        }

        var center = (entryA + entryB) * 0.5f;
        var queryBounds = isHorizontal
            ? new Box2(minX - 2, minY - 2 - curvePad, maxX + 3, maxY + 3 + curvePad)
            : new Box2(minX - 2 - curvePad, minY - 2, maxX + 3 + curvePad, maxY + 3);
        bridge = new MedievalBridgePlacement(
            minX, minY, maxX, maxY,
            center,
            entryA, entryB,
            isHorizontal, kind, archOffset, queryBounds,
            RotationDegrees: 0f,
            WidthTiles: deckWidth,
            OverrideId: string.Empty,
            OrigCenterX: center.X,
            OrigCenterY: center.Y);
        return true;
    }

    private void ApplyBridgeOverrides()
    {
        if (_bridges.Count == 0)
            return;

        var usedOverrides = _bridgeOverrides.Count > 0 ? new bool[_bridgeOverrides.Count] : Array.Empty<bool>();
        const float maxMatchDistSq = 14f * 14f;

        for (var i = _bridges.Count - 1; i >= 0; i--)
        {
            var br = _bridges[i];
            var origCenter = br.Center;
            var curWidth = br.WidthTiles > 0
                ? br.WidthTiles
                : (br.IsHorizontal ? (br.MaxTileY - br.MinTileY + 1) : (br.MaxTileX - br.MinTileX + 1));

            var matchedIdx = -1;
            var bestSq = maxMatchDistSq;
            for (var oi = 0; oi < _bridgeOverrides.Count; oi++)
            {
                if (usedOverrides[oi])
                    continue;
                var ov = _bridgeOverrides[oi];
                var dSq = Vector2.DistanceSquared(origCenter, new Vector2(ov.AnchorX, ov.AnchorY));
                if (dSq <= bestSq)
                {
                    bestSq = dSq;
                    matchedIdx = oi;
                }
            }

            if (matchedIdx < 0)
            {
                _bridges[i] = br with
                {
                    WidthTiles = curWidth,
                    OrigCenterX = origCenter.X,
                    OrigCenterY = origCenter.Y
                };
                continue;
            }

            usedOverrides[matchedIdx] = true;
            var m = _bridgeOverrides[matchedIdx];
            if (m.Disabled)
            {
                _bridges.RemoveAt(i);
                continue;
            }

            var kind = m.Kind switch
            {
                "Wood" => MedievalBridgeKind.Wood,
                "Stone" => MedievalBridgeKind.Stone,
                _ => br.Kind
            };

            var isHoriz = m.Orientation switch
            {
                "Horizontal" => true,
                "Vertical" => false,
                _ => br.IsHorizontal
            };

            var width = m.WidthTiles > 0 ? Math.Clamp(m.WidthTiles, 2, 24) : curWidth;
            var arch = m.ArchOffsetTiles.HasValue ? Math.Clamp(m.ArchOffsetTiles.Value, -12f, 12f) : br.ArchOffsetTiles;
            var rotDeg = m.RotationDegrees;
            while (rotDeg > 180f) rotDeg -= 360f;
            while (rotDeg < -180f) rotDeg += 360f;

            var minX = br.MinTileX;
            var minY = br.MinTileY;
            var maxX = br.MaxTileX;
            var maxY = br.MaxTileY;
            var cx = (int) MathF.Floor(origCenter.X);
            var cy = (int) MathF.Floor(origCenter.Y);
            var halfNeg = width / 2;
            var halfPos = width - halfNeg - 1;

            if (isHoriz != br.IsHorizontal)
            {
                var emptyObs = new List<MedievalWorldGenZone>(0);
                if (TryBuildBridgeOnAxis(cx, cy, isHoriz, width, 9000 + i, emptyObs, kind, out var rebuilt))
                {
                    minX = rebuilt.MinTileX;
                    minY = rebuilt.MinTileY;
                    maxX = rebuilt.MaxTileX;
                    maxY = rebuilt.MaxTileY;
                    origCenter = rebuilt.Center;
                }
                else
                {
                    // Keep the mapper's forced orientation by swapping span length around center.
                    var spanLen = br.IsHorizontal ? (br.MaxTileX - br.MinTileX + 1) : (br.MaxTileY - br.MinTileY + 1);
                    var halfSpan = spanLen / 2;
                    var posSpan = spanLen - halfSpan - 1;
                    if (isHoriz)
                    {
                        minX = cx - halfSpan;
                        maxX = cx + posSpan;
                        minY = cy - halfNeg;
                        maxY = cy + halfPos;
                    }
                    else
                    {
                        minX = cx - halfNeg;
                        maxX = cx + halfPos;
                        minY = cy - halfSpan;
                        maxY = cy + posSpan;
                    }
                }
            }
            else if (width != curWidth)
            {
                if (isHoriz)
                {
                    minY = cy - halfNeg;
                    maxY = cy + halfPos;
                }
                else
                {
                    minX = cx - halfNeg;
                    maxX = cx + halfPos;
                }
            }

            Vector2 entryA, entryB;
            if (isHoriz)
            {
                entryA = new Vector2(minX + 0.5f, (minY + maxY + 1) * 0.5f);
                entryB = new Vector2(maxX + 0.5f, (minY + maxY + 1) * 0.5f);
            }
            else
            {
                entryA = new Vector2((minX + maxX + 1) * 0.5f, minY + 0.5f);
                entryB = new Vector2((minX + maxX + 1) * 0.5f, maxY + 0.5f);
            }

            var center = (entryA + entryB) * 0.5f;
            var rEntryA = MedievalBridgePlacement.RotatePoint(entryA, center, rotDeg);
            var rEntryB = MedievalBridgePlacement.RotatePoint(entryB, center, rotDeg);
            var curvePad = (int) MathF.Ceiling(MathF.Abs(arch));
            var unrotBox = isHoriz
                ? new Box2(minX, minY - curvePad, maxX + 1, maxY + 1 + curvePad)
                : new Box2(minX - curvePad, minY, maxX + 1 + curvePad, maxY + 1);
            var rotAabb = MedievalBridgePlacement.ComputeRotatedAabb(unrotBox, center, rotDeg);
            var queryBounds = new Box2(rotAabb.Left - 2f, rotAabb.Bottom - 2f, rotAabb.Right + 2f, rotAabb.Top + 2f);

            _bridges[i] = new MedievalBridgePlacement(
                minX, minY, maxX, maxY,
                center,
                rEntryA, rEntryB,
                isHoriz, kind, arch, queryBounds,
                RotationDegrees: rotDeg,
                WidthTiles: width,
                OverrideId: m.Id ?? string.Empty,
                OrigCenterX: br.Center.X,
                OrigCenterY: br.Center.Y);
        }
    }

    private bool IsBridgeSliceWet(int cx, int cy, int sliceOffset, bool isHorizontal, int halfNeg, int halfPos, out bool hitsCoast)
    {
        hitsCoast = false;
        for (var w = -halfNeg; w <= halfPos; w++)
        {
            var tile = isHorizontal
                ? new Vector2i(cx + sliceOffset, cy + w)
                : new Vector2i(cx + w, cy + sliceOffset);

            var cont = ComputeCoastAndContinentalness(tile).Cont;
            if (cont < 0.04f)
            {
                hitsCoast = true;
                return false;
            }

            var isRiver = IsRiverChannelAt(tile, _riverSegments);
            if (isRiver)
                return true;
        }

        return false;
    }

    public void SetStaticChunkBounds(IReadOnlyList<Box2> bounds)
    {
        _runtimeStaticZones.Clear();
        for (var i = 0; i < bounds.Count; i++)
            _runtimeStaticZones.Add(new MedievalWorldGenZone(bounds[i]));

        RebuildMergedZones();
        RebuildRiverNetwork(_cachedAnchors);
    }

    public void SetStaticChunkZones(IReadOnlyList<MedievalWorldGenZone> zones)
    {
        _runtimeStaticZones.Clear();
        for (var i = 0; i < zones.Count; i++)
            _runtimeStaticZones.Add(zones[i]);

        RebuildMergedZones();
        RebuildRiverNetwork(_cachedAnchors);
    }

    public void SetRiverExclusionZones(IReadOnlyList<Box2> zones)
    {
        _runtimeRiverExclusions.Clear();
        for (var i = 0; i < zones.Count; i++)
            _runtimeRiverExclusions.Add(new MedievalWorldGenZone(zones[i]));

        RebuildMergedZones();
        RebuildRiverNetwork(_cachedAnchors);
    }

    public void SetRiverExclusionZoneShapes(IReadOnlyList<MedievalWorldGenZone> zones)
    {
        _runtimeRiverExclusions.Clear();
        for (var i = 0; i < zones.Count; i++)
            _runtimeRiverExclusions.Add(zones[i]);

        RebuildMergedZones();
        RebuildRiverNetwork(_cachedAnchors);
    }

    public void SetBridgeMarkers(IReadOnlyList<MedievalBridgePointData> markers)
    {
        _runtimeBridgeMarkers.Clear();
        for (var i = 0; i < markers.Count; i++)
            _runtimeBridgeMarkers.Add(markers[i]);
    }

    public void RebuildRiverNetwork(IReadOnlyList<MedievalRiverNodeData> anchors)
    {
        _cachedAnchors.Clear();
        for (var i = 0; i < anchors.Count; i++)
            _cachedAnchors.Add(anchors[i]);

        _authoredRiverSegments.Clear();
        CapturedTributaryCount = 0;

        RebuildProceduralRivers();

        if (Config.EnableAuthoredRivers && anchors.Count > 0)
        {
            var groups = new Dictionary<string, List<MedievalRiverNodeData>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < anchors.Count; i++)
            {
                var a = anchors[i];
                var key = string.IsNullOrWhiteSpace(a.GroupId) ? "Default" : a.GroupId;
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<MedievalRiverNodeData>();
                    groups[key] = list;
                }

                list.Add(a);
            }

            var obstacles = BuildObstacleList(0f);
            foreach (var (groupId, list) in groups)
            {
                list.Sort(static (a, b) =>
                {
                    var roleCmp = a.Role.CompareTo(b.Role);
                    return roleCmp != 0 ? roleCmp : a.Order.CompareTo(b.Order);
                });

                for (var i = 0; i < list.Count - 1; i++)
                {
                    var a = list[i];
                    var b = list[i + 1];
                    var startW = MathF.Max(RiverMinWidth, a.Width);
                    var endW = MathF.Max(RiverMinWidth, b.Width);
                    AddRoutedOrSplineRiver(
                        a.Position, b.Position, startW, endW,
                        MathF.Max(a.WarpAmplitude, b.WarpAmplitude),
                        groupId.GetHashCode() + i * 31,
                        obstacles,
                        _authoredRiverSegments,
                        allowEndpointsInsideObstacle: true);
                }

                if (!Config.EnableRivers || !Config.EnableProceduralRiverCapture)
                    continue;

                for (var i = 0; i < list.Count; i++)
                {
                    var node = list[i];
                    if (node.Role != MedievalRiverAnchorRole.End || node.CaptureRadius <= 2f)
                        continue;

                    CaptureProceduralRiversIntoEnd(node, groupId.GetHashCode() + i * 97, obstacles);
                }
            }
        }

        MergeRiverSegments();
        RebuildCoveragePlacements();
        RebuildAmbientPlacements();
        RebuildSpawnCurvePlacements();
    }

    private void MergeRiverSegments()
    {
        _riverSegments.Clear();
        _riverSegments.AddRange(_procRiverSegments);
        _riverSegments.AddRange(_authoredRiverSegments);
    }

    private List<MedievalWorldGenZone> BuildObstacleList(float padding)
    {
        var result = new List<MedievalWorldGenZone>(_staticChunkZones.Count + _riverExclusionZoneShapes.Count);

        for (var i = 0; i < _staticChunkZones.Count; i++)
            result.Add(_staticChunkZones[i].Expanded(padding));

        for (var i = 0; i < _riverExclusionZoneShapes.Count; i++)
            result.Add(_riverExclusionZoneShapes[i].Expanded(padding));

        return result;
    }

    private float ComputeShorelineRadius(Vector2 dir)
    {
        var step = 8f;
        var lastLand = 0f;
        for (var r = step; r <= IslandRadius; r += step)
        {
            var pt = WorldOrigin + dir * r;
            var tile = new Vector2i((int) MathF.Floor(pt.X), (int) MathF.Floor(pt.Y));
            if (ComputeCoastAndContinentalness(tile).Cont >= 0f)
                lastLand = r;
        }

        return lastLand > 0f ? lastLand : _maxLandRadius * 0.75f;
    }

    /// <summary>
    /// Generates continuous Minecraft-style ocean-to-ocean procedural rivers across the continent.
    /// Uses weighted coarse-grid A* routing to pick candidate templates that naturally meander around
    /// mountains, static chunks, and POIs without ever cutting off abruptly inside land.
    /// </summary>
    private void RebuildProceduralRivers()
    {
        _procRiverGroups.Clear();
        _procRiverSegments.Clear();

        if (!Config.EnableRivers || Config.ProceduralRiverCount <= 0)
            return;

        var targetCount = Math.Clamp(Config.ProceduralRiverCount, 0, 12);
        if (targetCount == 0)
            return;

        var cellSize = Math.Clamp(IslandRadius / 48f, 8f, 24f);
        var halfExtent = IslandRadius + cellSize;
        var gridDim = Math.Clamp((int) MathF.Ceiling((halfExtent * 2f) / cellSize), 16, 128);
        var gridOrigin = WorldOrigin - new Vector2(halfExtent, halfExtent);

        var primaryPad = MathF.Max(RiverMinWidth, RiverMaxWidth * 0.5f) + RiverBeachMaxTiles + Config.RiverStaticChunkPadding;
        var tightPad = MathF.Max(2f, RiverMinWidth * 0.5f) + RiverBeachMaxTiles + 1f;
        var primaryObstacles = BuildObstacleList(primaryPad);
        var tightObstacles = BuildObstacleList(tightPad);

        var primaryBlocked = BuildBlockedGrid(gridOrigin, cellSize, gridDim, primaryObstacles);
        var tightBlocked = BuildBlockedGrid(gridOrigin, cellSize, gridDim, tightObstacles);
        var nearRiverPenalty = new float[gridDim * gridDim];
        var usedAngles = new List<float>();

        var minChord = _maxLandRadius * 1.1f;

        for (var ri = 0; ri < targetCount; ri++)
        {
            List<Vector2>? chosenPath = null;
            List<MedievalWorldGenZone> chosenObstacles = primaryObstacles;
            var chosenStartAngle = 0f;
            var chosenGoalAngle = 0f;

            // Pass 0 uses generous clearance around static chunks; Pass 1 tightens clearance if crowded.
            for (var pass = 0; pass < 2 && chosenPath == null; pass++)
            {
                var blocked = pass == 0 ? primaryBlocked : tightBlocked;
                var obstacles = pass == 0 ? primaryObstacles : tightObstacles;

                for (var attempt = 0; attempt < 16; attempt++)
                {
                    var salt = ri * 31 + attempt * 17 + pass * 503;
                    var baseAngle = (MathF.Tau * ri) / targetCount;
                    var startAngle = NormalizeAngle(baseAngle + (Hash01(Seed, salt, 1, 733) - 0.5f) * (MathF.Tau / Math.Max(2, targetCount)));
                    var goalOffset = MathF.PI + (Hash01(Seed, salt, 2, 739) - 0.5f) * 1.55f;
                    var goalAngle = NormalizeAngle(startAngle + goalOffset);

                    if (attempt < 12 && (IsAngleTooClose(startAngle, usedAngles, 0.38f) || IsAngleTooClose(goalAngle, usedAngles, 0.38f)))
                        continue;

                    var startDir = new Vector2(MathF.Cos(startAngle), MathF.Sin(startAngle));
                    var goalDir = new Vector2(MathF.Cos(goalAngle), MathF.Sin(goalAngle));
                    var startR = MathF.Min(IslandRadius - 2f, ComputeShorelineRadius(startDir) + MaxOuterWaterBand + 4f);
                    var goalR = MathF.Min(IslandRadius - 2f, ComputeShorelineRadius(goalDir) + MaxOuterWaterBand + 4f);

                    var startPos = WorldOrigin + startDir * startR;
                    var goalPos = WorldOrigin + goalDir * goalR;
                    if (Vector2.Distance(startPos, goalPos) < minChord)
                        continue;

                    if (IsInsideAnyZone(startPos, obstacles) || IsInsideAnyZone(goalPos, obstacles))
                        continue;

                    var path = FindCoarseRiverPath(
                        startPos, goalPos, gridOrigin, cellSize, gridDim,
                        blocked, nearRiverPenalty, obstacles,
                        salt: salt + 11, allowEndpointsInsideBlocked: false, forbidOcean: true);

                    if (path == null || path.Count < 3)
                        continue;

                    chosenPath = path;
                    chosenObstacles = obstacles;
                    chosenStartAngle = startAngle;
                    chosenGoalAngle = goalAngle;
                    break;
                }
            }

            if (chosenPath == null)
                continue;

            usedAngles.Add(chosenStartAngle);
            usedAngles.Add(chosenGoalAngle);

            var smoothed = SmoothRiverPath(chosenPath, chosenObstacles, iterations: 2, keepOnLand: true);
            var segs = new List<MedievalRiverSegment>();
            var wobbleAmp = Math.Clamp(_maxLandRadius * 0.11f, 12f, 48f) * RiverMeanderStrength;
            EmitRiverPolyline(smoothed, RiverMinWidth, RiverMaxWidth, useNoiseWidth: true, wobbleAmp: wobbleAmp, salt: ri * 97 + 13, chosenObstacles, segs, keepOnLand: true);
            if (segs.Count == 0)
                continue;

            _procRiverGroups.Add(segs);
            _procRiverSegments.AddRange(segs);

            // Softly repel subsequent rivers so multiple ocean-to-ocean rivers spread across the continent.
            // Cap per-cell penalty so high river counts never choke interior routing or push rivers toward the coast.
            for (var pi = 0; pi < chosenPath.Count; pi++)
            {
                var p = chosenPath[pi];
                var gx = (int) MathF.Floor((p.X - gridOrigin.X) / cellSize);
                var gy = (int) MathF.Floor((p.Y - gridOrigin.Y) / cellSize);
                for (var dy = -3; dy <= 3; dy++)
                {
                    var ny = gy + dy;
                    if (ny < 0 || ny >= gridDim)
                        continue;
                    for (var dx = -3; dx <= 3; dx++)
                    {
                        var nx = gx + dx;
                        if (nx < 0 || nx >= gridDim)
                            continue;
                        var d = MathF.Sqrt(dx * dx + dy * dy);
                        if (d <= 3.2f)
                        {
                            var idx = ny * gridDim + nx;
                            nearRiverPenalty[idx] = MathF.Min(14f, nearRiverPenalty[idx] + (3.5f - d) * 1.1f);
                        }
                    }
                }
            }
        }
    }

    private void AddRoutedOrSplineRiver(
        Vector2 a,
        Vector2 b,
        float startWidth,
        float endWidth,
        float warpAmp,
        int salt,
        List<MedievalWorldGenZone> baseObstacles,
        List<MedievalRiverSegment> target,
        bool allowEndpointsInsideObstacle)
    {
        var minW = MathF.Max(RiverMinWidth, MathF.Min(startWidth, endWidth));
        var maxW = MathF.Max(minW, MathF.Max(startWidth, endWidth));

        if (baseObstacles.Count > 0)
        {
            var pad = maxW * 0.5f + RiverBeachMaxTiles + 1.5f;
            var padded = BuildObstacleList(pad);
            var cellSize = Math.Clamp(IslandRadius / 48f, 8f, 20f);
            var halfExtent = IslandRadius + cellSize;
            var gridDim = Math.Clamp((int) MathF.Ceiling((halfExtent * 2f) / cellSize), 16, 128);
            var gridOrigin = WorldOrigin - new Vector2(halfExtent, halfExtent);
            var blocked = BuildBlockedGrid(gridOrigin, cellSize, gridDim, padded);
            var emptyPenalty = Array.Empty<float>();

            var path = FindCoarseRiverPath(
                a, b, gridOrigin, cellSize, gridDim,
                blocked, emptyPenalty, padded,
                salt, allowEndpointsInsideObstacle, forbidOcean: false);

            if (path != null && path.Count >= 2)
            {
                var smoothed = SmoothRiverPath(path, allowEndpointsInsideObstacle ? baseObstacles : padded, iterations: 2, keepOnLand: false);
                EmitRiverPolyline(smoothed, startWidth, endWidth, useNoiseWidth: false, wobbleAmp: MathF.Min(warpAmp, cellSize * 0.3f), salt, allowEndpointsInsideObstacle ? baseObstacles : padded, target, keepOnLand: false);
                return;
            }
        }

        AddRiverSpline(a, b, startWidth, endWidth, warpAmp, salt, target);
    }

    private bool[] BuildBlockedGrid(Vector2 gridOrigin, float cellSize, int gridDim, List<MedievalWorldGenZone> obstacles)
    {
        var blocked = new bool[gridDim * gridDim];
        if (obstacles.Count == 0)
            return blocked;

        for (var gy = 0; gy < gridDim; gy++)
        {
            var minY = gridOrigin.Y + gy * cellSize;
            var maxY = minY + cellSize;
            var row = gy * gridDim;
            for (var gx = 0; gx < gridDim; gx++)
            {
                var minX = gridOrigin.X + gx * cellSize;
                var cellBox = new Box2(minX, minY, minX + cellSize, maxY);
                for (var oi = 0; oi < obstacles.Count; oi++)
                {
                    if (obstacles[oi].Intersects(cellBox))
                    {
                        blocked[row + gx] = true;
                        break;
                    }
                }
            }
        }

        return blocked;
    }

    private List<Vector2>? FindCoarseRiverPath(
        Vector2 startPos,
        Vector2 goalPos,
        Vector2 gridOrigin,
        float cellSize,
        int gridDim,
        bool[] blocked,
        float[] nearRiverPenalty,
        List<MedievalWorldGenZone> obstacles,
        int salt,
        bool allowEndpointsInsideBlocked,
        bool forbidOcean)
    {
        var sx = Math.Clamp((int) MathF.Floor((startPos.X - gridOrigin.X) / cellSize), 0, gridDim - 1);
        var sy = Math.Clamp((int) MathF.Floor((startPos.Y - gridOrigin.Y) / cellSize), 0, gridDim - 1);
        var gx = Math.Clamp((int) MathF.Floor((goalPos.X - gridOrigin.X) / cellSize), 0, gridDim - 1);
        var gy = Math.Clamp((int) MathF.Floor((goalPos.Y - gridOrigin.Y) / cellSize), 0, gridDim - 1);

        var startIdx = sy * gridDim + sx;
        var goalIdx = gy * gridDim + gx;
        if (startIdx == goalIdx)
            return new List<Vector2> { startPos, goalPos };

        if (!allowEndpointsInsideBlocked && (blocked[startIdx] || blocked[goalIdx]))
            return null;

        var total = gridDim * gridDim;
        var gScore = new float[total];
        Array.Fill(gScore, float.PositiveInfinity);
        var parent = new int[total];
        Array.Fill(parent, -1);
        var closed = new bool[total];

        var open = new PriorityQueue<int, float>();
        gScore[startIdx] = 0f;
        open.Enqueue(startIdx, Heuristic(sx, sy, gx, gy));

        ReadOnlySpan<int> dxs = [-1, 0, 1, -1, 1, -1, 0, 1];
        ReadOnlySpan<int> dys = [-1, -1, -1, 0, 0, 1, 1, 1];
        ReadOnlySpan<float> stepCosts = [1.4142f, 1f, 1.4142f, 1f, 1f, 1.4142f, 1f, 1.4142f];

        var maxRadiusSq = (IslandRadius + cellSize) * (IslandRadius + cellSize);
        var hasPenalty = nearRiverPenalty.Length == total;
        var saltOffX = salt * 13.7f;
        var saltOffY = salt * 9.3f;
        var found = false;

        while (open.Count > 0)
        {
            var cur = open.Dequeue();
            if (closed[cur])
                continue;
            closed[cur] = true;

            if (cur == goalIdx)
            {
                found = true;
                break;
            }

            var cx = cur % gridDim;
            var cy = cur / gridDim;
            var curG = gScore[cur];

            for (var di = 0; di < 8; di++)
            {
                var nx = cx + dxs[di];
                var ny = cy + dys[di];
                if (nx < 0 || nx >= gridDim || ny < 0 || ny >= gridDim)
                    continue;

                var nIdx = ny * gridDim + nx;
                if (closed[nIdx])
                    continue;

                var isNearEndpoint = allowEndpointsInsideBlocked &&
                    (Math.Max(Math.Abs(nx - sx), Math.Abs(ny - sy)) <= 1 || Math.Max(Math.Abs(nx - gx), Math.Abs(ny - gy)) <= 1);
                if (blocked[nIdx] && !isNearEndpoint)
                    continue;

                var wx = gridOrigin.X + (nx + 0.5f) * cellSize;
                var wy = gridOrigin.Y + (ny + 0.5f) * cellSize;
                var relX = wx - WorldOrigin.X;
                var relY = wy - WorldOrigin.Y;
                var distOriginSq = relX * relX + relY * relY;
                if (distOriginSq > maxRadiusSq)
                    continue;

                var meander01 = _riverMeanderNoise.GetNoise(relX + saltOffX, relY - saltOffY) * 0.5f + 0.5f;
                var elevPenalty = Math.Clamp(_elevationNoise.GetNoise(relX, relY), 0f, 1f);
                if (ImageMaps?.HasHeightmap == true && Config.HeightmapBlend > 0f)
                {
                    var imgElev = Math.Clamp((ImageMaps.SampleHeightmap01(new Vector2(relX, relY), _maxLandRadius) * 2f - 1f) * 1.15f, 0f, 1f);
                    elevPenalty = elevPenalty + (imgElev - elevPenalty) * Math.Clamp(Config.HeightmapBlend, 0f, 1f);
                }

                // Emphasize curving low-cost valleys so rivers bend naturally instead of bee-lining straight.
                var valleyCost = meander01 * meander01 * (1.5f + 8.0f * RiverMeanderStrength);
                var cost = stepCosts[di] * (1.0f + valleyCost + 4.5f * elevPenalty);

                if (hasPenalty)
                    cost += nearRiverPenalty[nIdx];

                // Keep middle of ocean-to-ocean rivers strictly on actual land (not just inside IslandRadius circle).
                // Hard-block open ocean cells for procedural rivers so high nearRiverPenalty at large river counts
                // can never push a river out into the sea around bays or custom continentMask coastlines.
                var mouthCells = Math.Max(1, (int) MathF.Ceiling((MaxOuterWaterBand + 6f) / MathF.Max(1f, cellSize)));
                var distToStart = Math.Max(Math.Abs(nx - sx), Math.Abs(ny - sy));
                var distToGoal = Math.Max(Math.Abs(nx - gx), Math.Abs(ny - gy));
                if (distToStart > mouthCells && distToGoal > mouthCells)
                {
                    var (coastDist, cont) = ComputeCoastAndContinentalness(new Vector2i((int) MathF.Floor(wx), (int) MathF.Floor(wy)));
                    if (cont < 0f)
                    {
                        if (forbidOcean)
                            continue;
                        cost += 60f;
                    }
                    else if (coastDist < cellSize * 2.0f)
                    {
                        cost += 12f;
                    }
                    else if (distOriginSq > (_maxLandRadius - 6f) * (_maxLandRadius - 6f))
                    {
                        cost += 7.5f;
                    }
                }

                var tentativeG = curG + cost;
                if (tentativeG >= gScore[nIdx])
                    continue;

                gScore[nIdx] = tentativeG;
                parent[nIdx] = cur;
                open.Enqueue(nIdx, tentativeG + Heuristic(nx, ny, gx, gy) * 0.62f);
            }
        }

        if (!found)
            return null;

        var result = new List<Vector2>();
        var trace = goalIdx;
        while (trace != -1)
        {
            var tx = trace % gridDim;
            var ty = trace / gridDim;
            result.Add(new Vector2(gridOrigin.X + (tx + 0.5f) * cellSize, gridOrigin.Y + (ty + 0.5f) * cellSize));
            trace = parent[trace];
        }

        result.Reverse();
        result[0] = startPos;
        result[^1] = goalPos;
        return result;

        static float Heuristic(int x0, int y0, int x1, int y1)
        {
            var dx = x1 - x0;
            var dy = y1 - y0;
            return MathF.Sqrt(dx * dx + dy * dy);
        }
    }

    private List<Vector2> SmoothRiverPath(List<Vector2> raw, List<MedievalWorldGenZone> obstacles, int iterations, bool keepOnLand)
    {
        var current = raw;
        for (var iter = 0; iter < iterations; iter++)
        {
            if (current.Count < 3)
                break;

            var next = new List<Vector2>(current.Count * 2) { current[0] };
            for (var i = 0; i < current.Count - 1; i++)
            {
                var p0 = current[i];
                var p1 = current[i + 1];
                var q = Vector2.Lerp(p0, p1, 0.25f);
                var r = Vector2.Lerp(p0, p1, 0.75f);
                var interior = keepOnLand && i > 0 && i < current.Count - 2;

                var qBad = IsInsideAnyZone(q, obstacles) || (interior && IsOceanAt(q));
                next.Add(qBad ? p0 : q);
                if (i < current.Count - 2)
                {
                    var rBad = IsInsideAnyZone(r, obstacles) || (interior && IsOceanAt(r));
                    next.Add(rBad ? p1 : r);
                }
            }

            next.Add(current[^1]);
            current = next;
        }

        return current;
    }

    private bool IsOceanAt(Vector2 worldPos)
    {
        var tile = new Vector2i((int) MathF.Floor(worldPos.X), (int) MathF.Floor(worldPos.Y));
        return ComputeCoastAndContinentalness(tile).Cont < 0f;
    }

    private void EmitRiverPolyline(
        List<Vector2> path,
        float startWidth,
        float endWidth,
        bool useNoiseWidth,
        float wobbleAmp,
        int salt,
        List<MedievalWorldGenZone> obstacles,
        List<MedievalRiverSegment> target,
        bool keepOnLand)
    {
        if (path.Count < 2)
            return;

        var minHalf = MathF.Max(2.05f, RiverMinWidth * 0.5f);
        var phase1 = Hash01(Seed, salt, 1, 751) * MathF.Tau;
        var phase2 = Hash01(Seed, salt, 2, 757) * MathF.Tau;
        var cycles1 = 2.2f + Hash01(Seed, salt, 3, 761) * 1.6f;
        var cycles2 = 4.6f + Hash01(Seed, salt, 4, 769) * 2.4f;

        // Compute smooth lateral meandering offsets while keeping both endpoints anchored and avoiding obstacles.
        var displaced = new Vector2[path.Count];
        displaced[0] = path[0];
        displaced[^1] = path[^1];

        for (var i = 1; i < path.Count - 1; i++)
        {
            var t = (float) i / (path.Count - 1);
            var pt = path[i];

            if (wobbleAmp > 0.2f)
            {
                // Smoothed local tangent avoids sharp spikes along curved A* polylines.
                var prevIdx = Math.Max(0, i - 2);
                var nextIdx = Math.Min(path.Count - 1, i + 2);
                var tangent = path[nextIdx] - path[prevIdx];
                var len = tangent.Length();
                if (len > 0.01f)
                {
                    var perp = new Vector2(-tangent.Y / len, tangent.X / len);
                    var envelope = MathF.Pow(MathF.Sin(t * MathF.PI), 0.5f);
                    var sWave = MathF.Sin(t * MathF.Tau * cycles1 + phase1) * 0.62f
                                + MathF.Sin(t * MathF.Tau * cycles2 + phase2) * 0.23f;
                    var fbm = _riverMeanderNoise.GetNoise(pt.X * 1.6f + salt * 0.51f, pt.Y * 1.6f - salt * 0.43f) * 0.45f;
                    var desiredOffset = (sWave + fbm) * wobbleAmp * envelope;

                    // Gently taper displacement down if nearing a static chunk/POI exclusion box or open sea.
                    var mustStayOnLand = keepOnLand && t > 0.03f && t < 0.97f;
                    var chosen = pt;
                    ReadOnlySpan<float> scales = [1f, 0.7f, 0.45f, 0.25f, 0f];
                    for (var si = 0; si < scales.Length; si++)
                    {
                        var candidate = pt + perp * (desiredOffset * scales[si]);
                        if (IsInsideAnyZone(candidate, obstacles))
                            continue;
                        if (mustStayOnLand && scales[si] > 0f)
                        {
                            var cTile = new Vector2i((int) MathF.Floor(candidate.X), (int) MathF.Floor(candidate.Y));
                            var (cd, cont) = ComputeCoastAndContinentalness(cTile);
                            if (cont < 0f || cd < 6f)
                                continue;
                            var mid = Vector2.Lerp(displaced[i - 1], candidate, 0.5f);
                            if (IsOceanAt(mid))
                                continue;
                        }

                        chosen = candidate;
                        break;
                    }

                    pt = chosen;
                }
            }

            displaced[i] = pt;
        }

        // One light averaging pass rounds off any transition near static obstacle boundaries.
        for (var i = 1; i < displaced.Length - 1; i++)
        {
            var t = (float) i / (displaced.Length - 1);
            var avg = displaced[i - 1] * 0.2f + displaced[i] * 0.6f + displaced[i + 1] * 0.2f;
            if (IsInsideAnyZone(avg, obstacles))
                continue;
            if (keepOnLand && t > 0.08f && t < 0.92f)
            {
                var cTile = new Vector2i((int) MathF.Floor(avg.X), (int) MathF.Floor(avg.Y));
                if (ComputeCoastAndContinentalness(cTile).Cont < 0f)
                    continue;
            }
            displaced[i] = avg;
        }

        var prev = displaced[0];
        var prevWidth = SampleRiverWidth(prev, 0f, startWidth, endWidth, useNoiseWidth, salt);
        var prevHalf = MathF.Max(minHalf, prevWidth * 0.5f);

        for (var i = 1; i < displaced.Length; i++)
        {
            var t = (float) i / (displaced.Length - 1);
            var pt = displaced[i];
            var nextWidth = SampleRiverWidth(pt, t, startWidth, endWidth, useNoiseWidth, salt);
            var nextHalf = MathF.Max(minHalf, nextWidth * 0.5f);

            var pad = MathF.Max(prevHalf, nextHalf) + 1.5f;
            var min = Vector2.Min(prev, pt) - new Vector2(pad, pad);
            var max = Vector2.Max(prev, pt) + new Vector2(pad, pad);
            target.Add(new MedievalRiverSegment(prev, pt, prevHalf, nextHalf, new Box2(min, max)));

            prev = pt;
            prevHalf = nextHalf;
        }
    }

    private float SampleRiverWidth(Vector2 pt, float t, float startWidth, float endWidth, bool useNoiseWidth, int salt)
    {
        if (!useNoiseWidth)
            return MathF.Max(RiverMinWidth, startWidth + (endWidth - startWidth) * t);

        var rel = pt - WorldOrigin;
        var n01 = Math.Clamp(_roadWarpNoise.GetNoise(rel.X * 0.35f + salt * 11.3f, rel.Y * 0.35f - salt * 7.1f) * 0.5f + 0.5f, 0f, 1f);
        // Slightly widen near ocean mouths for natural estuaries.
        var mouthBoost = MathF.Pow(MathF.Abs(t * 2f - 1f), 3f) * 0.28f;
        var factor = Math.Clamp(n01 + mouthBoost, 0f, 1f);
        return MathF.Max(RiverMinWidth, RiverMinWidth + (RiverMaxWidth - RiverMinWidth) * factor);
    }

    private static float NormalizeAngle(float angle)
    {
        angle %= MathF.Tau;
        if (angle < 0f)
            angle += MathF.Tau;
        return angle;
    }

    private static bool IsAngleTooClose(float angle, List<float> existing, float minDiff)
    {
        for (var i = 0; i < existing.Count; i++)
        {
            var diff = MathF.Abs(angle - existing[i]);
            if (diff > MathF.PI)
                diff = MathF.Tau - diff;
            if (diff < minDiff)
                return true;
        }

        return false;
    }

    private void AddRiverSpline(
        Vector2 a,
        Vector2 b,
        float startWidth,
        float endWidth,
        float warpAmp,
        int salt,
        List<MedievalRiverSegment> target)
    {
        var dist = Vector2.Distance(a, b);
        if (dist < 0.5f)
            return;

        var minHalf = MathF.Max(2.05f, RiverMinWidth * 0.5f);
        var dir = (b - a) / dist;
        var perp = new Vector2(-dir.Y, dir.X);
        var steps = Math.Max(4, (int) MathF.Ceiling(dist / 16f));

        var prev = a;
        var prevHalf = MathF.Max(minHalf, startWidth * 0.5f);

        for (var s = 1; s <= steps; s++)
        {
            var t = (float) s / steps;
            var basePt = Vector2.Lerp(a, b, t);
            var envelope = MathF.Sin(t * MathF.PI);
            var wobble = _roadWarpNoise.GetNoise(basePt.X + salt * 0.17f, basePt.Y - salt * 0.13f) * warpAmp * envelope;
            var next = s == steps ? b : basePt + perp * wobble;
            var nextHalf = MathF.Max(minHalf, (startWidth + (endWidth - startWidth) * t) * 0.5f);

            var pad = MathF.Max(prevHalf, nextHalf) + 1.5f;
            var min = Vector2.Min(prev, next) - new Vector2(pad, pad);
            var max = Vector2.Max(prev, next) + new Vector2(pad, pad);
            target.Add(new MedievalRiverSegment(prev, next, prevHalf, nextHalf, new Box2(min, max)));

            prev = next;
            prevHalf = nextHalf;
        }
    }

    private void CaptureProceduralRiversIntoEnd(MedievalRiverNodeData endNode, int salt, List<MedievalWorldGenZone> obstacles)
    {
        var captureSq = endNode.CaptureRadius * endNode.CaptureRadius;
        for (var gi = 0; gi < _procRiverGroups.Count; gi++)
        {
            var group = _procRiverGroups[gi];
            var bestDistSq = float.MaxValue;
            var bestPt = Vector2.Zero;

            for (var si = 0; si < group.Count; si++)
            {
                var seg = group[si];
                var ab = seg.End - seg.Start;
                var lenSq = ab.LengthSquared();
                var t = lenSq <= 0.0001f ? 0f : Math.Clamp(Vector2.Dot(endNode.Position - seg.Start, ab) / lenSq, 0f, 1f);
                var proj = seg.Start + ab * t;
                var dSq = Vector2.DistanceSquared(endNode.Position, proj);
                if (dSq <= captureSq && dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPt = proj;
                }
            }

            if (bestDistSq >= float.MaxValue || bestDistSq < 9f)
                continue;

            var tribWidth = MathF.Max(RiverMinWidth, endNode.Width * 0.8f);
            AddRoutedOrSplineRiver(
                bestPt, endNode.Position, tribWidth, MathF.Max(RiverMinWidth, endNode.Width),
                MathF.Min(8f, endNode.WarpAmplitude), salt + gi * 19,
                obstacles, _authoredRiverSegments, allowEndpointsInsideObstacle: true);
            CapturedTributaryCount++;
        }
    }

    #endregion

    #region Terrain Sampling & Region Generation

    public MedievalWorldGenTerrainSample SampleTile(Vector2i tileIndices)
    {
        return SampleTileCore(
            tileIndices, _roadSegments, _bridges, _riverSegments, _riverExclusionZoneShapes,
            precomputedCoastDist: null, precomputedCont: null,
            haloGrid: null, coastHaloPad: 0, coastHaloWidth: 0,
            riverHalo: null, riverHaloPad: 0, riverHaloWidth: 0,
            lx: 0, ly: 0, skipHaloDistanceCheck: false);
    }

    private enum CoastalLayer : byte
    {
        None = 0,
        DryBeach = 1,
        ShallowRiver = 2,
        DeepSeabed = 3,
        ShallowsWater = 4,
        ShallowsEmpty = 5,
        DeepOcean = 6
    }

    private enum RiverDepth : byte
    {
        None = 0,
        Shallow = 1,
        Deep = 2
    }

    // Bitflags stored in unified waterHalo grid (covers procedural, anchored, and painted water obstacles: rivers & lakes):
    private const byte WaterMaskIsLand = 1 << 0;
    private const byte WaterMaskIsRiver = 1 << 1;

    private enum WaterMaskTarget : byte
    {
        LandBank = 0,
        RiverLand = 1
    }

    private static bool MatchesWaterTarget(byte cell, WaterMaskTarget target)
    {
        return target switch
        {
            WaterMaskTarget.LandBank => (cell & WaterMaskIsLand) != 0 && (cell & WaterMaskIsRiver) == 0,
            _ => (cell & WaterMaskIsLand) != 0 && (cell & WaterMaskIsRiver) != 0
        };
    }

    private byte EvaluateWaterMaskCell(
        Vector2i tileIndices,
        float cont,
        IReadOnlyList<MedievalRiverSegment> riverSegments,
        IReadOnlyList<MedievalWorldGenZone> exclusionZones)
    {
        byte mask = 0;
        if (cont >= 0f)
            mask |= WaterMaskIsLand;

        if (IsRiverChannelAt(tileIndices, riverSegments))
            mask |= WaterMaskIsRiver;

        return mask;
    }

    private bool IsPaintedRiverAt(Vector2i tileIndices)
    {
        if (!Config.RiverMaskEnabled || ImageMaps?.HasRiverMask != true)
            return false;

        var rel = new Vector2(tileIndices.X + 0.5f, tileIndices.Y + 0.5f) - WorldOrigin;
        var thr = Math.Clamp(Config.RiverMaskThreshold, 0.05f, 0.95f);
        return ImageMaps.SampleRiverMask01(rel, _maxLandRadius) >= thr;
    }

    private bool IsRiverChannelAt(
        Vector2i tileIndices,
        IReadOnlyList<MedievalRiverSegment> riverSegments)
    {
        if (IsPaintedRiverAt(tileIndices))
            return true;
        if (riverSegments.Count == 0)
            return false;

        var worldPos = new Vector2(tileIndices.X + 0.5f, tileIndices.Y + 0.5f);
        return IsInsideRiverSegment(worldPos, riverSegments);
    }

    private MedievalWorldGenTerrainSample SampleTileCore(
        Vector2i tileIndices,
        IReadOnlyList<MedievalRoadSegment> roadSegments,
        IReadOnlyList<MedievalBridgePlacement> bridges,
        IReadOnlyList<MedievalRiverSegment> riverSegments,
        IReadOnlyList<MedievalWorldGenZone> exclusionZones,
        float? precomputedCoastDist,
        float? precomputedCont,
        float[]? haloGrid,
        int coastHaloPad,
        int coastHaloWidth,
        byte[]? riverHalo,
        int riverHaloPad,
        int riverHaloWidth,
        int lx,
        int ly,
        bool skipHaloDistanceCheck)
    {
        var worldPos = new Vector2(tileIndices.X + 0.5f, tileIndices.Y + 0.5f);
        var rel = worldPos - WorldOrigin;

        float coastDistance;
        float continentalness;
        if (precomputedCoastDist.HasValue && precomputedCont.HasValue)
        {
            coastDistance = precomputedCoastDist.Value;
            continentalness = precomputedCont.Value;
        }
        else
        {
            (coastDistance, continentalness) = ComputeCoastAndContinentalness(tileIndices);
        }

        if (rel.LengthSquared() > (IslandRadius + 2f) * (IslandRadius + 2f))
        {
            var deepProto = GetBiomeProto(MedievalWorldGenBiome.DeepOcean);
            return new MedievalWorldGenTerrainSample(
                continentalness, -1.5f, 0f, 0f, 0f, coastDistance,
                IsWater: true, IsRiver: false, IsRoad: false, IsBridge: false,
                MedievalTemperatureBand.Normal, MedievalWorldGenBiome.DeepOcean,
                deepProto?.Tile ?? "Space", deepProto?.WaterEntity);
        }

        // Voronoi region center enforces BiomeMinSizeTiles..BiomeMaxSizeTiles with configurable border diffusion.
        var regionRel = SampleVoronoiBiomeCenter(rel, tileIndices);
        var elevNoise = _elevationNoise.GetNoise(rel.X, rel.Y);
        var elevation = Math.Clamp(continentalness * 0.55f + elevNoise * 0.45f, -1.5f, 1.5f);
        if (ImageMaps?.HasHeightmap == true && Config.HeightmapBlend > 0f)
        {
            var h01 = ImageMaps.SampleHeightmap01(rel, _maxLandRadius);
            var imgElev = (h01 * 2f - 1f) * 1.15f;
            var targetElev = continentalness >= 0f
                ? MathF.Max(-0.35f, imgElev)
                : MathF.Min(-0.15f, continentalness * 0.8f);
            var blend = Math.Clamp(Config.HeightmapBlend, 0f, 1f);
            elevation = Math.Clamp(elevation + (targetElev - elevation) * blend, -1.5f, 1.5f);
        }

        var temperature = _temperatureNoise.GetNoise(regionRel.X, regionRel.Y);
        var humidity = _humidityNoise.GetNoise(regionRel.X, regionRel.Y);
        var tempBand = ClassifyTemperatureBand(temperature);

        MedievalWorldGenBiome? paintedBiome = null;
        if (Config.BiomeMapEnabled && ImageMaps?.HasBiomeMap == true &&
            ImageMaps.TrySampleBiome(
                rel, _maxLandRadius, tileIndices, Seed,
                BiomeDiffusionRadiusTiles, BiomeDiffusionStrength, _biomeDiffusionNoise,
                out var pb))
        {
            paintedBiome = pb;
            // Derive climate band from painted biome so cold zones automatically get rocky beaches (FloorCave).
            tempBand = MedievalWorldGenImageMaps.DeriveTemperatureBand(pb);
        }

        var riverRidge = 1f - MathF.Abs(_riverNoise.GetNoise(rel.X, rel.Y));

        var bandNoise01 = Math.Clamp(_coastBandNoise.GetNoise(rel.X, rel.Y) * 0.5f + 0.5f, 0f, 1f);
        // Lower-frequency noise for shallow depth bands prevents checkerboard 1-tile jumps along diagonal banks.
        var depthNoise01 = Math.Clamp(_coastBandNoise.GetNoise(rel.X * 0.35f, rel.Y * 0.35f) * 0.5f + 0.5f, 0f, 1f);
        var localBeachWidth = BeachMinTiles + (int) MathF.Round((BeachMaxTiles - BeachMinTiles) * bandNoise01);
        var localSandWaterWidth = CoastSandWaterMinTiles + (int) MathF.Round((CoastSandWaterMaxTiles - CoastSandWaterMinTiles) * bandNoise01);
        var localRiverBeachWidth = RiverBeachMinTiles + (int) MathF.Round((RiverBeachMaxTiles - RiverBeachMinTiles) * bandNoise01);
        var localRiverShallowWidth = RiverShallowMinTiles + (int) MathF.Round((RiverShallowMaxTiles - RiverShallowMinTiles) * depthNoise01);

        var coastalLayer = CoastalLayer.None;

        if (continentalness < 0f)
        {
            var distToLandSq = haloGrid != null
                ? FindNearestMaskDistSqCached(haloGrid, coastHaloPad, coastHaloWidth, lx, ly, targetIsLand: true, MaxOuterWaterBand)
                : FindNearestMaskDistSqDirect(tileIndices, targetIsLand: true, MaxOuterWaterBand, coastDistance);

            var shallowEnd = localSandWaterWidth;
            var deepSeabedEnd = shallowEnd + CoastDeepSeabedTiles;
            var shallowsWaterEnd = deepSeabedEnd + CoastShallowsWaterTiles;
            var shallowsEmptyEnd = shallowsWaterEnd + CoastShallowsEmptyTiles;

            if (localSandWaterWidth > 0 && distToLandSq <= shallowEnd * shallowEnd)
                coastalLayer = CoastalLayer.ShallowRiver;
            else if (CoastDeepSeabedTiles > 0 && distToLandSq <= deepSeabedEnd * deepSeabedEnd)
                coastalLayer = CoastalLayer.DeepSeabed;
            else if (CoastShallowsWaterTiles > 0 && distToLandSq <= shallowsWaterEnd * shallowsWaterEnd)
                coastalLayer = CoastalLayer.ShallowsWater;
            else if (CoastShallowsEmptyTiles > 0 && distToLandSq <= shallowsEmptyEnd * shallowsEmptyEnd)
                coastalLayer = CoastalLayer.ShallowsEmpty;
            else
                coastalLayer = CoastalLayer.DeepOcean;
        }
        else if (!skipHaloDistanceCheck && BeachMaxTiles > 0)
        {
            var distToSeaSq = haloGrid != null
                ? FindNearestMaskDistSqCached(haloGrid, coastHaloPad, coastHaloWidth, lx, ly, targetIsLand: false, BeachMaxTiles)
                : FindNearestMaskDistSqDirect(tileIndices, targetIsLand: false, BeachMaxTiles, coastDistance);

            if (localBeachWidth > 0 && distToSeaSq <= localBeachWidth * localBeachWidth)
                coastalLayer = CoastalLayer.DryBeach;
        }

        var excludedFromProcWater = IsInsideAnyZone(worldPos, exclusionZones);
        bool isRiverChannel;
        if (riverHalo != null)
        {
            var rv = riverHalo[(ly + riverHaloPad) * riverHaloWidth + (lx + riverHaloPad)];
            isRiverChannel = (rv & WaterMaskIsRiver) != 0;
        }
        else
        {
            isRiverChannel = IsRiverChannelAt(tileIndices, riverSegments);
        }

        var isRiver = false;
        var isRiverBeach = false;
        var isRiverCoastExit = false;
        var riverDepth = RiverDepth.None;
        var isRoad = false;
        var isBridge = false;

        var hasAnyWaterMask = riverSegments.Count > 0 || (Config.RiverMaskEnabled && ImageMaps?.HasRiverMask == true);
        if (coastalLayer == CoastalLayer.None)
        {
            if (isRiverChannel)
            {
                isRiver = true;
                riverDepth = ComputeWaterDepth(
                    tileIndices, riverHalo, riverHaloPad, riverHaloWidth, lx, ly,
                    localRiverShallowWidth, RiverShallowMaxTiles, riverSegments, exclusionZones);
            }
            else if (RiverBeachMaxTiles > 0 && hasAnyWaterMask && localRiverBeachWidth > 0)
            {
                var distToRiverSq = riverHalo != null
                    ? FindNearestWaterTargetDistSqCached(riverHalo, riverHaloPad, riverHaloWidth, lx, ly, WaterMaskTarget.RiverLand, RiverBeachMaxTiles)
                    : FindNearestWaterMaskDistSqDirect(tileIndices, WaterMaskTarget.RiverLand, RiverBeachMaxTiles, riverSegments, exclusionZones);

                if (distToRiverSq <= localRiverBeachWidth * localRiverBeachWidth)
                    isRiverBeach = true;
            }
        }
        else if (coastalLayer is CoastalLayer.DryBeach or CoastalLayer.ShallowRiver or CoastalLayer.DeepSeabed or CoastalLayer.ShallowsWater && isRiverChannel)
        {
            isRiver = true;
            isRiverCoastExit = true;
            if (coastalLayer is CoastalLayer.DryBeach or CoastalLayer.ShallowRiver)
            {
                riverDepth = ComputeWaterDepth(
                    tileIndices, riverHalo, riverHaloPad, riverHaloWidth, lx, ly,
                    localRiverShallowWidth, RiverShallowMaxTiles, riverSegments, exclusionZones);
            }
            else
            {
                riverDepth = RiverDepth.Deep;
            }
        }

        var isWater = coastalLayer is CoastalLayer.ShallowRiver or CoastalLayer.DeepSeabed or CoastalLayer.ShallowsWater or CoastalLayer.ShallowsEmpty or CoastalLayer.DeepOcean
                      || isRiver;

        var isColdCoast = tempBand is MedievalTemperatureBand.VeryCold or MedievalTemperatureBand.Cold;
        var beachBiomeType = isColdCoast ? MedievalWorldGenBiome.RockyBeach : MedievalWorldGenBiome.Beach;

        MedievalWorldGenBiome biome;
        if (coastalLayer == CoastalLayer.DeepOcean)
            biome = MedievalWorldGenBiome.DeepOcean;
        else if (isRiver)
            biome = MedievalWorldGenBiome.River;
        else if (coastalLayer != CoastalLayer.None || isRiverBeach)
            biome = beachBiomeType;
        else if (paintedBiome.HasValue)
            biome = paintedBiome.Value;
        else
            biome = PickLandBiome(tempBand, elevation, humidity);

        // Clean straight rectangular bridges win over water/river/coast; roads only paint dry land.
        var distToRoad = float.MaxValue;
        var paintedRoadEdge = false;
        var bridgeKind = MedievalBridgeKind.Wood;
        if (Config.EnableBridges && bridges.Count > 0 && TryGetBridgeAtTile(tileIndices, bridges, out bridgeKind))
        {
            isBridge = true;
            isRoad = true;
            isWater = false;
        }
        else if (!isWater && Config.EnableRoads && coastalLayer is not (CoastalLayer.DeepOcean or CoastalLayer.ShallowsEmpty) && roadSegments.Count > 0)
        {
            distToRoad = DistanceToRoadWithKind(worldPos, roadSegments, out bridgeKind);
            if (distToRoad <= Config.RoadWidth * 0.5f)
                isRoad = true;
        }

        // Manual painted RoadMask layer (with optional automatic bridges across painted/procedural rivers & lakes).
        byte paintedRoadTypeId = 0;
        if (!isBridge && !isRoad && Config.RoadMaskEnabled && ImageMaps?.HasRoadMask == true && coastalLayer != CoastalLayer.DeepOcean)
        {
            var rThr = Math.Clamp(Config.RoadMaskThreshold, 0.05f, 0.95f);
            var rVal = ImageMaps.SampleRoadMask01(rel, _maxLandRadius);
            if (rVal >= rThr)
            {
                if (isWater && Config.PaintedRoadAutoBridges && coastalLayer != CoastalLayer.ShallowsEmpty)
                {
                    isBridge = true;
                    isRoad = true;
                    isWater = false;
                    // Assign ONE coherent material (Wood or Stone) per connected painted bridge crossing.
                    bridgeKind = ResolvePaintedBridgeKind(tileIndices);
                }
                else if (!isWater && coastalLayer != CoastalLayer.ShallowsEmpty)
                {
                    isRoad = true;
                    ImageMaps.TrySampleRoadTypeRaw(rel, _maxLandRadius, out paintedRoadTypeId);
                    paintedRoadEdge = rVal < rThr + 0.14f && Hash01(Seed, tileIndices.X, tileIndices.Y, 9) > 0.55f;
                }
            }
        }

        string tileId;
        string? waterEntity = null;

        if (isBridge)
        {
            tileId = bridgeKind == MedievalBridgeKind.Stone ? Config.StoneBridgeTile : Config.WoodBridgeTile;
        }
        else if (isRoad)
        {
            var isEdge = distToRoad < float.MaxValue
                ? (distToRoad > Config.RoadWidth * 0.38f && Hash01(Seed, tileIndices.X, tileIndices.Y, 9) > 0.55f)
                : paintedRoadEdge;
            if (paintedRoadTypeId != 0 && _roadTypeByByte.TryGetValue(paintedRoadTypeId, out var rt))
            {
                var baseTile = string.IsNullOrWhiteSpace(rt.Tile) ? Config.RoadTile : rt.Tile;
                var edgeTile = string.IsNullOrWhiteSpace(rt.EdgeTile) ? baseTile : rt.EdgeTile;
                tileId = isEdge ? edgeTile : baseTile;
            }
            else
            {
                tileId = isEdge ? Config.RoadEdgeTile : Config.RoadTile;
            }
        }
        else if (isRiverCoastExit)
        {
            var rp = GetBiomeProto(MedievalWorldGenBiome.River);
            var bp = GetBiomeProto(beachBiomeType);
            var layers = bp?.BeachLayers;
            var deepWater = layers?.DeepWaterEntity ?? rp?.DeepWaterEntity ?? "MedievalWaterDeepDarkEntity";
            var deepTile = rp?.DeepWaterTile ?? layers?.DeepWaterTile ?? "InvisibleFloorSpace";

            if (coastalLayer is CoastalLayer.DryBeach or CoastalLayer.ShallowRiver && riverDepth == RiverDepth.Shallow)
            {
                // Shallow river edge continues through DryBeach and meets the continent's shallow strip smoothly.
                tileId = layers?.ShallowRiverTile ?? rp?.Tile ?? "FloorDesert";
                waterEntity = layers?.ShallowRiverEntity ?? rp?.WaterEntity ?? "FloorWaterEntity";
            }
            else if (coastalLayer == CoastalLayer.ShallowsWater)
            {
                tileId = layers?.ShallowsWaterTile ?? "InvisibleFloorSpace";
                waterEntity = layers?.ShallowsWaterEntity ?? deepWater;
            }
            else
            {
                // Deep water always sits over InvisibleFloorSpace.
                tileId = deepTile;
                waterEntity = deepWater;
            }
        }
        else if (isRiver)
        {
            var rp = GetBiomeProto(MedievalWorldGenBiome.River);
            if (riverDepth == RiverDepth.Shallow)
            {
                tileId = rp?.Tile ?? "FloorDesert";
                waterEntity = rp?.WaterEntity ?? "FloorWaterEntity";
            }
            else
            {
                tileId = rp?.DeepWaterTile ?? "InvisibleFloorSpace";
                waterEntity = rp?.DeepWaterEntity ?? "MedievalWaterDeepDarkEntity";
            }
        }
        else if (coastalLayer is CoastalLayer.ShallowRiver or CoastalLayer.DeepSeabed or CoastalLayer.ShallowsWater or CoastalLayer.ShallowsEmpty)
        {
            var bp = GetBiomeProto(beachBiomeType);
            var layers = bp?.BeachLayers;
            var shallowWater = layers?.ShallowRiverEntity ?? "FloorWaterEntity";
            var deepWater = layers?.DeepWaterEntity ?? "MedievalWaterDeepDarkEntity";

            switch (coastalLayer)
            {
                case CoastalLayer.ShallowRiver:
                    // River water always sits over sand (FloorDesert).
                    tileId = layers?.ShallowRiverTile ?? "FloorDesert";
                    waterEntity = shallowWater;
                    break;
                case CoastalLayer.DeepSeabed:
                    // Deep water always sits over InvisibleFloorSpace.
                    tileId = layers?.DeepWaterTile ?? "InvisibleFloorSpace";
                    waterEntity = deepWater;
                    break;
                case CoastalLayer.ShallowsWater:
                    tileId = layers?.ShallowsWaterTile ?? "InvisibleFloorSpace";
                    waterEntity = layers?.ShallowsWaterEntity ?? deepWater;
                    break;
                default: // ShallowsEmpty (outermost edge of the continent)
                    tileId = layers?.ShallowsEmptyTile ?? "InvisibleFloorSpace";
                    waterEntity = layers?.ShallowsEmptyEntity;
                    break;
            }
        }
        else
        {
            var bp = GetBiomeProto(biome);
            if (bp != null)
            {
                tileId = SelectBiomeTile(bp, tileIndices);
                waterEntity = bp.WaterEntity;
            }
            else
            {
                tileId = biome == MedievalWorldGenBiome.DeepOcean ? "Space" : "FloorPlanetGrass";
            }
        }

        return new MedievalWorldGenTerrainSample(
            continentalness,
            elevation,
            temperature,
            humidity,
            riverRidge,
            coastDistance,
            isWater,
            isRiver,
            isRoad,
            isBridge,
            tempBand,
            biome,
            tileId,
            waterEntity,
            bridgeKind);
    }

    /// <summary>
    /// Snaps climate evaluation to domain-warped Voronoi cell centers sized by BiomeMinSizeTiles..BiomeMaxSizeTiles,
    /// then softly diffuses tiles into the nearest neighboring Voronoi biome inside BiomeDiffusionRadiusTiles.
    /// </summary>
    private Vector2 SampleVoronoiBiomeCenter(Vector2 rel, Vector2i tileIndices)
    {
        var wx = rel.X + _biomeWarpX.GetNoise(rel.X, rel.Y) * _biomeWarpAmp;
        var wy = rel.Y + _biomeWarpY.GetNoise(rel.X, rel.Y) * _biomeWarpAmp;

        var cellX = (int) MathF.Floor(wx / _biomeCellSize);
        var cellY = (int) MathF.Floor(wy / _biomeCellSize);

        var bestDistSq = float.MaxValue;
        var secondDistSq = float.MaxValue;
        var bestCenter = rel;
        var secondCenter = rel;

        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var cx = cellX + dx;
                var cy = cellY + dy;
                var jx = 0.5f + (Hash01(Seed, cx, cy, 911) - 0.5f) * 2f * _biomeCellJitter;
                var jy = 0.5f + (Hash01(Seed, cx, cy, 919) - 0.5f) * 2f * _biomeCellJitter;
                var ptX = (cx + jx) * _biomeCellSize;
                var ptY = (cy + jy) * _biomeCellSize;

                var ddx = ptX - wx;
                var ddy = ptY - wy;
                var dSq = ddx * ddx + ddy * ddy;
                if (dSq < bestDistSq)
                {
                    secondDistSq = bestDistSq;
                    secondCenter = bestCenter;
                    bestDistSq = dSq;
                    bestCenter = new Vector2(ptX, ptY);
                }
                else if (dSq < secondDistSq)
                {
                    secondDistSq = dSq;
                    secondCenter = new Vector2(ptX, ptY);
                }
            }
        }

        if (BiomeDiffusionRadiusTiles > 0f && BiomeDiffusionStrength > 0f && secondDistSq < float.MaxValue)
        {
            // Approximate perpendicular distance to the Voronoi seam between best and second-closest biome centers.
            var borderDist = (MathF.Sqrt(secondDistSq) - MathF.Sqrt(bestDistSq)) * 0.5f;
            if (borderDist < BiomeDiffusionRadiusTiles)
            {
                var edge01 = 1f - Math.Clamp(borderDist / BiomeDiffusionRadiusTiles, 0f, 1f);
                var smooth = edge01 * edge01 * (3f - 2f * edge01);
                var swapProb = 0.5f * BiomeDiffusionStrength * smooth;

                var noise01 = Math.Clamp(_biomeDiffusionNoise.GetNoise(rel.X, rel.Y) * 0.5f + 0.5f, 0f, 1f);
                var tileJitter = Hash01(Seed, tileIndices.X, tileIndices.Y, 977);
                var roll = noise01 * 0.65f + tileJitter * 0.35f;
                if (roll < swapProb)
                    return secondCenter;
            }
        }

        return bestCenter;
    }

    private MedievalTemperatureBand ClassifyTemperatureBand(float temperature)
    {
        if (temperature < Config.TempVeryColdMax)
            return MedievalTemperatureBand.VeryCold;
        if (temperature < Config.TempColdMax)
            return MedievalTemperatureBand.Cold;
        if (temperature < Config.TempNormalMax)
            return MedievalTemperatureBand.Normal;
        if (temperature < Config.TempWarmMax)
            return MedievalTemperatureBand.Warm;
        return MedievalTemperatureBand.VeryWarm;
    }

    private string SelectBiomeTile(MedievalWorldGenBiomePrototype bp, Vector2i tileIndices)
    {
        if (bp.TileVariants.Count > 0)
        {
            var total = 0f;
            for (var i = 0; i < bp.TileVariants.Count; i++)
            {
                var v = bp.TileVariants[i];
                if (!string.IsNullOrEmpty(v.Tile) && v.Chance > 0f)
                    total += v.Chance;
            }

            if (total > 0f)
            {
                var roll = Hash01(Seed, tileIndices.X, tileIndices.Y, 3);
                var acc = 0f;
                if (total <= 1f)
                {
                    for (var i = 0; i < bp.TileVariants.Count; i++)
                    {
                        var v = bp.TileVariants[i];
                        if (string.IsNullOrEmpty(v.Tile) || v.Chance <= 0f)
                            continue;
                        acc += v.Chance;
                        if (roll < acc)
                            return v.Tile;
                    }
                    return bp.Tile;
                }

                // Total > 1: normalize as relative weights so all variants stay reachable.
                var target = roll * total;
                for (var i = 0; i < bp.TileVariants.Count; i++)
                {
                    var v = bp.TileVariants[i];
                    if (string.IsNullOrEmpty(v.Tile) || v.Chance <= 0f)
                        continue;
                    acc += v.Chance;
                    if (target < acc)
                        return v.Tile;
                }
            }
        }

        if (!string.IsNullOrEmpty(bp.VariantTile) && Hash01(Seed, tileIndices.X, tileIndices.Y, 3) < bp.VariantChance)
            return bp.VariantTile;

        return bp.Tile;
    }

    private MedievalWorldGenBiome PickLandBiome(MedievalTemperatureBand tempBand, float elevation, float humidity)
    {
        switch (tempBand)
        {
            case MedievalTemperatureBand.VeryCold:
                if (elevation >= Config.MountainThreshold)
                    return MedievalWorldGenBiome.Mountain;
                if (elevation >= Config.HillsThreshold)
                    return MedievalWorldGenBiome.Tundra;
                return MedievalWorldGenBiome.Snow;

            case MedievalTemperatureBand.Cold:
                if (elevation >= Config.MountainThreshold)
                    return MedievalWorldGenBiome.Mountain;
                if (elevation >= Config.HillsThreshold)
                    return MedievalWorldGenBiome.Hills;
                return humidity > 0.05f ? MedievalWorldGenBiome.Taiga : MedievalWorldGenBiome.Tundra;

            case MedievalTemperatureBand.Normal:
                if (elevation >= Config.MountainThreshold)
                    return MedievalWorldGenBiome.Mountain;
                if (elevation >= Config.HillsThreshold)
                    return MedievalWorldGenBiome.Hills;
                if (humidity > 0.35f && elevation < 0.18f)
                    return MedievalWorldGenBiome.Swamp;
                return humidity > 0.08f ? MedievalWorldGenBiome.Forest : MedievalWorldGenBiome.Plains;

            case MedievalTemperatureBand.Warm:
                if (elevation >= Config.MountainThreshold)
                    return MedievalWorldGenBiome.Mountain;
                if (elevation >= Config.HillsThreshold)
                    return MedievalWorldGenBiome.Badlands;
                return humidity > 0.32f ? MedievalWorldGenBiome.Forest : MedievalWorldGenBiome.Savanna;

            default:
                if (elevation >= Config.HillsThreshold)
                    return MedievalWorldGenBiome.Badlands;
                return humidity > 0.38f ? MedievalWorldGenBiome.Savanna : MedievalWorldGenBiome.Desert;
        }
    }

    private (float CoastDist, float Cont) ComputeCoastAndContinentalness(Vector2i tileIndices)
    {
        var worldPos = new Vector2(tileIndices.X + 0.5f, tileIndices.Y + 0.5f);
        var rel = worldPos - WorldOrigin;
        var distFromOrigin = rel.Length();

        if (distFromOrigin >= _maxLandRadius)
            return (_maxLandRadius - distFromOrigin, -1.5f);

        if (ImageMaps?.HasContinentMask == true)
        {
            var threshold = Math.Clamp(Config.ContinentMaskThreshold, 0.05f, 0.95f);
            var edgeWarp = MathF.Max(0f, Config.ContinentMaskEdgeWarp);
            var sampleRel = rel;
            if (edgeWarp > 0.01f)
            {
                sampleRel = new Vector2(
                    rel.X + _shapeWarpX.GetNoise(rel.X, rel.Y) * edgeWarp,
                    rel.Y + _shapeWarpY.GetNoise(rel.X, rel.Y) * edgeWarp);
            }

            var mask01 = ImageMaps.SampleContinentMask01(sampleRel, _maxLandRadius);
            var signedDist = (mask01 - threshold) * 48f;
            if (mask01 < threshold)
                return (signedDist, -1.0f);

            var maskCont = (mask01 - threshold) / MathF.Max(0.05f, 1f - threshold);
            var rawCont = _continentalNoise.GetNoise(rel.X, rel.Y);
            var contMasked = Math.Clamp(0.02f + maskCont * 1.15f + rawCont * Math.Clamp(maskCont * 0.2f, 0f, 0.16f), 0.01f, 1.5f);
            return (signedDist, contMasked);
        }

        // Rotate into seed-oriented ellipse so continents are elongated & asymmetric instead of circles.
        var rotX = rel.X * _continentCos - rel.Y * _continentSin;
        var rotY = rel.X * _continentSin + rel.Y * _continentCos;
        var major = _maxLandRadius;
        var minor = MathF.Max(12f, _maxLandRadius * (1f - _continentEllipticity));
        var normDist = MathF.Sqrt((rotX / major) * (rotX / major) + (rotY / minor) * (rotY / minor));
        if (normDist >= 1f)
            return ((1f - normDist) * minor, -1.2f);

        // Mild domain-warped 3-tier inward carving (keeps continent cohesive with gentle bays & peninsulas,
        // avoiding fragmented mini-islands). Strictly inside IslandRadius.
        var warpAmp = _maxLandRadius * 0.10f;
        var wx = rel.X + _shapeWarpX.GetNoise(rel.X, rel.Y) * warpAmp;
        var wy = rel.Y + _shapeWarpY.GetNoise(rel.X, rel.Y) * warpAmp;

        var lobe01 = Math.Clamp(_continentLobeNoise.GetNoise(wx, wy) * 0.5f + 0.5f, 0f, 1f);
        var bay01 = Math.Clamp(_continentBayNoise.GetNoise(wx, wy) * 0.5f + 0.5f, 0f, 1f);
        var detail01 = Math.Clamp(_continentDetailNoise.GetNoise(wx, wy) * 0.5f + 0.5f, 0f, 1f);

        var carve = Math.Clamp(
            lobe01 * _continentPeninsulaStrength +
            bay01 * _continentBayDepth +
            detail01 * _continentDetailAmplitude,
            0f, 0.45f);

        var localShoreNorm = 1f - carve;
        var coastDistance = (localShoreNorm - normDist) * minor;

        if (coastDistance <= 0f)
            return (coastDistance, -1.0f);

        var rawContinental = _continentalNoise.GetNoise(rel.X, rel.Y);
        var ramp = Math.Clamp(coastDistance / MathF.Max(1f, Config.IslandCoastWidth), 0f, 1.5f);
        var cont = Math.Clamp(ramp + rawContinental * Math.Clamp(coastDistance / 24f, 0f, 0.25f), 0f, 1.5f);
        return (coastDistance, cont);
    }

    /// <summary>
    /// Builds a low-resolution RLE silhouette of the entire continent (including unloaded chunks),
    /// leaving oceans, rivers, and lakes carved out so ship steering maps show navigable coasts &amp; mouths.
    /// </summary>
    public List<Box2> BuildContinentSilhouetteRects()
    {
        var rects = new List<Box2>();
        var step = IslandRadius <= 320f ? 3 : (IslandRadius <= 768f ? 6 : 10);
        var minC = (int) MathF.Floor(-IslandRadius / step) * step;
        var maxC = (int) MathF.Ceiling(IslandRadius / step) * step;
        var originX = (int) MathF.Floor(WorldOrigin.X);
        var originY = (int) MathF.Floor(WorldOrigin.Y);

        for (var ry = minC; ry < maxC; ry += step)
        {
            var wy = originY + ry;
            var inRun = false;
            var runStart = 0;

            for (var rx = minC; rx < maxC; rx += step)
            {
                var wx = originX + rx;
                var sampleTile = new Vector2i(wx + step / 2, wy + step / 2);
                var cont = ComputeCoastAndContinentalness(sampleTile).Cont;
                var solid = cont >= 0f && !IsRiverChannelAt(sampleTile, _riverSegments);

                if (solid && !inRun)
                {
                    inRun = true;
                    runStart = wx;
                }
                else if (!solid && inRun)
                {
                    inRun = false;
                    rects.Add(new Box2(runStart, wy, wx, wy + step));
                }
            }

            if (inRun)
                rects.Add(new Box2(runStart, wy, originX + maxC, wy + step));
        }

        return rects;
    }

    private static int FindNearestMaskDistSqCached(float[] haloGrid, int pad, int haloWidth, int lx, int ly, bool targetIsLand, int maxRadius)
    {
        var maxSq = maxRadius * maxRadius;
        var bestSq = int.MaxValue;
        var cx = lx + pad;
        var cy = ly + pad;

        for (var dy = -maxRadius; dy <= maxRadius; dy++)
        {
            var rowOffset = (cy + dy) * haloWidth;
            var dySq = dy * dy;
            if (dySq >= bestSq)
                continue;

            for (var dx = -maxRadius; dx <= maxRadius; dx++)
            {
                var dSq = dx * dx + dySq;
                if (dSq == 0 || dSq > maxSq || dSq >= bestSq)
                    continue;

                var val = haloGrid[rowOffset + cx + dx];
                if (targetIsLand ? val >= 0f : val < 0f)
                    bestSq = dSq;
            }
        }

        return bestSq;
    }

    private int FindNearestMaskDistSqDirect(Vector2i tileIndices, bool targetIsLand, int maxRadius, float coastDistance)
    {
        if (maxRadius <= 0)
            return int.MaxValue;

        if (targetIsLand && coastDistance < -(maxRadius + 2f))
            return int.MaxValue;

        if (!targetIsLand && coastDistance > maxRadius + 2f)
            return int.MaxValue;

        var maxSq = maxRadius * maxRadius;
        var bestSq = int.MaxValue;

        for (var dy = -maxRadius; dy <= maxRadius; dy++)
        {
            var dySq = dy * dy;
            if (dySq >= bestSq)
                continue;

            for (var dx = -maxRadius; dx <= maxRadius; dx++)
            {
                var dSq = dx * dx + dySq;
                if (dSq == 0 || dSq > maxSq || dSq >= bestSq)
                    continue;

                var cont = ComputeCoastAndContinentalness(new Vector2i(tileIndices.X + dx, tileIndices.Y + dy)).Cont;
                if (targetIsLand ? cont >= 0f : cont < 0f)
                    bestSq = dSq;
            }
        }

        return bestSq;
    }

    private RiverDepth ComputeWaterDepth(
        Vector2i tileIndices,
        byte[]? waterHalo,
        int waterHaloPad,
        int waterHaloWidth,
        int lx,
        int ly,
        int localShallowWidth,
        int maxShallowWidth,
        IReadOnlyList<MedievalRiverSegment> riverSegments,
        IReadOnlyList<MedievalWorldGenZone> exclusionZones)
    {
        if (localShallowWidth <= 0)
            return RiverDepth.Deep;

        var searchRadius = maxShallowWidth + 1;
        var distToBankSq = waterHalo != null
            ? FindNearestWaterTargetDistSqCached(waterHalo, waterHaloPad, waterHaloWidth, lx, ly, WaterMaskTarget.LandBank, searchRadius)
            : FindNearestWaterMaskDistSqDirect(tileIndices, WaterMaskTarget.LandBank, searchRadius, riverSegments, exclusionZones);

        // +0.5 buffer guarantees at least `localShallowWidth` full tiles diagonally as well as orthogonally,
        // preventing deep water from poking within 1 tile of a diagonal riverbank.
        var threshold = localShallowWidth + 0.5f;
        return distToBankSq <= threshold * threshold ? RiverDepth.Shallow : RiverDepth.Deep;
    }

    private static int FindNearestWaterTargetDistSqCached(
        byte[] haloGrid,
        int pad,
        int haloWidth,
        int lx,
        int ly,
        WaterMaskTarget target,
        int maxRadius)
    {
        var maxSq = maxRadius * maxRadius;
        var bestSq = int.MaxValue;
        var cx = lx + pad;
        var cy = ly + pad;

        for (var dy = -maxRadius; dy <= maxRadius; dy++)
        {
            var rowOffset = (cy + dy) * haloWidth;
            var dySq = dy * dy;
            if (dySq >= bestSq)
                continue;

            for (var dx = -maxRadius; dx <= maxRadius; dx++)
            {
                var dSq = dx * dx + dySq;
                if (dSq == 0 || dSq > maxSq || dSq >= bestSq)
                    continue;

                if (MatchesWaterTarget(haloGrid[rowOffset + cx + dx], target))
                    bestSq = dSq;
            }
        }

        return bestSq;
    }

    private int FindNearestWaterMaskDistSqDirect(
        Vector2i tileIndices,
        WaterMaskTarget target,
        int maxRadius,
        IReadOnlyList<MedievalRiverSegment> riverSegments,
        IReadOnlyList<MedievalWorldGenZone> exclusionZones)
    {
        if (maxRadius <= 0)
            return int.MaxValue;

        var maxSq = maxRadius * maxRadius;
        var bestSq = int.MaxValue;

        for (var dy = -maxRadius; dy <= maxRadius; dy++)
        {
            var dySq = dy * dy;
            if (dySq >= bestSq)
                continue;

            for (var dx = -maxRadius; dx <= maxRadius; dx++)
            {
                var dSq = dx * dx + dySq;
                if (dSq == 0 || dSq > maxSq || dSq >= bestSq)
                    continue;

                var neighbor = new Vector2i(tileIndices.X + dx, tileIndices.Y + dy);
                var cont = ComputeCoastAndContinentalness(neighbor).Cont;
                var val = EvaluateWaterMaskCell(neighbor, cont, riverSegments, exclusionZones);
                if (MatchesWaterTarget(val, target))
                    bestSq = dSq;
            }
        }

        return bestSq;
    }

    public (MedievalWorldGenTerrainSample[] Samples, MedievalWorldGenBiome DominantBiome, List<MedievalPlannedFeature> Features)
        GenerateRegionPlan(Vector2i tileOrigin, int width, int height)
    {
        var samples = new MedievalWorldGenTerrainSample[width * height];
        var features = new List<MedievalPlannedFeature>();
        var biomeCounts = new int[32];

        var minDist = MinDistanceFromBoxToPoint(
            new Box2(tileOrigin.X, tileOrigin.Y, tileOrigin.X + width, tileOrigin.Y + height),
            WorldOrigin);

        if (minDist > IslandRadius + 1f)
        {
            var deepProto = GetBiomeProto(MedievalWorldGenBiome.DeepOcean);
            var spaceSample = new MedievalWorldGenTerrainSample(
                -1.5f, -1.5f, 0f, 0f, 0f, IslandRadius - minDist,
                IsWater: true, IsRiver: false, IsRoad: false, IsBridge: false,
                MedievalTemperatureBand.Normal, MedievalWorldGenBiome.DeepOcean,
                deepProto?.Tile ?? "Space", deepProto?.WaterEntity);
            Array.Fill(samples, spaceSample);
            return (samples, MedievalWorldGenBiome.DeepOcean, features);
        }

        var coastHaloPad = CoastHaloPad;
        var waterHaloPad = WaterHaloPad;
        var roadPad = MathF.Max(Config.RoadWidth, Config.BridgeWidth) * 0.5f + 3f;
        var localRoads = CollectRoadSegments(new Box2(tileOrigin.X - roadPad, tileOrigin.Y - roadPad, tileOrigin.X + width + roadPad, tileOrigin.Y + height + roadPad));
        var localBridges = CollectBridges(new Box2(tileOrigin.X - 2f, tileOrigin.Y - 2f, tileOrigin.X + width + 2f, tileOrigin.Y + height + 2f));
        var riverQueryPad = waterHaloPad + 2f;
        var localRivers = CollectRiverSegments(new Box2(tileOrigin.X - riverQueryPad, tileOrigin.Y - riverQueryPad, tileOrigin.X + width + riverQueryPad, tileOrigin.Y + height + riverQueryPad));
        var exclQueryPad = waterHaloPad + 1f;
        var localExclusions = CollectExclusionZones(new Box2(tileOrigin.X - exclQueryPad, tileOrigin.Y - exclQueryPad, tileOrigin.X + width + exclQueryPad, tileOrigin.Y + height + exclQueryPad));

        var maxDist = MaxDistanceFromBoxToPoint(
            new Box2(tileOrigin.X, tileOrigin.Y, tileOrigin.X + width, tileOrigin.Y + height),
            WorldOrigin);
        var maxPad = Math.Max(coastHaloPad, waterHaloPad);
        var farInsideIsland = _safeInnerRadius > maxPad + 2f && maxDist < (_safeInnerRadius - maxPad - 2f);

        float[]? haloGrid = null;
        float[]? innerCoast = null;
        var coastHaloWidth = width + coastHaloPad * 2;
        if (!farInsideIsland && coastHaloPad > 0)
        {
            var coastHaloHeight = height + coastHaloPad * 2;
            haloGrid = new float[coastHaloWidth * coastHaloHeight];
            innerCoast = new float[width * height];

            for (var hy = 0; hy < coastHaloHeight; hy++)
            {
                var wy = tileOrigin.Y + hy - coastHaloPad;
                var row = hy * coastHaloWidth;
                for (var hx = 0; hx < coastHaloWidth; hx++)
                {
                    var wx = tileOrigin.X + hx - coastHaloPad;
                    var (cd, cont) = ComputeCoastAndContinentalness(new Vector2i(wx, wy));
                    haloGrid[row + hx] = cont;

                    var lx = hx - coastHaloPad;
                    var ly = hy - coastHaloPad;
                    if (lx >= 0 && lx < width && ly >= 0 && ly < height)
                        innerCoast[ly * width + lx] = cd;
                }
            }
        }

        byte[]? waterHalo = null;
        var waterHaloWidth = width + waterHaloPad * 2;
        var needWaterHalo = waterHaloPad > 0 &&
            (localRivers.Count > 0 ||
             (Config.RiverMaskEnabled && ImageMaps?.HasRiverMask == true));
        if (needWaterHalo)
        {
            var waterHaloHeight = height + waterHaloPad * 2;
            waterHalo = new byte[waterHaloWidth * waterHaloHeight];

            for (var hy = 0; hy < waterHaloHeight; hy++)
            {
                var wy = tileOrigin.Y + hy - waterHaloPad;
                var row = hy * waterHaloWidth;
                var lxBase = -waterHaloPad;
                var ly = hy - waterHaloPad;
                for (var hx = 0; hx < waterHaloWidth; hx++)
                {
                    var wx = tileOrigin.X + hx - waterHaloPad;
                    var worldTile = new Vector2i(wx, wy);
                    float cont;
                    if (haloGrid != null)
                    {
                        var chx = lxBase + hx + coastHaloPad;
                        var chy = ly + coastHaloPad;
                        if (chx >= 0 && chx < coastHaloWidth && chy >= 0 && chy < height + coastHaloPad * 2)
                            cont = haloGrid[chy * coastHaloWidth + chx];
                        else
                            cont = ComputeCoastAndContinentalness(worldTile).Cont;
                    }
                    else
                    {
                        // Always evaluate real continentalness for lakes/rivers so chunk borders never disagree.
                        cont = ComputeCoastAndContinentalness(worldTile).Cont;
                    }

                    waterHalo[row + hx] = EvaluateWaterMaskCell(worldTile, cont, localRivers, localExclusions);
                }
            }
        }

        var hasAnyBridgeInPlan = false;
        for (var ly = 0; ly < height; ly++)
        {
            for (var lx = 0; lx < width; lx++)
            {
                var idx = ly * width + lx;
                var worldTile = new Vector2i(tileOrigin.X + lx, tileOrigin.Y + ly);

                float? cd = innerCoast != null ? innerCoast[idx] : null;
                float? cont = haloGrid != null ? haloGrid[(ly + coastHaloPad) * coastHaloWidth + (lx + coastHaloPad)] : null;

                var sample = SampleTileCore(
                    worldTile, localRoads, localBridges, localRivers, localExclusions,
                    cd, cont, haloGrid, coastHaloPad, coastHaloWidth,
                    waterHalo, waterHaloPad, waterHaloWidth,
                    lx, ly, skipHaloDistanceCheck: farInsideIsland);

                samples[idx] = sample;
                biomeCounts[(int) sample.Biome]++;
                if (sample.IsBridge)
                    hasAnyBridgeInPlan = true;

                if (sample.IsWater && !string.IsNullOrEmpty(sample.WaterEntityProto))
                {
                    features.Add(new MedievalPlannedFeature(
                        new Vector2i(lx, ly),
                        sample.WaterEntityProto,
                        Angle.Zero,
                        BlocksSpawn: false));
                }
            }
        }

        // Seamless bridge railings & edge seabed tiles beneath water bordering bridges (including across chunk edges).
        // Shallow water uses BridgeWaterEdgeTile (FloorSandDesert); deep water uses shallow seabed (InvisibleFloorSpace).
        if (hasAnyBridgeInPlan && (Config.EnableBridges || (Config.RoadMaskEnabled && Config.PaintedRoadAutoBridges && ImageMaps?.HasRoadMask == true)))
        {
            Dictionary<Vector2i, MedievalWorldGenTerrainSample>? borderCache = null;

            MedievalWorldGenTerrainSample GetLocalOrBorder(int nlx, int nly)
            {
                if (nlx >= 0 && nlx < width && nly >= 0 && nly < height)
                    return samples[nly * width + nlx];

                var key = new Vector2i(nlx, nly);
                borderCache ??= new Dictionary<Vector2i, MedievalWorldGenTerrainSample>();
                if (borderCache.TryGetValue(key, out var cached))
                    return cached;

                var wt = new Vector2i(tileOrigin.X + nlx, tileOrigin.Y + nly);
                var sampled = SampleTileCore(
                    wt, localRoads, localBridges, localRivers, localExclusions,
                    precomputedCoastDist: null, precomputedCont: null,
                    haloGrid: null, coastHaloPad: 0, coastHaloWidth: 0,
                    riverHalo: null, riverHaloPad: 0, riverHaloWidth: 0,
                    lx: 0, ly: 0, skipHaloDistanceCheck: false);
                borderCache[key] = sampled;
                return sampled;
            }

            // Outer L-corner railings merge two adjacent water-facing sides on the same bridge tile.
            // Verified against structures.yml bounds (fix1=South, fix2=East at 0°):
            // S+E -> 0°, E+N -> 90°, N+W -> 180°, W+S -> 270°.
            const int bitN = 1 << 0;
            const int bitS = 1 << 1;
            const int bitE = 1 << 2;
            const int bitW = 1 << 3;
            ReadOnlySpan<(int Mask, float Deg)> outerCornerPairs =
            [
                (bitS | bitE, 0f),
                (bitE | bitN, 90f),
                (bitN | bitW, 180f),
                (bitW | bitS, 270f)
            ];
            ReadOnlySpan<(int Mask, float Deg)> singleSideDirs =
            [
                (bitN, 180f),
                (bitS, 0f),
                (bitE, 90f),
                (bitW, 270f)
            ];

            // Inner L-corners where two adjacent bridge tiles border the same diagonal water tile.
            // Reversed (+180°): matches corner_small bounds "-0.49,0.49,-0.25,0.25" (NW at 0°):
            // NW -> 0°, SW -> 90°, SE -> 180°, NE -> 270°.
            ReadOnlySpan<(int SideADx, int SideADy, int SideBDx, int SideBDy, int DiagDx, int DiagDy, float Deg)> cornerDirs =
            [
                (-1, 0, 0, 1, -1, 1, 0f),     // NW
                (-1, 0, 0, -1, -1, -1, 90f),  // SW
                (1, 0, 0, -1, 1, -1, 180f),   // SE
                (1, 0, 0, 1, 1, 1, 270f)      // NE
            ];

            for (var ly = 0; ly < height; ly++)
            {
                for (var lx = 0; lx < width; lx++)
                {
                    var idx = ly * width + lx;
                    var sample = samples[idx];

                    if (sample.IsBridge)
                    {
                        var isStone = sample.BridgeKind == MedievalBridgeKind.Stone;
                        var railingProto = isStone ? Config.StoneBridgeRailing : Config.WoodBridgeRailing;
                        var outerCornerProto = isStone ? Config.StoneBridgeOuterCornerRailing : Config.WoodBridgeOuterCornerRailing;
                        var cornerProto = isStone ? Config.StoneBridgeCornerRailing : Config.WoodBridgeCornerRailing;
                        var placedAnyRailing = false;

                        var waterMask = 0;
                        if (GetLocalOrBorder(lx, ly + 1).IsWater) waterMask |= bitN;
                        if (GetLocalOrBorder(lx, ly - 1).IsWater) waterMask |= bitS;
                        if (GetLocalOrBorder(lx + 1, ly).IsWater) waterMask |= bitE;
                        if (GetLocalOrBorder(lx - 1, ly).IsWater) waterMask |= bitW;

                        if (!string.IsNullOrEmpty(outerCornerProto))
                        {
                            for (var oi = 0; oi < outerCornerPairs.Length; oi++)
                            {
                                var (mask, deg) = outerCornerPairs[oi];
                                if ((waterMask & mask) != mask)
                                    continue;

                                features.Add(new MedievalPlannedFeature(
                                    new Vector2i(lx, ly),
                                    outerCornerProto,
                                    Angle.FromDegrees(deg),
                                    BlocksSpawn: true,
                                    Anchor: true));
                                waterMask &= ~mask;
                                placedAnyRailing = true;
                            }
                        }

                        if (!string.IsNullOrEmpty(railingProto) && waterMask != 0)
                        {
                            for (var di = 0; di < singleSideDirs.Length; di++)
                            {
                                var (mask, deg) = singleSideDirs[di];
                                if ((waterMask & mask) == 0)
                                    continue;

                                features.Add(new MedievalPlannedFeature(
                                    new Vector2i(lx, ly),
                                    railingProto,
                                    Angle.FromDegrees(deg),
                                    BlocksSpawn: true,
                                    Anchor: true));
                                placedAnyRailing = true;
                            }
                        }

                        if (!string.IsNullOrEmpty(cornerProto))
                        {
                            for (var ci = 0; ci < cornerDirs.Length; ci++)
                            {
                                var (ax, ay, bx, by, dx, dy, deg) = cornerDirs[ci];
                                if (!GetLocalOrBorder(lx + dx, ly + dy).IsWater)
                                    continue;
                                if (!GetLocalOrBorder(lx + ax, ly + ay).IsBridge || !GetLocalOrBorder(lx + bx, ly + by).IsBridge)
                                    continue;

                                features.Add(new MedievalPlannedFeature(
                                    new Vector2i(lx, ly),
                                    cornerProto,
                                    Angle.FromDegrees(deg),
                                    BlocksSpawn: true,
                                    Anchor: true));
                                placedAnyRailing = true;
                            }
                        }

                        if (placedAnyRailing && !string.IsNullOrEmpty(Config.BridgeRailingUnderlayEntity))
                        {
                            features.Add(new MedievalPlannedFeature(
                                new Vector2i(lx, ly),
                                Config.BridgeRailingUnderlayEntity,
                                Angle.Zero,
                                BlocksSpawn: false));
                        }
                    }
                    else if (sample.IsWater && !string.IsNullOrEmpty(sample.WaterEntityProto))
                    {
                        var touchesBridge = false;
                        for (var dy = -1; dy <= 1 && !touchesBridge; dy++)
                        {
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0)
                                    continue;

                                if (GetLocalOrBorder(lx + dx, ly + dy).IsBridge)
                                {
                                    touchesBridge = true;
                                    break;
                                }
                            }
                        }

                        if (touchesBridge)
                        {
                            var wp = GetBiomeProto(sample.Biome);
                            var deepWaterEntity = wp?.BeachLayers?.DeepWaterEntity ?? wp?.DeepWaterEntity ?? "MedievalWaterDeepDarkEntity";
                            var edgeTile = sample.WaterEntityProto == deepWaterEntity
                                ? (wp?.BeachLayers?.DeepWaterTile ?? wp?.DeepWaterTile ?? "InvisibleFloorSpace")
                                : Config.BridgeWaterEdgeTile;
                            samples[idx] = sample with { TileId = edgeTile };
                        }
                    }
                }
            }
        }

        var dominant = MedievalWorldGenBiome.Plains;
        var bestCount = -1;
        for (var i = 0; i < biomeCounts.Length; i++)
        {
            if (biomeCounts[i] > bestCount)
            {
                bestCount = biomeCounts[i];
                dominant = (MedievalWorldGenBiome) i;
            }
        }

        if (Config.EnableFeatures)
        {
            var clearance = MathF.Max(Config.RoadWidth, Config.BridgeWidth) * 0.5f + 1.25f;
            for (var ly = 0; ly < height; ly++)
            {
                for (var lx = 0; lx < width; lx++)
                {
                    var sample = samples[ly * width + lx];
                    if (sample.IsWater || sample.IsRoad || sample.IsBridge)
                        continue;

                    var bp = GetBiomeProto(sample.Biome);
                    if (bp == null || bp.Features.Count == 0)
                        continue;

                    var wx = tileOrigin.X + lx;
                    var wy = tileOrigin.Y + ly;

                    if (localRoads.Count > 0 && DistanceToRoad(new Vector2(wx + 0.5f, wy + 0.5f), localRoads) <= clearance)
                        continue;

                    for (var fi = 0; fi < bp.Features.Count; fi++)
                    {
                        var rule = bp.Features[fi];
                        if (rule.Prototypes.Count == 0 || rule.Chance <= 0f)
                            continue;

                        if (rule.CellSize > 1 && !IsCellWinner(wx, wy, rule.CellSize, 50 + rule.Salt))
                            continue;

                        var roll = Hash01(Seed, wx, wy, 100 + rule.Salt);
                        if (roll >= rule.Chance)
                            continue;

                        var proto = Pick(rule.Prototypes, wx, wy, 200 + rule.Salt);
                        var rot = rule.RandomRotation
                            ? Angle.FromDegrees(Hash01(Seed, wx, wy, 300 + rule.Salt) * 360f)
                            : Angle.Zero;

                        features.Add(new MedievalPlannedFeature(new Vector2i(lx, ly), proto, rot, rule.BlocksSpawn));
                        break;
                    }
                }
            }
        }

        // Emit radius-coverage zone anchor objects (e.g. ambient music emitters covering an entire zone).
        if (_coveragePlacements.Count > 0)
        {
            var maxX = tileOrigin.X + width;
            var maxY = tileOrigin.Y + height;
            for (var ci = 0; ci < _coveragePlacements.Count; ci++)
            {
                var (zone, pts) = _coveragePlacements[ci];
                if (string.IsNullOrWhiteSpace(zone.PrototypeId))
                    continue;
                for (var pi = 0; pi < pts.Count; pi++)
                {
                    var pt = pts[pi];
                    if (pt.X < tileOrigin.X || pt.X >= maxX || pt.Y < tileOrigin.Y || pt.Y >= maxY)
                        continue;
                    features.Add(new MedievalPlannedFeature(
                        new Vector2i(pt.X - tileOrigin.X, pt.Y - tileOrigin.Y),
                        zone.PrototypeId.Trim(),
                        Angle.Zero,
                        BlocksSpawn: false,
                        Anchor: true));
                }
            }
        }

        // Emit painted ambient-layer emitter anchor objects (skipping disabled & priority-suppressed emitters).
        if (_ambientPlacements.Count > 0)
        {
            var maxX = tileOrigin.X + width;
            var maxY = tileOrigin.Y + height;
            for (var ai = 0; ai < _ambientPlacements.Count; ai++)
            {
                var (layer, activePts, _, _) = _ambientPlacements[ai];
                if (!layer.Enabled || string.IsNullOrWhiteSpace(layer.PrototypeId))
                    continue;
                var proto = layer.PrototypeId.Trim();
                for (var pi = 0; pi < activePts.Count; pi++)
                {
                    var pt = activePts[pi];
                    if (pt.X < tileOrigin.X || pt.X >= maxX || pt.Y < tileOrigin.Y || pt.Y >= maxY)
                        continue;
                    features.Add(new MedievalPlannedFeature(
                        new Vector2i(pt.X - tileOrigin.X, pt.Y - tileOrigin.Y),
                        proto,
                        Angle.Zero,
                        BlocksSpawn: false,
                        Anchor: true));
                }
            }
        }

        // Emit upright (unrotated) prototypes along authored spawn curves and continuous 4-connected location lines.
        if (_spawnCurvePlacements.Count > 0)
        {
            var maxX = tileOrigin.X + width;
            var maxY = tileOrigin.Y + height;
            for (var ci = 0; ci < _spawnCurvePlacements.Count; ci++)
            {
                var (curve, pts) = _spawnCurvePlacements[ci];
                if (!curve.Enabled)
                    continue;
                for (var pi = 0; pi < pts.Count; pi++)
                {
                    var (pt, proto) = pts[pi];
                    if (string.IsNullOrWhiteSpace(proto))
                        continue;
                    if (pt.X < tileOrigin.X || pt.X >= maxX || pt.Y < tileOrigin.Y || pt.Y >= maxY)
                        continue;
                    features.Add(new MedievalPlannedFeature(
                        new Vector2i(pt.X - tileOrigin.X, pt.Y - tileOrigin.Y),
                        proto,
                        Angle.Zero,
                        BlocksSpawn: curve.BlocksSpawn,
                        Anchor: true));
                }
            }
        }

        return (samples, dominant, features);
    }

    private MedievalWorldGenBiomePrototype? GetBiomeProto(MedievalWorldGenBiome biome)
    {
        return _biomes.GetValueOrDefault(biome);
    }

    #endregion

    #region Spatial & Hash Helpers

    private List<MedievalRoadSegment> CollectRoadSegments(Box2 regionBounds)
    {
        var result = new List<MedievalRoadSegment>();
        if (!Config.EnableRoads || _roadSegments.Count == 0)
            return result;

        for (var i = 0; i < _roadSegments.Count; i++)
        {
            if (_roadSegments[i].Bounds.Intersects(regionBounds))
                result.Add(_roadSegments[i]);
        }

        return result;
    }

    private List<MedievalRiverSegment> CollectRiverSegments(Box2 regionBounds)
    {
        var result = new List<MedievalRiverSegment>();
        if (_riverSegments.Count == 0)
            return result;

        for (var i = 0; i < _riverSegments.Count; i++)
        {
            if (_riverSegments[i].Bounds.Intersects(regionBounds))
                result.Add(_riverSegments[i]);
        }

        return result;
    }

    private List<MedievalWorldGenZone> CollectExclusionZones(Box2 regionBounds)
    {
        var result = new List<MedievalWorldGenZone>();
        if (_riverExclusionZoneShapes.Count == 0)
            return result;

        for (var i = 0; i < _riverExclusionZoneShapes.Count; i++)
        {
            if (_riverExclusionZoneShapes[i].Intersects(regionBounds))
                result.Add(_riverExclusionZoneShapes[i]);
        }

        return result;
    }

    private List<MedievalBridgePlacement> CollectBridges(Box2 regionBounds)
    {
        var result = new List<MedievalBridgePlacement>();
        if (!Config.EnableBridges || _bridges.Count == 0)
            return result;

        for (var i = 0; i < _bridges.Count; i++)
        {
            if (_bridges[i].QueryBounds.Intersects(regionBounds))
                result.Add(_bridges[i]);
        }

        return result;
    }

    private static bool TryGetBridgeAtTile(Vector2i tile, IReadOnlyList<MedievalBridgePlacement> bridges, out MedievalBridgeKind kind)
    {
        for (var i = 0; i < bridges.Count; i++)
        {
            if (bridges[i].ContainsTile(tile.X, tile.Y))
            {
                kind = bridges[i].Kind;
                return true;
            }
        }

        kind = MedievalBridgeKind.Wood;
        return false;
    }

    private List<(Vector2 Hit, Vector2 RiverDir)> FindAllLineWaterCrossings(Vector2 a, Vector2 b, float minSepTiles)
    {
        var raw = new List<(float T, Vector2 Hit, Vector2 Dir)>();

        // 1) Procedural & authored river vector intersections.
        if (_riverSegments.Count > 0)
        {
            var lineBounds = new Box2(Vector2.Min(a, b), Vector2.Max(a, b));
            for (var i = 0; i < _riverSegments.Count; i++)
            {
                var seg = _riverSegments[i];
                if (!seg.Bounds.Intersects(lineBounds))
                    continue;

                if (!TrySegmentIntersection(a, b, seg.Start, seg.End, out var t, out var pt))
                    continue;

                var d = seg.End - seg.Start;
                var dir = d.LengthSquared() > 0.0001f ? Vector2.Normalize(d) : Vector2.UnitX;
                raw.Add((t, pt, dir));
            }
        }

        // 2) Painted RiverMask crossings (rivers & lakes drawn in SPWorldGen on river_mask.png).
        if (Config.RiverMaskEnabled && ImageMaps?.HasRiverMask == true)
        {
            var thr = Math.Clamp(Config.RiverMaskThreshold, 0.05f, 0.95f);
            var dist = Vector2.Distance(a, b);
            var steps = Math.Max(2, (int) MathF.Ceiling(dist / 2f));
            var roadDir = dist > 0.0001f ? (b - a) / dist : Vector2.UnitX;
            var fallbackRiverDir = new Vector2(-roadDir.Y, roadDir.X);

            var inWater = false;
            var enterT = 0f;
            var enterPt = a;
            for (var s = 0; s <= steps; s++)
            {
                var t = (float) s / steps;
                var pt = Vector2.Lerp(a, b, t);
                var val = ImageMaps.SampleRiverMask01(pt - WorldOrigin, _maxLandRadius);
                var wet = val >= thr;
                if (!inWater && wet)
                {
                    inWater = true;
                    enterT = t;
                    enterPt = pt;
                }
                else if (inWater && !wet)
                {
                    inWater = false;
                    var midT = (enterT + t) * 0.5f;
                    var mid = (enterPt + pt) * 0.5f;
                    // Estimate local bank normal via central finite difference on the river mask.
                    const float eps = 4f;
                    var gx = ImageMaps.SampleRiverMask01(mid - WorldOrigin + new Vector2(eps, 0f), _maxLandRadius)
                           - ImageMaps.SampleRiverMask01(mid - WorldOrigin - new Vector2(eps, 0f), _maxLandRadius);
                    var gy = ImageMaps.SampleRiverMask01(mid - WorldOrigin + new Vector2(0f, eps), _maxLandRadius)
                           - ImageMaps.SampleRiverMask01(mid - WorldOrigin - new Vector2(0f, eps), _maxLandRadius);
                    var grad = new Vector2(gx, gy);
                    var dir = grad.LengthSquared() > 0.0001f
                        ? Vector2.Normalize(new Vector2(-grad.Y, grad.X))
                        : fallbackRiverDir;
                    raw.Add((midT, mid, dir));
                }
            }
        }

        if (raw.Count == 0)
            return new List<(Vector2, Vector2)>(0);

        raw.Sort(static (x, y) => x.T.CompareTo(y.T));
        var dedup = new List<(Vector2 Hit, Vector2 RiverDir)>(raw.Count);
        var minSepSq = minSepTiles * minSepTiles;
        for (var i = 0; i < raw.Count; i++)
        {
            var keep = true;
            for (var j = 0; j < dedup.Count; j++)
            {
                if (Vector2.DistanceSquared(dedup[j].Hit, raw[i].Hit) < minSepSq)
                {
                    keep = false;
                    break;
                }
            }

            if (keep)
                dedup.Add((raw[i].Hit, raw[i].Dir));
        }

        return dedup;
    }

    private static bool TrySegmentIntersection(Vector2 a, Vector2 b, Vector2 c, Vector2 d, out float tOut, out Vector2 hit)
    {
        tOut = 0f;
        hit = Vector2.Zero;

        var r = b - a;
        var s = d - c;
        var denom = r.X * s.Y - r.Y * s.X;
        if (MathF.Abs(denom) < 0.0001f)
            return false;

        var ac = c - a;
        var t = (ac.X * s.Y - ac.Y * s.X) / denom;
        var u = (ac.X * r.Y - ac.Y * r.X) / denom;
        if (t < 0f || t > 1f || u < 0f || u > 1f)
            return false;

        tOut = t;
        hit = a + r * t;
        return true;
    }

    private static bool IsInsideAnyZone(Vector2 point, IReadOnlyList<MedievalWorldGenZone> zones)
    {
        for (var i = 0; i < zones.Count; i++)
        {
            if (zones[i].Contains(point))
                return true;
        }

        return false;
    }

    private static bool IsInsideRiverSegment(Vector2 worldPos, IReadOnlyList<MedievalRiverSegment> segments)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (!seg.Bounds.Contains(worldPos))
                continue;

            var ab = seg.End - seg.Start;
            var lenSq = ab.LengthSquared();
            var t = lenSq <= 0.0001f ? 0f : Math.Clamp(Vector2.Dot(worldPos - seg.Start, ab) / lenSq, 0f, 1f);
            var proj = seg.Start + ab * t;
            var halfWidth = seg.StartHalfWidth + (seg.EndHalfWidth - seg.StartHalfWidth) * t;
            if (Vector2.DistanceSquared(worldPos, proj) <= halfWidth * halfWidth)
                return true;
        }

        return false;
    }

    private static float MinDistanceFromBoxToPoint(Box2 box, Vector2 point)
    {
        var cx = Math.Clamp(point.X, box.Left, box.Right);
        var cy = Math.Clamp(point.Y, box.Bottom, box.Top);
        return Vector2.Distance(new Vector2(cx, cy), point);
    }

    private static float MaxDistanceFromBoxToPoint(Box2 box, Vector2 point)
    {
        var dx = MathF.Max(MathF.Abs(box.Left - point.X), MathF.Abs(box.Right - point.X));
        var dy = MathF.Max(MathF.Abs(box.Bottom - point.Y), MathF.Abs(box.Top - point.Y));
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private bool IsCellWinner(int wx, int wy, int cellSize, int salt)
    {
        var cx = FloorDiv(wx, cellSize);
        var cy = FloorDiv(wy, cellSize);
        var winX = cx * cellSize + (int) (HashU64(Seed, cx, cy, salt) % (ulong) cellSize);
        var winY = cy * cellSize + (int) (HashU64(Seed, cx, cy, salt + 100) % (ulong) cellSize);
        return wx == winX && wy == winY;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        var r = value % divisor;
        if (r != 0 && ((r < 0) ^ (divisor < 0)))
            q--;
        return q;
    }

    private static float DistanceToRoad(Vector2 worldPos, IReadOnlyList<MedievalRoadSegment> segments)
    {
        return DistanceToRoadWithKind(worldPos, segments, out _);
    }

    private static float DistanceToRoadWithKind(Vector2 worldPos, IReadOnlyList<MedievalRoadSegment> segments, out MedievalBridgeKind bridgeKind)
    {
        var bestSq = float.MaxValue;
        bridgeKind = MedievalBridgeKind.Wood;
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (!seg.Bounds.Contains(worldPos))
                continue;

            var dSq = PointToSegmentDistanceSquared(worldPos, seg.Start, seg.End);
            if (dSq < bestSq)
            {
                bestSq = dSq;
                bridgeKind = seg.BridgeKind;
            }
        }

        return bestSq < float.MaxValue ? MathF.Sqrt(bestSq) : float.MaxValue;
    }

    private static float PointToSegmentDistanceSquared(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var lenSq = ab.LengthSquared();
        if (lenSq <= 0.0001f)
            return Vector2.DistanceSquared(p, a);

        var t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.DistanceSquared(p, a + ab * t);
    }

    private string Pick(List<string> pool, int x, int y, int salt)
    {
        var idx = (int) (HashU64(Seed, x, y, salt) % (ulong) pool.Count);
        return pool[idx];
    }

    public static float Hash01(int seed, int x, int y, int salt)
    {
        var h = HashU64(seed, x, y, salt);
        return (h >> 40) / (float) (1UL << 24);
    }

    public static ulong HashU64(int seed, int x, int y, int salt)
    {
        unchecked
        {
            ulong z = (ulong) (uint) seed;
            z = (z ^ ((ulong) (uint) x * 0x9E3779B97F4A7C15UL)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ ((ulong) (uint) y * 0x94D049BB133111EBUL)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ ((ulong) (uint) salt * 0xD6E8FEB86659FD93UL)) * 0x94D049BB133111EBUL;
            z ^= z >> 30;
            z *= 0xBF58476D1CE4E5B9UL;
            z ^= z >> 27;
            z *= 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return z;
        }
    }

    #endregion
}
