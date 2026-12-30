using System.Numerics;
using Robust.Shared.Noise;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Palette entry mapping a fixed RGB color inside biome_map.png to a <see cref="MedievalWorldGenBiome"/>.
/// Single source of truth shared between the SS14 server and SPWorldGen brush editor.
/// </summary>
public readonly record struct MedievalBiomePaletteEntry(
    MedievalWorldGenBiome Biome,
    byte R,
    byte G,
    byte B,
    string Hex,
    string LabelRu);

public sealed class MedievalAmbientMaskData
{
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
}

/// <summary>
/// Pure C# container for optional manual world-gen image layers mapped onto [-radius..+radius] around WorldOrigin:
/// - ContinentMask: grayscale 0..255 (row 0 = North / +Y, col 0 = West / -X), bilinearly sampled.
/// - Heightmap: grayscale 0..255 (128 ≈ sea/flatland, 255 = high peaks, 0 = deep basin), bilinearly sampled.
/// - BiomeMap: byte array storing <see cref="MedievalWorldGenBiome"/> values or <see cref="UnsetBiome"/> (255 = procedural).
/// Zero ECS / ImageSharp dependencies so both Content.Server and SPWorldGen share the exact same logic.
/// </summary>
public sealed class MedievalWorldGenImageMaps
{
    public const byte UnsetBiome = byte.MaxValue;

    public static readonly MedievalBiomePaletteEntry[] BiomePalette =
    [
        new(MedievalWorldGenBiome.DeepOcean, 11, 18, 29, "#0b121d", "Океан"),
        new(MedievalWorldGenBiome.Beach, 224, 202, 142, "#e0ca8e", "Пляж"),
        new(MedievalWorldGenBiome.RockyBeach, 124, 122, 126, "#7c7a7e", "Скальн. пляж"),
        new(MedievalWorldGenBiome.Swamp, 66, 88, 62, "#42583e", "Болото"),
        new(MedievalWorldGenBiome.Plains, 108, 156, 78, "#6c9c4e", "Равнины"),
        new(MedievalWorldGenBiome.Forest, 54, 108, 56, "#366c38", "Лес"),
        new(MedievalWorldGenBiome.Taiga, 154, 118, 56, "#9a7638", "Тайга"),
        new(MedievalWorldGenBiome.Hills, 126, 104, 72, "#7e6848", "Холмы"),
        new(MedievalWorldGenBiome.Mountain, 134, 136, 142, "#86888e", "Горы"),
        new(MedievalWorldGenBiome.Snow, 224, 236, 246, "#e0ecf6", "Снег"),
        new(MedievalWorldGenBiome.Tundra, 156, 182, 174, "#9cb6ae", "Тундра"),
        new(MedievalWorldGenBiome.Savanna, 182, 166, 78, "#b6a64e", "Саванна"),
        new(MedievalWorldGenBiome.Desert, 218, 188, 118, "#dabc76", "Пустыня"),
        new(MedievalWorldGenBiome.Badlands, 176, 114, 72, "#b07248", "Пустоши")
    ];

    /// <summary>
    /// Optional runtime-registered custom biome slots (byte IDs 16..254) used by SPWorldGen
    /// so mappers can add/remove extra biome slots beyond the 15 base enum values.
    /// Empty by default on the SS14 server.
    /// </summary>
    public static MedievalBiomePaletteEntry[] CustomBiomePalette = Array.Empty<MedievalBiomePaletteEntry>();

    public byte[]? ContinentMask { get; init; }
    public int MaskWidth { get; init; }
    public int MaskHeight { get; init; }

    public byte[]? Heightmap { get; init; }
    public int HeightWidth { get; init; }
    public int HeightHeight { get; init; }

    public byte[]? BiomeMap { get; init; }
    public int BiomeWidth { get; init; }
    public int BiomeHeight { get; init; }

    public byte[]? RiverMask { get; init; }
    public int RiverWidth { get; init; }
    public int RiverHeight { get; init; }

    public byte[]? RoadMask { get; init; }
    public byte[]? RoadTypeMap { get; init; }
    public int RoadWidth { get; init; }
    public int RoadHeight { get; init; }

