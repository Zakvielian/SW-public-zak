using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Content.Shared.Imperial.Medieval.Chunking;
using Robust.Server.Player;
using Robust.Shared.ContentPack;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.Imperial.Medieval.Chunking;

/// <summary>
/// Records time-series CSV telemetry for server health (tick ms, TPS, GC, RAM, players, entities),
/// chunk streaming queues/phases, and any decoupled external system columns (via events).
/// Automatically flushes every sample and cleanly stops/closes on server shutdown.
/// </summary>
public sealed class MedievalChunkMetricsSystem : EntitySystem
{
    private const string MetricsDir = "/chunk_metrics";

    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly ILogManager _logManager = default!;
    [Dependency] private readonly IPlayerManager _playerManager = default!;
    [Dependency] private readonly IResourceManager _resManager = default!;
    [Dependency] private readonly MedievalChunkManagerSystem _chunks = default!;

    private static readonly string[] BaseColumns =
    [
        "timestamp_utc",
        "elapsed_s",
        "server_tick",
        "tick_rate",
        "tps_est",
        "tick_ms_avg",
        "tick_ms_max",
        "players_online",
        "entities_total",
        "working_set_mb",
        "gc_heap_mb",
        "gc_gen0_delta",
        "gc_gen1_delta",
        "gc_gen2_delta",
        "grid_uid",
        "chunks_static",
        "chunks_dynamic",
        "chunks_loaded",
        "chunks_pending_unload",
        "unload_heap_size",
        "chunks_load_queue",
        "pending_spawns",
        "max_load_q_depth",
        "max_unload_q_depth",
        "pop_count",
        "pop_avg_ms",
        "pop_max_ms",
        "rtile_count",
        "rtile_avg_ms",
        "rtile_max_ms",
        "unpark_count",
        "unpark_avg_ms",
        "unpark_max_ms",
        "scan_count",
        "scan_avg_ms",
        "scan_max_ms",
        "park_count",
        "park_avg_ms",
        "park_max_ms"
    ];

    private ISawmill _sawmill = default!;
    private Process? _process;
    private StreamWriter? _writer;
    private ResPath _virtualPath;
    private string _displayPath = string.Empty;
    private EntityUid? _preferredGrid;

    private readonly List<string> _extraColumns = new();
    private readonly Dictionary<string, double> _extraValues = new();
    private readonly StringBuilder _lineBuffer = new(512);

    private bool _recording;
    private float _intervalSeconds = 1f;
    private float _durationSeconds;
    private float _sampleTimer;
    private TimeSpan _startRealTime;
    private TimeSpan _lastTickRealTime;
    private TimeSpan _windowStartRealTime;
    private int _sampleCount;
    private int _windowTickCount;
    private double _windowTickSumMs;
    private double _windowTickMaxMs;
    private int _lastGen0;
    private int _lastGen1;
    private int _lastGen2;

    public bool IsRecording => _recording;

    public override void Initialize()
    {
        base.Initialize();
        _sawmill = _logManager.GetSawmill("medieval.chunking.metrics");
        _process = Process.GetCurrentProcess();
    }

    public override void Shutdown()
    {
        if (_recording)
            Stop("server shutdown");

        _process?.Dispose();
        _process = null;
        base.Shutdown();
    }

    public bool Start(
        out string message,
        float intervalSeconds = 1f,
        string? customFileName = null,
        float durationSeconds = 0f,
        EntityUid? preferredGrid = null)
    {
        if (_recording)
        {
            message = $"Metrics recording is already running: {_displayPath} ({_sampleCount} samples).";
            return false;
        }

        _intervalSeconds = Math.Clamp(intervalSeconds, 0.25f, 60f);
        _durationSeconds = MathF.Max(0f, durationSeconds);
        _preferredGrid = preferredGrid;

        var safeName = BuildSafeFileName(customFileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            message = $"Invalid file name '{customFileName}'.";
            return false;
        }

        try
        {
            var dirPath = new ResPath(MetricsDir).ToRootedPath();
            _resManager.UserData.CreateDir(dirPath);
            _virtualPath = dirPath / safeName;
            _writer = _resManager.UserData.OpenWriteText(_virtualPath);
            _displayPath = _resManager.UserData.RootDir is { } rootDir
                ? Path.Combine(rootDir, MetricsDir.TrimStart('/'), safeName)
                : _virtualPath.ToString();
        }
        catch (Exception e)
        {
            _writer?.Dispose();
            _writer = null;
            message = $"Failed to open metrics file: {e.Message}";
            _sawmill.Error(message);
            return false;
        }

        _extraColumns.Clear();
        var colEv = new MedievalChunkMetricsColumnsEvent(_extraColumns);
        RaiseLocalEvent(ref colEv);

        WriteHeader();
        _writer.Flush();

        var now = _timing.RealTime;
        _startRealTime = now;
        _lastTickRealTime = now;
        _windowStartRealTime = now;
        _sampleTimer = 0f;
        _sampleCount = 0;
        _windowTickCount = 0;
        _windowTickSumMs = 0;
        _windowTickMaxMs = 0;
        _lastGen0 = GC.CollectionCount(0);
        _lastGen1 = GC.CollectionCount(1);
        _lastGen2 = GC.CollectionCount(2);
        _recording = true;

        var durText = _durationSeconds > 0f ? $", auto-stop={_durationSeconds:F0}s" : ", auto-stop=off (stops on stop/shutdown)";
        message = $"Started chunk metrics recording (interval={_intervalSeconds:F2}s{durText}) -> {_displayPath}";
        _sawmill.Info(message);
        return true;
    }

