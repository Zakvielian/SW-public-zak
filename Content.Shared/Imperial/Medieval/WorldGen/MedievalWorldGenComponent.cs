using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Attached to any MapGrid to enable independent Minecraft-inspired procedural terrain generation.
/// Works standalone (direct area generation API) or automatically plugs into the chunking system
/// via <see cref="Content.Shared.Imperial.Medieval.Chunking.MedievalChunkPopulateEvent"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalWorldGenComponent : Component
{
    [DataField, AutoNetworkedField]
    public ProtoId<MedievalWorldGenConfigPrototype> ConfigProto = "MedievalDefaultWorldGen";

    [DataField, AutoNetworkedField]
    public int Seed = 1337;

    [DataField, AutoNetworkedField]
    public Vector2 WorldOrigin = Vector2.Zero;

    [DataField, AutoNetworkedField]
    public float IslandRadius = 768f;

    /// <summary>
    /// Overrides config coastal river-water band min/max along continent beach when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int CoastSandWaterMinTiles = -1;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int CoastSandWaterMaxTiles = -1;

    /// <summary>
    /// Overrides config deep water over seabed width after shallow river water when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int CoastDeepSeabedTiles = -1;

    /// <summary>
    /// Overrides config shallow-water-with-InvisibleFloorSpace width when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int CoastShallowsWaterTiles = -1;

    /// <summary>
    /// Overrides config empty shallow-water rim width (before Space/ocean) when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int CoastShallowsEmptyTiles = -1;

    /// <summary>
    /// Overrides config biome diffusion transition width (in tiles) when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float BiomeDiffusionRadiusTiles = -1f;

    /// <summary>
    /// Overrides config biome diffusion intensity (0..1) when &gt;= 0.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float BiomeDiffusionStrength = -1f;

    [DataField, AutoNetworkedField]
    public bool Enabled = true;
}