    public Dictionary<string, MedievalAmbientMaskData>? AmbientMasks { get; init; }

    public string VersionTag { get; init; } = string.Empty;

    public bool HasContinentMask => ContinentMask != null && MaskWidth > 0 && MaskHeight > 0;
    public bool HasHeightmap => Heightmap != null && HeightWidth > 0 && HeightHeight > 0;
    public bool HasBiomeMap => BiomeMap != null && BiomeWidth > 0 && BiomeHeight > 0;
    public bool HasRiverMask => RiverMask != null && RiverWidth > 0 && RiverHeight > 0;
    public bool HasRoadMask => RoadMask != null && RoadWidth > 0 && RoadHeight > 0;

    public bool HasAmbientMask(string? layerId)
    {
        return !string.IsNullOrEmpty(layerId) &&
               AmbientMasks != null &&
               AmbientMasks.TryGetValue(layerId, out var m) &&
               m.Data.Length > 0 && m.Width > 0 && m.Height > 0;
    }

    /// <summary>
    /// Converts an RGBA pixel from biome_map.png to a biome enum byte using Euclidean nearest-palette matching
    /// (protects against Photoshop/Krita anti-aliasing along painted boundaries). Transparent pixels become <see cref="UnsetBiome"/>.
    /// </summary>
    public static byte MatchBiomeColor(byte r, byte g, byte b, byte a)
    {
        if (a < 32)
            return UnsetBiome;

        // Treat legacy removed Lake biome color (#348ab2) as unset instead of mapping to an unrelated land biome.
        if (Math.Abs(r - 52) <= 4 && Math.Abs(g - 138) <= 4 && Math.Abs(b - 178) <= 4)
            return UnsetBiome;

        var bestDist = int.MaxValue;
        var bestBiome = UnsetBiome;
        for (var i = 0; i < BiomePalette.Length; i++)
        {
            var e = BiomePalette[i];
            var dr = r - e.R;
            var dg = g - e.G;
            var db = b - e.B;
            var d = dr * dr + dg * dg + db * db;
            if (d < bestDist)
            {
                bestDist = d;
                bestBiome = (byte) e.Biome;
            }
        }

        var custom = CustomBiomePalette;
        for (var i = 0; i < custom.Length; i++)
        {
            var e = custom[i];
            var dr = r - e.R;
            var dg = g - e.G;
            var db = b - e.B;
            var d = dr * dr + dg * dg + db * db;
            if (d < bestDist)
            {
                bestDist = d;
                bestBiome = (byte) e.Biome;
            }
        }

        return bestBiome;
    }

    public static (byte R, byte G, byte B, byte A) GetBiomeColor(byte biomeByte)
    {
        if (biomeByte == UnsetBiome)
            return (0, 0, 0, 0);

        for (var i = 0; i < BiomePalette.Length; i++)
        {
            if ((byte) BiomePalette[i].Biome == biomeByte)
                return (BiomePalette[i].R, BiomePalette[i].G, BiomePalette[i].B, 255);
        }

        var custom = CustomBiomePalette;
        for (var i = 0; i < custom.Length; i++)
        {
            if ((byte) custom[i].Biome == biomeByte)
                return (custom[i].R, custom[i].G, custom[i].B, 255);
        }

        return (0, 0, 0, 0);
    }

    public static MedievalTemperatureBand DeriveTemperatureBand(MedievalWorldGenBiome biome)
    {
        return biome switch
        {
            MedievalWorldGenBiome.Snow => MedievalTemperatureBand.VeryCold,
            MedievalWorldGenBiome.Tundra or MedievalWorldGenBiome.Taiga or MedievalWorldGenBiome.RockyBeach => MedievalTemperatureBand.Cold,
            MedievalWorldGenBiome.Savanna or MedievalWorldGenBiome.Badlands => MedievalTemperatureBand.Warm,
            MedievalWorldGenBiome.Desert => MedievalTemperatureBand.VeryWarm,
            _ => MedievalTemperatureBand.Normal
        };
    }

