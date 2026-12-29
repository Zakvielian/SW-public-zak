using Content.Shared.Shuttles.BUIStates;
using JetBrains.Annotations;
using Robust.Client.UserInterface;
using Content.Shared.Imperial.Medieval.CartographerTable;

namespace Content.Client.Imperial.Medieval.CartographerTable;

[UsedImplicitly]
public sealed class MedievalCartographerTableBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private MedievalCartographerTableWindow? _window;

    private List<CartographerGridSilhouetteData>? _pendingSilhouettes;

    public MedievalCartographerTableBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<MedievalCartographerTableWindow>();
        if (_pendingSilhouettes != null)
        {
            _window.UpdateSilhouettes(_pendingSilhouettes);
            _pendingSilhouettes = null;
        }
    }

    protected override void ReceiveMessage(BoundUserInterfaceMessage message)
    {
        base.ReceiveMessage(message);

        if (message is not MedievalCartographerSilhouettesMessage silMsg)
            return;

        if (_window != null)
            _window.UpdateSilhouettes(silMsg.Silhouettes);
        else
            _pendingSilhouettes = silMsg.Silhouettes;
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is not MedievalCartographerBoundUserInterfaceState navState)
            return;

        _window?.UpdateState(navState);
    }
}
