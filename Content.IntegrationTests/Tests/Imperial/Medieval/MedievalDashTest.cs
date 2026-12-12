using System.Collections.Generic;
using System.Numerics;
using Content.Shared.Gravity;
using Content.Shared.Imperial.Dash;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;

namespace Content.IntegrationTests.Tests.Imperial.Medieval;

[TestFixture]
[TestOf(typeof(MedievalDashSystem))]
public sealed class MedievalDashTest
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  id: MedievalDashTestWall
  components:
  - type: Transform
    anchored: true
  - type: Physics
    bodyType: Static
  - type: Fixtures
    fixtures:
      fix1:
        shape:
          !type:PhysShapeAabb
          bounds: ""-0.5,-0.5,0.5,0.5""
        mask:
        - FullTileMask
        layer:
        - WallLayer

- type: entity
  id: MedievalDashTestMobLarge
  components:
  - type: Physics
    bodyType: KinematicController
  - type: Fixtures
    fixtures:
      fix1:
        shape:
          !type:PhysShapeCircle
          radius: 0.45
        density: 50
        mask:
        - MobMask
        layer:
        - MobLayer
  - type: InputMover
  - type: MobMover
  - type: MovementSpeedModifier
  - type: GravityAffected
  - type: MedievalDash
    force: 770

- type: entity
  id: MedievalDashTestMobStandard
  components:
  - type: Physics
    bodyType: KinematicController
  - type: Fixtures
    fixtures:
      fix1:
        shape:
          !type:PhysShapeCircle
          radius: 0.35
        density: 50
        mask:
        - MobMask
        layer:
        - MobLayer
  - type: InputMover
  - type: MobMover
  - type: MovementSpeedModifier
  - type: GravityAffected
  - type: MedievalDash
    force: 770
