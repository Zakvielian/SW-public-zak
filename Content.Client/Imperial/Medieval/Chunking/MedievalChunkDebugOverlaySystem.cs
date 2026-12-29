using Content.Shared.Imperial.Medieval.Chunking;
using Robust.Client.Graphics;

namespace Content.Client.Imperial.Medieval.Chunking;

/// <summary>
/// Manages toggling and receiving snapshots for <see cref="MedievalChunkDebugOverlay"/>.
/// </summary>
public sealed class MedievalChunkDebugOverlaySystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlayManager = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private MedievalChunkDebugOverlay? _overlay;

    public MedievalChunkDebugSnapshotMessage? LatestSnapshot { get; private set; }

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<MedievalChunkDebugToggleEvent>(OnToggle);
        SubscribeNetworkEvent<MedievalChunkDebugSnapshotMessage>(OnSnapshot);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        SetEnabled(false);
    }

    private void OnToggle(MedievalChunkDebugToggleEvent args)
    {
        SetEnabled(args.Enabled);
    }

    private void OnSnapshot(MedievalChunkDebugSnapshotMessage args)
    {
        LatestSnapshot = args;
    }

    private void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            if (_overlay != null)
                return;

            _overlay = new MedievalChunkDebugOverlay(this, EntityManager, _transform);
            _overlayManager.AddOverlay(_overlay);
        }
        else
        {
            if (_overlay == null)
                return;

            _overlayManager.RemoveOverlay(_overlay);
            _overlay = null;
            LatestSnapshot = null;
        }
    }
}
