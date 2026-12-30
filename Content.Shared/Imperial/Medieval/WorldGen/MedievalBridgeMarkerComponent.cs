using Robust.Shared.GameStates;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Placed by mappers on maps or inside POI .yml presets to explicitly spawn a bank-to-bank bridge
/// across a nearby river/lake even when no road crosses that spot.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalBridgeMarkerComponent : Component
{
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public string Name = "Bridge";

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public MedievalBridgeMarkerKind Kind = MedievalBridgeMarkerKind.Auto;
}
