using System.Buffers.Binary;
using AutoCore.Game.Structures;
using AutoCore.Sim.Worker;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Sim.Tests.Worker;

[TestClass]
public sealed class SimPipeCodecTests
{
    [TestMethod]
    public void RoundTrip_PreservesVersionOneSessionTickAndBody()
    {
        var start = SampleStart(session: 7, tick: 0);
        Assert.IsTrue(SimPipeCodec.TryDecode(SimPipeCodec.Encode(start), out var decodedStart, out var startFault));
        Assert.AreEqual(SimPipeFault.None, startFault);
        Assert.AreEqual(SimPipeCodec.Version, decodedStart.Version);
        Assert.AreEqual(SimPipeMessageType.Start, decodedStart.Type);
        Assert.AreEqual(7u, decodedStart.SessionId);
        Assert.AreEqual(0u, decodedStart.Tick);
        Assert.AreEqual(606, decodedStart.Start.TemplateId);
        Assert.AreEqual(16045, decodedStart.Start.RouteId);
        Assert.AreEqual("sec_f_b_map_hwy_a2_1_scrapvalley", decodedStart.Start.MapName);
        Assert.AreEqual(2, decodedStart.Start.Points.Length);
        Assert.AreEqual(250, decodedStart.Start.Points[1].WaitMs);
        Assert.AreEqual(42L, decodedStart.Start.Points[1].ReactionCoid);
        Assert.AreEqual(15f, decodedStart.Start.PatrolDistance);
        Assert.AreEqual(123456789u, decodedStart.Start.Seed);
        Assert.AreEqual(4.5f, decodedStart.Start.Velocity.X);
        Assert.AreEqual(0, decodedStart.Start.Layer);
        Assert.IsFalse(decodedStart.Start.Reversing);
        Assert.AreEqual(-1, decodedStart.Start.ExtraPathId);
        Assert.IsFalse(decodedStart.Start.Road);
        Assert.AreEqual(0, decodedStart.Start.WheelsetCbid);
        Assert.AreEqual(0, decodedStart.Start.Prefixes.Length);

        var hello = SimPipeCodec.Encode(SampleHello(session: 4));
        Assert.IsTrue(SimPipeCodec.TryDecode(hello, out var decodedHello, out var helloFault));
        Assert.AreEqual(SimPipeFault.None, helloFault);
        Assert.AreEqual(SimPipeMessageType.Hello, decodedHello.Type);
        Assert.AreEqual(4u, decodedHello.SessionId);

        var snapshot = SampleSnapshot(session: 7, tick: 3);
        Assert.IsTrue(SimPipeCodec.TryAcceptReply(
            SimPipeCodec.Encode(snapshot), 7, 3, SimPipeMessageType.Snapshot, out var decoded, out var fault));
        Assert.AreEqual(SimPipeFault.None, fault);
        Assert.AreEqual(3u, decoded.Tick);
        Assert.AreEqual(11.25f, decoded.Snapshot.Position.Y);
        Assert.AreEqual(0.2f, decoded.Snapshot.Throttle);
        Assert.AreEqual(-0.5f, decoded.Snapshot.Steering);
        Assert.AreEqual(0.25f, decoded.Snapshot.AngularVelocity.X);
        Assert.AreEqual(-0.5f, decoded.Snapshot.AngularVelocity.Y);
        Assert.AreEqual(1f, decoded.Snapshot.Brake);
        Assert.IsTrue(decoded.Snapshot.Reverse);
        Assert.AreEqual(4, decoded.Snapshot.Waypoint);
        Assert.AreEqual(2, decoded.Snapshot.AiState);
    }

    [TestMethod]
    public void Rejects_VersionOtherThanOne()
    {
        var bytes = SimPipeCodec.Encode(SampleHello(session: 4));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(SimPipeCodec.VersionOffset), 2);

