using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;

namespace Content.Shared.Imperial.Medieval.CartographerTable;

[Serializable, NetSerializable]
public sealed class MedievalCartographerBoundUserInterfaceState : BoundUserInterfaceState
{
    public readonly NetCoordinates Coordinates;
    public readonly Angle Angle;
    public readonly float MaxRange;
    public readonly bool RotateWithEntity;
    public readonly List<CartographerRadarMarkerData> RadarMarkers;
    public readonly List<CartographerGridPoseData> GridPoses;

    public MedievalCartographerBoundUserInterfaceState(
        NetCoordinates coordinates,
        Angle angle,
        float maxRange,
        bool rotateWithEntity,
        List<CartographerRadarMarkerData> radarMarkers,
        List<CartographerGridPoseData> gridPoses)
    {
        Coordinates = coordinates;
        Angle = angle;
        MaxRange = maxRange;
        RotateWithEntity = rotateWithEntity;
        RadarMarkers = radarMarkers;
        GridPoses = gridPoses;
    }
}

[Serializable, NetSerializable]
public struct CartographerGridPoseData
{
    public NetEntity GridUid;
    public Vector2 WorldPosition;
    public Angle WorldRotation;
    public Color Color;
}

/// <summary>
/// Sent as a dedicated UI message (never overwritten by periodic SetUiState updates)
/// so ship steering maps always show full continents even across unloaded chunks or outside PVS.
/// </summary>
[Serializable, NetSerializable]
public sealed class MedievalCartographerSilhouettesMessage : BoundUserInterfaceMessage
{
    public readonly List<CartographerGridSilhouetteData> Silhouettes;

    public MedievalCartographerSilhouettesMessage(List<CartographerGridSilhouetteData> silhouettes)
    {
        Silhouettes = silhouettes;
    }
}

[Serializable, NetSerializable]
public struct CartographerGridSilhouetteData
{
    public NetEntity GridUid;
    public Vector2 WorldPosition;
    public Angle WorldRotation;
    public int Version;
    public List<Box2> LocalRects;
    public Color? Color;
}

/// <summary>
/// Raised on the map entity so decoupled world systems can supply full silhouettes
/// (including unloaded chunks) to the ship steering map without direct coupling.
/// </summary>
[ByRefEvent]
public readonly record struct MedievalCartographerQuerySilhouettesEvent(
    EntityUid MapUid,
    List<CartographerGridSilhouetteData> Silhouettes);

[Serializable, NetSerializable]
public struct CartographerRadarMarkerData
{
    public Vector2 Position;
    public Color Color;
    public float Size;
    public bool ZoomScaling;
    public string? RsiPath;
    public string? State;
}