    /// <summary>
    /// Samples ContinentMask (0..1) with bilinear interpolation over [-radius..+radius].
    /// </summary>
    public float SampleContinentMask01(Vector2 rel, float radius)
    {
        if (!HasContinentMask)
            return 0f;

        return SampleGrayBilinear(ContinentMask!, MaskWidth, MaskHeight, rel, radius);
    }

    /// <summary>
    /// Samples Heightmap (0..1) with bilinear interpolation over [-radius..+radius].
    /// </summary>
    public float SampleHeightmap01(Vector2 rel, float radius)
    {
        if (!HasHeightmap)
            return 0.5f;

        return SampleGrayBilinear(Heightmap!, HeightWidth, HeightHeight, rel, radius);
    }

    /// <summary>
    /// Samples RiverMask (0..1) with bilinear interpolation over [-radius..+radius].
    /// </summary>
    public float SampleRiverMask01(Vector2 rel, float radius)
    {
        if (!HasRiverMask)
            return 0f;

        return SampleGrayBilinear(RiverMask!, RiverWidth, RiverHeight, rel, radius);
    }

    /// <summary>
    /// Decodes an RGBA pixel from road_mask.png into (maskStrength 0..255, roadTypeByteId 0..254).
    /// Supports both legacy grayscale white masks (typeId = 0 -> Config.RoadTile) and colored road types.
    /// </summary>
    public static (byte Mask, byte TypeId) DecodeRoadPixel(
        byte r, byte g, byte b, byte a,
        ReadOnlySpan<(byte ByteId, byte R, byte G, byte B)> palette)
    {
        if (a < 16)
            return (0, 0);

        var maxC = Math.Max(r, Math.Max(g, b));
        var minC = Math.Min(r, Math.Min(g, b));
        if (maxC < 16)
            return (0, 0);

        if (palette.Length > 0)
        {
            var isNearWhite = minC >= 232;
            var bestDist = int.MaxValue;
            byte bestId = 0;
            for (var i = 0; i < palette.Length; i++)
            {
                var e = palette[i];
                var dr = r - e.R;
                var dg = g - e.G;
                var db = b - e.B;
                var d = dr * dr + dg * dg + db * db;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = e.ByteId;
                }
            }

            if (bestDist <= 42 * 42 && !isNearWhite)
                return (a, bestId);

            // Strongly colored pixels (even slightly darkened/anti-aliased) snap to the closest road type.
            if (maxC - minC >= 22 && maxC >= 36)
                return (a, bestId);
        }