        Assert.IsFalse(SimPipeCodec.TryDecode(bytes, out _, out var fault));
        Assert.AreEqual(SimPipeFault.Version, fault);
    }

    [TestMethod]
    public void Rejects_PayloadLongerThanCap()
    {
        var bytes = SimPipeCodec.Encode(SampleHello(session: 4));
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(SimPipeCodec.PayloadLengthOffset),
            (uint)SimPipeCodec.MaxPayloadLength + 1);

        Assert.IsFalse(SimPipeCodec.TryDecode(bytes, out _, out var fault));
        Assert.AreEqual(SimPipeFault.Bounds, fault);
    }

    [TestMethod]
    public void Rejects_PointCountOutsideAllowedRange()
    {
        var tooFew = SampleStart(session: 1, tick: 0);
        tooFew.Start.Points = tooFew.Start.Points.Take(1).ToArray();
        Assert.IsFalse(SimPipeCodec.TryDecode(SimPipeCodec.Encode(tooFew), out _, out var fewFault));
        Assert.AreEqual(SimPipeFault.Bounds, fewFault);

        var tooMany = SampleStart(session: 1, tick: 0);
        var point = tooMany.Start.Points[0];
        tooMany.Start.Points = Enumerable.Repeat(point, SimPipeCodec.MaxRoutePoints + 1).ToArray();
        Assert.IsFalse(SimPipeCodec.TryDecode(SimPipeCodec.Encode(tooMany), out _, out var manyFault));
        Assert.AreEqual(SimPipeFault.Bounds, manyFault);
    }

    [TestMethod]
    public void Rejects_NonFinitePoseAndVelocity()
    {
        var nanPose = SampleSnapshot(session: 2, tick: 1);
        nanPose.Snapshot.Position = new Vector3(float.NaN, 1f, 2f);
        Assert.IsFalse(SimPipeCodec.TryDecode(SimPipeCodec.Encode(nanPose), out _, out var nanFault));
        Assert.AreEqual(SimPipeFault.NonFinite, nanFault);

        var infiniteVelocity = SampleStart(session: 2, tick: 0);
        infiniteVelocity.Start.Velocity = new Vector3(0f, float.PositiveInfinity, 0f);
        Assert.IsFalse(SimPipeCodec.TryDecode(SimPipeCodec.Encode(infiniteVelocity), out _, out var infFault));
        Assert.AreEqual(SimPipeFault.NonFinite, infFault);
    }

    [TestMethod]
    public void Rejects_TruncatedHeaderAndDeclaredPayload()
    {
        var bytes = SimPipeCodec.Encode(SampleStart(session: 8, tick: 0));

        Assert.IsFalse(SimPipeCodec.TryDecode(bytes.AsSpan(0, SimPipeCodec.HeaderSize - 1), out _, out var headerFault));
        Assert.AreEqual(SimPipeFault.Truncated, headerFault);

        Assert.IsFalse(SimPipeCodec.TryDecode(bytes.AsSpan(0, bytes.Length - 1), out _, out var payloadFault));
        Assert.AreEqual(SimPipeFault.Truncated, payloadFault);
    }

    [TestMethod]
    public void Rejects_SnapshotWhoseTickDoesNotMatchTheStep()
    {
        var bytes = SimPipeCodec.Encode(SampleSnapshot(session: 9, tick: 4));

        Assert.IsTrue(SimPipeCodec.TryDecode(bytes, out var structural, out var structuralFault));
        Assert.AreEqual(SimPipeFault.None, structuralFault);
        Assert.AreEqual(4u, structural.Tick);

        Assert.IsFalse(SimPipeCodec.TryAcceptReply(
            bytes, 9, 5, SimPipeMessageType.Snapshot, out _, out var fault));
        Assert.AreEqual(SimPipeFault.StaleTick, fault);
    }

    [TestMethod]
    public void RoundTrip_StartTrailerAndPursuitStep()
    {
        var start = SampleStart(session: 3, tick: 0);
        start.Start.ExtraPathId = 7;
        start.Start.Reversing = true;
        start.Start.Road = true;
        start.Start.WheelsetCbid = 830002;
        start.Start.Prefixes = new[] { 11, 22 };

        Assert.IsTrue(SimPipeCodec.TryDecode(SimPipeCodec.Encode(start), out var decoded, out var fault));
        Assert.AreEqual(SimPipeFault.None, fault);
        Assert.AreEqual(7, decoded.Start.ExtraPathId);
        Assert.IsTrue(decoded.Start.Reversing);
        Assert.IsTrue(decoded.Start.Road);
        Assert.AreEqual(830002, decoded.Start.WheelsetCbid);
        CollectionAssert.AreEqual(new[] { 11, 22 }, decoded.Start.Prefixes);

        var chasing = new SimPipeFrame
        {
            Version = SimPipeCodec.Version,
            Type = SimPipeMessageType.Step,
            SessionId = 3,
            Tick = 4,
            Pursuit = new SimPipePursuit { HasTarget = true, Position = new Vector3(30f, 4f, 5f) },
        };
        Assert.IsTrue(SimPipeCodec.TryDecode(SimPipeCodec.Encode(chasing), out var step, out var stepFault));
        Assert.AreEqual(SimPipeFault.None, stepFault);
        Assert.IsTrue(step.Pursuit.HasTarget);
        Assert.AreEqual(30f, step.Pursuit.Position.X);

        var cleared = new SimPipeFrame
        {
            Version = SimPipeCodec.Version,
            Type = SimPipeMessageType.Step,
            SessionId = 3,
            Tick = 5,
        };
        Assert.IsTrue(SimPipeCodec.TryDecode(SimPipeCodec.Encode(cleared), out var clear, out var clearFault));
        Assert.AreEqual(SimPipeFault.None, clearFault);
        Assert.IsNull(clear.Pursuit);

        var shortStep = SimPipeCodec.Encode(chasing);
        Assert.IsFalse(SimPipeCodec.TryDecode(shortStep.AsSpan(0, shortStep.Length - 4), out _, out var shortFault));
        Assert.AreEqual(SimPipeFault.Truncated, shortFault);
    }

    private static SimPipeFrame SampleHello(uint session) => new()
    {
        Version = SimPipeCodec.Version,
        Type = SimPipeMessageType.Hello,
        SessionId = session,
        Tick = 0,
    };

    private static SimPipeFrame SampleStart(uint session, uint tick) => new()
    {
        Version = SimPipeCodec.Version,
        Type = SimPipeMessageType.Start,
        SessionId = session,
        Tick = tick,
        Start = new SimPipeStart
        {
            Layer = 0,
            Reversing = false,
            TemplateId = 606,
            ChassisCbid = 0,
            DriverCbid = 0,
            SourceCoid = 12500,
            RouteId = 16045,
            PatrolDistance = 15f,
            Position = new Vector3(1477f, 104f, 8400f),
            Orientation = new Quaternion(0f, 0f, 0f, 1f),
            Velocity = new Vector3(4.5f, 0f, -1f),
            Seed = 123456789,
            MapName = "sec_f_b_map_hwy_a2_1_scrapvalley",
            Points = new[]
            {
                new SimPipeRoutePoint(new Vector3(1f, 2f, 3f), 5f, 0, 0),
                new SimPipeRoutePoint(new Vector3(6f, 7f, 8f), 5f, 250, 42),
            },
        },
    };

    private static SimPipeFrame SampleSnapshot(uint session, uint tick) => new()
    {
        Version = SimPipeCodec.Version,
        Type = SimPipeMessageType.Snapshot,
        SessionId = session,
        Tick = tick,
        Snapshot = new SimPipeSnapshot
        {
            Position = new Vector3(10f, 11.25f, 12f),
            Orientation = new Quaternion(0f, 0.1f, 0f, 0.9f),
            Velocity = new Vector3(1f, 0f, 2f),
            AngularVelocity = new Vector3(0.25f, -0.5f, 0.125f),
            Throttle = 0.2f,
            Steering = -0.5f,
            Brake = 1f,
            Reverse = true,
            Waypoint = 4,
            AiState = 2,
        },
    };
}
