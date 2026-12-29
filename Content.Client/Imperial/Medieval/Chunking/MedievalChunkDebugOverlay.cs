using System.Numerics;
using Content.Client.Resources;
using Content.Shared.Imperial.Medieval.Chunking;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.Enums;
using Robust.Shared.Map;

namespace Content.Client.Imperial.Medieval.Chunking;

/// <summary>
/// Admin debug overlay for the pure MedievalImperial chunking system:
/// - 16x16 chunk borders colored by Kind (Static vs Dynamic) and State (Loaded / PendingUnload / Queued / Unloaded)
/// - Smart text LOD so 16x16 chunk labels never overlap when zoomed out
/// - MaxWorldRange circle + optional extra circles/HUD lines pushed by independent systems via event
/// </summary>
public sealed class MedievalChunkDebugOverlay : Overlay
{
    [Dependency] private readonly IEyeManager _eye = default!;
    [Dependency] private readonly IResourceCache _cache = default!;
    [Dependency] private readonly IUserInterfaceManager _uiManager = default!;

    private readonly MedievalChunkDebugOverlaySystem _system;
    private readonly SharedTransformSystem _transform;
    private readonly IEntityManager _entManager;
    private readonly Font _font;
    private readonly List<(string Text, Color Color)> _hudLines = new(8);

    public override OverlaySpace Space => OverlaySpace.WorldSpace | OverlaySpace.ScreenSpace;

    public MedievalChunkDebugOverlay(
        MedievalChunkDebugOverlaySystem system,
        IEntityManager entManager,
        SharedTransformSystem transform)
    {
        IoCManager.InjectDependencies(this);
        _system = system;
        _entManager = entManager;
        _transform = transform;
        _font = _cache.GetFont("/Fonts/NotoSans/NotoSans-Regular.ttf", 12);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var snapshot = _system.LatestSnapshot;
        if (snapshot == null)
            return;

        if (!_entManager.TryGetEntity(snapshot.GridUid, out var gridUid))
            return;

        var gridMap = _transform.GetMapId(gridUid.Value);
        if (args.MapId != gridMap)
            return;

        if (args.Space == OverlaySpace.ScreenSpace)
        {
            DrawScreenHud(args, gridUid.Value, snapshot);
            return;
        }

        DrawWorldGrid(args, gridUid.Value, snapshot);
    }

    private void DrawWorldGrid(in OverlayDrawArgs args, EntityUid gridUid, MedievalChunkDebugSnapshotMessage snapshot)
    {
        var handle = args.WorldHandle;
        var chunkSize = Math.Max(1, snapshot.ChunkSize);
        var worldMatrix = _transform.GetWorldMatrix(gridUid);

        handle.SetTransform(worldMatrix);

        var invMatrix = _transform.GetInvWorldMatrix(gridUid);
        var localViewBounds = invMatrix.TransformBox(args.WorldBounds);

        for (var i = 0; i < snapshot.Chunks.Count; i++)
        {
            var entry = snapshot.Chunks[i];
            var box = MedievalChunkConstants.ChunkToLocalBounds(entry.Coord, chunkSize);
            if (!box.Intersects(localViewBounds))
                continue;

            var color = GetChunkColor(entry);
            var fill = color.WithAlpha(entry.State == MedievalChunkState.Loaded ? 0.08f : 0.04f);

            handle.DrawRect(box, fill, filled: true);
            handle.DrawRect(box, color.WithAlpha(0.85f), filled: false);

            if (entry.IsPinned || entry.HasLoader)
            {
                var corner = new Box2(box.Left + 0.35f, box.Top - 1.35f, box.Left + 1.35f, box.Top - 0.35f);
                handle.DrawRect(corner, entry.IsPinned ? Color.Magenta : Color.Lime, filled: true);
            }
        }

        // Optional guide circles supplied by independent systems (e.g., IslandRadius from WorldGen).
        for (var i = 0; i < snapshot.ExtraCircles.Count; i++)
        {
            var circle = snapshot.ExtraCircles[i];
            DrawCircle(handle, circle.Center, circle.Radius, circle.Color, 64);
        }

        // Always draw the chunking system's own MaxWorldRange boundary.
        DrawCircle(handle, snapshot.WorldOrigin, snapshot.MaxWorldRange, Color.Red.WithAlpha(0.85f), 64);

        handle.SetTransform(Matrix3x2.Identity);
    }

