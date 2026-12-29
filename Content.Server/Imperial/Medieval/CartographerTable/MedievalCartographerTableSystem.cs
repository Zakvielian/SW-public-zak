using System.Linq;
using System.Numerics;
using Content.Server.Imperial.Medieval.UserInterface;
using Content.Shared.Examine;
using Content.Shared.Imperial.Medieval;
using Content.Shared.Imperial.Medieval.CartographerTable;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Shuttles.Components;
using JetBrains.Annotations;
using Robust.Server.GameObjects;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.Imperial.Medieval.CartographerTable;

[UsedImplicitly]
public sealed class MedievalCartographerTableSystem : EntitySystem
{
    [Dependency] private readonly UserInterfaceSystem _uiSystem = default!;
    [Dependency] private readonly SharedMapSystem _map = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly MedievalUserInterfaceRateLimitSystem _uiRateLimit = default!;

    private float _updateTimer;
    private readonly Dictionary<EntityUid, int> _lastSilhouetteHash = new();
    private readonly Dictionary<EntityUid, CachedGridSilhouette> _gridSilhouetteCache = new();
    private readonly Dictionary<EntityUid, List<CartographerGridSilhouetteData>> _tickSilhouettesByMap = new();

    private sealed class CachedGridSilhouette
    {
        public GameTick LastModifiedTick;
        public bool Dirty = true;
        public int Version;
        public List<Box2> Rects = new();
    }

