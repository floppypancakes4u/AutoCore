using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Entities;

using AutoCore.Database.World.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Npc;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;

/// <summary>
/// Boost (24) is pure-client via 0x206C (CVOGReaction_Dispatch case 0x18).
/// Server returns success so GroupReactionCall fires; no Incomplete.Unhandled.
/// </summary>
[TestClass]
public class ReactionBoostTests
{
    private const int ContId = 824;
    private const int BoostMagnitudeVarId = 10;

    private readonly List<string> _incomplete = new();

    [TestInitialize]
    public void SetUp()
    {
        _incomplete.Clear();
        IncompleteHandlerLog.TestSink = msg => _incomplete.Add(msg);
        TriggerManager.Instance.ClearAllForTests();
    }

    [TestCleanup]
    public void TearDown()
    {
        IncompleteHandlerLog.TestSink = null;
        TriggerManager.Instance.ClearAllForTests();
        _incomplete.Clear();
    }

    [TestMethod]
    public void Boost_ActOnActivator_SucceedsWithoutUnhandled()
    {
        var (_, vehicle, map) = CreatePlayer();

        var tpl = new ReactionTemplate
        {
            COID = 37661,
            Name = "1_Boost",
            ReactionType = ReactionType.Boost,
            ActOnActivator = true,
            GenericVar1 = BoostMagnitudeVarId,
            GenericVar3 = 0,
        };
        var reaction = new Reaction(tpl);
        reaction.SetCoid(37661, false);
        reaction.SetMap(map);

        Assert.IsTrue(reaction.TriggerIfPossible(vehicle));
        AssertNoUnhandledLog();
    }

    [TestMethod]
    public void Boost_EmptyObjects_SucceedsWithoutUnhandled()
    {
        var (_, vehicle, map) = CreatePlayer();

        var tpl = new ReactionTemplate
        {
            COID = 37662,
            Name = "boost_empty_objs",
            ReactionType = ReactionType.Boost,
            GenericVar1 = BoostMagnitudeVarId,
            GenericVar3 = -1,
        };
        var reaction = new Reaction(tpl);
        reaction.SetCoid(37662, false);
        reaction.SetMap(map);

        Assert.IsTrue(reaction.TriggerIfPossible(vehicle));
        AssertNoUnhandledLog();
    }

    [TestMethod]
    public void Boost_Replace_RewritesMovingVehicleAlongItsTravel()
    {
        var (vehicle, map) = CreateNpcVehicle(new Vector3(10f, 0f, 0f));
        SeedMagnitude(map, 35f);
        var reaction = PlaceBoostReaction(map, 37670, mode: 0);

        Assert.IsTrue(reaction.TriggerIfPossible(vehicle));
        Assert.AreEqual(35f, vehicle.Velocity.X, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Y, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Z, 0.001f);
        AssertNoUnhandledLog();
    }

    [TestMethod]
    public void Boost_Add_AddsMagnitudeAlongCurrentVelocity()
    {
        var (vehicle, map) = CreateNpcVehicle(new Vector3(0f, 6f, 8f));
        SeedMagnitude(map, 5f);
        var reaction = PlaceBoostReaction(map, 37671, mode: -1);

        Assert.IsTrue(reaction.TriggerIfPossible(vehicle));
        var velocity = vehicle.Velocity;
        var speed = MathF.Sqrt((velocity.X * velocity.X) + (velocity.Y * velocity.Y) + (velocity.Z * velocity.Z));
        Assert.AreEqual(15f, speed, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.X, 0.001f);
        Assert.AreEqual(9f, vehicle.Velocity.Y, 0.001f);
        Assert.AreEqual(12f, vehicle.Velocity.Z, 0.001f);
    }