        var lum = 0.299f * r + 0.587f * g + 0.114f * b;
        var m = (byte) Math.Clamp(MathF.Round(lum * (a / 255f)), 0f, 255f);
        return (m, 0);
    }

    /// <summary>
    /// Samples RoadTypeMap (nearest pixel so road type IDs never interpolate across borders).
    /// Returns true if a non-zero custom road type ID is stored at <paramref name="rel"/>.
    /// </summary>
    public bool TrySampleRoadTypeRaw(Vector2 rel, float radius, out byte typeId)
    {
        typeId = 0;
        if (RoadTypeMap == null || RoadWidth <= 0 || RoadHeight <= 0 || radius <= 0.1f)
            return false;

        var u = (rel.X / radius) * 0.5f + 0.5f;
        var v = 0.5f - (rel.Y / radius) * 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return false;

        var px = Math.Clamp((int) MathF.Round(u * (RoadWidth - 1)), 0, RoadWidth - 1);
        var py = Math.Clamp((int) MathF.Round(v * (RoadHeight - 1)), 0, RoadHeight - 1);
        var raw = RoadTypeMap[py * RoadWidth + px];
        if (raw == 0)
            return false;

        typeId = raw;
        return true;
    }

    /// <summary>
    /// Samples RoadMask (0..1) with bilinear interpolation over [-radius..+radius].
    /// </summary>
    public float SampleRoadMask01(Vector2 rel, float radius)
    {
        if (!HasRoadMask)
            return 0f;

        return SampleGrayBilinear(RoadMask!, RoadWidth, RoadHeight, rel, radius);
    }

    /// <summary>
    /// Samples a named ambient grayscale mask (0..1) with bilinear interpolation over [-radius..+radius].
    /// </summary>
    public float SampleAmbientMask01(string layerId, Vector2 rel, float radius)
    {
        if (AmbientMasks == null || !AmbientMasks.TryGetValue(layerId, out var m) ||
            m.Data.Length == 0 || m.Width <= 0 || m.Height <= 0)
        {
            return 0f;
        }

        return SampleGrayBilinear(m.Data, m.Width, m.Height, rel, radius);
    }

    /// <summary>
    /// Reads the exact nearest pixel from BiomeMap without border diffusion (used for water/lake halo masks).
    /// </summary>
    public bool TrySampleBiomeRaw(Vector2 rel, float radius, out MedievalWorldGenBiome biome)
    {
        biome = default;
        if (!HasBiomeMap || radius <= 0.1f)
            return false;

        var u = (rel.X / radius) * 0.5f + 0.5f;
        var v = 0.5f - (rel.Y / radius) * 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return false;

        var px = Math.Clamp((int) MathF.Round(u * (BiomeWidth - 1)), 0, BiomeWidth - 1);
        var py = Math.Clamp((int) MathF.Round(v * (BiomeHeight - 1)), 0, BiomeHeight - 1);
        var raw = BiomeMap![py * BiomeWidth + px];
        if (raw == UnsetBiome)
            return false;

        biome = (MedievalWorldGenBiome) raw;
        return true;
    }

    /// <summary>
    /// Evaluates whether a painted biome (e.g. Lake) occupies world-relative position <paramref name="rel"/>
    /// using a C2-smooth 4x4 cubic B-spline filter over the binary indicator grid, eliminating blocky
    /// nearest-neighbor pixel staircases when the biome map is scaled up to large worlds.
    /// </summary>
    public bool IsPaintedBiomeSmoothed(Vector2 rel, float radius, MedievalWorldGenBiome target, float threshold = 0.40f)
    {
        if (!HasBiomeMap || radius <= 0.1f)
            return false;

        var u = (rel.X / radius) * 0.5f + 0.5f;
        var v = 0.5f - (rel.Y / radius) * 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return false;

        var fx = u * (BiomeWidth - 1);
        var fy = v * (BiomeHeight - 1);
        var ix = (int) MathF.Floor(fx);
        var iy = (int) MathF.Floor(fy);
        var tx = fx - ix;
        var ty = fy - iy;

        var wx0 = BSpline0(tx);
        var wx1 = BSpline1(tx);
        var wx2 = BSpline2(tx);
        var wx3 = BSpline3(tx);

        var wy0 = BSpline0(ty);
        var wy1 = BSpline1(ty);
        var wy2 = BSpline2(ty);
        var wy3 = BSpline3(ty);

        var targetByte = (byte) target;
        var map = BiomeMap!;
        var maxX = BiomeWidth - 1;
        var maxY = BiomeHeight - 1;

        var sum = 0f;
        for (var oy = -1; oy <= 2; oy++)
        {
            var py = Math.Clamp(iy + oy, 0, maxY);
            var row = py * BiomeWidth;
            var rowSum = 0f;
            for (var ox = -1; ox <= 2; ox++)
            {
                var px = Math.Clamp(ix + ox, 0, maxX);
                if (map[row + px] == targetByte)
                {
                    rowSum += ox switch
                    {
                        -1 => wx0,
                        0 => wx1,
                        1 => wx2,
                        _ => wx3
                    };
                }
            }

            var wyVal = oy switch
            {
                -1 => wy0,
                0 => wy1,
                1 => wy2,
                _ => wy3
            };
            sum += rowSum * wyVal;
        }

        return sum >= threshold;

        static float BSpline0(float t) { var m = 1f - t; return (m * m * m) / 6f; }
        static float BSpline1(float t) => (3f * t * t * t - 6f * t * t + 4f) / 6f;
        static float BSpline2(float t) => (-3f * t * t * t + 3f * t * t + 3f * t + 1f) / 6f;
        static float BSpline3(float t) => (t * t * t) / 6f;
    }

    /// <summary>
    /// Samples BiomeMap at world-relative coordinates with optional noise-based border diffusion
    /// matching the procedural Voronoi transition feel. Returns false if the pixel is <see cref="UnsetBiome"/>.
    /// </summary>
    public bool TrySampleBiome(
        Vector2 rel,
        float radius,
        Vector2i tileIndices,
        int seed,
        float diffusionRadiusTiles,
        float diffusionStrength,
        FastNoiseLite diffusionNoise,
        out MedievalWorldGenBiome biome)
    {
        biome = default;
        if (!HasBiomeMap || radius <= 0.1f)
            return false;

        var u = (rel.X / radius) * 0.5f + 0.5f;
        // Row 0 = North (+Y) to match Photoshop/Krita/SPWorldGen top-down orientation.
        var v = 0.5f - (rel.Y / radius) * 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return false;

        var fx = u * (BiomeWidth - 1);
        var fy = v * (BiomeHeight - 1);
        var px = Math.Clamp((int) MathF.Round(fx), 0, BiomeWidth - 1);
        var py = Math.Clamp((int) MathF.Round(fy), 0, BiomeHeight - 1);
        var raw = BiomeMap![py * BiomeWidth + px];

        if (diffusionRadiusTiles > 0f && diffusionStrength > 0f)
        {
            var jitterAngle = Hash01(seed, tileIndices.X, tileIndices.Y, 1301) * MathF.Tau;
            var n01 = Math.Clamp(diffusionNoise.GetNoise(rel.X, rel.Y) * 0.5f + 0.5f, 0f, 1f);
            var amp = diffusionRadiusTiles * diffusionStrength * (0.35f + 0.65f * n01);
            var dRelX = rel.X + MathF.Cos(jitterAngle) * amp;
            var dRelY = rel.Y + MathF.Sin(jitterAngle) * amp;
            var du = (dRelX / radius) * 0.5f + 0.5f;
            var dv = 0.5f - (dRelY / radius) * 0.5f;
            if (du >= 0f && du <= 1f && dv >= 0f && dv <= 1f)
            {
                var dpx = Math.Clamp((int) MathF.Round(du * (BiomeWidth - 1)), 0, BiomeWidth - 1);
                var dpy = Math.Clamp((int) MathF.Round(dv * (BiomeHeight - 1)), 0, BiomeHeight - 1);
                var neighbor = BiomeMap[dpy * BiomeWidth + dpx];
                if (neighbor != UnsetBiome && neighbor != raw)
                    raw = neighbor;
            }
        }

        if (raw == UnsetBiome)
            return false;

        biome = (MedievalWorldGenBiome) raw;
        return true;
    }

    private static float SampleGrayBilinear(byte[] data, int w, int h, Vector2 rel, float radius)
    {
        if (radius <= 0.1f)
            return 0f;

        var u = (rel.X / radius) * 0.5f + 0.5f;
        var v = 0.5f - (rel.Y / radius) * 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return 0f;

        var fx = u * (w - 1);
        var fy = v * (h - 1);
        var x0 = (int) MathF.Floor(fx);
        var y0 = (int) MathF.Floor(fy);
        var x1 = Math.Min(x0 + 1, w - 1);
        var y1 = Math.Min(y0 + 1, h - 1);
        var tx = fx - x0;
        var ty = fy - y0;

        var p00 = data[y0 * w + x0];
        var p10 = data[y0 * w + x1];
        var p01 = data[y1 * w + x0];
        var p11 = data[y1 * w + x1];

        var top = p00 + (p10 - p00) * tx;
        var bot = p01 + (p11 - p01) * tx;
        return (top + (bot - top) * ty) / 255f;
    }

    private static float Hash01(int seed, int x, int y, int salt)
    {
        unchecked
        {
            var h = (uint) seed * 0x9E3779B9u;
            h ^= (uint) x * 0x85EBCA6Bu;
            h ^= (uint) y * 0xC2B2AE35u;
            h ^= (uint) salt * 0x27D4EB2Fu;
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            h *= 0x846CA68Bu;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777216f;
        }
    }
}
