using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Content.Shared.ActionBlocker;
using Content.Shared.Damage.Systems;
using Content.Shared.Friction;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Imperial.MedievalNotAllowDash.Components;
using Content.Shared.Imperial.PhaseSpace;
using Content.Shared.Input;
using Content.Shared.Movement.Systems;
using Content.Shared.Standing;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Shared.Imperial.Dash;

/// <summary>
/// Handles directional dashes and swept collision clamping so dashing entities
/// cannot tunnel through walls or get wedged/flung inside narrow openings.
/// </summary>
public sealed partial class MedievalDashSystem : EntitySystem
{
    [Dependency] private readonly ActionBlockerSystem _actionBlockerSystem = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly RayCastSystem _rayCast = default!;
    [Dependency] private readonly SharedHandsSystem _handsSystem = default!;
    [Dependency] private readonly SharedPhysicsSystem _physicsSystem = default!;
    [Dependency] private readonly SharedStaminaSystem _staminaSystem = default!;
    [Dependency] private readonly SharedTransformSystem _transformSystem = default!;

    private EntityQuery<FixturesComponent> _fixturesQuery;
    private EntityQuery<MedievalNotAllowDashComponent> _notAllowDashQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<StandingStateComponent> _standingQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private readonly HashSet<EntityUid> _initialContactCandidates = new();

    private const float DiagonalImpulseScale = 2f * 1.41421356f;
    private const float DashTimeDivisor = 990f;
    private const float NotAllowDashCheckRange = 0.35f;
    private const float StopSpeedSquared = 0.04f;
    private const float MinDirectionSquared = 1e-6f;
    private const float MinStepDistance = 1e-4f;
    private const float SkinWidth = 0.01f;
    private const float ObstacleStopEpsilon = 0.001f;
    private const float InitialContactBlockDot = 0.02f;
    private const float MaxSlideImpactDot = 0.7f;

    public override void Initialize()
    {
        base.Initialize();

        _fixturesQuery = GetEntityQuery<FixturesComponent>();
        _notAllowDashQuery = GetEntityQuery<MedievalNotAllowDashComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _standingQuery = GetEntityQuery<StandingStateComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        CommandBinds.Builder
            .Bind(ContentKeyFunctions.MedievalDash, new PointerInputCmdHandler(DashButtonPressed))
            .Register<MedievalDashSystem>();

        SubscribeLocalEvent<PhysicsUpdateBeforeSolveEvent>(
            OnPhysicsBeforeSolve,
            after: [typeof(SharedMoverController), typeof(TileFrictionController)]);
        SubscribeLocalEvent<PhysicsUpdateAfterSolveEvent>(OnPhysicsAfterSolve);
        SubscribeLocalEvent<MedievalDashComponent, ComponentShutdown>(OnDashShutdown);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        CommandBinds.Unregister<MedievalDashSystem>();
    }

    private void OnDashShutdown(EntityUid uid, MedievalDashComponent component, ComponentShutdown args)
    {
        if (!component.IsDashing)
            return;

        component.IsDashing = false;
        component.StoppedByObstacle = false;
        RemComp<PhaseSpaceShadowComponent>(uid);
    }

