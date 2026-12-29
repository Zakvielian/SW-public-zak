using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Gravity;
using Content.Shared.Imperial.Medieval.WorldGen;
using Content.Shared.Light.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Events;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Applies non-lethal breathable atmosphere, map-wide gravity (even over Space/sea),
/// and steady ambient light (no day/night cycle) for maps carrying <see cref="MedievalSpaceWorldComponent"/>.
/// Also strips <see cref="GridAtmosphereComponent"/> and <see cref="GasTileOverlayComponent"/> from all grids
/// on the map so Monstermos/LINDA never run across chunked worlds, islands, or ships
/// (and <see cref="AtmosphereSystem.GetTileMixture"/> falls straight through to <see cref="MapAtmosphereComponent"/>).
/// </summary>
public sealed class MedievalSpaceWorldSystem : EntitySystem
{
    [Dependency] private readonly AtmosphereSystem _atmos = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<MedievalSpaceWorldComponent, ComponentStartup>(OnSpaceWorldStartup);
        SubscribeLocalEvent<MedievalSpaceWorldComponent, MapInitEvent>(OnSpaceWorldMapInit);
        SubscribeLocalEvent<MedievalWorldGenComponent, MassDataChangedEvent>(
            OnWorldGridMassDataChanged,
            after: [typeof(AutomaticAtmosSystem)]);
    }

    private void OnSpaceWorldStartup(EntityUid uid, MedievalSpaceWorldComponent comp, ComponentStartup args)
    {
        ApplyMapEnvironment(uid, comp);
    }

    private void OnSpaceWorldMapInit(EntityUid uid, MedievalSpaceWorldComponent comp, MapInitEvent args)
    {
        ApplyMapEnvironment(uid, comp);
    }

    private void OnWorldGridMassDataChanged(EntityUid uid, MedievalWorldGenComponent _, ref MassDataChangedEvent args)
    {
        if (!ShouldDisableGridAtmos(uid))
            return;

        DisableGridAtmosSimulation(uid);
    }

    /// <summary>
    /// Ensures <see cref="MedievalSpaceWorldComponent"/> is attached to a space map entity
    /// and immediately applies atmosphere, gravity, steady light (no day/night cycle), and safe grid atmos.
    /// </summary>
    public void EnsureSpaceWorld(EntityUid mapUid, EntityUid? worldGridUid = null, Color? ambientLight = null)
    {
        var comp = EnsureComp<MedievalSpaceWorldComponent>(mapUid);
        if (ambientLight.HasValue)
            comp.AmbientLightColor = ambientLight.Value;

        Dirty(mapUid, comp);
        ApplyMapEnvironment(mapUid, comp);

        if (worldGridUid.HasValue)
            DisableGridAtmosSimulation(worldGridUid.Value);
    }

    public void ApplyMapEnvironment(EntityUid mapUid, MedievalSpaceWorldComponent comp)
    {
        if (!HasComp<MapComponent>(mapUid))
            return;

        if (comp.EnableGravity)
        {
            var gravity = EnsureComp<GravityComponent>(mapUid);
            gravity.Enabled = true;
            gravity.Inherent = true;
            Dirty(mapUid, gravity);
        }

        var light = EnsureComp<MapLightComponent>(mapUid);
        light.AmbientLightColor = comp.AmbientLightColor;
        Dirty(mapUid, light);

        // Explicitly strip day/night & sun shadow components so the space map stays steady.
        RemComp<LightCycleComponent>(mapUid);
        RemComp<SunShadowComponent>(mapUid);
        RemComp<SunShadowCycleComponent>(mapUid);
        RemComp<RoofComponent>(mapUid);

        if (comp.EnableBreathableAtmosphere)
        {
            var moles = new float[Atmospherics.AdjustedNumberOfGases];
            moles[(int) Gas.Oxygen] = 21.824779f;
            moles[(int) Gas.Nitrogen] = 82.10312f;
            var mixture = new GasMixture(moles, Atmospherics.T20C);
            _atmos.SetMapAtmosphere(mapUid, false, mixture);
        }

        if (comp.DisableWorldGridAtmosSimulation)
        {
            var query = EntityQueryEnumerator<MapGridComponent, TransformComponent>();
            while (query.MoveNext(out var gridUid, out _, out var xform))
            {
                if (xform.MapUid == mapUid)
                    DisableGridAtmosSimulation(gridUid);
            }
        }
    }

    /// <summary>
    /// Removes <see cref="GridAtmosphereComponent"/> and <see cref="GasTileOverlayComponent"/> from a grid
    /// so Monstermos/LINDA/gas overlays never run and all atmosphere queries fall straight through to
    /// the map's breathable <see cref="MapAtmosphereComponent"/>.
    /// </summary>
    public void DisableGridAtmosSimulation(EntityUid gridUid)
    {
        if (HasComp<GridAtmosphereComponent>(gridUid))
            RemComp<GridAtmosphereComponent>(gridUid);

        if (HasComp<GasTileOverlayComponent>(gridUid))
            RemComp<GasTileOverlayComponent>(gridUid);
    }

    private bool ShouldDisableGridAtmos(EntityUid gridUid)
    {
        if (!HasComp<MedievalWorldGenComponent>(gridUid))
            return false;

        var xform = Transform(gridUid);
        if (xform.MapUid is { } mapUid &&
            TryComp<MedievalSpaceWorldComponent>(mapUid, out var spaceWorld) &&
            !spaceWorld.DisableWorldGridAtmosSimulation)
        {
            return false;
        }

        return true;
    }
}