    [TestMethod]
    public void Boost_BelowCutoff_LeavesTheBodyAndSkipsLaterTargets()
    {
        var (slow, map) = CreateNpcVehicle(new Vector3(0.0004f, 0f, 0f), 880);
        var fast = new Vehicle();
        fast.SetCoid(881, false);
        fast.SetVelocityForTests(new Vector3(10f, 0f, 0f));
        fast.SetMap(map);
        SeedMagnitude(map, 35f);

        var tpl = new ReactionTemplate
        {
            COID = 37672,
            Name = "boost_cutoff",
            ReactionType = ReactionType.Boost,
            ActOnActivator = false,
            GenericVar1 = BoostMagnitudeVarId,
            GenericVar3 = 0,
        };
        tpl.Objects.Add(slow.ObjectId.Coid);
        tpl.Objects.Add(fast.ObjectId.Coid);
        var reaction = new Reaction(tpl);
        reaction.SetCoid(37672, false);
        reaction.SetMap(map);

        Assert.IsTrue(reaction.TriggerIfPossible(slow));
        Assert.AreEqual(0.0004f, slow.Velocity.X, 1e-6f);
        Assert.AreEqual(10f, fast.Velocity.X, 0.001f);
    }

    [TestMethod]
    public void Boost_PlayerOwned_LeavesServerVelocityForTheClientPacket()
    {
        var (_, vehicle, map) = CreatePlayer();
        vehicle.SetVelocityForTests(new Vector3(10f, 0f, 0f));
        SeedMagnitude(map, 62f);
        var reaction = PlaceBoostReaction(map, 37673, mode: -1);

        Assert.IsTrue(reaction.TriggerIfPossible(vehicle));
        Assert.AreEqual(10f, vehicle.Velocity.X, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Y, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Z, 0.001f);
    }

    [TestMethod]
    public void NpcTicker_BoostRamp_ReplacesVelocityAndDoesNotStack()
    {
        var map = CreateMap();
        var vehicle = PlacePatrollingNpc(map, 890, new Vector3(12f, 0f, 0f));
        SeedMagnitude(map, 35f);
        PlaceBoostRamp(map, 37680, 37681, mode: 0);

        NpcTicker.Tick(map, nowMs: 10_000, dt: 0.1f);

        Assert.AreEqual(35f, vehicle.Velocity.X, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Z, 0.001f);

        NpcTicker.Tick(map, nowMs: 10_100, dt: 0.1f);

        Assert.AreEqual(35f, vehicle.Velocity.X, 0.001f, "a body still inside the ramp is boosted once");
    }

    [TestMethod]
    public void NpcTicker_BoostRamp_AddsAlongVelocity()
    {
        var map = CreateMap();
        var vehicle = PlacePatrollingNpc(map, 891, new Vector3(10f, 0f, 0f));
        SeedMagnitude(map, 5f);
        PlaceBoostRamp(map, 37682, 37683, mode: -1);

        NpcTicker.Tick(map, nowMs: 10_000, dt: 0.1f);

        Assert.AreEqual(15f, vehicle.Velocity.X, 0.001f);
        Assert.AreEqual(0f, vehicle.Velocity.Y, 0.001f);
    }

    [TestMethod]
    public void NpcTicker_BoostRamp_SlowBodyIsUnchanged()
    {
        var map = CreateMap();
        var vehicle = PlacePatrollingNpc(map, 892, new Vector3(0.0005f, 0f, 0f));
        SeedMagnitude(map, 35f);
        PlaceBoostRamp(map, 37684, 37685, mode: 0);

        NpcTicker.Tick(map, nowMs: 10_000, dt: 0.1f);

        Assert.AreEqual(0.0005f, vehicle.Velocity.X, 1e-6f);
    }

    private void AssertNoUnhandledLog()
    {
        Assert.IsFalse(
            _incomplete.Any(m => m.Contains("[Reaction.Unhandled]")),
            "Expected no Reaction.Unhandled log, got: " + string.Join(" | ", _incomplete));
    }