    private void DrawScreenHud(in OverlayDrawArgs args, EntityUid gridUid, MedievalChunkDebugSnapshotMessage snapshot)
    {
        var handle = args.ScreenHandle;
        var uiScale = MathF.Max(1f, _uiManager.RootControl.UIScale);
        // Keep clear of the top action toolbar (F10..F1) and the left vertical hotbar (Num1..Num9).
        var x = 76f * uiScale;
        var y = 92f * uiScale;
        const float lineHeight = 18f;
        const float pad = 6f;

        _hudLines.Clear();
        _hudLines.Add((
            $"MedievalChunks | Size: {snapshot.ChunkSize}x{snapshot.ChunkSize} | " +
            $"Static: {snapshot.StaticCount} | Dynamic: {snapshot.DynamicCount} | " +
            $"Loaded: {snapshot.LoadedCount} | PendingSpawns: {snapshot.PendingSpawnCount} | " +
            $"MaxR: {snapshot.MaxWorldRange:F0}",
            Color.White));

        for (var i = 0; i < snapshot.ExtraHudLines.Count; i++)
            _hudLines.Add((snapshot.ExtraHudLines[i], Color.SandyBrown));

        _hudLines.Add((
            "Colors: Gold=Static | Green=Dynamic | Orange=PendingUnload | Blue=Queued | Gray=Unloaded | MagentaCorner=Pinned",
            Color.LightGray));

        var maxWidth = 0f;
        for (var i = 0; i < _hudLines.Count; i++)
        {
            var dim = handle.GetDimensions(_font, _hudLines[i].Text, 1f);
            if (dim.X > maxWidth)
                maxWidth = dim.X;
        }

        var box = new UIBox2(x - pad, y - pad, x + maxWidth + pad, y + _hudLines.Count * lineHeight + pad * 0.5f);
        handle.DrawRect(box, Color.Black.WithAlpha(0.62f), filled: true);

        for (var i = 0; i < _hudLines.Count; i++)
            handle.DrawString(_font, new Vector2(x, y + i * lineHeight), _hudLines[i].Text, _hudLines[i].Color);

        var worldMatrix = _transform.GetWorldMatrix(gridUid);
        var chunkSize = Math.Max(1, snapshot.ChunkSize);

        // Compute pixel width of one chunk for clean LOD label rendering on 16x16 grids.
        var p0 = _eye.WorldToScreen(Vector2.Transform(Vector2.Zero, worldMatrix));
        var p1 = _eye.WorldToScreen(Vector2.Transform(new Vector2(chunkSize, 0f), worldMatrix));
        var chunkPixelWidth = Vector2.Distance(p0, p1);

        if (chunkPixelWidth < 48f)
            return;

        var showFull = chunkPixelWidth >= 150f;

        for (var i = 0; i < snapshot.Chunks.Count; i++)
        {
            var entry = snapshot.Chunks[i];
            var localCenter = MedievalChunkConstants.ChunkToLocalCenter(entry.Coord, chunkSize);
            var worldCenter = Vector2.Transform(localCenter, worldMatrix);
            var screenPos = _eye.WorldToScreen(worldCenter);

            if (screenPos.X < 0 || screenPos.Y < 0 ||
                screenPos.X > args.ViewportBounds.Width || screenPos.Y > args.ViewportBounds.Height)
            {
                continue;
            }

            var color = GetChunkColor(entry);
            if (!showFull)
            {
                var compact = entry.State == MedievalChunkState.PendingUnload
                    ? $"{entry.Coord.X},{entry.Coord.Y} ({entry.UnloadTimer:F0}s)"
                    : $"{entry.Coord.X},{entry.Coord.Y}";
                handle.DrawString(_font, screenPos - new Vector2(18f, 6f), compact, color);
                continue;
            }

            // Multi-line compact labels so text stays neatly inside each 16x16 chunk box.
            var kindShort = entry.Kind == MedievalChunkKind.Static ? "S" : "D";
            var stateShort = entry.State switch
            {
                MedievalChunkState.Loaded => "Load",
                MedievalChunkState.PendingUnload => $"{entry.UnloadTimer:F0}s",
                MedievalChunkState.Queued => "Queue",
                _ => "Off"
            };

            var line1 = $"{entry.Coord.X},{entry.Coord.Y} [{kindShort}/{stateShort}]";
            var line2 = entry.Tag;
            var line3 = $"E:{entry.EntityCount} P:{entry.PendingSpawns}";

            handle.DrawString(_font, screenPos + new Vector2(-42f, -20f), line1, color);
            handle.DrawString(_font, screenPos + new Vector2(-42f, -6f), line2, color);
            handle.DrawString(_font, screenPos + new Vector2(-42f, 8f), line3, color);
        }
    }

    private static void DrawCircle(DrawingHandleWorld handle, Vector2 center, float radius, Color color, int segments)
    {
        if (radius <= 0f)
            return;

        var step = MathF.Tau / segments;
        var prev = center + new Vector2(radius, 0f);
        for (var i = 1; i <= segments; i++)
        {
            var a = step * i;
            var next = center + new Vector2(MathF.Cos(a) * radius, MathF.Sin(a) * radius);
            handle.DrawLine(prev, next, color);
            prev = next;
        }
    }

    private static Color GetChunkColor(MedievalChunkDebugEntry entry)
    {
        if (entry.State == MedievalChunkState.PendingUnload)
            return Color.Orange;

        if (entry.State == MedievalChunkState.Queued)
            return Color.DeepSkyBlue;

        if (entry.State == MedievalChunkState.Unloaded)
            return entry.Kind == MedievalChunkKind.Static ? Color.CadetBlue : Color.DimGray;

        return entry.Kind == MedievalChunkKind.Static ? Color.Gold : Color.LimeGreen;
    }
}
