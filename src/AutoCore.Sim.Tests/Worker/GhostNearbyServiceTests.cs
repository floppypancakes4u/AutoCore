using System.Diagnostics;
using System.Linq;
using AutoCore.Database.World.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Npc;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.Tests.Inventory.Fakes;
using AutoCore.Game.TNL;
using AutoCore.Sim.Worker;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Sim.Tests.Worker;

[TestClass]
public sealed class GhostNearbyServiceTests
{
    private const int ChassisCbid = 830_001;
    private const int WheelsetCbid = 830_002;
    private const int DriverCbid = 830_003;
    private int _stubPid;

    [TestInitialize]
    public void Init()
    {
        AssetManagerTestHelper.ClearRegisteredCloneBases();
        AssetManagerTestHelper.RegisterVehicleCloneBase(ChassisCbid, DriverCbid, WheelsetCbid);
        AssetManagerTestHelper.RegisterCloneBase(WheelsetCbid, CloneBaseObjectType.WheelSet);
        AssetManagerTestHelper.RegisterCreatureCloneBase(DriverCbid, baseLevel: 3);
        WorkerPipeSettings.Reset();
    }

    [TestCleanup]
    public void Cleanup()
    {
        WorkerPipeSettings.Reset();
        Environment.SetEnvironmentVariable("AA_GHOST_STUB", null);
        Environment.SetEnvironmentVariable("AA_GHOST_STUB_PID", null);
        if (_stubPid > 0 && IsAlive(_stubPid))
        {
            try
            {
                using var process = Process.GetProcessById(_stubPid);
                process.Kill(entireProcessTree: true);
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        _stubPid = 0;
        AssetManagerTestHelper.ClearRegisteredCloneBases();
    }

    [TestMethod]
    public void Toggle_NotConfigured_DoesNotSpawn()
    {
        var map = CreateMap("test_patrol");
        var caller = Caller(map, 1);
        var source = AddDriver(map, 101, 10, new Vector3(0, 0, 0));
        var before = Snapshot(source);
        var peer = new ScriptedPeer();
        WorkerPipeSettings.Connect = () => peer;
        var service = new GhostNearbyService();

        var message = service.Toggle(caller);

        Assert.IsTrue(message.Contains("not configured", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(service.ActiveGhost);
        AssertSame(before, source);
        Assert.AreEqual(0, peer.Calls);
    }

    [TestMethod]
    public void Toggle_NoEligibleRoute_DoesNotSpawn()
    {
        WorkerPipeSettings.Enabled = true;
        var peer = new ScriptedPeer();
        WorkerPipeSettings.Connect = () => peer;
        var map = CreateMap("test_patrol");
        var caller = Caller(map, 1);
        var service = new GhostNearbyService();

        var message = service.Toggle(caller);

        Assert.IsTrue(message.Contains("eligible", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(service.ActiveGhost);
        Assert.AreEqual(0, peer.Calls);
    }

    [TestMethod]
    public void Toggle_NamesSourceAndRoute_SecondAdminIsBusy_OwnerStops()
    {
        var (service, peer, caller, source, _) = Start(out var before);
        var message = service.Toggle(caller);
        service.WaitForExchanges(2);

        StringAssert.Contains(message, "GHOSTGHOST");
        StringAssert.Contains(message, source.ObjectId.Coid.ToString());
        StringAssert.Contains(message, source.CoidCurrentPath.ToString());
        Assert.AreEqual("GHOSTGHOST", service.ActiveGhost.Name);
        Assert.AreEqual(source.TemplateId, service.ActiveGhost.TemplateId);
        Assert.AreEqual(source.CBID, service.ActiveGhost.CBID);
        Assert.AreEqual(WheelsetCbid, service.ActiveGhost.WheelSet.CBID);
        Assert.AreEqual(source.CoidCurrentPath, service.ActiveGhost.CoidCurrentPath);
        Assert.IsNull(service.ActiveGhost.NpcAi);
        Assert.AreEqual(606, peer.LastStart.Start.TemplateId);
        Assert.AreEqual("test_patrol", peer.LastStart.Start.MapName);
        Assert.AreEqual(10, peer.LastStart.Start.RouteId);
        Assert.AreEqual(2, peer.LastStart.Start.Points.Length);
        Assert.AreEqual(4.5f, peer.LastStart.Start.Velocity.X);
        Assert.AreEqual(source.ExtraPathId, peer.LastStart.Start.ExtraPathId);
        Assert.AreEqual(source.PathReversing, peer.LastStart.Start.Reversing);
        Assert.AreEqual(source.PathIsRoad, peer.LastStart.Start.Road);
        Assert.AreEqual(WheelsetCbid, peer.LastStart.Start.WheelsetCbid);

        var other = Caller(caller.Map, 2);
        var busy = service.Toggle(other);
        Assert.IsTrue(busy.Contains("already running", StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(service.ActiveGhost);

        var stopped = service.Toggle(caller);
        Assert.IsTrue(stopped.Contains("stopped", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(service.ActiveGhost);
        AssertSame(before, source);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Toggle_SendsLiveWaypointRoadWheelsetAndPrefixes()
    {
        var (service, peer, caller, source, _) = Start(out _);
        source.ExtraPathId = 7;
        source.PathReversing = true;
        source.PathIsRoad = true;
        source.HandlingPrefixes = new[] { 11, 22 };

        service.Toggle(caller);
        service.WaitForExchanges(2);

        Assert.AreEqual(7, peer.LastStart.Start.ExtraPathId);
        Assert.IsTrue(peer.LastStart.Start.Reversing);
        Assert.IsTrue(peer.LastStart.Start.Road);
        Assert.AreEqual(WheelsetCbid, peer.LastStart.Start.WheelsetCbid);
        CollectionAssert.AreEqual(new[] { 11, 22 }, peer.LastStart.Start.Prefixes);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Toggle_UsesNpcPathIndexWhenExtraPathIdWasNeverSet()
    {
        var (service, peer, caller, source, _) = Start(out _);
        source.ExtraPathId = -1;
        source.PathReversing = true;
        source.PathIsRoad = false;
        source.NpcAi.PathIndex = 1;

        service.Toggle(caller);
        service.WaitForExchanges(2);

        Assert.AreEqual(-1, source.ExtraPathId);
        Assert.AreEqual(1, peer.LastStart.Start.ExtraPathId);
        Assert.IsTrue(peer.LastStart.Start.Reversing);
        Assert.IsFalse(peer.LastStart.Start.Road);
        Assert.AreEqual(1, service.ActiveGhost.ExtraPathId);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Toggle_AcceptsRoadNodeSourceWithoutAPolyline()
    {
        WorkerPipeSettings.Enabled = true;
        var peer = new ScriptedPeer();
        WorkerPipeSettings.Connect = () => peer;
        var map = CreateMap("test_road");
        var node = new RoadNode { UniqueId = 5092, Position = new Vector3(20f, 1f, 30f) };
        node.NodeIds.Add(5093);
        map.MapData.RoadNodes.Add(node);
        map.MapData.RoadNodes.Add(new RoadNode { UniqueId = 5093, Position = new Vector3(40f, 1f, 30f) });
        var source = new KillableVehicle
        {
            CoidCurrentPath = 5092,
            Position = new Vector3(20f, 1f, 30f),
            Rotation = new Quaternion(0, 0, 0, 1),
            Layer = 0,
            TemplateId = 606,
            PatrolDistance = 15,
            PathReversing = true,
            ExtraPathId = -1,
            PathIsRoad = false,
            NpcAi = new NpcAiState { Profile = new CreatureAiProfile { AiCode = HBAICode.Driver }, PathIndex = 3 },
        };
        source.SetCoid(101, false);
        source.LoadCloneBase(ChassisCbid);
        source.SetupCBFields();
        source.SetOwner(new Creature());
        source.SetMap(map);
        source.EnsureDefaultWheelSetForWire();
        var caller = Caller(map, 7);
        var service = new GhostNearbyService();

        var message = service.Toggle(caller);
        service.WaitForExchanges(2);

        StringAssert.Contains(message, "tracking");
        Assert.IsFalse(map.TryGetMapPath(5092, out _));
        Assert.AreEqual(-1, source.ExtraPathId);
        Assert.IsFalse(source.PathIsRoad);
        Assert.IsTrue(peer.LastStart.Start.Road);
        Assert.AreEqual(5092, peer.LastStart.Start.RouteId);
        Assert.AreEqual(-1, peer.LastStart.Start.ExtraPathId);
        Assert.IsTrue(peer.LastStart.Start.Reversing);
        Assert.IsTrue(peer.LastStart.Start.Points.Length >= 2);
        Assert.AreEqual(20f, peer.LastStart.Start.Points[0].Position.X);
        Assert.AreEqual(40f, peer.LastStart.Start.Points[1].Position.X);
        Assert.IsTrue(service.ActiveGhost.PathIsRoad);
        Assert.AreEqual(5092, service.ActiveGhost.CoidCurrentPath);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_SendsPursuitWhileChasing_AndClearsItWhenTheTargetIsGone()
    {
        var (service, peer, caller, source, _) = Start(out _);
        service.Toggle(caller);
        service.WaitForExchanges(2);

        var quarry = new Vehicle();
        quarry.SetCoid(202, false);
        quarry.Position = new Vector3(30f, 4f, 5f);
        quarry.Layer = source.Layer;
        quarry.SetMap(source.Map);
        source.SetTargetObject(quarry);
        source.NpcAi.CombatState = HBAICombatState.Engage;

        service.Tick();
        service.WaitForExchanges(3);

        Assert.IsNotNull(peer.LastStep.Pursuit);
        Assert.IsTrue(peer.LastStep.Pursuit.HasTarget);
        Assert.AreEqual(30f, peer.LastStep.Pursuit.Position.X);
        Assert.AreEqual(4f, peer.LastStep.Pursuit.Position.Y);
        Assert.AreEqual(5f, peer.LastStep.Pursuit.Position.Z);

        source.SetTargetObject(null);
        source.NpcAi.CombatState = HBAICombatState.IdlePatrol;
        source.NpcAi.PursuingThisTick = false;
        service.Tick();
        service.WaitForExchanges(4);

        Assert.IsNull(peer.LastStep.Pursuit);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_AppliesSnapshotOnlyToTheGhost()
    {
        var (service, peer, caller, source, ghostPose) = Start(out var before);
        service.Toggle(caller);
        service.WaitForExchanges(2);
        service.Tick();
        service.WaitForExchanges(3);
        service.Tick();

        Assert.AreEqual(50f, service.ActiveGhost.Position.X);
        Assert.AreEqual(10f, service.ActiveGhost.Position.Y);
        Assert.AreEqual(20f, service.ActiveGhost.Position.Z);
        Assert.AreEqual(1f, service.ActiveGhost.Velocity.X);
        Assert.AreEqual(0.2f, service.ActiveGhost.AngularVelocity.Y);
        Assert.AreEqual(ghostPose, source.Position);
        AssertSame(before, source);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_RampBoost_NextPoseStaysAboveThePreBoostCruise()
    {
        TriggerManager.Instance.ClearAllForTests();
        var (service, peer, caller, _, _) = Start(out _);
        try
        {
            service.Toggle(caller);
            service.WaitForExchanges(2);
            service.Tick();
            service.WaitForExchanges(3);
            service.Tick();
            service.WaitForExchanges(4);
            var ghost = service.ActiveGhost;
            var cruise = MathF.Sqrt((ghost.Velocity.X * ghost.Velocity.X) + (ghost.Velocity.Y * ghost.Velocity.Y) + (ghost.Velocity.Z * ghost.Velocity.Z));
            const int varId = 87;
            ghost.Map.MapData.Variables[varId] = Variable.CreateForTests(
                varId, LogicVariableStore.TypeConstant, 35f, 35f, "l0_var_boost_scav-ramp");
            var reaction = new Reaction(new ReactionTemplate
            {
                COID = 50920,
                Name = "l0_boost_scav-ramp",
                ReactionType = ReactionType.Boost,
                ActOnActivator = true,
                GenericVar1 = varId,
                GenericVar3 = 0,
            });
            reaction.SetCoid(50920, false);
            reaction.SetMap(ghost.Map);
            var triggerTemplate = new TriggerTemplate
            {
                COID = 50921,
                Name = "l0_coll_boost_dirtrack_scav-ramp01",
                TargetType = TriggerTargetType.Vehicles,
                Scale = 30f,
                DoCollision = true,
                ActivationCount = -1,
            };
            triggerTemplate.Reactions.Add(50920);
            var trigger = new Trigger(triggerTemplate);
            trigger.SetCoid(50921, false);
            trigger.Position = ghost.Position;
            trigger.Scale = 30f;
            trigger.SetMap(ghost.Map);

            service.Tick();
            service.WaitForExchanges(5);
            Assert.IsNotNull(peer.LastStep.BoostVelocity);
            var sent = peer.LastStep.BoostVelocity.Value;
            var sentSpeed = MathF.Sqrt((sent.X * sent.X) + (sent.Y * sent.Y) + (sent.Z * sent.Z));
            Assert.AreEqual(35f, sentSpeed, 0.05f, "the step carries reaction 24's replace magnitude, not a hardcoded boost");
            var snapshot = peer.LastSnapshotVelocity;
            var snapshotSpeed = MathF.Sqrt(
                (snapshot.X * snapshot.X) + (snapshot.Y * snapshot.Y) + (snapshot.Z * snapshot.Z));
            Assert.AreEqual(35f, snapshotSpeed, 0.05f, "the step reply snapshot is the reaction velocity");

            service.Tick();
            var pose = service.ActiveGhost.Velocity;
            var poseSpeed = MathF.Sqrt((pose.X * pose.X) + (pose.Y * pose.Y) + (pose.Z * pose.Z));
            Assert.AreEqual(35f, poseSpeed, 0.05f, "the next sent pose keeps the reaction velocity");
            Assert.IsTrue(poseSpeed > cruise + 0.05f);
            Console.WriteLine(
                $"reaction=24 magnitude=35 mode=replace cruise={cruise:F3} sent={sent.X:F3},{sent.Y:F3},{sent.Z:F3} snapshot={snapshot.X:F3},{snapshot.Y:F3},{snapshot.Z:F3} pose={pose.X:F3},{pose.Y:F3},{pose.Z:F3}");
            service.Shutdown();
            WaitDisposed(peer);
        }
        finally
        {
            TriggerManager.Instance.ClearAllForTests();
        }
    }

    [TestMethod]
    public void Tick_StepCarriesOtherVehicleAndPlayerVehicle()
    {
        var (service, peer, caller, source, _) = Start(out _);
        service.Toggle(caller);
        service.WaitForExchanges(2);
        var ghost = service.ActiveGhost;

        var other = new Vehicle();
        other.SetCoid(8801, false);
        other.Position = new Vector3(ghost.Position.X + 6f, ghost.Position.Y, ghost.Position.Z);
        other.Layer = ghost.Layer;
        other.SetVelocityForTests(new Vector3(4f, 0f, 0f));
        other.SetMap(ghost.Map);

        var player = new Vehicle();
        player.SetCoid(8802, false);
        player.Position = new Vector3(ghost.Position.X, ghost.Position.Y, ghost.Position.Z + 8f);
        player.Layer = ghost.Layer;
        var character = new Character();
        character.SetCoid(8803, true);
        character.SetOwningConnection(new TNLConnection());
        character.SetCurrentVehicleForTests(player);
        player.SetMap(ghost.Map);

        service.Tick();
        service.WaitForExchanges(3);

        Assert.IsNotNull(peer.LastStep.Contacts);
        Assert.IsTrue(peer.LastStep.Contacts.Any(contact =>
            !contact.PlayerVehicle && MathF.Abs(contact.Position.X - (ghost.Position.X + 6f)) < 0.05f));
        Assert.IsTrue(peer.LastStep.Contacts.Any(contact => contact.PlayerVehicle));
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_StepOmitsTheVehicleTheGhostIsSpawnedInside()
    {
        var (service, peer, caller, source, _) = Start(out _);
        service.Toggle(caller);
        service.WaitForExchanges(2);
        var ghost = service.ActiveGhost;

        var buried = new Vehicle();
        buried.SetCoid(8821, false);
        buried.Position = ghost.Position;
        buried.Layer = ghost.Layer;
        buried.SetMap(ghost.Map);

        var clear = new Vehicle();
        clear.SetCoid(8822, false);
        clear.Position = new Vector3(ghost.Position.X + 20f, ghost.Position.Y, ghost.Position.Z);
        clear.Layer = ghost.Layer;
        clear.SetMap(ghost.Map);

        // Just outside the ghost box. This used to be sent, and the box then shoved the clone back.
        source.Position = new Vector3(ghost.Position.X + 3f, ghost.Position.Y, ghost.Position.Z);
        var alongside = new Vehicle();
        alongside.SetCoid(8823, false);
        alongside.Position = new Vector3(ghost.Position.X, ghost.Position.Y, ghost.Position.Z + 5f);
        alongside.Layer = ghost.Layer;
        alongside.SetMap(ghost.Map);

        service.Tick();
        service.WaitForExchanges(3);

        Assert.IsNotNull(peer.LastStep.Contacts);
        Assert.IsFalse(peer.LastStep.Contacts.Any(contact =>
            contact.Position.X == ghost.Position.X && contact.Position.Z == ghost.Position.Z));
        Assert.IsFalse(peer.LastStep.Contacts.Any(contact =>
            MathF.Abs(contact.Position.X - source.Position.X) < 0.05f
            && MathF.Abs(contact.Position.Z - source.Position.Z) < 0.05f));
        Assert.IsTrue(peer.LastStep.Contacts.Any(contact =>
            MathF.Abs(contact.Position.Z - (ghost.Position.Z + 5f)) < 0.05f));
        Assert.IsTrue(peer.LastStep.Contacts.Any(contact =>
            MathF.Abs(contact.Position.X - (ghost.Position.X + 20f)) < 0.05f));
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_ContactResultsMoveTheOtherVehicleAndThePlayerVehicle()
    {
        var (service, peer, caller, _, _) = Start(out _);
        peer.ReturnContactResults = true;
        service.Toggle(caller);
        service.WaitForExchanges(2);
        var ghost = service.ActiveGhost;

        var other = new Vehicle();
        other.SetCoid(8811, false);
        other.Position = new Vector3(ghost.Position.X + 6f, ghost.Position.Y, ghost.Position.Z);
        other.Layer = ghost.Layer;
        other.SetVelocityForTests(new Vector3(4f, 0f, 0f));
        other.SetMap(ghost.Map);

        var player = new Vehicle();
        player.SetCoid(8812, false);
        player.Position = new Vector3(ghost.Position.X, ghost.Position.Y, ghost.Position.Z + 8f);
        player.Layer = ghost.Layer;
        var character = new Character();
        character.SetCoid(8813, true);
        character.SetOwningConnection(new TNLConnection());
        character.SetCurrentVehicleForTests(player);
        player.SetMap(ghost.Map);

        service.Tick();
        service.WaitForExchanges(3);
        var otherX = other.Position.X;
        var playerX = player.Position.X;
        service.Tick();

        Assert.AreEqual(otherX + 1f, other.Position.X, 0.05f);
        Assert.AreEqual(7f, other.Velocity.X, 0.05f);
        Assert.AreEqual(playerX + 1f, player.Position.X, 0.05f);
        Assert.AreEqual(3f, player.Velocity.X, 0.05f);
        Console.WriteLine(
            $"hit session otherMoved=1 playerMoved=1 otherX={other.Position.X:F3} playerVx={other.Velocity.X:F3} playerVx={player.Velocity.X:F3}");
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_SharpYaw_KeepsTheSpawnOffset_AndSetsHandbrake()
    {
        var (service, peer, caller, _, _) = Start(out _);
        peer.QuarterTurn = true;
        peer.Handbrake = true;
        service.Toggle(caller);
        service.WaitForExchanges(2);
        service.Tick();
        service.WaitForExchanges(3);
        service.Tick();

        Assert.AreEqual(50f, service.ActiveGhost.Position.X, 0.01f);
        Assert.AreEqual(10f, service.ActiveGhost.Position.Y, 0.01f);
        Assert.AreEqual(20f, service.ActiveGhost.Position.Z, 0.01f);
        Assert.AreEqual(1f, service.ActiveGhost.Velocity.X);
        Assert.AreEqual(0.1f, service.ActiveGhost.AngularVelocity.X);
        Assert.AreEqual(0.2f, service.ActiveGhost.AngularVelocity.Y);
        Assert.AreEqual(0.3f, service.ActiveGhost.AngularVelocity.Z);
        Assert.AreNotEqual(0, (byte)(service.ActiveGhost.VehicleFlags & VehicleMovedFlags.Handbreak));
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Tick_HeldReply_DoesNotMoveTheGhostUntilTheWorkerAnswers()
    {
        var (service, peer, caller, source, _) = Start(out var before);
        peer.Hold();
        service.Toggle(caller);
        var ghost = service.ActiveGhost;
        service.Tick();

        Assert.AreEqual(source.Position, ghost.Position);
        AssertSame(before, source);
        peer.Release();
        service.WaitForExchanges(2);
        service.Tick();
        service.WaitForExchanges(3);
        service.Tick();

        Assert.AreEqual(50f, ghost.Position.X);
        AssertSame(before, source);
        service.Shutdown();
        WaitDisposed(peer);
    }

    [TestMethod]
    public void Stop_SourceDeathDespawnDisconnectMapAndLayer_RemoveTheGhost()
    {
        AssertRemoved((service, source, caller) => source.Kill(), sourceDies: true);
        AssertRemoved((service, source, caller) => source.SetMap(null), sourceDies: false);
        AssertRemoved((service, source, caller) => caller.SetOwningConnection(null), sourceDies: false);
        AssertRemoved((service, source, caller) => caller.SetMap(CreateMap("other_map")), sourceDies: false);
        AssertRemoved((service, source, caller) => caller.Layer = 1, sourceDies: false);
    }

    [TestMethod]
    public void Stop_MalformedStaleAndWorkerExit_RemoveTheGhost()
    {
        AssertPeerFault(peer => peer.NanPose = true);
        AssertPeerFault(peer => peer.StaleTick = true);
        AssertPeerFault(peer => peer.DieOnStep = true);
    }

    [TestMethod]
    public void Connect_WorkerExitsBeforePipe_RemovesGhostAndReapsProcess()
    {
        var (service, caller, source, before, pidPath) = ArmStub("exit");
        try
        {
            var message = service.Toggle(caller);
            StringAssert.Contains(message, "GHOSTGHOST");
            service.WaitForExchanges(1);

            Assert.IsNull(service.ActiveGhost);
            AssertSame(before, source);
            _stubPid = ReadPid(pidPath);
            Assert.IsTrue(_stubPid > 0, "worker process did not start");
            Assert.IsFalse(IsAlive(_stubPid));
        }
        finally
        {
            service.Shutdown();
            service.WaitForExchanges(1);
        }
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Connect_StopDuringWait_RemovesGhostAndReapsProcess(bool shutdown)
    {
        var (service, caller, source, before, pidPath) = ArmStub("hang");
        try
        {
            var message = service.Toggle(caller);
            StringAssert.Contains(message, "GHOSTGHOST");
            _stubPid = WaitForPid(pidPath);
            Assert.IsTrue(IsAlive(_stubPid));
            Assert.IsNotNull(service.ActiveGhost);

            if (shutdown)
                service.Shutdown();
            else
                StringAssert.Contains(service.Toggle(caller), "stopped");

            service.WaitForExchanges(1);
            Assert.IsNull(service.ActiveGhost);
            AssertSame(before, source);
            Assert.IsFalse(IsAlive(_stubPid), "worker process was not reaped");
        }
        finally
        {
            service.Shutdown();
            service.WaitForExchanges(1);
        }
    }

    private (GhostNearbyService Service, Character Caller, KillableVehicle Source, Driving Before, string PidPath) ArmStub(string mode)
    {
        var pidPath = Path.Combine(Path.GetTempPath(), "aa-ghost-stub-" + Guid.NewGuid().ToString("N") + ".pid");
        Environment.SetEnvironmentVariable("AA_GHOST_STUB", mode);
        Environment.SetEnvironmentVariable("AA_GHOST_STUB_PID", pidPath);
        WorkerPipeSettings.Enabled = true;
        WorkerPipeSettings.Connect = null;
        WorkerPipeSettings.ExecutablePath = GhostWorkerStubBuild.Executable();
        WorkerPipeSettings.GameDataPath = AppContext.BaseDirectory;
        var map = CreateMap("test_patrol");
        var caller = Caller(map, 7);
        var source = AddDriver(map, 101, 10, new Vector3(3, 4, 5));
        return (new GhostNearbyService(), caller, source, Snapshot(source), pidPath);
    }

    private static int WaitForPid(string path)
    {
        var until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until)
        {
            if (File.Exists(path))
            {
                var pid = ReadPid(path);
                if (pid > 0)
                    return pid;
            }

            Thread.Sleep(10);
        }

        throw new TimeoutException("The worker stub did not write its process id.");
    }

    private static int ReadPid(string path)
    {
        try
        {
            return int.TryParse(File.ReadAllText(path).Trim(), out var pid) ? pid : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void AssertRemoved(Action<GhostNearbyService, KillableVehicle, Character> fault, bool sourceDies)
    {
        var (service, peer, caller, source, _) = Start(out var before, connection: true);
        service.Toggle(caller);
        service.WaitForExchanges(2);
        fault(service, source, caller);
        service.Tick();

        Assert.IsNull(service.ActiveGhost);
        if (!sourceDies && source.Map != null)
            AssertSame(before, source);
        service.Shutdown();
        WaitDisposed(peer);
    }

    private static void AssertPeerFault(Action<ScriptedPeer> arm)
    {
        var (service, peer, caller, source, _) = Start(out var before);
        arm(peer);
        service.Toggle(caller);
        service.WaitForExchanges(2);
        service.Tick();
        service.WaitForExchanges(3);
        service.Tick();

        Assert.IsNull(service.ActiveGhost);
        AssertSame(before, source);
        service.Shutdown();
        WaitDisposed(peer);
    }

    private static (GhostNearbyService Service, ScriptedPeer Peer, Character Caller, KillableVehicle Source, Vector3 Pose) Start(
        out Driving before, bool connection = false)
    {
        WorkerPipeSettings.Enabled = true;
        var peer = new ScriptedPeer();
        WorkerPipeSettings.Connect = () => peer;
        var map = CreateMap("test_patrol");
        var caller = Caller(map, 7);
        if (connection)
            caller.SetOwningConnection(new TNLConnection());
        var source = AddDriver(map, 101, 10, new Vector3(3, 4, 5));
        before = Snapshot(source);
        return (new GhostNearbyService(), peer, caller, source, source.Position);
    }

    private static SectorMap CreateMap(string name) => SectorMap.CreateForTests(new ContinentObject
    {
        Id = 398,
        MapFileName = name,
        DisplayName = name,
    }, new Vector4(0, 0, 0, 0));

    private static Character Caller(SectorMap map, long id)
    {
        var caller = new Character();
        caller.SetCoid(id, true);
        caller.Position = new Vector3(0, 0, 0);
        caller.Layer = 0;
        caller.SetMap(map);
        return caller;
    }

    private static KillableVehicle AddDriver(SectorMap map, long id, long path, Vector3 position)
    {
        var route = new MapPathTemplate { COID = (int)path };
        route.Points.Add(new MapPathTemplate.MapPathPoint { Position = new Vector3(-10, 0, 0), AcceptDistance = 15 });
        route.Points.Add(new MapPathTemplate.MapPathPoint { Position = new Vector3(10, 0, 0), AcceptDistance = 15 });
        map.MapData.Templates.Add(path, route);

        var vehicle = new KillableVehicle
        {
            CoidCurrentPath = path,
            Position = position,
            Rotation = new Quaternion(0, 0, 0, 1),
            Layer = 0,
            TemplateId = 606,
            PatrolDistance = 15,
            PathReversing = false,
            Acceleration = 0.3f,
            Steering = -0.2f,
            ExtraPathId = 4,
            NpcAi = new NpcAiState { Profile = new CreatureAiProfile { AiCode = HBAICode.Driver } },
        };
        vehicle.SetCoid(id, false);
        vehicle.LoadCloneBase(ChassisCbid);
        vehicle.SetupCBFields();
        vehicle.SetVelocityForTests(new Vector3(4.5f, 0, -1));
        vehicle.SetOwner(new Creature());
        vehicle.SetMap(map);
        vehicle.EnsureDefaultWheelSetForWire();
        return vehicle;
    }

    private static Driving Snapshot(Vehicle source) => new(
        source.Position, source.CoidCurrentPath, source.ExtraPathId, source.PatrolDistance,
        source.PathReversing, source.Acceleration, source.Steering, source.Velocity);

    private static void AssertSame(Driving before, Vehicle source)
    {
        Assert.AreEqual(before.Position, source.Position);
        Assert.AreEqual(before.Path, source.CoidCurrentPath);
        Assert.AreEqual(before.ExtraPath, source.ExtraPathId);
        Assert.AreEqual(before.Patrol, source.PatrolDistance);
        Assert.AreEqual(before.Reversing, source.PathReversing);
        Assert.AreEqual(before.Acceleration, source.Acceleration);
        Assert.AreEqual(before.Steering, source.Steering);
        Assert.AreEqual(before.Velocity, source.Velocity);
    }

    private static void WaitDisposed(ScriptedPeer peer)
    {
        var until = Environment.TickCount64 + 5000;
        while (peer.Disposed == 0 && Environment.TickCount64 < until)
            Thread.Sleep(1);
        Assert.IsTrue(peer.Disposed > 0);
    }

    private readonly record struct Driving(
        Vector3 Position, long Path, int ExtraPath, float Patrol, bool Reversing,
        float Acceleration, float Steering, Vector3 Velocity);

    private sealed class KillableVehicle : Vehicle
    {
        public void Kill() => IsCorpse = true;
    }

    private sealed class ScriptedPeer : ISimWorkerPeer
    {
        private readonly ManualResetEventSlim _gate = new(true);
        public int Calls;
        public int Disposed;
        public SimPipeFrame LastStart;
        public SimPipeFrame LastStep;
        public bool NanPose;
        public bool StaleTick;
        public bool DieOnStep;
        public bool QuarterTurn;
        public bool Handbrake;
        public bool ReturnContactResults;
        public Vector3 LastSnapshotVelocity;

        public void Hold() => _gate.Reset();
        public void Release() => _gate.Set();

        public SimPipeFrame Transact(SimPipeFrame request)
        {
            if (!_gate.Wait(5000))
                throw new TimeoutException("peer stayed held");
            Interlocked.Increment(ref Calls);
            if (request.Type == SimPipeMessageType.Hello)
            {
                return new SimPipeFrame
                {
                    Version = SimPipeCodec.Version,
                    Type = SimPipeMessageType.Hello,
                    SessionId = request.SessionId,
                    Tick = request.Tick,
                };
            }

            if (request.Type == SimPipeMessageType.Start)
            {
                LastStart = request;
                return new SimPipeFrame
                {
                    Version = SimPipeCodec.Version,
                    Type = SimPipeMessageType.Ready,
                    SessionId = request.SessionId,
                    Tick = 0,
                };
            }

            if (request.Type == SimPipeMessageType.Step)
            {
                LastStep = request;
                if (DieOnStep)
                    return null;
                var snapshotVelocity = request.BoostVelocity ?? new Vector3(1, 0, 0);
                LastSnapshotVelocity = snapshotVelocity;
                SimPipeContactResult[] contactResults = null;
                if (ReturnContactResults && request.Contacts != null && request.Contacts.Length > 0)
                {
                    contactResults = new SimPipeContactResult[request.Contacts.Length];
                    for (var i = 0; i < request.Contacts.Length; i++)
                    {
                        var contact = request.Contacts[i];
                        contactResults[i] = new SimPipeContactResult
                        {
                            Position = new Vector3(contact.Position.X + 1f, contact.Position.Y, contact.Position.Z),
                            Velocity = new Vector3(contact.Velocity.X + 3f, contact.Velocity.Y, contact.Velocity.Z),
                        };
                    }
                }

                return new SimPipeFrame
                {
                    Version = SimPipeCodec.Version,
                    Type = SimPipeMessageType.Snapshot,
                    SessionId = request.SessionId,
                    Tick = StaleTick ? request.Tick + 9 : request.Tick,
                    ContactResults = contactResults,
                    Snapshot = new SimPipeSnapshot
                    {
                        Position = new Vector3(NanPose ? float.NaN : 50f, 10f, 20f),
                        Orientation = QuarterTurn
                            ? new Quaternion(0f, 0.70710678f, 0f, 0.70710678f)
                            : new Quaternion(0, 0, 0, 1),
                        Velocity = snapshotVelocity,
                        AngularVelocity = new Vector3(0.1f, 0.2f, 0.3f),
                        Throttle = 0.4f,
                        Steering = 0.2f,
                        Brake = Handbrake ? 1f : 0f,
                        Reverse = false,
                        Waypoint = 1,
                        AiState = 0,
                    },
                };
            }

            return new SimPipeFrame
            {
                Version = SimPipeCodec.Version,
                Type = SimPipeMessageType.Stop,
                SessionId = request.SessionId,
                Tick = request.Tick,
            };
        }

        public void Dispose()
        {
            Interlocked.Increment(ref Disposed);
            _gate.Dispose();
        }
        public void WaitReaped() { }
    }
}