    public bool Stop(string reason, out string message)
    {
        if (!_recording)
        {
            message = "Metrics recording is not running.";
            return false;
        }

        var elapsed = (_timing.RealTime - _startRealTime).TotalSeconds;
        var path = _displayPath;
        var count = _sampleCount;

        // Capture one final partial sample if ticks happened since the last flush.
        if (_windowTickCount > 0 && _writer != null)
            WriteSample();

        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch (Exception e)
        {
            _sawmill.Error($"Error closing metrics file '{path}': {e}");
        }

        _writer = null;
        _recording = false;
        count = _sampleCount;

        message = $"Stopped metrics recording ({reason}). Samples: {count}, Duration: {elapsed:F1}s, File: {path}";
        _sawmill.Info(message);
        return true;
    }

    public void Stop(string reason)
    {
        Stop(reason, out _);
    }

    public string GetStatus()
    {
        if (!_recording)
            return "Metrics recording: STOPPED. Use: mchunk_metrics start [intervalSec=1] [fileName] [durationSec=0]";

        var elapsed = (_timing.RealTime - _startRealTime).TotalSeconds;
        var durText = _durationSeconds > 0f ? $" / {_durationSeconds:F0}s" : string.Empty;
        return $"Metrics recording: RUNNING | Elapsed: {elapsed:F1}s{durText} | Interval: {_intervalSeconds:F2}s | Samples: {_sampleCount} | File: {_displayPath}";
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (!_recording || _writer == null)
            return;

        var now = _timing.RealTime;
        var tickMs = (now - _lastTickRealTime).TotalMilliseconds;
        _lastTickRealTime = now;

        if (tickMs >= 0 && tickMs < 60_000)
        {
            _windowTickCount++;
            _windowTickSumMs += tickMs;
            if (tickMs > _windowTickMaxMs)
                _windowTickMaxMs = tickMs;
        }

        _sampleTimer += frameTime;
        if (_sampleTimer >= _intervalSeconds)
        {
            _sampleTimer = 0f;
            WriteSample();
        }

        if (_durationSeconds > 0f && (now - _startRealTime).TotalSeconds >= _durationSeconds)
            Stop($"reached duration {_durationSeconds:F0}s");
    }

    private void WriteHeader()
    {
        _lineBuffer.Clear();
        for (var i = 0; i < BaseColumns.Length; i++)
        {
            if (i > 0)
                _lineBuffer.Append(',');
            _lineBuffer.Append(BaseColumns[i]);
        }

        for (var i = 0; i < _extraColumns.Count; i++)
        {
            _lineBuffer.Append(',');
            _lineBuffer.Append(SanitizeCsvToken(_extraColumns[i]));
        }

        _writer!.WriteLine(_lineBuffer.ToString());
    }

