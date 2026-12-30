using System.Numerics;
using Content.Server.Administration;
using Content.Shared.Administration;
using Content.Shared.Imperial.Medieval.Chunking;
using Robust.Shared.Console;
using Robust.Shared.Map;

namespace Content.Server.Imperial.Medieval.Chunking;

/// <summary>
/// Admin &amp; mapper commands for the pure MedievalImperial chunking system.
/// (World generation commands live separately under Content.Server/Imperial/Medieval/WorldGen.)
/// </summary>
[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkInitCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_init";
    public override string Description => "Initializes the Medieval 16x16 chunk partitioning system on the current map's grid (no WorldGen attached automatically).";
    public override string Help => "mchunk_init [chunkSize=16] [maxWorldRange=1024] [sliceExisting=true] [forceReset=false]";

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
        var chunks = _entManager.System<MedievalChunkManagerSystem>();

        var gridUid = xform.GridUid ?? chunks.FindWorldGridOnMap(xform.MapID);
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
            shell.WriteLine($"Created new world MapGrid {gridUid}.");
        }

        var chunkSize = args.Length >= 1 && int.TryParse(args[0], out var cs) ? cs : MedievalChunkConstants.DefaultChunkSize;
        float? maxRange = args.Length >= 2 && float.TryParse(args[1], out var r) ? r : null;
        var slice = args.Length < 3 || !bool.TryParse(args[2], out var sl) || sl;
        var forceReset = args.Length >= 4 && bool.TryParse(args[3], out var fr) && fr;

        if (chunks.InitializeWorld(gridUid.Value, chunkSize, maxRange, slice, forceReset))
            shell.WriteLine($"Chunk system initialized on grid {gridUid} (chunkSize={chunkSize}, slice={slice}, reset={forceReset}). Run 'mwgen_attach' separately if you want procedural terrain.");
        else
            shell.WriteError("Failed to initialize chunk system. Check server logs.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkSliceCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_slice";
    public override string Description => "Captures handcrafted tiles, entities, and static areas into Static chunks and notifies listeners.";
    public override string Help => "mchunk_slice";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var count = _entManager.System<MedievalChunkManagerSystem>().CaptureStaticChunks(gridUid.Value);
        shell.WriteLine($"Captured/tagged {count} static chunks.");
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalChunkInfoCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_info";
    public override string Description => "Shows stats and per-phase profiling for the active Medieval chunk grid.";
    public override string Help => "mchunk_info [reset]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var comp = _entManager.GetComponent<MedievalChunkWorldComponent>(gridUid.Value);
        var chunks = _entManager.System<MedievalChunkManagerSystem>();

        if (args.Length >= 1 && args[0].Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            chunks.ResetProfiling(gridUid.Value);
            shell.WriteLine("Chunk profiling counters reset.");
            return;
        }

        shell.WriteLine($"Chunk Grid: {gridUid.Value} | ChunkSize: {comp.ChunkSize} | UnloadMode: {comp.UnloadMode} | LoadRadius: {comp.LoadRadius} | GhostRadius: {comp.GhostLoadRadius} | UnloadDelay: {comp.UnloadDelaySeconds}s");
        shell.WriteLine($"Budgets -> Load/tick: {comp.MaxChunksLoadedPerTick} | Unload/tick: {comp.MaxChunksUnloadedPerTick} | MaxWorldRange: {comp.MaxWorldRange}");
        shell.WriteLine($"Chunks -> Static: {comp.StaticChunkCount}, Dynamic: {comp.DynamicChunkCount}, Loaded: {comp.LoadedChunkCount}, PendingSpawns: {comp.PendingSpawnCount}");
        shell.WriteLine(chunks.GetProfilingSummary(gridUid.Value));

        if (shell.Player?.AttachedEntity is { } ent)
        {
            var xform = _entManager.GetComponent<TransformComponent>(ent);
            var coord = MedievalChunkConstants.WorldToChunk(xform.LocalPosition, comp.ChunkSize);
            var info = chunks.GetChunkInfo(gridUid.Value, coord);
            if (info is { } ci)
            {
                shell.WriteLine($"Current Chunk {ci.Coord}: {ci.Kind} | {ci.State} | Tag={ci.Tag} | Ents={ci.SavedEntityCount} | Decals={ci.SavedDecalCount} | PendingSpawns={ci.PendingSpawns} | Pinned={ci.IsPinned} | Neighbors={ci.LoadedNeighbors} | UnloadTimer={ci.UnloadTimer:F1}s");
            }
            else
            {
                shell.WriteLine($"Current Chunk {coord}: not tracked yet.");
            }
        }
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkLoadCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_load";
    public override string Description => "Force-loads a chunk by chunk coordinates.";
    public override string Help => "mchunk_load <chunkX> <chunkY> [pin=false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out var x) || !int.TryParse(args[1], out var y))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var pin = args.Length >= 3 && bool.TryParse(args[2], out var p) && p;
        var ok = _entManager.System<MedievalChunkManagerSystem>().ForceLoadChunk(gridUid.Value, new Vector2i(x, y), pin);
        shell.WriteLine(ok ? $"Loaded chunk ({x}, {y}) (pin={pin})." : $"Chunk ({x}, {y}) was already loaded or failed.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkUnloadCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_unload";
    public override string Description => "Force-unloads a chunk into in-memory storage.";
    public override string Help => "mchunk_unload <chunkX> <chunkY> [ignorePin=false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out var x) || !int.TryParse(args[1], out var y))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var ignorePin = args.Length >= 3 && bool.TryParse(args[2], out var ip) && ip;
        var ok = _entManager.System<MedievalChunkManagerSystem>().ForceUnloadChunk(gridUid.Value, new Vector2i(x, y), ignorePin);
        shell.WriteLine(ok ? $"Unloaded chunk ({x}, {y}) to memory." : $"Chunk ({x}, {y}) could not be unloaded.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkPinCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_pin";
    public override string Description => "Pins or unpins a chunk so it stays loaded regardless of player distance.";
    public override string Help => "mchunk_pin <chunkX> <chunkY> <true|false>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[0], out var x) || !int.TryParse(args[1], out var y) || !bool.TryParse(args[2], out var pin))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalChunkManagerSystem>().SetChunkPinned(gridUid.Value, new Vector2i(x, y), pin);
        shell.WriteLine($"Chunk ({x}, {y}) pinned = {pin}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkStaticCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_static";
    public override string Description => "Marks a chunk as Static (mapper-owned) or Dynamic.";
    public override string Help => "mchunk_static <chunkX> <chunkY> <true|false>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[0], out var x) || !int.TryParse(args[1], out var y) || !bool.TryParse(args[2], out var isStatic))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalChunkManagerSystem>().SetChunkStatic(gridUid.Value, new Vector2i(x, y), isStatic);
        shell.WriteLine($"Chunk ({x}, {y}) kind = {(isStatic ? "Static" : "Dynamic")}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkMarkStaticCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_markstatic";
    public override string Description => "Places a persistent MedievalChunkStaticArea marker at your position, marks ONLY intersecting chunks as Static (without freezing generated Dynamic chunks), saves them to StaticChunks, and notifies WorldGen.";
    public override string Help => "mchunk_markstatic [areaName=StaticArea] [halfTiles=8] [reportAsHub=true]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var playerEnt = shell.Player!.AttachedEntity!.Value;
        var pos = _entManager.GetComponent<TransformComponent>(playerEnt).LocalPosition;
        var name = args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0]) ? args[0] : "StaticArea";
        var half = args.Length >= 2 && int.TryParse(args[1], out var h) ? Math.Clamp(h, 0, 512) : 8;
        var reportHub = args.Length < 3 || !bool.TryParse(args[2], out var rh) || rh;

        var marker = _entManager.SpawnEntity(null, new EntityCoordinates(gridUid.Value, pos));
        _entManager.System<MetaDataSystem>().SetEntityName(marker, $"StaticArea:{name}");
        var area = _entManager.EnsureComponent<MedievalChunkStaticAreaComponent>(marker);
        area.AreaName = name;
        area.HalfExtents = new Vector2i(half, half);
        area.ReportAsHub = reportHub;

        var bounds = new Box2(pos.X - half, pos.Y - half, pos.X + half, pos.Y + half);
        var ev = new MedievalChunkMarkAreaEvent(gridUid.Value, bounds, IsStatic: true, MarkLoaded: true);
        _entManager.EventBus.RaiseLocalEvent(gridUid.Value, ref ev);

        shell.WriteLine($"Marked persistent static area '{name}' at ({pos.X:F1}, {pos.Y:F1}) ±{half}t (reportHub={reportHub}). Run 'mwgen_regen' to rebuild surrounding Dynamic chunks.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkSpawnCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_spawn";
    public override string Description => "Spawns an entity via the Spawn Anchor API into a loaded or unloaded chunk.";
    public override string Help => "mchunk_spawn <protoId> <x> <y> [requireClear=true] [immediate=false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 3 || !float.TryParse(args[1], out var x) || !float.TryParse(args[2], out var y))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var requireClear = args.Length < 4 || !bool.TryParse(args[3], out var rc) || rc;
        var immediate = args.Length >= 5 && bool.TryParse(args[4], out var im) && im;

        var opts = new MedievalChunkSpawnOptions
        {
            RequireClearSpot = requireClear,
            SpawnImmediatelyIfUnloaded = immediate
        };

        var spawner = _entManager.System<MedievalChunkSpawnAnchorSystem>();
        var ok = spawner.SpawnAtPosition(gridUid.Value, args[0], new Vector2(x, y), out var ent, opts, out var status);
        shell.WriteLine($"Result={ok} | Entity={ent} | {status}");
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalChunkCheckClearCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_checkclear";
    public override string Description => "Checks whether a cleared spawn spot exists at world/grid coordinates (loaded or unloaded).";
    public override string Help => "mchunk_checkclear <x> <y> [searchRadiusTiles=8] [allowWater=false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || !float.TryParse(args[0], out var x) || !float.TryParse(args[1], out var y))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var searchRadius = args.Length >= 3 && int.TryParse(args[2], out var r) ? r : 8;
        var allowWater = args.Length >= 4 && bool.TryParse(args[3], out var aw) && aw;

        var spawner = _entManager.System<MedievalChunkSpawnAnchorSystem>();
        var ok = spawner.TryFindClearSpot(gridUid.Value, new Vector2(x, y), searchRadius, 0.75f, allowWater, out var found, out var reason);
        shell.WriteLine($"Clear={ok} | Pos=({found.X:F1}, {found.Y:F1}) | {reason}");
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalChunkOverlayCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_overlay";
    public override string Description => "Toggles the client visual debug overlay for chunk boundaries, states, and world border.";
    public override string Help => "mchunk_overlay";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player == null)
        {
            shell.WriteError("Must be run by a client.");
            return;
        }

        _entManager.System<MedievalChunkManagerSystem>().ToggleDebugOverlay(shell.Player);
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkBorderCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_border";
    public override string Description => "Updates the maximum world range (physical/shader border) at runtime.";
    public override string Help => "mchunk_border <maxRange>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || !float.TryParse(args[0], out var range))
        {
            shell.WriteError(Help);
            return;
        }

        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        _entManager.System<MedievalChunkManagerSystem>().SetMaxWorldRange(gridUid.Value, range);
        shell.WriteLine($"Updated max world range to {range}.");
    }
}

internal static class MedievalChunkCommandHelper
{
    public static EntityUid? GetPlayerWorldGrid(IEntityManager entManager, IConsoleShell shell)
    {
        if (shell.Player?.AttachedEntity is not { } playerEnt)
        {
            shell.WriteError("Must be executed by an attached player.");
            return null;
        }

        var xform = entManager.GetComponent<TransformComponent>(playerEnt);
        var chunks = entManager.System<MedievalChunkManagerSystem>();
        var grid = chunks.FindWorldGridOnMap(xform.MapID);
        if (grid == null)
        {
            shell.WriteError("No Medieval chunk system initialized on your current map. Run 'mchunk_init' first.");
            return null;
        }

        return grid;
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class MedievalChunkMetricsCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_metrics";
    public override string Description => "Starts, stops, or checks CSV time-series profiling for server load and chunk streaming (auto-stops on shutdown).";
    public override string Help => "mchunk_metrics <start|stop|status> [intervalSec=1] [fileName] [durationSec=0]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var metrics = _entManager.System<MedievalChunkMetricsSystem>();
        var action = args.Length >= 1 ? args[0].ToLowerInvariant() : "status";

        switch (action)
        {
            case "start":
            {
                var interval = 1f;
                if (args.Length >= 2 &&
                    !float.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out interval))
                {
                    shell.WriteError($"Invalid intervalSec '{args[1]}'.\n{Help}");
                    return;
                }

                var fileName = args.Length >= 3 ? args[2] : null;
                var duration = 0f;
                if (args.Length >= 4 &&
                    !float.TryParse(args[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out duration))
                {
                    shell.WriteError($"Invalid durationSec '{args[3]}'.\n{Help}");
                    return;
                }

                EntityUid? preferredGrid = null;
                if (shell.Player?.AttachedEntity is { } ent &&
                    _entManager.TryGetComponent<TransformComponent>(ent, out var xform) &&
                    xform.GridUid is { } g &&
                    _entManager.HasComponent<MedievalChunkWorldComponent>(g))
                {
                    preferredGrid = g;
                }

                if (metrics.Start(out var msg, interval, fileName, duration, preferredGrid))
                    shell.WriteLine(msg);
                else
                    shell.WriteError(msg);
                break;
            }
            case "stop":
            {
                if (metrics.Stop("manual command", out var msg))
                    shell.WriteLine(msg);
                else
                    shell.WriteError(msg);
                break;
            }
            case "status":
            {
                shell.WriteLine(metrics.GetStatus());
                break;
            }
            default:
                shell.WriteError($"Unknown action '{action}'.\n{Help}");
                break;
        }
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkUnloadToggleCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_autounload";
    public override string Description => "Shows or toggles dynamic chunk unloading/parking (default: false — generate progressively once and keep loaded).";
    public override string Help => "mchunk_autounload [true|false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var comp = _entManager.GetComponent<MedievalChunkWorldComponent>(gridUid.Value);
        if (args.Length == 0)
        {
            shell.WriteLine($"EnableChunkUnload={comp.EnableChunkUnload}");
            return;
        }

        if (!bool.TryParse(args[0], out var enabled))
        {
            shell.WriteError(Help);
            return;
        }

        _entManager.System<MedievalChunkManagerSystem>().SetChunkUnloadEnabled(gridUid.Value, enabled);
        shell.WriteLine($"Set EnableChunkUnload={enabled} on grid {gridUid.Value}.");
    }
}

[AdminCommand(AdminFlags.Mapping)]
public sealed class MedievalChunkPregenCommand : LocalizedCommands
{
    [Dependency] private readonly IEntityManager _entManager = default!;

    public override string Command => "mchunk_pregen";
    public override string Description => "Shows or configures progressive background pregeneration (active when EnableChunkUnload is false).";
    public override string Help => "mchunk_pregen [on|off|radiusTiles]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var gridUid = MedievalChunkCommandHelper.GetPlayerWorldGrid(_entManager, shell);
        if (gridUid == null)
            return;

        var comp = _entManager.GetComponent<MedievalChunkWorldComponent>(gridUid.Value);
        var chunks = _entManager.System<MedievalChunkManagerSystem>();

        if (args.Length == 0)
        {
            shell.WriteLine($"EnableBackgroundPregen={comp.EnableBackgroundPregen} | PregenRadius={comp.PregenRadius:F0} | MaxChunksPerTick={comp.PregenMaxChunksPerTick} | BudgetMs={comp.PregenMsBudget:F1}");
            return;
        }

        var arg = args[0].Trim();
        if (string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase))
        {
            chunks.ConfigureBackgroundPregen(gridUid.Value, true);
            shell.WriteLine("Background progressive pregen enabled.");
        }
        else if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "false", StringComparison.OrdinalIgnoreCase))
        {
            chunks.ConfigureBackgroundPregen(gridUid.Value, false);
            shell.WriteLine("Background progressive pregen disabled.");
        }
        else if (float.TryParse(arg, out var radius) && radius >= 0f)
        {
            chunks.ConfigureBackgroundPregen(gridUid.Value, true, radius);
            shell.WriteLine($"Background progressive pregen enabled with radius={radius:F0}t (0=auto).");
        }
        else
        {
            shell.WriteError(Help);
        }
    }
}
