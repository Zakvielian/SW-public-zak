using System.Numerics;

namespace Content.Shared.Imperial.Medieval.Chunking;

/// <summary>
/// Coordinate helpers and default settings for the MedievalImperial seamless chunk system.
/// Uses floor division everywhere so negative chunk coordinates behave identically to positive ones.
/// Aligned 1:1 with RobustToolbox's native 16x16 MapGrid chunk size.
/// </summary>
public static class MedievalChunkConstants
{
    public const int DefaultChunkSize = 16;

    /// <summary>
    /// Radius 1 = current chunk + 8 neighboring chunks (3x3 = 48x48 tiles).
    /// </summary>
    public const int DefaultLoadRadius = 1;
    public const int DefaultGhostLoadRadius = 1;
    public const float DefaultUnloadDelaySeconds = 30f;

    /// <summary>
    /// Per-tick chunk &amp; millisecond budgets to prevent server frame spikes.
    /// </summary>
    public const int DefaultMaxLoadsPerTick = 3;
    public const int DefaultMaxUnloadsPerTick = 2;
    public const float DefaultMaxLoadMsPerTick = 3.0f;
    public const float DefaultMaxUnloadMsPerTick = 1.5f;

    public const float DefaultDemandUpdateInterval = 0.1f;
    public const float DefaultDebugSyncInterval = 0.5f;
    public const float DefaultMaxWorldRange = 1024f;
    public const int BoundaryCircleSegments = 64;

    public static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        var r = value % divisor;
        if (r != 0 && ((r < 0) ^ (divisor < 0)))
            q--;
        return q;
    }

    public static int FloorMod(int value, int divisor)
    {
        var r = value % divisor;
        return r < 0 ? r + divisor : r;
    }

    public static Vector2i TileToChunk(Vector2i tileIndices, int chunkSize = DefaultChunkSize)
    {
        return new Vector2i(FloorDiv(tileIndices.X, chunkSize), FloorDiv(tileIndices.Y, chunkSize));
    }

    public static Vector2i WorldToChunk(Vector2 localPos, int chunkSize = DefaultChunkSize)
    {
        return new Vector2i(
            (int) MathF.Floor(localPos.X / chunkSize),
            (int) MathF.Floor(localPos.Y / chunkSize));
    }

    public static Vector2i ChunkToTileOrigin(Vector2i chunkCoord, int chunkSize = DefaultChunkSize)
    {
        return new Vector2i(chunkCoord.X * chunkSize, chunkCoord.Y * chunkSize);
    }

    public static Box2i ChunkToTileBounds(Vector2i chunkCoord, int chunkSize = DefaultChunkSize)
    {
        var minX = chunkCoord.X * chunkSize;
        var minY = chunkCoord.Y * chunkSize;
        return new Box2i(minX, minY, minX + chunkSize - 1, minY + chunkSize - 1);
    }

    public static Box2 ChunkToLocalBounds(Vector2i chunkCoord, int chunkSize = DefaultChunkSize)
    {
        var minX = chunkCoord.X * chunkSize;
        var minY = chunkCoord.Y * chunkSize;
        return new Box2(minX, minY, minX + chunkSize, minY + chunkSize);
    }

    public static Vector2 ChunkToLocalCenter(Vector2i chunkCoord, int chunkSize = DefaultChunkSize)
    {
        return new Vector2((chunkCoord.X + 0.5f) * chunkSize, (chunkCoord.Y + 0.5f) * chunkSize);
    }

    public static int LocalTileIndex(int localX, int localY, int chunkSize = DefaultChunkSize)
    {
        return localY * chunkSize + localX;
    }

    public static Vector2i ToLocalTile(Vector2i tileIndices, int chunkSize = DefaultChunkSize)
    {
        return new Vector2i(FloorMod(tileIndices.X, chunkSize), FloorMod(tileIndices.Y, chunkSize));
    }
}