    private void WriteSample()
    {
        if (_writer == null)
            return;

        var now = _timing.RealTime;
        var elapsed = (now - _startRealTime).TotalSeconds;
        var windowSeconds = Math.Max(0.001, (now - _windowStartRealTime).TotalSeconds);
        var tpsEst = _windowTickCount / windowSeconds;
        var tickAvgMs = _windowTickCount > 0 ? _windowTickSumMs / _windowTickCount : 0;
        var tickMaxMs = _windowTickMaxMs;

        _windowStartRealTime = now;
        _windowTickCount = 0;
        _windowTickSumMs = 0;
        _windowTickMaxMs = 0;

        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var gen0Delta = gen0 - _lastGen0;
        var gen1Delta = gen1 - _lastGen1;
        var gen2Delta = gen2 - _lastGen2;
        _lastGen0 = gen0;
        _lastGen1 = gen1;
        _lastGen2 = gen2;

        var workingSetMb = 0.0;
        if (_process != null)
        {
            try
            {
                _process.Refresh();
                workingSetMb = _process.WorkingSet64 / 1048576.0;
            }
            catch
            {
                workingSetMb = 0.0;
            }
        }

        var gcHeapMb = GC.GetTotalMemory(false) / 1048576.0;
        var hasChunk = _chunks.TryConsumeMetricsSnapshot(_preferredGrid, out var snap);

        _extraValues.Clear();
        if (_extraColumns.Count > 0)
        {
            var sampleEv = new MedievalChunkMetricsSampleEvent(hasChunk ? snap.GridUid : null, _extraValues);
            if (hasChunk)
                RaiseLocalEvent(snap.GridUid, ref sampleEv, broadcast: true);
            else
                RaiseLocalEvent(ref sampleEv);
        }

        var inv = CultureInfo.InvariantCulture;
        _lineBuffer.Clear();
        _lineBuffer.Append(DateTime.UtcNow.ToString("O", inv)).Append(',');
        _lineBuffer.Append(elapsed.ToString("F3", inv)).Append(',');
        _lineBuffer.Append(_timing.CurTick.Value.ToString(inv)).Append(',');
        _lineBuffer.Append(_timing.TickRate.ToString(inv)).Append(',');
        _lineBuffer.Append(tpsEst.ToString("F2", inv)).Append(',');
        _lineBuffer.Append(tickAvgMs.ToString("F3", inv)).Append(',');
        _lineBuffer.Append(tickMaxMs.ToString("F3", inv)).Append(',');
        _lineBuffer.Append(_playerManager.PlayerCount.ToString(inv)).Append(',');
        _lineBuffer.Append(EntityManager.EntityCount.ToString(inv)).Append(',');
        _lineBuffer.Append(workingSetMb.ToString("F2", inv)).Append(',');
        _lineBuffer.Append(gcHeapMb.ToString("F2", inv)).Append(',');
        _lineBuffer.Append(gen0Delta.ToString(inv)).Append(',');
        _lineBuffer.Append(gen1Delta.ToString(inv)).Append(',');
        _lineBuffer.Append(gen2Delta.ToString(inv)).Append(',');

        if (hasChunk)
        {
            _lineBuffer.Append(snap.GridUid.Id.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.StaticChunks.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.DynamicChunks.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.LoadedChunks.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.PendingUnloadChunks.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.PendingUnloadHeapSize.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.LoadQueueCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.PendingSpawnCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.MaxLoadQueueDepth.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.MaxUnloadQueueDepth.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.PopCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.PopAvgMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.PopMaxMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.RestoreTilesCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.RestoreTilesAvgMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.RestoreTilesMaxMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.UnparkCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.UnparkAvgMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.UnparkMaxMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.UnloadScanCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.UnloadScanAvgMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.UnloadScanMaxMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.ParkCount.ToString(inv)).Append(',');
            _lineBuffer.Append(snap.ParkAvgMs.ToString("F3", inv)).Append(',');
            _lineBuffer.Append(snap.ParkMaxMs.ToString("F3", inv));
        }
        else
        {
            // 25 zeroed chunk columns when no chunk grid is initialized yet.
            for (var i = 0; i < 24; i++)
                _lineBuffer.Append("0,");
            _lineBuffer.Append('0');
        }

        for (var i = 0; i < _extraColumns.Count; i++)
        {
            _lineBuffer.Append(',');
            var val = _extraValues.TryGetValue(_extraColumns[i], out var v) ? v : 0.0;
            _lineBuffer.Append(val.ToString("F3", inv));
        }

        try
        {
            _writer.WriteLine(_lineBuffer.ToString());
            _writer.Flush();
            _sampleCount++;
        }
        catch (Exception e)
        {
            _sawmill.Error($"Failed writing metrics sample; stopping recording: {e}");
            Stop("write error");
        }
    }

    private static string BuildSafeFileName(string? customFileName)
    {
        if (string.IsNullOrWhiteSpace(customFileName))
            return $"chunk_metrics_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv";

        var name = Path.GetFileName(customFileName.Trim());
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        foreach (var ch in Path.GetInvalidFileNameChars())
            name = name.Replace(ch, '_');

        if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            name += ".csv";

        return name;
    }

    private static string SanitizeCsvToken(string token)
    {
        return token.Replace(',', '_').Replace('\n', '_').Replace('\r', '_');
    }
}
