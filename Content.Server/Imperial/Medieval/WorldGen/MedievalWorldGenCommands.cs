using System.Numerics;
using Content.Server.Administration;
using Content.Shared.Administration;
using Content.Shared.Imperial.Medieval.WorldGen;
using Robust.Shared.Console;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Imperial.Medieval.WorldGen;

/// <summary>
/// Admin/mapper commands for the independent MedievalWorldGen system.
/// </summary>
[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenAttachCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_attach";
    public override string Description => "Attaches or reconfigures independent procedural WorldGen on the current MapGrid.";
    public override string Help => "mwgen_attach [configProto=MedievalDefaultWorldGen] [seed=1337] [islandRadius]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var playerEnt = shell.Player?.AttachedEntity;
        if (playerEnt == null)
        {
            shell.WriteError("Must be executed by an attached player.");
            return;
        }

        var mapManager = IoCManager.Resolve<IMapManager>();
        var xform = _entManager.GetComponent<TransformComponent>(playerEnt.Value);
        var wgen = _entManager.System<MedievalWorldGenSystem>();
        var gridUid = xform.GridUid ?? wgen.FindWorldGenGridOnMap(xform.MapID);

        if (gridUid == null)
        {
            foreach (var existing in mapManager.GetAllGrids(xform.MapID))
            {
                gridUid = existing.Owner;
                break;
            }
        }

        if (gridUid == null)
        {
            gridUid = mapManager.CreateGridEntity(xform.MapID).Owner;
            shell.WriteLine($"Created new MapGrid {gridUid}.");
        }

        var configProto = args.Length >= 1 ? args[0] : "MedievalDefaultWorldGen";
        int? seed = args.Length >= 2 && int.TryParse(args[1], out var s) ? s : null;
        float? islandRadius = args.Length >= 3 && float.TryParse(args[2], out var r) ? r : null;

        if (wgen.AttachWorldGen(gridUid.Value, configProto, seed, islandRadius))
            shell.WriteLine($"Attached MedievalWorldGen on grid {gridUid} (config={configProto}).");
        else
            shell.WriteError("Failed to attach MedievalWorldGen. Check server logs.");
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalWorldGenInfoCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_info";
    public override string Description => "Displays WorldGen configuration, road network stats, and terrain sample at your position.";
    public override string Help => "mwgen_info";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var comp = _entManager.GetComponent<MedievalWorldGenComponent>(gridUid.Value);
        var wgen = _entManager.System<MedievalWorldGenSystem>();
        if (!wgen.TryGetRuntime(gridUid.Value, out var rt) || rt == null)
            return;

        shell.WriteLine($"WorldGen Grid: {gridUid.Value} | Enabled: {comp.Enabled} | Config: {comp.ConfigProto} | Seed: {comp.Seed}");
        shell.WriteLine($"Origin: {comp.WorldOrigin} | ContinentRadius: {comp.IslandRadius} | Diffusion: {rt.Generator.BiomeDiffusionRadiusTiles:F1}t @ {rt.Generator.BiomeDiffusionStrength:F2} (freq={rt.Generator.BiomeDiffusionNoiseFrequency:F2}) | Beach: {rt.Generator.BeachMinTiles}-{rt.Generator.BeachMaxTiles} | Coast: {rt.Generator.CoastSandWaterMinTiles}-{rt.Generator.CoastSandWaterMaxTiles} riverWater + {rt.Generator.CoastDeepSeabedTiles} deepSeabed + {rt.Generator.CoastShallowsWaterTiles} shallowsWater + {rt.Generator.CoastShallowsEmptyTiles} emptyShallows | RiverBeach: {rt.Generator.RiverBeachMinTiles}-{rt.Generator.RiverBeachMaxTiles} | RiverShallow: {rt.Generator.RiverShallowMinTiles}-{rt.Generator.RiverShallowMaxTiles} | LakeBeach: {rt.Generator.LakeBeachMinTiles}-{rt.Generator.LakeBeachMaxTiles} | LakeShallow: {rt.Generator.LakeShallowMinTiles}-{rt.Generator.LakeShallowMaxTiles} | RoadNodes: {rt.RoadNodes.Count} | RoadSegments: {rt.Generator.RoadSegments.Count} | Bridges: {rt.Generator.BridgeCount} (Spacing: {rt.Generator.BridgeMinSpacingChunks:F0}-{rt.Generator.BridgeAvgSpacingChunks:F0}-{rt.Generator.BridgeMaxSpacingChunks:F0} ch)");
        shell.WriteLine($"RiverAnchors: {rt.RiverAnchors.Count} | ProceduralRivers: {rt.Generator.ProceduralRiverCountActive}/{rt.Generator.Config.ProceduralRiverCount} | MinW: {rt.Generator.RiverMinWidth:F1} | MaxW: {rt.Generator.RiverMaxWidth:F1} | RiverSegments: {rt.Generator.RiverSegments.Count} | CapturedTributaries: {rt.Generator.CapturedTributaryCount} | StaticBounds: {rt.StaticChunkBounds.Count} | PlacedPOIs: {rt.PlacedPois.Count} | RiverExclusions: {rt.RiverExclusionZones.Count}");

        if (shell.Player?.AttachedEntity is { } ent)
        {
            var xform = _entManager.GetComponent<TransformComponent>(ent);
            var tile = new Vector2i((int) MathF.Floor(xform.LocalPosition.X), (int) MathF.Floor(xform.LocalPosition.Y));
            var sample = wgen.SampleTile(gridUid.Value, tile);
            if (sample is { } s)
                shell.WriteLine($"Here {tile}: TempBand={s.TemperatureBand} ({s.Temperature:F2}) | Biome={s.Biome} | Tile={s.TileId} | Water={s.IsWater} | River={s.IsRiver} | Lake={s.IsLake} | Road={s.IsRoad} | Bridge={s.IsBridge} | Elev={s.Elevation:F2}");
        }
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalWorldGenSampleCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_sample";
    public override string Description => "Samples pure procedural terrain data at arbitrary tile coordinates without generating a chunk.";
    public override string Help => "mwgen_sample <tileX> <tileY>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out var tx) || !int.TryParse(args[1], out var ty))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var sample = _entManager.System<MedievalWorldGenSystem>().SampleTile(gridUid.Value, new Vector2i(tx, ty));
        if (sample is not { } s)
        {
            shell.WriteError("WorldGen runtime unavailable.");
            return;
        }

        shell.WriteLine($"Tile ({tx}, {ty}): TempBand={s.TemperatureBand} ({s.Temperature:F2}) | Biome={s.Biome} | Tile={s.TileId} | CoastDist={s.CoastDistance:F1} | Elev={s.Elevation:F2} | Hum={s.Humidity:F2} | Water={s.IsWater} | River={s.IsRiver} | Lake={s.IsLake} | Road={s.IsRoad} | Bridge={s.IsBridge}");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenAddRoadCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_addroad";
    public override string Description => "Adds a road hub node and rebuilds the MST road and bridge network.";
    public override string Help => "mwgen_addroad <x> <y>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !float.TryParse(args[0], out var x) || !float.TryParse(args[1], out var y))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalWorldGenSystem>().AddRoadNode(gridUid.Value, new Vector2(x, y));
        shell.WriteLine($"Added road hub at ({x}, {y}) and rebuilt road network.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenIslandCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_island";
    public override string Description => "Updates the procedural island landmass radius at runtime.";
    public override string Help => "mwgen_island <islandRadius>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || !float.TryParse(args[0], out var radius))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalWorldGenSystem>().SetIslandRadius(gridUid.Value, radius);
        shell.WriteLine($"Updated WorldGen island radius to {radius}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenCoastCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_coast";
    public override string Description => "Sets continent coastal water bands: shallow river water min/max, deep seabed, shallow InvisibleFloorSpace water, empty rim, then open sea (Space).";
    public override string Help => "mwgen_coast <shallowRiverMin> <shallowRiverMax> [deepSeabed=1] [shallowsWater=2] [shallowsEmpty=1]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out var sandMin) || !int.TryParse(args[1], out var sandMax))
        {
            shell.WriteError(Help);
            return;
        }

        var deepSeabed = args.Length >= 3 && int.TryParse(args[2], out var ds) ? ds : 1;
        var shallowsWater = args.Length >= 4 && int.TryParse(args[3], out var sw) ? sw : 2;
        var shallowsEmpty = args.Length >= 5 && int.TryParse(args[4], out var se) ? se : 1;

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalWorldGenSystem>().SetCoastBands(gridUid.Value, sandMin, sandMax, deepSeabed, shallowsWater, shallowsEmpty);
        shell.WriteLine($"Updated coast bands: {Math.Max(0, sandMin)}-{Math.Max(sandMin, sandMax)} river-water + {Math.Max(0, deepSeabed)} deep-seabed + {Math.Max(0, shallowsWater)} shallow-water-tile + {Math.Max(0, shallowsEmpty)} empty-shallows (beyond -> Space).");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenAddRiverCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_addriver";
    public override string Description => "Places a river anchor marker (Start, Waypoint, or End) and rebuilds authored rivers + procedural river captures.";
    public override string Help => "mwgen_addriver <groupId> <start|waypoint|end> [width=5] [captureRadius=48] [order=0] [x] [y]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !Enum.TryParse<MedievalRiverAnchorRole>(args[1], ignoreCase: true, out var role))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var width = args.Length >= 3 && float.TryParse(args[2], out var w) ? w : 6f;
        var captureRadius = args.Length >= 4 && float.TryParse(args[3], out var cr) ? cr : 48f;
        var order = args.Length >= 5 && int.TryParse(args[4], out var ord) ? ord : 0;

        Vector2 pos;
        if (args.Length >= 7 && float.TryParse(args[5], out var px) && float.TryParse(args[6], out var py))
        {
            pos = new Vector2(px, py);
        }
        else
        {
            var playerXform = _entManager.GetComponent<TransformComponent>(shell.Player!.AttachedEntity!.Value);
            pos = playerXform.LocalPosition;
        }

        var wgen = _entManager.System<MedievalWorldGenSystem>();
        wgen.TryGetRuntime(gridUid.Value, out var rtBefore);
        var minWidth = rtBefore?.Generator.RiverMinWidth ?? 4f;

        var marker = _entManager.SpawnEntity(null, new Robust.Shared.Map.EntityCoordinates(gridUid.Value, pos));
        _entManager.System<MetaDataSystem>().SetEntityName(marker, $"RiverAnchor:{args[0]}:{role}");
        var comp = _entManager.EnsureComponent<MedievalRiverAnchorComponent>(marker);
        comp.GroupId = args[0];
        comp.Role = role;
        comp.Order = order;
        comp.Width = MathF.Max(minWidth, width);
        comp.CaptureRadius = MathF.Max(0f, captureRadius);
        _entManager.Dirty(marker, comp);

        var segs = wgen.RebuildRiversFromAnchors(gridUid.Value);
        wgen.TryGetRuntime(gridUid.Value, out var rt);
        shell.WriteLine($"Placed {role} anchor '{args[0]}' at ({pos.X:F1}, {pos.Y:F1}) [W={comp.Width:F1}, CaptureR={comp.CaptureRadius:F0}, Order={order}]. RiverSegments={segs}, CapturedTributaries={rt?.Generator.CapturedTributaryCount ?? 0}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenRebuildRiversCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_rivers";
    public override string Description => "Rescans all MedievalRiverAnchor markers on the grid, rebuilds river splines/captures, and prints summary.";
    public override string Help => "mwgen_rivers";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var wgen = _entManager.System<MedievalWorldGenSystem>();
        var segs = wgen.RebuildRiversFromAnchors(gridUid.Value);
        if (!wgen.TryGetRuntime(gridUid.Value, out var rt) || rt == null)
            return;

        shell.WriteLine($"Rebuilt rivers: Anchors={rt.RiverAnchors.Count}, Segments={segs}, CapturedTributaries={rt.Generator.CapturedTributaryCount}.");
        for (var i = 0; i < rt.RiverAnchors.Count; i++)
        {
            var a = rt.RiverAnchors[i];
            shell.WriteLine($"  - [{a.GroupId}] {a.Role} (order={a.Order}) at ({a.Position.X:F1}, {a.Position.Y:F1}) width={a.Width:F1} captureR={a.CaptureRadius:F0}");
        }
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenClearRiversCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_clearrivers";
    public override string Description => "Deletes all MedievalRiverAnchor markers on the grid and rebuilds the river network.";
    public override string Help => "mwgen_clearrivers";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalWorldGenSystem>().ClearRiverAnchors(gridUid.Value);
        shell.WriteLine("Cleared all authored river anchors.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenSpawnPoiCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_spawnpoi";
    public override string Description => "Stamps a .yml medievalPoiPreset directly onto the current WorldGen MapGrid.";
    public override string Help => "mwgen_spawnpoi <presetId> [x] [y] [rotationDeg=0]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1)
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        Vector2 pos;
        if (args.Length >= 3 && float.TryParse(args[1], out var px) && float.TryParse(args[2], out var py))
        {
            pos = new Vector2(px, py);
        }
        else
        {
            var playerXform = _entManager.GetComponent<TransformComponent>(shell.Player!.AttachedEntity!.Value);
            pos = playerXform.LocalPosition;
        }

        var rotDeg = args.Length >= 4 && float.TryParse(args[3], out var r) ? r : 0f;
        var poi = _entManager.System<MedievalPoiPlacementSystem>();
        if (poi.TrySpawnPreset(gridUid.Value, args[0], pos, rotDeg, out var bounds))
            shell.WriteLine($"Stamped POI preset '{args[0]}' -> bounds={bounds}.");
        else
            shell.WriteError($"Failed to stamp POI preset '{args[0]}'. Check server logs.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenPopulatePoisCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_populatepois";
    public override string Description => "Spawns all FixedPois and RandomPois configured in the active medievalWorldGenConfig.";
    public override string Help => "mwgen_populatepois";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var count = _entManager.System<MedievalPoiPlacementSystem>().PopulateConfiguredPois(gridUid.Value);
        shell.WriteLine($"Placed {count} POI presets onto grid {gridUid.Value}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenFillAreaCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_fill";
    public override string Description => "Generates a rectangular area directly on the grid (works even without chunking).";
    public override string Help => "mwgen_fill <originX> <originY> <width> <height>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 4 ||
            !int.TryParse(args[0], out var x) ||
            !int.TryParse(args[1], out var y) ||
            !int.TryParse(args[2], out var w) ||
            !int.TryParse(args[3], out var h))
        {
            shell.WriteError(Help);
            return;
        }

        w = Math.Clamp(w, 1, 128);
        h = Math.Clamp(h, 1, 128);

        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var (biome, spawned) = _entManager.System<MedievalWorldGenSystem>().GenerateArea(gridUid.Value, new Vector2i(x, y), w, h);
        shell.WriteLine($"Generated {w}x{h} at ({x}, {y}): dominantBiome={biome}, spawnedEntities={spawned}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenDiffusionCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mwgen_diffusion";
    public override string Description => "Sets biome border diffusion width (in tiles) and blend strength (0..1) for smoother transitions.";
    public override string Help => "mwgen_diffusion <radiusTiles> [strength=0.85]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || !float.TryParse(args[0], out var radius))
        {
            shell.WriteError(Help);
            return;
        }

        var strength = args.Length >= 2 && float.TryParse(args[1], out var s) ? s : 0.85f;
        var gridUid = MedievalWorldGenCommandHelper.GetPlayerWorldGenGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalWorldGenSystem>().SetBiomeDiffusion(gridUid.Value, radius, strength);
        shell.WriteLine($"Updated biome diffusion: radius={MathF.Max(0f, radius):F1} tiles, strength={Math.Clamp(strength, 0f, 1f):F2}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalWorldGenTestMapCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;
    [Dependency] private readonly IMapManager _mapManager = default!;

    public override string Command => "mwgen_testmap";
    public override string Description => "Creates (if needed) a space map with MedievalSpaceWorldComponent (breathable atmosphere, map-wide gravity, no day cycle) and one immobile continent grid, teleports you there, attaches WorldGen, initializes 16x16 chunking, and enables the overlay.";
    public override string Help => "mwgen_testmap [mapId=2] [continentRadius=220] [seed=1337] [maxWorldRange] [configProto=MedievalDefaultWorldGen]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var playerEnt = shell.Player?.AttachedEntity;
        if (playerEnt == null)
        {
            shell.WriteError("Must be executed by an attached player.");
            return;
        }

        var mapIdInt = 2;
        if (args.Length >= 1 && (!int.TryParse(args[0], out mapIdInt) || mapIdInt < 1))
        {
            shell.WriteError($"Invalid mapId '{args[0]}'. Expected integer >= 1.\n{Help}");
            return;
        }

        var continentRadius = args.Length >= 2 && float.TryParse(args[1], out var r) ? MathF.Max(32f, r) : 220f;
        var seed = args.Length >= 3 && int.TryParse(args[2], out var s) ? s : 1337;
        var maxWorldRange = args.Length >= 4 && float.TryParse(args[3], out var mr)
            ? MathF.Max(64f, mr)
            : MathF.Max(64f, MathF.Ceiling(continentRadius + 100f));
        var configProto = args.Length >= 5 ? args[4] : "MedievalDefaultWorldGen";

        var mapSystem = _entManager.System<SharedMapSystem>();
        var transformSystem = _entManager.System<SharedTransformSystem>();
        var wgen = _entManager.System<MedievalWorldGenSystem>();

        var mapId = new MapId(mapIdInt);
        var createdMap = false;
        if (!mapSystem.MapExists(mapId))
        {
            shell.ExecuteCommand($"addmap {mapIdInt}");
            createdMap = true;
        }

        if (!mapSystem.MapExists(mapId))
        {
            shell.WriteError($"Failed to create map {mapIdInt}.");
            return;
        }

        if (!mapSystem.IsInitialized(mapId))
            mapSystem.InitializeMap(mapId);

        var mapUid = mapSystem.GetMapOrInvalid(mapId);

        // Single immobile continent grid inside the space map (separate from mapUid).
        EntityUid? gridUid = wgen.FindWorldGenGridOnMap(mapId);
        if (gridUid == null)
        {
            foreach (var existing in _mapManager.GetAllGrids(mapId))
            {
                if (existing.Owner == mapUid)
                    continue;

                gridUid = existing.Owner;
                break;
            }
        }

        gridUid ??= _mapManager.CreateGridEntity(mapId).Owner;
        wgen.EnsureSpaceWorldEnvironment(mapUid, gridUid.Value);

        // Teleport before running mchunk_init / mchunk_overlay so shell commands target the new map.
        transformSystem.SetCoordinates(playerEnt.Value, new EntityCoordinates(gridUid.Value, Vector2.Zero));

        var hasExistingGen = _entManager.HasComponent<MedievalWorldGenComponent>(gridUid.Value);
        var configuredFresh = false;
        if (!hasExistingGen || args.Length >= 2)
        {
            if (!wgen.AttachWorldGen(gridUid.Value, configProto, seed, continentRadius))
            {
                shell.WriteError("Failed to attach MedievalWorldGen. Check server logs.");
                return;
            }

            configuredFresh = true;
        }

        if (createdMap || !hasExistingGen)
        {
            shell.ExecuteCommand($"mchunk_init 16 {(int) maxWorldRange} false");
            shell.ExecuteCommand("mchunk_overlay");
            shell.WriteLine($"Prepared space test map {mapIdInt} (grid={gridUid.Value}, immobile=true, MedievalSpaceWorld=on, no-day-cycle, config={configProto}, seed={seed}, continentR={continentRadius:F0}, maxRange={maxWorldRange:F0}) and teleported you to (0, 0).");
        }
        else if (configuredFresh)
        {
            shell.ExecuteCommand($"mchunk_border {(int) maxWorldRange}");
            shell.WriteLine($"Reconfigured space test map {mapIdInt} (grid={gridUid.Value}, config={configProto}, seed={seed}, continentR={continentRadius:F0}, maxRange={maxWorldRange:F0}) and teleported you to (0, 0).");
        }
        else
        {
            shell.WriteLine($"Teleported to existing prepared space test map {mapIdInt} (grid={gridUid.Value}) at (0, 0).");
        }
    }
}

internal static class MedievalWorldGenCommandHelper
{
    public static EntityUid? GetPlayerWorldGenGrid(IEntityManager entManager, IConsoleShell shell)
    {
        if (shell.Player?.AttachedEntity is not { } playerEnt)
        {
            shell.WriteError("Must be executed by an attached player.");
            return null;
        }

        var xform = entManager.GetComponent<TransformComponent>(playerEnt);
        var wgen = entManager.System<MedievalWorldGenSystem>();
        var grid = xform.GridUid != null && entManager.HasComponent<MedievalWorldGenComponent>(xform.GridUid.Value)
            ? xform.GridUid
            : wgen.FindWorldGenGridOnMap(xform.MapID);

        if (grid == null)
        {
            shell.WriteError("No MedievalWorldGen attached on your current map. Run 'mwgen_attach' first.");
            return null;
        }

        return grid;
    }
}
