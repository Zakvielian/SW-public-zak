using Robust.Shared.Serialization;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Five discrete climate temperature bands ordered from coldest to hottest.
/// Smooth continuous temperature noise guarantees adjacent tiles never skip bands
/// (e.g. Desert / VeryWarm can never spawn directly next to Snow / VeryCold).
/// </summary>
[Serializable, NetSerializable]
public enum MedievalTemperatureBand : byte
{
    VeryCold = 0,
    Cold = 1,
    Normal = 2,
    Warm = 3,
    VeryWarm = 4
}

/// <summary>
/// Biome categories produced by the independent MedievalWorldGen system.
/// Tile, water entity, beach transition layers, and spawnable object lists are configured
/// per biome via <see cref="MedievalWorldGenBiomePrototype"/> in YAML.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalWorldGenBiome : byte
{
    DeepOcean = 0,
    Beach = 1,
    RockyBeach = 2,
    River = 3,
    Lake = 4,
    Swamp = 5,
    Plains = 6,
    Forest = 7,
    Taiga = 8,
    Hills = 9,
    Mountain = 10,
    Snow = 11,
    Tundra = 12,
    Savanna = 13,
    Desert = 14,
    Badlands = 15
}

/// <summary>
/// Style of automatically generated road bridges across water.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalBridgeKind : byte
{
    Wood = 0,
    Stone = 1
}

/// <summary>
/// Pure deterministic terrain sample for a single tile coordinate.
/// </summary>
public readonly record struct MedievalWorldGenTerrainSample(
    float Continentalness,
    float Elevation,
    float Temperature,
    float Humidity,
    float RiverNoise,
    float LakeNoise,
    float CoastDistance,
    bool IsWater,
    bool IsRiver,
    bool IsLake,
    bool IsRoad,
    bool IsBridge,
    MedievalTemperatureBand TemperatureBand,
    MedievalWorldGenBiome Biome,
    string TileId,
    string? WaterEntityProto,
    MedievalBridgeKind BridgeKind = MedievalBridgeKind.Wood);
