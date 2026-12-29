using Robust.Shared.GameStates;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Marks a space map so it provides planet-like breathable atmosphere and gravity everywhere
/// (including over empty Space / sea) without BiomeComponent and without a day/night light cycle.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalSpaceWorldComponent : Component
{
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool EnableBreathableAtmosphere = true;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool EnableGravity = true;

    /// <summary>
    /// Steady ambient light color (used instead of LightCycleComponent / sun shadows).
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public Color AmbientLightColor = Color.FromHex("#D8B059");

    /// <summary>
    /// Disables simulated GridAtmosphereComponent processing on chunked WorldGen grids on this map
    /// so Monstermos never runs across millions of tiles or crashes during chunk load/unload.
    /// Ships without MedievalWorldGenComponent keep their normal atmosphere simulation.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public bool DisableWorldGridAtmosSimulation = true;
}