    private static (Character Character, Vehicle Vehicle, SectorMap Map) CreatePlayer()
    {
        var continent = new ContinentObject
        {
            Id = ContId,
            MapFileName = $"tm_boost_{ContId}",
            DisplayName = "test",
            IsTown = false,
            IsPersistent = true,
        };
        var map = SectorMap.CreateForTests(continent, new Vector4(0, 0, 0, 0));
        var connection = new TNLConnection();
        connection.SetGhostFrom(true);
        connection.SetGhostTo(false);

        var character = new Character();
        character.SetCoid(350, true);
        character.SetOwningConnection(connection);
        connection.CurrentCharacter = character;

        var vehicle = new Vehicle();
        vehicle.SetCoid(351, true);
        character.SetCurrentVehicleForTests(vehicle);

        character.SetMap(map);
        vehicle.SetMap(map);
        return (character, vehicle, map);
    }

    private static SectorMap CreateMap()
    {
        return SectorMap.CreateForTests(new ContinentObject
        {
            Id = ContId,
            MapFileName = $"tm_boost_{ContId}",
            DisplayName = "test",
            IsTown = false,
            IsPersistent = true,
        }, new Vector4(0, 0, 0, 0));
    }

    private static void SeedMagnitude(SectorMap map, float magnitude)
    {
        map.MapData.Variables[BoostMagnitudeVarId] = Variable.CreateForTests(
            BoostMagnitudeVarId, LogicVariableStore.TypeConstant, magnitude, magnitude, "l0_var_boost");
    }

    private static (Vehicle Vehicle, SectorMap Map) CreateNpcVehicle(Vector3 velocity, long coid = 880)
    {
        var map = CreateMap();
        var vehicle = new Vehicle();
        vehicle.SetCoid(coid, false);
        vehicle.Position = new Vector3(0f, 0f, 0f);
        vehicle.SetVelocityForTests(velocity);
        vehicle.SetMap(map);
        return (vehicle, map);
    }

    private static Reaction PlaceBoostReaction(SectorMap map, long coid, int mode)
    {
        var tpl = new ReactionTemplate
        {
            COID = (int)coid,
            Name = "l0_boost",
            ReactionType = ReactionType.Boost,
            ActOnActivator = true,
            GenericVar1 = BoostMagnitudeVarId,
            GenericVar3 = mode,
        };
        var reaction = new Reaction(tpl);
        reaction.SetCoid(coid, false);
        reaction.SetMap(map);
        return reaction;
    }

    private static Vehicle PlacePatrollingNpc(SectorMap map, long coid, Vector3 velocity)
    {
        var pathCoid = 91000 + coid;
        var path = new MapPathTemplate { COID = (int)pathCoid };
        path.Points.Add(new MapPathTemplate.MapPathPoint
        {
            Position = new Vector3(0f, 0f, 0f),
            AcceptDistance = 5f,
        });
        map.MapData.Templates[pathCoid] = path;

        var vehicle = new Vehicle();
        vehicle.SetCoid(coid, false);
        vehicle.Position = new Vector3(0f, 0f, 0f);
        vehicle.SetVelocityForTests(velocity);
        vehicle.CoidCurrentPath = pathCoid;
        vehicle.NpcAi = new NpcAiState
        {
            CombatState = HBAICombatState.IdlePatrol,
            WaitUntilMs = 20_000L,
        };
        vehicle.SetMap(map);
        return vehicle;
    }

    private static void PlaceBoostRamp(SectorMap map, long reactionCoid, long triggerCoid, int mode)
    {
        var reaction = PlaceBoostReaction(map, reactionCoid, mode);
        var tpl = new TriggerTemplate
        {
            COID = (int)triggerCoid,
            Name = "l0_coll_boost",
            TargetType = TriggerTargetType.Vehicles,
            Scale = 30f,
            DoCollision = true,
            ActivationCount = -1,
        };
        tpl.Reactions.Add(reaction.ObjectId.Coid);
        var trigger = new Trigger(tpl);
        trigger.SetCoid(triggerCoid, false);
        trigger.Position = new Vector3(0f, 0f, 0f);
        trigger.Scale = 30f;
        trigger.SetMap(map);
    }
}
