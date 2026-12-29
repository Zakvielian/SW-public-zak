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

    public readonly int LakeBeachMinTiles;
    public readonly int LakeBeachMaxTiles;
    public readonly int LakeShallowMinTiles;
    public readonly int LakeShallowMaxTiles;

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
    private int WaterHaloPad => Math.Clamp(
        Math.Max(
            Math.Max(RiverBeachMaxTiles, LakeBeachMaxTiles),
            Math.Max(RiverShallowMaxTiles, LakeShallowMaxTiles) + 1),
        0, 12);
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
    private readonly FastNoiseLite _lakeNoise;
    private readonly FastNoiseLite _roadWarpNoise;

    private readonly Dictionary<MedievalWorldGenBiome, MedievalWorldGenBiomePrototype> _biomes = new();
    private readonly List<MedievalRoadSegment> _roadSegments = new();
    private readonly List<MedievalBridgePlacement> _bridges = new();
    private readonly List<Box2> _staticChunkBounds = new();
    private readonly List<Box2> _riverExclusionZones = new();
    private readonly List<List<MedievalRiverSegment>> _procRiverGroups = new();
    private readonly List<MedievalRiverSegment> _procRiverSegments = new();
    private readonly List<MedievalRiverSegment> _authoredRiverSegments = new();
    private readonly List<MedievalRiverSegment> _riverSegments = new();
    private readonly List<MedievalRiverNodeData> _cachedAnchors = new();

    public IReadOnlyList<MedievalRoadSegment> RoadSegments => _roadSegments;
    public IReadOnlyList<MedievalBridgePlacement> Bridges => _bridges;
    public IReadOnlyList<MedievalRiverSegment> RiverSegments => _riverSegments;
    public IReadOnlyList<Box2> RiverExclusionZones => _riverExclusionZones;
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
        float? biomeDiffusionStrengthOverride = null)
    {
        Config = config;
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

        LakeBeachMinTiles = Math.Max(0, config.LakeBeachMinTiles);
        LakeBeachMaxTiles = Math.Max(LakeBeachMinTiles, config.LakeBeachMaxTiles);
        LakeShallowMinTiles = Math.Max(0, config.LakeShallowMinTiles);
        LakeShallowMaxTiles = Math.Max(LakeShallowMinTiles, config.LakeShallowMaxTiles);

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
        _safeInnerRadius = _maxLandRadius * (1f - _continentEllipticity) * (1f - maxCarve);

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
        _lakeNoise = CreateFbm(seed + 808, config.LakeFrequency, 2);
        _roadWarpNoise = CreateFbm(seed + 909, config.RoadWarpFrequency, 2);

        // Build rivers first so road generation can route extra river-crossing links scaled by BridgeFrequencyMultiplier.
        RebuildProceduralRivers();
        MergeRiverSegments();
        RebuildRoadNetwork(Array.Empty<Vector2>());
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
        _bridges.Clear();

        var obstacles = BuildObstacleList(1f);

        // 1) Collect hub nodes and build base MST road edges.
        var nodes = new List<Vector2>(hubNodes);
        if (nodes.Count == 0 && Config.GenerateDefaultRoadLoop)
        {
            const int loopPoints = 8;
            for (var i = 0; i < loopPoints; i++)
            {
                var angle = (MathF.Tau * i) / loopPoints;
                var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                var shoreR = ComputeShorelineRadius(dir);
                var jitter = 0.45f + 0.25f * Hash01(Seed, i, 77, 1);
                nodes.Add(WorldOrigin + dir * MathF.Max(20f, shoreR * jitter));
            }

            nodes.Add(WorldOrigin);
        }
        else if (nodes.Count == 1 && Config.GenerateDefaultRoadLoop)
        {
            var hub = nodes[0];
            var ringRadius = MathF.Max(48f, _maxLandRadius * 0.38f);
            for (var i = 0; i < 4; i++)
            {
                var angle = (MathF.Tau * i) / 4f + 0.4f;
                nodes.Add(hub + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * ringRadius);
            }
        }

        var edges = new List<(Vector2 A, Vector2 B)>();
        if (Config.EnableRoads && nodes.Count >= 2)
        {
            var connected = new HashSet<int> { 0 };
            while (connected.Count < nodes.Count)
            {
                var bestDistSq = float.MaxValue;
                var bestFrom = -1;
                var bestTo = -1;

                foreach (var fromIdx in connected)
                {
                    for (var toIdx = 0; toIdx < nodes.Count; toIdx++)
                    {
                        if (connected.Contains(toIdx))
                            continue;

                        var dSq = Vector2.DistanceSquared(nodes[fromIdx], nodes[toIdx]);
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestFrom = fromIdx;
                            bestTo = toIdx;
                        }
                    }
                }

                if (bestTo == -1)
                    break;

                connected.Add(bestTo);
                edges.Add((nodes[bestFrom], nodes[bestTo]));
            }
        }

        // 2) For every road edge crossing a river, place a clean straight cardinal bridge (or snap to a nearby one).
        var minSpacingTiles = BridgeMinSpacingChunks * BridgeSpacingTilesPerChunk;
        var pad = MathF.Max(Config.RoadWidth, Config.BridgeWidth) + 2f;

        for (var edgeIdx = 0; edgeIdx < edges.Count; edgeIdx++)
        {
            var (a, b) = edges[edgeIdx];
            if (Config.EnableBridges && _riverSegments.Count > 0 && TryFindFirstLineRiverIntersection(a, b, out var hit, out var riverDir))
            {
                MedievalBridgePlacement? bridge = null;
                if (TryFindNearestBridge(hit, minSpacingTiles, out var nearby))
                {
                    bridge = nearby;
                }
                else if (TryBuildCleanBridge(hit, riverDir, edgeIdx * 17, obstacles, minSpacingTiles, out var built))
                {
                    _bridges.Add(built);
                    bridge = built;
                }

                if (bridge is { } br)
                {
                    // Attach road cleanly to the nearer dry-bank entrance on each side.
                    var dA1 = Vector2.DistanceSquared(a, br.EntryA);
                    var dA2 = Vector2.DistanceSquared(a, br.EntryB);
                    var entryForA = dA1 <= dA2 ? br.EntryA : br.EntryB;
                    var entryForB = dA1 <= dA2 ? br.EntryB : br.EntryA;

                    AddRoadPolyline(a, entryForA, pad, br.Kind);
                    AddRoadPolyline(entryForB, b, pad, br.Kind);
                    continue;
                }
            }

            var kind = Hash01(Seed, edgeIdx, 41, 881) < Config.StoneBridgeChance
                ? MedievalBridgeKind.Stone
                : MedievalBridgeKind.Wood;
            AddRoadPolyline(a, b, pad, kind);
        }

        // 3) Place clean straight bridges along every procedural river at [min=4 .. max=12] chunks (avg=8).
        if (Config.EnableBridges)
            PopulateSpacedRiverBridges(obstacles, minSpacingTiles);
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

    private void PopulateSpacedRiverBridges(List<Box2> obstacles, float minSpacingTiles)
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
        List<Box2> obstacles,
        float minSpacingTiles,
        out MedievalBridgePlacement bridge)
    {
        bridge = default;

        var cx = (int) MathF.Floor(center.X);
        var cy = (int) MathF.Floor(center.Y);

        // Reject ocean coasts and beaches — bridges only cross inland rivers cleanly.
        if (ComputeCoastAndContinentalness(new Vector2i(cx, cy)).Cont < 0.08f)
            return false;

        if (TryFindNearestBridge(center, minSpacingTiles, out _))
            return false;

        // Perpendicular normal snapped to exact cardinal axis (East-West or North-South) for zero stair-steps!
        var normal = new Vector2(-riverTangent.Y, riverTangent.X);
        var isHorizontal = MathF.Abs(normal.X) >= MathF.Abs(normal.Y);

        var deckWidth = Math.Max(3, (int) MathF.Round(Config.BridgeWidth));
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
            if (deckBounds.Intersects(obstacles[i]))
                return false;
        }

        var kind = Hash01(Seed, cx, cy, 881 + salt) < Config.StoneBridgeChance
            ? MedievalBridgeKind.Stone
            : MedievalBridgeKind.Wood;

        var queryBounds = isHorizontal
            ? new Box2(minX - 2, minY - 2 - curvePad, maxX + 3, maxY + 3 + curvePad)
            : new Box2(minX - 2 - curvePad, minY - 2, maxX + 3 + curvePad, maxY + 3);
        bridge = new MedievalBridgePlacement(
            minX, minY, maxX, maxY,
            (entryA + entryB) * 0.5f,
            entryA, entryB,
            isHorizontal, kind, archOffset, queryBounds);
        return true;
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
            if (isRiver || IsRawLakeAt(tile, cont, isRiverChannel: false, _riverExclusionZones))
                return true;
        }

        return false;
    }

    public void SetStaticChunkBounds(IReadOnlyList<Box2> bounds)
    {
        _staticChunkBounds.Clear();
        for (var i = 0; i < bounds.Count; i++)
            _staticChunkBounds.Add(bounds[i]);

        RebuildRiverNetwork(_cachedAnchors);
    }

    public void SetRiverExclusionZones(IReadOnlyList<Box2> zones)
    {
        _riverExclusionZones.Clear();
        for (var i = 0; i < zones.Count; i++)
            _riverExclusionZones.Add(zones[i]);

        RebuildRiverNetwork(_cachedAnchors);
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
    }

    private void MergeRiverSegments()
    {
        _riverSegments.Clear();
        _riverSegments.AddRange(_procRiverSegments);
        _riverSegments.AddRange(_authoredRiverSegments);
    }

    private List<Box2> BuildObstacleList(float padding)
    {
        var result = new List<Box2>(_staticChunkBounds.Count + _riverExclusionZones.Count);
        var padVec = new Vector2(padding, padding);

        for (var i = 0; i < _staticChunkBounds.Count; i++)
        {
            var b = _staticChunkBounds[i];
            result.Add(new Box2(b.BottomLeft - padVec, b.TopRight + padVec));
        }

        for (var i = 0; i < _riverExclusionZones.Count; i++)
        {
            var b = _riverExclusionZones[i];
            result.Add(new Box2(b.BottomLeft - padVec, b.TopRight + padVec));
        }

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
            List<Box2> chosenObstacles = primaryObstacles;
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

                    if (IsInsideAnyBox(startPos, obstacles) || IsInsideAnyBox(goalPos, obstacles))
                        continue;

                    var path = FindCoarseRiverPath(
                        startPos, goalPos, gridOrigin, cellSize, gridDim,
                        blocked, nearRiverPenalty, obstacles,
                        salt: salt + 11, allowEndpointsInsideBlocked: false);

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

            var smoothed = SmoothRiverPath(chosenPath, chosenObstacles, iterations: 2);
            var segs = new List<MedievalRiverSegment>();
            var wobbleAmp = Math.Clamp(_maxLandRadius * 0.11f, 12f, 48f) * RiverMeanderStrength;
            EmitRiverPolyline(smoothed, RiverMinWidth, RiverMaxWidth, useNoiseWidth: true, wobbleAmp: wobbleAmp, salt: ri * 97 + 13, chosenObstacles, segs);
            if (segs.Count == 0)
                continue;

            _procRiverGroups.Add(segs);
            _procRiverSegments.AddRange(segs);

            // Softly repel subsequent rivers so multiple ocean-to-ocean rivers spread across the continent.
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
                            nearRiverPenalty[ny * gridDim + nx] += (3.5f - d) * 1.4f;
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
        List<Box2> baseObstacles,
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
                salt, allowEndpointsInsideObstacle);

            if (path != null && path.Count >= 2)
            {
                var smoothed = SmoothRiverPath(path, allowEndpointsInsideObstacle ? baseObstacles : padded, iterations: 2);
                EmitRiverPolyline(smoothed, startWidth, endWidth, useNoiseWidth: false, wobbleAmp: MathF.Min(warpAmp, cellSize * 0.3f), salt, allowEndpointsInsideObstacle ? baseObstacles : padded, target);
                return;
            }
        }

        AddRiverSpline(a, b, startWidth, endWidth, warpAmp, salt, target);
    }

    private bool[] BuildBlockedGrid(Vector2 gridOrigin, float cellSize, int gridDim, List<Box2> obstacles)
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
                    if (cellBox.Intersects(obstacles[oi]))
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
        List<Box2> obstacles,
        int salt,
        bool allowEndpointsInsideBlocked)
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
                // Emphasize curving low-cost valleys so rivers bend naturally instead of bee-lining straight.
                var valleyCost = meander01 * meander01 * (1.5f + 8.0f * RiverMeanderStrength);
                var cost = stepCosts[di] * (1.0f + valleyCost + 4.5f * elevPenalty);

                if (hasPenalty)
                    cost += nearRiverPenalty[nIdx];

                // Keep middle of ocean-to-ocean rivers sweeping inland rather than hugging the outer rim.
                var distToStart = Math.Max(Math.Abs(nx - sx), Math.Abs(ny - sy));
                var distToGoal = Math.Max(Math.Abs(nx - gx), Math.Abs(ny - gy));
                if (distToStart > 3 && distToGoal > 3 && distOriginSq > (_maxLandRadius - 6f) * (_maxLandRadius - 6f))
                    cost += 7.5f;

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

    private static List<Vector2> SmoothRiverPath(List<Vector2> raw, List<Box2> obstacles, int iterations)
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

                next.Add(IsInsideAnyBox(q, obstacles) ? p0 : q);
                if (i < current.Count - 2)
                    next.Add(IsInsideAnyBox(r, obstacles) ? p1 : r);
            }

            next.Add(current[^1]);
            current = next;
        }

        return current;
    }

    private void EmitRiverPolyline(
        List<Vector2> path,
        float startWidth,
        float endWidth,
        bool useNoiseWidth,
        float wobbleAmp,
        int salt,
        List<Box2> obstacles,
        List<MedievalRiverSegment> target)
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

                    // Gently taper displacement down if nearing a static chunk/POI exclusion box.
                    var chosen = pt;
                    ReadOnlySpan<float> scales = [1f, 0.7f, 0.45f, 0.25f];
                    for (var si = 0; si < scales.Length; si++)
                    {
                        var candidate = pt + perp * (desiredOffset * scales[si]);
                        if (!IsInsideAnyBox(candidate, obstacles))
                        {
                            chosen = candidate;
                            break;
                        }
                    }

                    pt = chosen;
                }
            }

            displaced[i] = pt;
        }

        // One light averaging pass rounds off any transition near static obstacle boundaries.
        for (var i = 1; i < displaced.Length - 1; i++)
        {
            var avg = displaced[i - 1] * 0.2f + displaced[i] * 0.6f + displaced[i + 1] * 0.2f;
            if (!IsInsideAnyBox(avg, obstacles))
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

    private void CaptureProceduralRiversIntoEnd(MedievalRiverNodeData endNode, int salt, List<Box2> obstacles)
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
            tileIndices, _roadSegments, _bridges, _riverSegments, _riverExclusionZones,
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

    // Bitflags stored in unified waterHalo grid (covers both rivers and lakes seamlessly):
    private const byte WaterMaskIsLand = 1 << 0;
    private const byte WaterMaskIsRiver = 1 << 1;
    private const byte WaterMaskIsLake = 1 << 2;

    private enum WaterMaskTarget : byte
    {
        LandBank = 0,
        RiverLand = 1,
        LakeLand = 2
    }

    private static bool MatchesWaterTarget(byte cell, WaterMaskTarget target)
    {
        return target switch
        {
            WaterMaskTarget.LandBank => (cell & WaterMaskIsLand) != 0 && (cell & WaterMaskIsRiver) == 0 && (cell & WaterMaskIsLake) == 0,
            WaterMaskTarget.RiverLand => (cell & WaterMaskIsLand) != 0 && (cell & WaterMaskIsRiver) != 0,
            _ => (cell & WaterMaskIsLand) != 0 && (cell & WaterMaskIsLake) != 0
        };
    }

    private bool IsRawLakeAt(Vector2i tileIndices, float cont, bool isRiverChannel, IReadOnlyList<Box2> exclusionZones)
    {
        if (!Config.EnableLakes || isRiverChannel || cont <= 0.2f)
            return false;

        var worldPos = new Vector2(tileIndices.X + 0.5f, tileIndices.Y + 0.5f);
        if (IsInsideAnyBox(worldPos, exclusionZones))
            return false;

        var rel = worldPos - WorldOrigin;
        var lakeValue = _lakeNoise.GetNoise(rel.X, rel.Y);
        if (lakeValue >= Config.LakeNoiseThreshold)
            return false;

        var elevNoise = _elevationNoise.GetNoise(rel.X, rel.Y);
        var elevation = Math.Clamp(cont * 0.55f + elevNoise * 0.45f, -1.5f, 1.5f);
        return elevation < Config.LakeMaxElevation;
    }

    private byte EvaluateWaterMaskCell(
        Vector2i tileIndices,
        float cont,
        IReadOnlyList<MedievalRiverSegment> riverSegments,
        IReadOnlyList<Box2> exclusionZones)
    {
        byte mask = 0;
        if (cont >= 0f)
            mask |= WaterMaskIsLand;

        var isRiver = IsRiverChannelAt(tileIndices, riverSegments);
        if (isRiver)
            mask |= WaterMaskIsRiver;
        else if (IsRawLakeAt(tileIndices, cont, isRiverChannel: false, exclusionZones))
            mask |= WaterMaskIsLake;

        return mask;
    }

    private static bool IsRiverChannelAt(
        Vector2i tileIndices,
        IReadOnlyList<MedievalRiverSegment> riverSegments)
    {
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
        IReadOnlyList<Box2> exclusionZones,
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
                continentalness, -1.5f, 0f, 0f, 0f, 0f, coastDistance,
                IsWater: true, IsRiver: false, IsLake: false, IsRoad: false, IsBridge: false,
                MedievalTemperatureBand.Normal, MedievalWorldGenBiome.DeepOcean,
                deepProto?.Tile ?? "Space", deepProto?.WaterEntity);
        }

        // Voronoi region center enforces BiomeMinSizeTiles..BiomeMaxSizeTiles with configurable border diffusion.
        var regionRel = SampleVoronoiBiomeCenter(rel, tileIndices);
        var elevNoise = _elevationNoise.GetNoise(rel.X, rel.Y);
        var elevation = Math.Clamp(continentalness * 0.55f + elevNoise * 0.45f, -1.5f, 1.5f);
        var temperature = _temperatureNoise.GetNoise(regionRel.X, regionRel.Y);
        var humidity = _humidityNoise.GetNoise(regionRel.X, regionRel.Y);
        var tempBand = ClassifyTemperatureBand(temperature);

        var riverRidge = 1f - MathF.Abs(_riverNoise.GetNoise(rel.X, rel.Y));
        var lakeValue = _lakeNoise.GetNoise(rel.X, rel.Y);

        var bandNoise01 = Math.Clamp(_coastBandNoise.GetNoise(rel.X, rel.Y) * 0.5f + 0.5f, 0f, 1f);
        // Lower-frequency noise for shallow depth bands prevents checkerboard 1-tile jumps along diagonal banks.
        var depthNoise01 = Math.Clamp(_coastBandNoise.GetNoise(rel.X * 0.35f, rel.Y * 0.35f) * 0.5f + 0.5f, 0f, 1f);
        var localBeachWidth = BeachMinTiles + (int) MathF.Round((BeachMaxTiles - BeachMinTiles) * bandNoise01);
        var localSandWaterWidth = CoastSandWaterMinTiles + (int) MathF.Round((CoastSandWaterMaxTiles - CoastSandWaterMinTiles) * bandNoise01);
        var localRiverBeachWidth = RiverBeachMinTiles + (int) MathF.Round((RiverBeachMaxTiles - RiverBeachMinTiles) * bandNoise01);
        var localRiverShallowWidth = RiverShallowMinTiles + (int) MathF.Round((RiverShallowMaxTiles - RiverShallowMinTiles) * depthNoise01);
        var localLakeBeachWidth = LakeBeachMinTiles + (int) MathF.Round((LakeBeachMaxTiles - LakeBeachMinTiles) * bandNoise01);
        var localLakeShallowWidth = LakeShallowMinTiles + (int) MathF.Round((LakeShallowMaxTiles - LakeShallowMinTiles) * depthNoise01);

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

        var excludedFromProcWater = IsInsideAnyBox(worldPos, exclusionZones);
        bool isRiverChannel;
        bool isRawLake;
        if (riverHalo != null)
        {
            var rv = riverHalo[(ly + riverHaloPad) * riverHaloWidth + (lx + riverHaloPad)];
            isRiverChannel = (rv & WaterMaskIsRiver) != 0;
            isRawLake = (rv & WaterMaskIsLake) != 0;
        }
        else
        {
            isRiverChannel = IsRiverChannelAt(tileIndices, riverSegments);
            isRawLake = !excludedFromProcWater && Config.EnableLakes && !isRiverChannel &&
                        continentalness > 0.2f && lakeValue < Config.LakeNoiseThreshold && elevation < Config.LakeMaxElevation;
        }

        var isRiver = false;
        var isRiverBeach = false;
        var isLakeBeach = false;
        var isRiverCoastExit = false;
        var riverDepth = RiverDepth.None;
        var lakeDepth = RiverDepth.None;
        var isLake = false;
        var isRoad = false;
        var isBridge = false;

        if (coastalLayer == CoastalLayer.None)
        {
            if (isRiverChannel)
            {
                isRiver = true;
                riverDepth = ComputeWaterDepth(
                    tileIndices, riverHalo, riverHaloPad, riverHaloWidth, lx, ly,
                    localRiverShallowWidth, RiverShallowMaxTiles, riverSegments, exclusionZones);
            }
            else if (isRawLake)
            {
                isLake = true;
                lakeDepth = ComputeWaterDepth(
                    tileIndices, riverHalo, riverHaloPad, riverHaloWidth, lx, ly,
                    localLakeShallowWidth, LakeShallowMaxTiles, riverSegments, exclusionZones);
            }
            else
            {
                if (RiverBeachMaxTiles > 0 && riverSegments.Count > 0 && localRiverBeachWidth > 0)
                {
                    var distToRiverSq = riverHalo != null
                        ? FindNearestWaterTargetDistSqCached(riverHalo, riverHaloPad, riverHaloWidth, lx, ly, WaterMaskTarget.RiverLand, RiverBeachMaxTiles)
                        : FindNearestWaterMaskDistSqDirect(tileIndices, WaterMaskTarget.RiverLand, RiverBeachMaxTiles, riverSegments, exclusionZones);

                    if (distToRiverSq <= localRiverBeachWidth * localRiverBeachWidth)
                        isRiverBeach = true;
                }

                if (!isRiverBeach && LakeBeachMaxTiles > 0 && Config.EnableLakes && localLakeBeachWidth > 0)
                {
                    var distToLakeSq = riverHalo != null
                        ? FindNearestWaterTargetDistSqCached(riverHalo, riverHaloPad, riverHaloWidth, lx, ly, WaterMaskTarget.LakeLand, LakeBeachMaxTiles)
                        : FindNearestWaterMaskDistSqDirect(tileIndices, WaterMaskTarget.LakeLand, LakeBeachMaxTiles, riverSegments, exclusionZones);

                    if (distToLakeSq <= localLakeBeachWidth * localLakeBeachWidth)
                        isLakeBeach = true;
                }
            }
        }
        else if (coastalLayer is CoastalLayer.DryBeach or CoastalLayer.ShallowRiver or CoastalLayer.DeepSeabed or CoastalLayer.ShallowsWater && isRiverChannel)
        {
            isRiver = true;
            isRiverCoastExit = true;
            // On DryBeach and ShallowRiver, keep shallow river water along the banks so it connects seamlessly
            // with the continent beach's shallow water strip instead of cutting off abruptly!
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
                      || isRiver || isLake;

        var isColdCoast = tempBand is MedievalTemperatureBand.VeryCold or MedievalTemperatureBand.Cold;
        var beachBiomeType = isColdCoast ? MedievalWorldGenBiome.RockyBeach : MedievalWorldGenBiome.Beach;

        MedievalWorldGenBiome biome;
        if (coastalLayer == CoastalLayer.DeepOcean)
            biome = MedievalWorldGenBiome.DeepOcean;
        else if (isRiver)
            biome = MedievalWorldGenBiome.River;
        else if (isLake)
            biome = MedievalWorldGenBiome.Lake;
        else if (coastalLayer != CoastalLayer.None || isRiverBeach || isLakeBeach)
            biome = beachBiomeType;
        else
            biome = PickLandBiome(tempBand, elevation, humidity);

        // Clean straight rectangular bridges win over water/river/coast; roads only paint dry land.
        var distToRoad = float.MaxValue;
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

        string tileId;
        string? waterEntity = null;

        if (isBridge)
        {
            tileId = bridgeKind == MedievalBridgeKind.Stone ? Config.StoneBridgeTile : Config.WoodBridgeTile;
        }
        else if (isRoad)
        {
            var isEdge = distToRoad > Config.RoadWidth * 0.38f && Hash01(Seed, tileIndices.X, tileIndices.Y, 9) > 0.55f;
            tileId = isEdge ? Config.RoadEdgeTile : Config.RoadTile;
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
        else if (isLake)
        {
            var lp = GetBiomeProto(MedievalWorldGenBiome.Lake);
            if (lakeDepth == RiverDepth.Shallow)
            {
                tileId = lp?.Tile ?? "FloorDesert";
                waterEntity = lp?.WaterEntity ?? "FloorWaterEntity";
            }
            else
            {
                tileId = lp?.DeepWaterTile ?? "InvisibleFloorSpace";
                waterEntity = lp?.DeepWaterEntity ?? "MedievalWaterDeepDarkEntity";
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
                tileId = !string.IsNullOrEmpty(bp.VariantTile) && Hash01(Seed, tileIndices.X, tileIndices.Y, 3) < bp.VariantChance
                    ? bp.VariantTile
                    : bp.Tile;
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
            lakeValue,
            coastDistance,
            isWater,
            isRiver,
            isLake,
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
                var solid = cont >= 0f && !IsRiverChannelAt(sampleTile, _riverSegments) && !IsRawLakeAt(sampleTile, cont, false, _riverExclusionZones);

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
        IReadOnlyList<Box2> exclusionZones)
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
        IReadOnlyList<Box2> exclusionZones)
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
                -1.5f, -1.5f, 0f, 0f, 0f, 0f, IslandRadius - minDist,
                IsWater: true, IsRiver: false, IsLake: false, IsRoad: false, IsBridge: false,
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
        var needWaterHalo = waterHaloPad > 0 && (localRivers.Count > 0 || Config.EnableLakes);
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
        if (Config.EnableBridges && localBridges.Count > 0)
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

    private List<Box2> CollectExclusionZones(Box2 regionBounds)
    {
        var result = new List<Box2>();
        if (_riverExclusionZones.Count == 0)
            return result;

        for (var i = 0; i < _riverExclusionZones.Count; i++)
        {
            if (_riverExclusionZones[i].Intersects(regionBounds))
                result.Add(_riverExclusionZones[i]);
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

    private bool TryFindFirstLineRiverIntersection(Vector2 a, Vector2 b, out Vector2 hitPoint, out Vector2 riverDir)
    {
        hitPoint = Vector2.Zero;
        riverDir = Vector2.UnitX;
        if (_riverSegments.Count == 0)
            return false;

        var lineBounds = new Box2(Vector2.Min(a, b), Vector2.Max(a, b));
        var bestT = float.MaxValue;
        var found = false;

        for (var i = 0; i < _riverSegments.Count; i++)
        {
            var seg = _riverSegments[i];
            if (!seg.Bounds.Intersects(lineBounds))
                continue;

            if (!TrySegmentIntersection(a, b, seg.Start, seg.End, out var t, out var pt))
                continue;

            if (t < bestT)
            {
                bestT = t;
                hitPoint = pt;
                var d = seg.End - seg.Start;
                riverDir = d.LengthSquared() > 0.0001f ? Vector2.Normalize(d) : Vector2.UnitX;
                found = true;
            }
        }

        return found;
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

    private static bool IsInsideAnyBox(Vector2 point, IReadOnlyList<Box2> boxes)
    {
        for (var i = 0; i < boxes.Count; i++)
        {
            if (boxes[i].Contains(point))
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
