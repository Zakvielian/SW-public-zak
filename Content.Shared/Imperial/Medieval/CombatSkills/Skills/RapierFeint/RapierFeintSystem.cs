using Content.Shared.Imperial.Medieval.Poise.LightAttack;
using Content.Shared.MeleeParry;
using Content.Shared.Weapons.Melee;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Shared.Imperial.Medieval.CombatSkills;

public sealed class RapierFeintSystem : EntitySystem
{
    [Dependency] private readonly AdvancedAttackSystem _advanced = default!;
    [Dependency] private readonly CombatSkillSequenceSystem _sequences = default!;
    [Dependency] private readonly MeleeParrySystem _parry = default!;
    [Dependency] private readonly INetManager _net = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<RapierFeintComponent, CombatSkillProviderEvent>(OnProvider);
        SubscribeLocalEvent<RapierFeintComponent, CombatSkillSequenceOptionsEvent>(OnSequenceOptions);
        SubscribeLocalEvent<RapierFeintComponent, CombatSkillUseEvent>(OnUse);
        SubscribeLocalEvent<RapierFeintComponent, CombatSkillProviderChangedEvent>(OnProviderChanged);
        SubscribeLocalEvent<CombatSkillUserComponent, MeleeParrySucceededEvent>(OnParrySucceeded);
    }

    private void OnProvider(Entity<RapierFeintComponent> ent, ref CombatSkillProviderEvent args)
    {
        if (!_net.IsServer)
            return;
        EnsureComp<RapierFeintRuntimeComponent>(args.User);
    }

    private void OnSequenceOptions(Entity<RapierFeintComponent> ent, ref CombatSkillSequenceOptionsEvent args)
    {
        if (MetaData(ent.Owner).EntityPrototype?.ID != args.SkillId.Id)
            return;

        args.Options = ent.Comp.GetSequenceOptions();
    }

    private void OnProviderChanged(Entity<RapierFeintComponent> ent, ref CombatSkillProviderChangedEvent args)
    {
        if (!TryComp<RapierFeintRuntimeComponent>(args.User, out var state))
            return;

        if (state.RiposteWindowEnd == TimeSpan.Zero && state.RiposteWeapon == null)
            return;

        state.RiposteWindowEnd = TimeSpan.Zero;
        state.RiposteWeapon = null;
        Dirty(args.User, state);
    }

    private void OnParrySucceeded(Entity<CombatSkillUserComponent> ent, ref MeleeParrySucceededEvent args)
    {
        var userSkills = ent.Comp;
        TryOpenRiposte(userSkills.PrimaryAction, args.Defender, args.DefendingWeapon);
        TryOpenRiposte(userSkills.SecondaryAction, args.Defender, args.DefendingWeapon);
    }

    private void TryOpenRiposte(EntityUid? actionUid, EntityUid defender, EntityUid defendingWeapon)
    {
        if (actionUid is not { } action ||
            !TryComp<RapierFeintComponent>(action, out var skill) ||
            !TryComp<CombatSkillSequenceStateComponent>(action, out var sequence) ||
            !TryComp<RapierFeintRuntimeComponent>(defender, out var state))
            return;

        if (sequence.EquipmentProvider != defendingWeapon)
            return;

        _sequences.ResetCooldown(action);
        _advanced.EndParryAttackStartDelay(defender);
        state.RiposteWeapon = defendingWeapon;
        state.RiposteWindowEnd = _timing.CurTime + TimeSpan.FromSeconds(skill.RiposteWindowDuration);
        Dirty(defender, state);
    }

    private void OnUse(Entity<RapierFeintComponent> ent, ref CombatSkillUseEvent args)
    {
        if (args.Handled || MetaData(ent.Owner).EntityPrototype?.ID != args.SkillId.Id)
            return;
        if (!TryComp<RapierFeintRuntimeComponent>(args.User, out var state))
            return;
        if (!_sequences.TryPrepare(args, out var activation))
            return;

        var use = args;
        var weapon = activation.Weapon;
        var user = args.User;
        var riposteReady = state.RiposteWeapon == weapon && _timing.CurTime < state.RiposteWindowEnd;
        if (riposteReady)
        {
            if (args.Target is not { } target || !TryComp<MeleeWeaponComponent>(weapon, out var melee))
                return;

            var attack = ent.Comp.GetAttackSettings();
            if (!attack.IsValid())
                return;

            bool CommitActivation()
            {
                if (!_sequences.TryActivate(activation, use))
                    return false;

                state.RiposteWindowEnd = TimeSpan.Zero;
                state.RiposteWeapon = null;
                Dirty(user, state);
                return true;
            }

            if (_advanced.TryBeginSkillAttack(user, weapon, melee, target, attack, out var attackId,
                    commitActivation: CommitActivation))
                _sequences.BindPendingAttack(activation, attackId, ownsAttack: true);
            return;
        }

        if (!_sequences.TryActivate(activation, args))
            return;

        _parry.PlayFakeParryVisual(user, weapon);
    }
}