    public override void Initialize()
    {
        base.Initialize();

        _uiRateLimit.Register<MedievalCartographerTableComponent>("CartographerUi");

        Subs.BuiEvents<MedievalCartographerTableComponent>(RadarConsoleUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnUiOpened);
            subs.Event<BoundUIClosedEvent>(OnUiClosed);
        });

        SubscribeLocalEvent<MedievalCartographerTableComponent, ExaminedEvent>(OnExamine);
        SubscribeLocalEvent<TileChangedEvent>(OnGridTileChanged);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoved);
    }

    private void OnGridTileChanged(ref TileChangedEvent args)
    {
        if (_gridSilhouetteCache.TryGetValue(args.Entity.Owner, out var cached))
            cached.Dirty = true;
    }

    private void OnGridRemoved(GridRemovalEvent ev)
    {
        _gridSilhouetteCache.Remove(ev.EntityUid);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _updateTimer += frameTime;

        var updateInterval = 0.1f;
        var intervalQuery = EntityQueryEnumerator<MedievalCartographerTableComponent, RadarConsoleComponent, TransformComponent>();
        if (intervalQuery.MoveNext(out _, out var tableComp, out _, out _))
            updateInterval = tableComp.UpdateInterval;

        if (_updateTimer < updateInterval)
            return;

        _updateTimer -= updateInterval;

        _tickSilhouettesByMap.Clear();
        var query = EntityQueryEnumerator<MedievalCartographerTableComponent, RadarConsoleComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var radarComp, out var xform))
        {
            if (_uiSystem.GetActors(uid, RadarConsoleUiKey.Key).Count() == 0)
                continue;

            List<CartographerGridSilhouetteData> silhouettes;
            if (xform.MapUid is { } mapUid)
            {
                if (!_tickSilhouettesByMap.TryGetValue(mapUid, out silhouettes!))
                {
                    silhouettes = CollectSilhouettes(xform);
                    _tickSilhouettesByMap[mapUid] = silhouettes;
                }
            }
            else
            {
                silhouettes = CollectSilhouettes(xform);
            }

            UpdateTableInterface(uid, radarComp, xform, silhouettes);
            SendSilhouettes(uid, silhouettes, force: false);
        }

        _tickSilhouettesByMap.Clear();
    }

    private void OnUiOpened(EntityUid uid, MedievalCartographerTableComponent component, BoundUIOpenedEvent args)
    {
        if (!component.OpenSoundPlayed)
        {
            component.OpenSoundPlayed = true;
            component.CloseSoundPlayed = false;
            _audio.PlayGlobal(new SoundPathSpecifier("/Audio/Imperial/Medieval/Plague/menu_open.ogg"), args.Actor);
        }

        if (!TryComp(uid, out RadarConsoleComponent? radarComp))
            return;

        var xform = Transform(uid);
        var silhouettes = CollectSilhouettes(xform);
        UpdateTableInterface(uid, radarComp, xform, silhouettes);
        SendSilhouettes(uid, silhouettes, force: true);
    }

    private void OnUiClosed(EntityUid uid, MedievalCartographerTableComponent component, BoundUIClosedEvent args)
    {
        _lastSilhouetteHash.Remove(uid);
        if (component.CloseSoundPlayed)
            return;

        component.CloseSoundPlayed = true;
        component.OpenSoundPlayed = false;
        _audio.PlayGlobal(new SoundPathSpecifier("/Audio/Imperial/Medieval/Plague/menu_close.ogg"), args.Actor);
    }

    private void OnExamine(EntityUid uid, MedievalCartographerTableComponent component, ref ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;

        var grid = Transform(uid).GridUid;

        if (grid is not { } gridUid)
            return;

        if (!TryComp<PhysicsComponent>(gridUid, out var physics))
            return;

        var messageSpeed = new FormattedMessage();
        messageSpeed.AddText(Loc.GetString("examine-carthographer-table-show-speed"));
        messageSpeed.PushColor(Color.BlueViolet);
        messageSpeed.AddText(physics.LinearVelocity.Length().ToString("F1"));
        messageSpeed.Pop();
        args.PushMessage(messageSpeed);

        var messageRotate = new FormattedMessage();
        messageRotate.AddText(Loc.GetString("examine-carthographer-table-show-rotation"));
        messageRotate.PushColor(Color.SkyBlue);
        messageRotate.AddText(Transform(gridUid).LocalRotation.Degrees.ToString("F1"));
        messageRotate.Pop();
        args.PushMessage(messageRotate);
    }

    private void UpdateTableInterface(
        EntityUid uid,
        RadarConsoleComponent radarComp,
        TransformComponent xform,
        List<CartographerGridSilhouetteData> silhouettes)
    {
        if (xform.MapID == MapId.Nullspace)
            return;

        var onGrid = xform.ParentUid == xform.GridUid;
        EntityCoordinates? coordinates = onGrid ? xform.Coordinates : null;
        Angle? angle = onGrid ? xform.LocalRotation : null;

        if (radarComp.FollowEntity)
        {
            coordinates = new EntityCoordinates(uid, Vector2.Zero);
            angle = Angle.Zero;
        }

        if (coordinates == null || angle == null)
            return;

        var netCoordinates = GetNetCoordinates(coordinates.Value);
        var rotateWithEntity = !radarComp.FollowEntity;
        var maxRange = radarComp.MaxRange;

        var markersToSend = new List<CartographerRadarMarkerData>();
        var markerQuery = EntityQueryEnumerator<CartographerRadarMarkerComponent, TransformComponent>();

        while (markerQuery.MoveNext(out var mUid, out var mComp, out var mXform))
        {
            if (mXform.MapID != xform.MapID || mXform.MapID == MapId.Nullspace)
                continue;

            var worldPos = _transform.GetWorldPosition(mXform);

            var markerData = new CartographerRadarMarkerData
            {
                Position = worldPos,
                Color = mComp.Color,
                Size = mComp.Size,
                ZoomScaling = mComp.ZoomScaling,
                RsiPath = mComp.RsiPath,
                State = mComp.State
            };

            markersToSend.Add(markerData);
        }

        var poses = new List<CartographerGridPoseData>(silhouettes.Count);
        for (var i = 0; i < silhouettes.Count; i++)
        {
            var sil = silhouettes[i];
            poses.Add(new CartographerGridPoseData
            {
                GridUid = sil.GridUid,
                WorldPosition = sil.WorldPosition,
                WorldRotation = sil.WorldRotation,
                Color = sil.Color ?? Color.LimeGreen
            });
        }

        var state = new MedievalCartographerBoundUserInterfaceState(
            netCoordinates,
            angle.Value,
            maxRange,
            rotateWithEntity,
            markersToSend,
            poses
        );

        _uiSystem.SetUiState(uid, RadarConsoleUiKey.Key, state);
    }

    private List<CartographerGridSilhouetteData> CollectSilhouettes(TransformComponent xform)
    {
        var silList = new List<CartographerGridSilhouetteData>();
        if (xform.MapUid is not { } mapUid)
            return silList;

        var silEv = new MedievalCartographerQuerySilhouettesEvent(mapUid, silList);
        RaiseLocalEvent(mapUid, ref silEv, broadcast: true);

        var provided = new HashSet<NetEntity>();
        for (var i = 0; i < silList.Count; i++)
            provided.Add(silList[i].GridUid);

        // Also include all other non-hidden grids on the same map (ships, islands, custom grids)
        // so they render on the steering map even outside PVS range or with small mass.
        var gridQuery = EntityQueryEnumerator<MapGridComponent, TransformComponent>();
        while (gridQuery.MoveNext(out var gridUid, out var grid, out var gridXform))
        {
            if (gridXform.MapUid != mapUid || gridUid == mapUid)
                continue;

            var netGridUid = GetNetEntity(gridUid);
            if (provided.Contains(netGridUid))
                continue;

            TryComp<IFFComponent>(gridUid, out var iff);
            if (iff != null && (iff.Flags & IFFFlags.Hide) != 0)
                continue;

            var cached = GetOrBuildGridSilhouette(gridUid, grid);
            if (cached.Rects.Count == 0)
                continue;

            var (worldPos, worldRot) = _transform.GetWorldPositionRotation(gridUid);
            silList.Add(new CartographerGridSilhouetteData
            {
                GridUid = netGridUid,
                WorldPosition = worldPos,
                WorldRotation = worldRot,
                Version = cached.Version,
                LocalRects = cached.Rects,
                Color = iff?.Color ?? IFFComponent.IFFColor
            });
        }

        return silList;
    }

    private CachedGridSilhouette GetOrBuildGridSilhouette(EntityUid gridUid, MapGridComponent grid)
    {
        if (!_gridSilhouetteCache.TryGetValue(gridUid, out var cached))
        {
            cached = new CachedGridSilhouette();
            _gridSilhouetteCache[gridUid] = cached;
        }

        if (!cached.Dirty && cached.LastModifiedTick == grid.LastTileModifiedTick)
            return cached;

        cached.Rects = BuildGridSilhouetteRects(gridUid, grid);
        cached.LastModifiedTick = grid.LastTileModifiedTick;
        cached.Dirty = false;
        cached.Version++;
        return cached;
    }

    private List<Box2> BuildGridSilhouetteRects(EntityUid gridUid, MapGridComponent grid)
    {
        var rows = new Dictionary<int, List<int>>();
        var tiles = _map.GetAllTilesEnumerator(gridUid, grid);
        while (tiles.MoveNext(out var tileRef))
        {
            if (tileRef.Value.Tile.IsEmpty)
                continue;

            var idx = tileRef.Value.GridIndices;
            if (!rows.TryGetValue(idx.Y, out var xs))
            {
                xs = new List<int>();
                rows[idx.Y] = xs;
            }

            xs.Add(idx.X);
        }

        var rects = new List<Box2>();
        if (rows.Count == 0)
            return rects;

        var tileSize = grid.TileSize;
        foreach (var (y, xs) in rows)
        {
            xs.Sort();
            var runStart = xs[0];
            var runEnd = xs[0];
            for (var i = 1; i < xs.Count; i++)
            {
                var x = xs[i];
                if (x == runEnd + 1)
                {
                    runEnd = x;
                }
                else
                {
                    rects.Add(new Box2(runStart * tileSize, y * tileSize, (runEnd + 1) * tileSize, (y + 1) * tileSize));
                    runStart = x;
                    runEnd = x;
                }
            }

            rects.Add(new Box2(runStart * tileSize, y * tileSize, (runEnd + 1) * tileSize, (y + 1) * tileSize));
        }

        return rects;
    }

    private void SendSilhouettes(EntityUid uid, List<CartographerGridSilhouetteData> silList, bool force)
    {
        var versionHash = 17;
        versionHash = unchecked(versionHash * 31 + silList.Count);
        for (var i = 0; i < silList.Count; i++)
        {
            versionHash = unchecked(versionHash * 31 + silList[i].GridUid.Id);
            versionHash = unchecked(versionHash * 31 + silList[i].Version);
        }

        if (!force && _lastSilhouetteHash.TryGetValue(uid, out var prevHash) && prevHash == versionHash)
            return;

        if (silList.Count == 0 && !force && !_lastSilhouetteHash.ContainsKey(uid))
            return;

        _lastSilhouetteHash[uid] = versionHash;
        _uiSystem.ServerSendUiMessage(uid, RadarConsoleUiKey.Key, new MedievalCartographerSilhouettesMessage(silList));
    }
}
