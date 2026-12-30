using Content.Shared.Damage;
using Content.Shared.Imperial.Medieval.Poise.LightAttack;
using Robust.Shared.GameStates;

namespace Content.Shared.Imperial.Medieval.CombatSkills;

/// <summary>
/// Configures a fake parry skill for the rapier. Landing a real parry with the rapier
/// resets the skill cooldown and opens a short window for an instant strong attack.
/// </summary>
// Настройки фейкового парирования для рапиры. Успешное обычное парирование рапирой
// сбрасывает откат навыка и открывает короткое окно для моментального сильного удара.
public sealed partial class RapierFeintComponent
{
    /// <summary>Seconds after a successful parry during which the instant attack can be used.</summary>
    // Время в секундах после успешного парирования, в течение которого доступна моментальная атака.
    [DataField, AutoNetworkedField] public float RiposteWindowDuration = 1.5f;

    /// <summary>Damage by type for the dedicated riposte attack.</summary>
    // Урон по типам для моментальной сильной атаки после парирования.
    [DataField, AutoNetworkedField]
    public DamageSpecifier AttackDamage = new()
    {
        DamageDict = new()
        {
            { "Piercing", 28 },
            { "Slash", 7 },
        },
    };
    /// <summary>Poise damage dealt by the dedicated attack.</summary>
    // Урон стойке от атаки навыка.
    [DataField, AutoNetworkedField] public int AttackPoiseDamage = 18;
    /// <summary>Stamina damage dealt by the dedicated attack.</summary>
    // Урон выносливости от атаки навыка.
    [DataField, AutoNetworkedField] public float AttackStaminaDamage = 12f;
    /// <summary>Windup in seconds before the riposte strikes.</summary>
    // Замах в секундах перед ударом (0 — моментально).
    [DataField, AutoNetworkedField] public float AttackWindup;
    /// <summary>Recovery in seconds after the dedicated attack.</summary>
    // Время восстановления после атаки навыка в секундах.
    [DataField, AutoNetworkedField] public float AttackRecovery = 0.65f;
    /// <summary>Maximum reach of the attack in meters.</summary>
    // Максимальная дальность атаки в метрах.
    [DataField, AutoNetworkedField] public float AttackRange = 1.75f;
    /// <summary>Width of the hit detection arc in degrees.</summary>
    // Угол сектора проверки попаданий в градусах.
    [DataField, AutoNetworkedField] public float AttackArc = 30f;
    /// <summary>Animation prototype played for the attack.</summary>
    // Прототип анимации атаки.
    [DataField, AutoNetworkedField] public string AttackAnimation = "CP14WeaponArcThrust";
    /// <summary>Visual arc in degrees, independent of the hit detection arc.</summary>
    // Угол визуальной дуги в градусах, независимый от сектора проверки попаданий.
    [DataField, AutoNetworkedField] public float AttackAnimationAngle = 30f;
    /// <summary>Rotation of the attack animation in degrees.</summary>
    // Поворот анимации атаки в градусах.
    [DataField, AutoNetworkedField] public float AttackAnimationRotation;
    /// <summary>Duration of the attack animation in seconds.</summary>
    // Длительность анимации атаки в секундах.
    [DataField, AutoNetworkedField] public float AttackAnimationLength = 0.35f;
    /// <summary>Offset of the attack animation from the attacker.</summary>
    // Смещение анимации атаки относительно атакующего.
    [DataField, AutoNetworkedField] public float AttackAnimationOffset = 1f;
    /// <summary>Whether the dedicated attack bypasses damage resistance.</summary>
    // Игнорирует ли атака навыка сопротивление урону.
    [DataField, AutoNetworkedField] public bool AttackResistanceBypass;

    public AdvancedSkillAttackSettings GetAttackSettings() => new()
    {
        // Advanced Combat clones this profile when the attack is accepted.
        // При принятии атаки система Advanced Combat копирует этот профиль.
        // Stage > 1 skips InputDelay so with AttackWindup = 0 the strike lands immediately.
        SequenceStage = 2,
        Damage = AttackDamage,
        PoiseDamage = AttackPoiseDamage,
        StaminaDamage = AttackStaminaDamage,
        WindupSeconds = AttackWindup,
        RecoverySeconds = AttackRecovery,
        Range = AttackRange,
        RaycastArcDegrees = AttackArc,
        Animation = AttackAnimation,
        AnimationAngleDegrees = AttackAnimationAngle,
        AnimationRotationDegrees = AttackAnimationRotation,
        AnimationLength = AttackAnimationLength,
        AnimationOffset = AttackAnimationOffset,
        ResistanceBypass = AttackResistanceBypass,
        BypassWeaponReadiness = BypassWeaponReadiness,
        RequireCombatMode = RequireCombatMode,
        AllowPerfectParry = false,
        ApplyParryLockout = true,
        AllowParryCounterattack = false,
    };
}

/// <summary>Only skill-specific runtime state stored on the user. Core owns the sequence and attack reference.</summary>
// Здесь хранится только состояние окна рипоста на персонаже. Серией и ссылкой на атаку управляет Core.
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState, AutoGenerateComponentPause]
public sealed partial class RapierFeintRuntimeComponent : Component
{
    /// <summary>Game time when the post-parry instant attack window expires.</summary>
    // Момент игрового времени, когда закрывается окно моментальной атаки после парирования.
    [AutoNetworkedField, AutoPausedField] public TimeSpan RiposteWindowEnd;

    /// <summary>Weapon that triggered the active riposte window.</summary>
    // Оружие, открывшее текущее окно моментальной атаки.
    [AutoNetworkedField] public EntityUid? RiposteWeapon;
}
