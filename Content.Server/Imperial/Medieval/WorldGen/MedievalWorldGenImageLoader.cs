using Content.Shared.Imperial.Medieval.WorldGen;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Loads optional PNG world-gen layers (ContinentMask, Heightmap, BiomeMap) from game Resources/
/// using SixLabors.ImageSharp so the SS14 server matches SPWorldGen 1:1.
/// </summary>
public static class MedievalWorldGenImageLoader
{
    public static MedievalWorldGenImageMaps? LoadFromResources(
        IResourceManager res,
        MedievalWorldGenConfigPrototype config,
        ISawmill? log = null,
        IReadOnlyList<MedievalRoadTypeData>? roadTypes = null)
    {
        var hasAnyAmbient = false;
        for (var i = 0; i < config.AmbientLayers.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(config.AmbientLayers[i].MaskPath))
            {
                hasAnyAmbient = true;
                break;
            }
        }

        var hasAny = !string.IsNullOrWhiteSpace(config.ContinentMaskPath) ||
                     !string.IsNullOrWhiteSpace(config.HeightmapPath) ||
                     !string.IsNullOrWhiteSpace(config.BiomeMapPath) ||
                     !string.IsNullOrWhiteSpace(config.RiverMaskPath) ||
                     !string.IsNullOrWhiteSpace(config.RoadMaskPath) ||
                     hasAnyAmbient;
        if (!hasAny)
            return null;

        byte[]? mask = null;
        int maskW = 0, maskH = 0;
        if (!string.IsNullOrWhiteSpace(config.ContinentMaskPath))
        {
            if (TryLoadGrayscale(res, config.ContinentMaskPath, transparentValue: 0, log, out mask, out maskW, out maskH))
                log?.Info($"Loaded continent mask '{config.ContinentMaskPath}' ({maskW}x{maskH}).");
        }

        byte[]? height = null;
        int heightW = 0, heightH = 0;
        if (!string.IsNullOrWhiteSpace(config.HeightmapPath))
        {
            if (TryLoadGrayscale(res, config.HeightmapPath, transparentValue: 128, log, out height, out heightW, out heightH))
                log?.Info($"Loaded heightmap '{config.HeightmapPath}' ({heightW}x{heightH}).");
        }

        byte[]? biomes = null;
        int biomeW = 0, biomeH = 0;
        if (!string.IsNullOrWhiteSpace(config.BiomeMapPath))
        {
            if (TryLoadBiomeMap(res, config.BiomeMapPath, log, out biomes, out biomeW, out biomeH))
                log?.Info($"Loaded biome map '{config.BiomeMapPath}' ({biomeW}x{biomeH}).");
        }

        byte[]? rivers = null;
        int riverW = 0, riverH = 0;
        if (!string.IsNullOrWhiteSpace(config.RiverMaskPath))
        {
            if (TryLoadGrayscale(res, config.RiverMaskPath, transparentValue: 0, log, out rivers, out riverW, out riverH))
                log?.Info($"Loaded river mask '{config.RiverMaskPath}' ({riverW}x{riverH}).");
        }

        byte[]? roads = null;
        byte[]? roadTypeMap = null;
        int roadW = 0, roadH = 0;
        if (!string.IsNullOrWhiteSpace(config.RoadMaskPath))
        {
            if (TryLoadRoadMask(res, config.RoadMaskPath, roadTypes, log, out roads, out roadTypeMap, out roadW, out roadH))
                log?.Info($"Loaded road mask '{config.RoadMaskPath}' ({roadW}x{roadH}).");
        }

        Dictionary<string, MedievalAmbientMaskData>? ambientMasks = null;
        var ambientTag = string.Empty;
        for (var i = 0; i < config.AmbientLayers.Count; i++)
        {
            var layer = config.AmbientLayers[i];
            if (string.IsNullOrWhiteSpace(layer.Id) || string.IsNullOrWhiteSpace(layer.MaskPath))
                continue;
            if (TryLoadGrayscale(res, layer.MaskPath, transparentValue: 0, log, out var am, out var amW, out var amH) && am != null)
            {
                ambientMasks ??= new Dictionary<string, MedievalAmbientMaskData>(StringComparer.Ordinal);
                ambientMasks[layer.Id] = new MedievalAmbientMaskData { Data = am, Width = amW, Height = amH };
                ambientTag += $"|{layer.Id}={layer.MaskPath}";
                log?.Info($"Loaded ambient mask '{layer.Id}' from '{layer.MaskPath}' ({amW}x{amH}).");
            }
        }

        if (mask == null && height == null && biomes == null && rivers == null && roads == null && ambientMasks == null)
            return null;

