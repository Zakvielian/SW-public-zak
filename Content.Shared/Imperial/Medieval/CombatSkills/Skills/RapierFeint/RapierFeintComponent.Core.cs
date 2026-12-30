using Robust.Shared.GameStates;

namespace Content.Shared.Imperial.Medieval.CombatSkills;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class RapierFeintComponent : Component
{
    /// <summary>Cancel the sequence if the user's poise breaks.</summary>
    // Прервать серию при сломе стойки персонажа.
    [DataField, AutoNetworkedField] public bool CancelOnPoiseBreak;

    /// <summary>Require combat mode to activate the skill.</summary>
    // Для активации навыка требуется боевой режим.
    [DataField, AutoNetworkedField] public bool RequireCombatMode = true;

    /// <summary>Prevent activation while stamina is critical.</summary>
    // Запретить активацию при критически низком уровне выносливости.
    [DataField, AutoNetworkedField] public bool RequireNonCriticalStamina = true;

    /// <summary>Allow activation during attack recovery.</summary>
    // Разрешить активацию во время восстановления после атаки.
    [DataField, AutoNetworkedField] public bool AllowDuringRecovery = true;

    /// <summary>Allow activation while blocking.</summary>
    // Разрешить активацию во время блока.
    [DataField, AutoNetworkedField] public bool AllowDuringBlocking;

    /// <summary>Allow activation while in shield stance.</summary>
    // Разрешить активацию в стойке со щитом.
    [DataField, AutoNetworkedField] public bool AllowDuringShieldStance;

    /// <summary>Allow activation during an attack windup.</summary>
    // Разрешить активацию во время замаха.
    [DataField, AutoNetworkedField] public bool AllowDuringWindup = true;

    /// <summary>Allow activation during a pending feint.</summary>
    // Разрешить активацию во время финта.
    [DataField, AutoNetworkedField] public bool AllowDuringFeint = true;

    /// <summary>Skip the weapon readiness check when starting the riposte attack.</summary>
    // Пропустить проверку готовности оружия при начале контратаки.
    [DataField, AutoNetworkedField] public bool BypassWeaponReadiness = true;

    public CombatSkillSequenceOptions GetSequenceOptions() => new(
        MaxActivations: 1,
        CancelOnPoiseBreak: CancelOnPoiseBreak,
        RequireCombatMode: RequireCombatMode,
        RequireNonCriticalStamina: RequireNonCriticalStamina,
        AllowDuringRecovery: AllowDuringRecovery,
        AllowDuringBlocking: AllowDuringBlocking,
        AllowDuringShieldStance: AllowDuringShieldStance,
        AllowDuringWindup: AllowDuringWindup,
        AllowDuringFeint: AllowDuringFeint);
}
