using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared.Imperial.Medieval.WorldGen;

/// <summary>
/// Role of a mapper-placed river marker along a named river channel.
/// </summary>
[Serializable, NetSerializable]
public enum MedievalRiverAnchorRole : byte
{
    /// <summary>
    /// Source of an authored river (placed at the headwaters or city canal entrance).
    /// </summary>
    Start = 0,

    /// <summary>
    /// Intermediate point the authored river channel must pass through (ordered by <see cref="MedievalRiverAnchorComponent.Order"/>).
    /// </summary>
    Waypoint = 1,

    /// <summary>
    /// Mouth/confluence of the river. Procedural rivers passing within <see cref="MedievalRiverAnchorComponent.CaptureRadius"/>
    /// automatically bend and flow into this marker.
    /// </summary>
    End = 2
}

/// <summary>
/// Placed by mappers on maps or inside POI .yml presets to author river paths.
/// Markers sharing the same <see cref="GroupId"/> are connected Start -&gt; Waypoints -&gt; End.
/// Procedural rivers passing near an End marker automatically flow into it.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MedievalRiverAnchorComponent : Component
{
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public string GroupId = "MainRiver";

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public MedievalRiverAnchorRole Role = MedievalRiverAnchorRole.Waypoint;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public int Order;

    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float Width = 5f;

    /// <summary>
    /// Radius (in tiles) around an End marker within which nearby procedural rivers
    /// are smoothly captured and routed into this marker.
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float CaptureRadius = 48f;

    /// <summary>
    /// Organic meandering amplitude between consecutive markers (tapers to 0 at every marker).
    /// </summary>
    [DataField, AutoNetworkedField, ViewVariables(VVAccess.ReadWrite)]
    public float WarpAmplitude = 10f;
}