        return new MedievalWorldGenImageMaps
        {
            ContinentMask = mask,
            MaskWidth = maskW,
            MaskHeight = maskH,
            Heightmap = height,
            HeightWidth = heightW,
            HeightHeight = heightH,
            BiomeMap = biomes,
            BiomeWidth = biomeW,
            BiomeHeight = biomeH,
            RiverMask = rivers,
            RiverWidth = riverW,
            RiverHeight = riverH,
            RoadMask = roads,
            RoadTypeMap = roadTypeMap,
            RoadWidth = roadW,
            RoadHeight = roadH,
            AmbientMasks = ambientMasks,
            VersionTag = $"{config.ContinentMaskPath}|{config.HeightmapPath}|{config.BiomeMapPath}|{config.RiverMaskPath}|{config.RoadMaskPath}{ambientTag}"
        };
    }

    private static ResPath NormalizePath(string raw)
    {
        var s = raw.Trim().Replace('\\', '/');
        if (!s.StartsWith('/'))
            s = "/" + s;
        return new ResPath(s);
    }

    private static bool TryLoadGrayscale(
        IResourceManager res,
        string rawPath,
        byte transparentValue,
        ISawmill? log,
        out byte[]? data,
        out int width,
        out int height)
    {
        data = null;
        width = 0;
        height = 0;
        var resPath = NormalizePath(rawPath);
        if (!res.ContentFileExists(resPath))
        {
            log?.Warning($"WorldGen image not found: {resPath}");
            return false;
        }

        try
        {
            using var stream = res.ContentFileRead(resPath);
            using var img = Image.Load<Rgba32>(stream);
            var w = img.Width;
            var h = img.Height;
            var buf = new byte[w * h];

            img.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var dst = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        var p = row[x];
                        var lum = 0.299f * p.R + 0.587f * p.G + 0.114f * p.B;
                        var a = p.A / 255f;
                        buf[dst + x] = (byte) Math.Clamp(MathF.Round(lum * a + transparentValue * (1f - a)), 0f, 255f);
                    }
                }
            });

            data = buf;
            width = w;
            height = h;
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"Failed to load WorldGen image '{resPath}': {ex.Message}");
            return false;
        }
    }

    private static bool TryLoadRoadMask(
        IResourceManager res,
        string rawPath,
        IReadOnlyList<MedievalRoadTypeData>? roadTypes,
        ISawmill? log,
        out byte[]? maskData,
        out byte[]? typeData,
        out int width,
        out int height)
    {
        maskData = null;
        typeData = null;
        width = 0;
        height = 0;
        var resPath = NormalizePath(rawPath);
        if (!res.ContentFileExists(resPath))
        {
            log?.Warning($"WorldGen road mask not found: {resPath}");
            return false;
        }

        try
        {
            (byte ByteId, byte R, byte G, byte B)[] palette;
            if (roadTypes != null && roadTypes.Count > 0)
            {
                var palList = new List<(byte, byte, byte, byte)>(roadTypes.Count);
                for (var i = 0; i < roadTypes.Count; i++)
                {
                    var rt = roadTypes[i];
                    if (rt.ByteId != 0 && rt.ByteId != byte.MaxValue)
                        palList.Add((rt.ByteId, rt.R, rt.G, rt.B));
                }
                palette = palList.ToArray();
            }
            else
            {
                palette = Array.Empty<(byte, byte, byte, byte)>();
            }

            using var stream = res.ContentFileRead(resPath);
            using var img = Image.Load<Rgba32>(stream);
            var w = img.Width;
            var h = img.Height;
            var mask = new byte[w * h];
            var types = new byte[w * h];

            img.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var dst = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        var p = row[x];
                        var (m, t) = MedievalWorldGenImageMaps.DecodeRoadPixel(p.R, p.G, p.B, p.A, palette);
                        mask[dst + x] = m;
                        types[dst + x] = t;
                    }
                }
            });

            maskData = mask;
            typeData = types;
            width = w;
            height = h;
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"Failed to load WorldGen road mask '{resPath}': {ex.Message}");
            return false;
        }
    }

    private static bool TryLoadBiomeMap(
        IResourceManager res,
        string rawPath,
        ISawmill? log,
        out byte[]? data,
        out int width,
        out int height)
    {
        data = null;
        width = 0;
        height = 0;
        var resPath = NormalizePath(rawPath);
        if (!res.ContentFileExists(resPath))
        {
            log?.Warning($"WorldGen biome map not found: {resPath}");
            return false;
        }

        try
        {
            using var stream = res.ContentFileRead(resPath);
            using var img = Image.Load<Rgba32>(stream);
            var w = img.Width;
            var h = img.Height;
            var buf = new byte[w * h];

            img.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var dst = y * w;
                    for (var x = 0; x < w; x++)
                    {
                        var p = row[x];
                        buf[dst + x] = MedievalWorldGenImageMaps.MatchBiomeColor(p.R, p.G, p.B, p.A);
                    }
                }
            });

            data = buf;
            width = w;
            height = h;
            return true;
        }
        catch (Exception ex)
        {
            log?.Error($"Failed to load WorldGen biome map '{resPath}': {ex.Message}");
            return false;
        }
    }
}