    private void OnPhysicsBeforeSolve(ref PhysicsUpdateBeforeSolveEvent ev)
    {
        if (ev.DeltaTime <= 0f)
            return;

        var query = EntityQueryEnumerator<MedievalDashComponent, PhysicsComponent, FixturesComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var dash, out var physics, out var fixtures, out var xform))
        {
            if (!dash.IsDashing)
                continue;

            if (ev.Prediction && !physics.Predict)
                continue;

            dash.StoppedByObstacle = false;

            if (!physics.CanCollide || xform.MapID == MapId.Nullspace)
                continue;

            var velocity = physics.LinearVelocity;
            var stepDelta = velocity * ev.DeltaTime;
            var stepDistance = stepDelta.Length();

            if (stepDistance <= MinStepDistance)
                continue;

            var stepDirection = stepDelta / stepDistance;
            if (!TryGetSweepCollision(uid, physics, fixtures, xform, stepDirection, stepDistance, out var allowedDistance, out var contactNormal))
                continue;

            if (allowedDistance > ObstacleStopEpsilon)
            {
                var clampedVelocity = stepDirection * (allowedDistance / ev.DeltaTime);
                _physicsSystem.SetLinearVelocity(uid, clampedVelocity, body: physics);
                dash.StoppedByObstacle = true;
                continue;
            }

            if (contactNormal != Vector2.Zero &&
                Vector2.Dot(stepDirection, -contactNormal) < MaxSlideImpactDot &&
                TryGetSlideVelocity(uid, physics, fixtures, xform, velocity, contactNormal, ev.DeltaTime, out var slideVelocity))
            {
                _physicsSystem.SetLinearVelocity(uid, slideVelocity, body: physics);
                continue;
            }

            _physicsSystem.SetLinearVelocity(uid, Vector2.Zero, body: physics);
            dash.StoppedByObstacle = true;
        }
    }

    private void OnPhysicsAfterSolve(ref PhysicsUpdateAfterSolveEvent ev)
    {
        var curTime = _physicsSystem.EffectiveCurTime ?? _timing.CurTime;
        var query = EntityQueryEnumerator<MedievalDashComponent, PhysicsComponent>();

        while (query.MoveNext(out var uid, out var dash, out var physics))
        {
            if (!dash.IsDashing)
                continue;

            if (ev.Prediction && !physics.Predict)
                continue;

            if (dash.StoppedByObstacle)
            {
                _physicsSystem.SetLinearVelocity(uid, Vector2.Zero, body: physics);
                EndDash(uid, dash);
                continue;
            }

            if (curTime >= dash.DashEndTime || physics.LinearVelocity.LengthSquared() < StopSpeedSquared)
            {
                EndDash(uid, dash);
            }
        }
    }

    private void EndDash(EntityUid uid, MedievalDashComponent dash)
    {
        dash.IsDashing = false;
        dash.StoppedByObstacle = false;
        Dirty(uid, dash);

        var ev = new DashEndedEvent();
        RaiseLocalEvent(uid, ref ev);

        RemComp<PhaseSpaceShadowComponent>(uid);
    }

    private bool DashButtonPressed(ICommonSession? playerSession, EntityCoordinates coordinates, EntityUid entity)
    {
        TryDash(playerSession);
        return false;
    }

    public bool CanDash(EntityUid uid, [NotNullWhen(true)] out MedievalDashComponent? component)
    {
        if (!TryComp(uid, out component))
            return false;

        if (component.Force <= 0f)
            return false;

        var isSimulationTick = _timing.CurTick == component.DashButtonPressedTick;

        if (component.IsDashing && !isSimulationTick)
            return false;

        if (_timing.CurTime < component.NextDash && !isSimulationTick)
            return false;

        if (!_actionBlockerSystem.CanMove(uid))
            return false;

        var xform = Transform(uid);
        var coords = xform.Coordinates;

        foreach (var entity in _lookup.GetEntitiesInRange(coords, NotAllowDashCheckRange))
        {
            if (_notAllowDashQuery.HasComp(entity))
                return false;
        }

        if (_standingQuery.TryComp(uid, out var standingComp) &&
            !standingComp.Standing &&
            _handsSystem.GetEmptyHandCount(uid) == 0)
        {
            return false;
        }

        var ev = new CanDashEvent();
        RaiseLocalEvent(uid, ref ev);
        return !ev.Cancelled;
    }

    public bool TryDash(ICommonSession? playerSession, Vector2? targetPos = null)
    {
        if (playerSession?.AttachedEntity is not { Valid: true } player || !Exists(player))
            return false;

        return TryDash(player, targetPos);
    }

    public bool TryDash(EntityUid uid, Vector2? targetPos = null)
    {
        if (!CanDash(uid, out var component))
            return false;

        if (!_physicsQuery.TryComp(uid, out var physicsComponent) || physicsComponent.Mass <= 0f)
            return false;

        if (!component.RequiredBodyStatus.Contains(physicsComponent.BodyStatus))
            return false;

        var rawDirection = targetPos == null
            ? physicsComponent.LinearVelocity
            : targetPos.Value - _transformSystem.GetWorldPosition(uid);

        if (rawDirection.LengthSquared() <= MinDirectionSquared)
            return false;

        var direction = Vector2.Normalize(rawDirection);

        var distEv = new CheckDashDistanceModifiersEvent(1f);
        RaiseLocalEvent(uid, ref distEv);
        var distanceModifier = MathF.Max(0f, distEv.Modifier);
        if (distanceModifier <= 0f)
            return false;

        var staminaEv = new CheckDashStaminaCostModifiersEvent(1f);
        RaiseLocalEvent(uid, ref staminaEv);
        var staminaCost = MathF.Max(0f, component.StaminaDamage * staminaEv.Modifier);

        if (!_staminaSystem.TryTakeStamina(uid, staminaCost, ignoreResist: true))
            return false;

        var impulse = direction * (component.Force * DiagonalImpulseScale * distanceModifier);
        var dashTime = TimeSpan.FromSeconds(component.Force / DashTimeDivisor / physicsComponent.Mass);

        _physicsSystem.ApplyLinearImpulse(uid, impulse, null, physicsComponent);

        var shadowComponent = EnsureComp<PhaseSpaceShadowComponent>(uid);
        shadowComponent.ShadowUpdateRate = TimeSpan.Zero;
        shadowComponent.PositionUpdateRate = TimeSpan.Zero;

        var cooldownEv = new CheckDashCooldownModifiersEvent(1f);
        RaiseLocalEvent(uid, ref cooldownEv, true);
        var cooldownModifier = MathF.Max(0f, cooldownEv.Modifier);

        var curTime = _timing.CurTime;
        component.DashEndTime = curTime + dashTime;
        component.NextDash = curTime + component.DashReloadTime * cooldownModifier;
        component.DashButtonPressedTick = _timing.CurTick;
        component.IsDashing = true;
        component.StoppedByObstacle = false;
        Dirty(uid, component);

        var startEv = new DashStartedEvent();
        RaiseLocalEvent(uid, ref startEv);

        return true;
    }

    private bool TryGetSlideVelocity(
        EntityUid uid,
        PhysicsComponent physics,
        FixturesComponent fixtures,
        TransformComponent xform,
        Vector2 velocity,
        Vector2 contactNormal,
        float deltaTime,
        out Vector2 slideVelocity)
    {
        slideVelocity = Vector2.Zero;

        var intoWall = Vector2.Dot(velocity, contactNormal);
        var tangentVelocity = intoWall < 0f
            ? velocity - contactNormal * intoWall
            : velocity;

        var slideDelta = tangentVelocity * deltaTime;
        var slideDistance = slideDelta.Length();
        if (slideDistance <= MinStepDistance)
            return false;

        var slideDirection = slideDelta / slideDistance;
        if (TryGetSweepCollision(uid, physics, fixtures, xform, slideDirection, slideDistance, out var allowedSlide, out _))
        {
            if (allowedSlide <= ObstacleStopEpsilon)
                return false;

            slideVelocity = slideDirection * (allowedSlide / deltaTime);
            return true;
        }

        slideVelocity = tangentVelocity;
        return true;
    }

    private bool TryGetSweepCollision(
        EntityUid uid,
        PhysicsComponent body,
        FixturesComponent fixtures,
        TransformComponent xform,
        Vector2 direction,
        float desiredDistance,
        out float allowedDistance,
        out Vector2 contactNormal)
    {
        allowedDistance = desiredDistance;
        contactNormal = Vector2.Zero;

        if (xform.MapID == MapId.Nullspace || fixtures.FixtureCount == 0)
            return false;

        var originTransform = _physicsSystem.GetPhysicsTransform(uid, xform);

        if (TryGetInitialBlockingContact(uid, body, fixtures, xform, originTransform, direction, out contactNormal))
        {
            allowedDistance = 0f;
            return true;
        }

        var sweepDistance = desiredDistance + SkinWidth;
        var translation = direction * sweepDistance;
        var ignoredPredicate = (EntityUid other) => ShouldIgnoreObstacle(uid, body, other);
        EntityUid? closestHitEntity = null;
        var blocked = false;

        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (!fixture.Hard || fixture.CollisionMask == 0)
                continue;

            var castShape = GetCastableShape(fixture.Shape);
            if (castShape == null)
                continue;

            var filter = new QueryFilter
            {
                LayerBits = 0,
                MaskBits = fixture.CollisionMask,
                Flags = QueryFlags.Dynamic | QueryFlags.Static,
                IsIgnored = ignoredPredicate
            };

            var rayResult = _rayCast.CastShape(
                xform.MapID,
                castShape,
                originTransform,
                translation,
                filter,
                RayCastSystem.RayCastClosestCallback);

            if (!rayResult.Hit)
                continue;

            var minFraction = float.MaxValue;
            EntityUid? hitEntity = null;
            foreach (var hit in rayResult.Results)
            {
                if (hit.Fraction < minFraction)
                {
                    minFraction = hit.Fraction;
                    hitEntity = hit.Entity;
                }
            }

            if (hitEntity == null)
                continue;

            var hitDistance = MathF.Max(0f, minFraction * sweepDistance - SkinWidth);
            if (hitDistance < allowedDistance)
            {
                allowedDistance = hitDistance;
                closestHitEntity = hitEntity;
                blocked = true;
            }
        }

        if (!blocked)
            return false;

        if (closestHitEntity != null)
        {
            var impactPos = originTransform.Position + direction * allowedDistance;
            if (_physicsSystem.TryGetNearest(
                    closestHitEntity.Value,
                    new MapCoordinates(impactPos, xform.MapID),
                    out var wallPoint,
                    out var centerDist) &&
                centerDist > 1e-4f)
            {
                contactNormal = (impactPos - wallPoint) / centerDist;
            }
            else
            {
                contactNormal = -direction;
            }
        }

        return true;
    }

    private bool TryGetInitialBlockingContact(
        EntityUid uid,
        PhysicsComponent body,
        FixturesComponent fixtures,
        TransformComponent xform,
        Transform originTransform,
        Vector2 direction,
        out Vector2 contactNormal)
    {
        contactNormal = Vector2.Zero;

        var combinedMask = 0;
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (fixture.Hard)
                combinedMask |= fixture.CollisionMask;
        }

        if (combinedMask == 0)
            return false;

        _initialContactCandidates.Clear();
        _physicsSystem.GetContactingEntities((uid, body), _initialContactCandidates, approximate: true);

        foreach (var intersecting in _physicsSystem.GetEntitiesIntersectingBody(
                     uid,
                     combinedMask,
                     approximate: true,
                     body,
                     fixtures,
                     xform))
        {
            _initialContactCandidates.Add(intersecting);
        }

        var originMapCoords = new MapCoordinates(originTransform.Position, xform.MapID);

        foreach (var other in _initialContactCandidates)
        {
            if (ShouldIgnoreObstacle(uid, body, other))
                continue;

            if (!_physicsQuery.TryComp(other, out var otherBody) ||
                !_fixturesQuery.TryComp(other, out var otherFixtures) ||
                !_xformQuery.TryComp(other, out var otherXform))
            {
                continue;
            }

            if (!HasMatchingHardFixture(otherFixtures, combinedMask))
                continue;

            var otherTransform = _physicsSystem.GetPhysicsTransform(other, otherXform);
            if (!_physicsSystem.TryGetNearest(
                    uid,
                    other,
                    out var pointA,
                    out var pointB,
                    out var dist,
                    originTransform,
                    otherTransform,
                    fixtures,
                    otherFixtures,
                    body,
                    otherBody))
            {
                continue;
            }

            if (dist > SkinWidth)
                continue;

            if (dist > 1e-4f)
            {
                var toObstacle = (pointB - pointA) / dist;
                if (Vector2.Dot(toObstacle, direction) > InitialContactBlockDot)
                {
                    contactNormal = -toObstacle;
                    return true;
                }

                continue;
            }

            if (_physicsSystem.TryGetNearest(
                    other,
                    originMapCoords,
                    out var wallPoint,
                    out var centerDist,
                    otherXform,
                    otherFixtures,
                    otherBody) &&
                centerDist > 1e-4f)
            {
                var toObstacle = (wallPoint - originTransform.Position) / centerDist;
                if (Vector2.Dot(toObstacle, direction) > InitialContactBlockDot)
                {
                    contactNormal = -toObstacle;
                    return true;
                }
            }
            else
            {
                contactNormal = -direction;
                return true;
            }
        }

        return false;
    }

    private bool ShouldIgnoreObstacle(EntityUid self, PhysicsComponent selfBody, EntityUid other)
    {
        if (other == self)
            return true;

        if (!_physicsQuery.TryComp(other, out var otherBody) || !otherBody.CanCollide)
            return true;

        if ((selfBody.BodyType & (BodyType.Kinematic | BodyType.Static)) != 0 &&
            (otherBody.BodyType & (BodyType.Kinematic | BodyType.Static)) != 0)
        {
            return true;
        }

        if (selfBody.BodyType == BodyType.KinematicController &&
            otherBody.BodyType == BodyType.KinematicController)
        {
            return true;
        }

        if (_xformQuery.TryComp(self, out var selfXform) &&
            other == selfXform.ParentUid &&
            otherBody.BodyType == BodyType.Static)
        {
            return true;
        }

        if (_xformQuery.TryComp(other, out var otherXform) &&
            self == otherXform.ParentUid &&
            otherBody.BodyType == BodyType.Static)
        {
            return true;
        }

        return false;
    }

    private static bool HasMatchingHardFixture(FixturesComponent fixtures, int collisionMask)
    {
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (fixture.Hard && (fixture.CollisionLayer & collisionMask) != 0)
                return true;
        }

        return false;
    }

    private static IPhysShape? GetCastableShape(IPhysShape shape)
    {
        if (shape is PhysShapeCircle or PolygonShape)
            return shape;

        if (shape is PhysShapeAabb aabb)
        {
            var poly = new PolygonShape();
            poly.SetAsBox(aabb.LocalBounds);
            return poly;
        }

        return shape.ShapeType == ShapeType.Polygon ? shape : null;
    }
}