";

    private static void SetupFloorAndGravity(
        IEntityManager entMan,
        ITileDefinitionManager tileDefMan,
        Entity<MapGridComponent> grid)
    {
        var mapSys = entMan.System<SharedMapSystem>();
        var floorTileId = tileDefMan["FloorSteel"].TileId;
        for (var x = -2; x <= 6; x++)
        {
            for (var y = -2; y <= 8; y++)
            {
                mapSys.SetTile(grid, new Vector2i(x, y), new Tile(floorTileId));
            }
        }

        var gravity = entMan.EnsureComponent<GravityComponent>(grid);
        gravity.Inherent = true;
        gravity.Enabled = true;
        entMan.Dirty(grid, gravity);
    }

    [Test]
    public async Task DashStopsCleanlyAtNarrowOpeningWhenEntityDoesNotFit()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var dashSys = entMan.System<MedievalDashSystem>();
        var xformSys = entMan.System<SharedTransformSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);

            // Narrow opening centered at x = 2.0:
            // Left wall right edge at x = 1.75, right wall left edge at x = 2.25 (0.5m gap).
            // Front wall face is at y = 3.0. Mob radius is 0.45m (diameter 0.9m > 0.5m),
            // so a center ray goes straight through the gap while the collider cannot fit.
            entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 1.25f, 3.5f));
            entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 2.75f, 3.5f));

            mob = entMan.SpawnEntity("MedievalDashTestMobLarge", new EntityCoordinates(map.Grid, 2.0f, 1.5f));
        });

        await server.WaitRunTicks(2);

        await server.WaitAssertion(() =>
        {
            Assert.That(dashSys.TryDash(mob, new Vector2(2.0f, 6.0f)), Is.True);
        });

        await server.WaitRunTicks(15);

        await server.WaitAssertion(() =>
        {
            var pos = xformSys.GetWorldPosition(mob);
            var physics = entMan.GetComponent<PhysicsComponent>(mob);
            var dash = entMan.GetComponent<MedievalDashComponent>(mob);

            // Mob must stop cleanly in front of the narrow gap (y < 3.0),
            // without tunneling through, bouncing far backward, or deflecting sideways.
            Assert.That(dash.IsDashing, Is.False);
            Assert.That(pos.Y, Is.GreaterThan(2.0f).And.LessThan(2.75f));
            Assert.That(MathF.Abs(pos.X - 2.0f), Is.LessThan(0.05f));
            Assert.That(physics.LinearVelocity.Length(), Is.LessThan(0.05f));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DashPassesThroughOpeningWhenEntityFits()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var dashSys = entMan.System<MedievalDashSystem>();
        var xformSys = entMan.System<SharedTransformSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);

            // Wide opening centered at x = 2.0:
            // Left wall right edge at x = 1.4, right wall left edge at x = 2.6 (1.2m gap).
            // Mob radius is 0.35m (diameter 0.7m < 1.2m), so it fits cleanly through the gap.
            entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 0.9f, 3.5f));
            entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 3.1f, 3.5f));

            mob = entMan.SpawnEntity("MedievalDashTestMobStandard", new EntityCoordinates(map.Grid, 2.0f, 1.5f));
        });

        await server.WaitRunTicks(2);

        await server.WaitAssertion(() =>
        {
            Assert.That(dashSys.TryDash(mob, new Vector2(2.0f, 6.0f)), Is.True);
        });

        await server.WaitRunTicks(15);

        await server.WaitAssertion(() =>
        {
            var pos = xformSys.GetWorldPosition(mob);
            Assert.That(pos.Y, Is.GreaterThan(3.5f));
            Assert.That(MathF.Abs(pos.X - 2.0f), Is.LessThan(0.05f));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DashDoesNotTunnelWhenStartingAgainstWall()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var dashSys = entMan.System<MedievalDashSystem>();
        var xformSys = entMan.System<SharedTransformSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);

            // Solid wall face at y = 3.0. Mob (radius 0.45) starts touching it at y = 2.55.
            entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 2.0f, 3.5f));
            mob = entMan.SpawnEntity("MedievalDashTestMobLarge", new EntityCoordinates(map.Grid, 2.0f, 2.55f));
        });

        await server.WaitRunTicks(2);

        await server.WaitAssertion(() =>
        {
            Assert.That(dashSys.TryDash(mob, new Vector2(2.0f, 6.0f)), Is.True);
        });

        await server.WaitRunTicks(10);

        await server.WaitAssertion(() =>
        {
            var pos = xformSys.GetWorldPosition(mob);
            var physics = entMan.GetComponent<PhysicsComponent>(mob);
            var dash = entMan.GetComponent<MedievalDashComponent>(mob);

            Assert.That(dash.IsDashing, Is.False);
            Assert.That(pos.Y, Is.LessThan(2.65f).And.GreaterThan(2.45f));
            Assert.That(physics.LinearVelocity.Length(), Is.LessThan(0.05f));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task IdleMobDoesNotSpamDashEndedEvent()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var testSys = server.System<MedievalDashTestSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);
            mob = entMan.SpawnEntity("MedievalDashTestMobStandard", new EntityCoordinates(map.Grid, 2.0f, 2.0f));
            testSys.DashEndedCounts[mob] = 0;
        });

        await server.WaitRunTicks(10);

        await server.WaitAssertion(() =>
        {
            Assert.That(testSys.DashEndedCounts[mob], Is.EqualTo(0));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DashSlidesAlongWallWhenBrushingAtShallowAngle()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var dashSys = entMan.System<MedievalDashSystem>();
        var xformSys = entMan.System<SharedTransformSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);

            // Long vertical wall along x in [1.0, 2.0], right face at x = 2.0.
            // Mob (radius 0.45) touches the wall at x = 2.45 and dashes slightly into the wall (up-left ~10 deg).
            for (var y = 1; y <= 5; y++)
            {
                entMan.SpawnEntity("MedievalDashTestWall", new EntityCoordinates(map.Grid, 1.5f, y + 0.5f));
            }

            mob = entMan.SpawnEntity("MedievalDashTestMobLarge", new EntityCoordinates(map.Grid, 2.45f, 1.5f));
        });

        await server.WaitRunTicks(2);

        await server.WaitAssertion(() =>
        {
            Assert.That(dashSys.TryDash(mob, new Vector2(2.45f - 0.8f, 6.0f)), Is.True);
        });

        await server.WaitRunTicks(10);

        await server.WaitAssertion(() =>
        {
            var pos = xformSys.GetWorldPosition(mob);
            Assert.That(pos.Y, Is.GreaterThan(2.2f));
            Assert.That(pos.X, Is.GreaterThanOrEqualTo(2.40f));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DashAppliesCooldownAndDistanceModifiers()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entMan = server.EntMan;
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();
        var dashSys = entMan.System<MedievalDashSystem>();
        var testSys = server.System<MedievalDashTestSystem>();

        EntityUid mob = default;

        await server.WaitPost(() =>
        {
            SetupFloorAndGravity(entMan, tileDefMan, map.Grid);
            mob = entMan.SpawnEntity("MedievalDashTestMobStandard", new EntityCoordinates(map.Grid, 2.0f, 1.5f));
            testSys.DistanceModifiers[mob] = 0.5f;
            testSys.CooldownModifiers[mob] = 0f;
        });

        await server.WaitRunTicks(2);

        await server.WaitAssertion(() =>
        {
            Assert.That(dashSys.TryDash(mob, new Vector2(2.0f, 6.0f)), Is.True);
            var physics = entMan.GetComponent<PhysicsComponent>(mob);
            var dash = entMan.GetComponent<MedievalDashComponent>(mob);

            // Distance modifier 0.5 halves impulse velocity (~113.18 -> ~56.59).
            Assert.That(physics.LinearVelocity.Y, Is.InRange(50f, 65f));
            // Cooldown modifier 0 sets NextDash == CurTime (no cooldown wait once dash ends).
            Assert.That(dash.NextDash, Is.LessThanOrEqualTo(server.ResolveDependency<Robust.Shared.Timing.IGameTiming>().CurTime));
        });

        testSys.DistanceModifiers.Remove(mob);
        testSys.CooldownModifiers.Remove(mob);
        await pair.CleanReturnAsync();
    }
}

public sealed class MedievalDashTestSystem : EntitySystem
{
    public readonly Dictionary<EntityUid, int> DashEndedCounts = new();
    public readonly Dictionary<EntityUid, float> DistanceModifiers = new();
    public readonly Dictionary<EntityUid, float> CooldownModifiers = new();

    public override void Initialize()
    {
        SubscribeLocalEvent<MedievalDashComponent, DashEndedEvent>(OnDashEnded);
        SubscribeLocalEvent<MedievalDashComponent, CheckDashDistanceModifiersEvent>(OnDistanceMod);
        SubscribeLocalEvent<MedievalDashComponent, CheckDashCooldownModifiersEvent>(OnCooldownMod);
    }

    private void OnDashEnded(EntityUid uid, MedievalDashComponent component, ref DashEndedEvent args)
    {
        DashEndedCounts[uid] = DashEndedCounts.GetValueOrDefault(uid) + 1;
    }

    private void OnDistanceMod(EntityUid uid, MedievalDashComponent component, ref CheckDashDistanceModifiersEvent args)
    {
        if (DistanceModifiers.TryGetValue(uid, out var mod))
            args.Modifier *= mod;
    }

    private void OnCooldownMod(EntityUid uid, MedievalDashComponent component, ref CheckDashCooldownModifiersEvent args)
    {
        if (CooldownModifiers.TryGetValue(uid, out var mod))
            args.Modifier *= mod;
    }
}
