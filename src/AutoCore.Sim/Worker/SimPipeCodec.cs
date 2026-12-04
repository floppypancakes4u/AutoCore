using System.Buffers.Binary;
using System.Text;
using AutoCore.Game.Structures;

namespace AutoCore.Sim.Worker;

internal enum SimPipeMessageType : ushort
{
    Hello = 0,
    Start = 1,
    Ready = 2,
    Step = 3,
    Snapshot = 4,
    Stop = 5,
    Error = 6,
}

internal enum SimPipeFault
{
    None = 0,
    Truncated,
    Version,
    Bounds,
    NonFinite,
    StaleTick,
}

internal readonly record struct SimPipeRoutePoint(Vector3 Position, float AcceptDistance, int WaitMs, long ReactionCoid);

internal sealed class SimPipeStart
{
    public byte Layer { get; set; }
    public bool Reversing { get; set; }
    public int TemplateId { get; set; }
    public int ChassisCbid { get; set; }
    public int DriverCbid { get; set; }
    public long SourceCoid { get; set; }
    public int RouteId { get; set; }
    public float PatrolDistance { get; set; }
    public Vector3 Position { get; set; }
    public Quaternion Orientation { get; set; }
    public Vector3 Velocity { get; set; }
    public uint Seed { get; set; }
    public string MapName { get; set; }
    public SimPipeRoutePoint[] Points { get; set; }
    public int ExtraPathId { get; set; } = -1;
    public bool Road { get; set; }
    public int WheelsetCbid { get; set; }
    public int[] Prefixes { get; set; }
}

internal sealed class SimPipePursuit
{
    public bool HasTarget { get; set; }
    public Vector3 Position { get; set; }
}

/// <summary>One other rigid body in the ghost's physics step. A box stands in for that chassis.</summary>
internal sealed class SimPipeContact
{
    public bool PlayerVehicle { get; set; }
    public Vector3 Position { get; set; }
    public Vector3 Velocity { get; set; }
    public Vector3 HalfExtents { get; set; }
}

internal sealed class SimPipeSnapshot
{
    public Vector3 Position { get; set; }
    public Quaternion Orientation { get; set; }
    public Vector3 Velocity { get; set; }
    public Vector3 AngularVelocity { get; set; }
    public float Throttle { get; set; }
    public float Steering { get; set; }
    public float Brake { get; set; }
    public bool Reverse { get; set; }
    public int Waypoint { get; set; }
    public int AiState { get; set; }
}

internal sealed class SimPipeFrame
{
    public ushort Version { get; set; }
    public SimPipeMessageType Type { get; set; }
    public uint SessionId { get; set; }
    public uint Tick { get; set; }
    public SimPipeStart Start { get; set; }
    public SimPipeSnapshot Snapshot { get; set; }
    public SimPipePursuit Pursuit { get; set; }
    public Vector3? BoostVelocity { get; set; }
    public SimPipeContact[] Contacts { get; set; }

    /// <summary>Poses the worker integrated for the contact bodies, in the same order they were sent.</summary>
    public SimPipeContactResult[] ContactResults { get; set; }
    public string ErrorMessage { get; set; }
}

internal sealed class SimPipeContactResult
{
    public Vector3 Position { get; set; }
    public Vector3 Velocity { get; set; }
}

/// <summary>
/// Version-1 little-endian frames. No process, socket, or native-pointer fields.
/// Header: u16 version, u16 type, u32 session, u32 tick, u32 payloadLength.
/// Start adds layer, reversing, template, chassis, driver, source, route, patrol distance,
/// pose, velocity, seed, map name, points (xyz, accept, waitMs, reactionCoid), then the
/// current waypoint, road flag, wheelset, and handling prefixes.
/// An empty Step clears pursuit. A 16-byte Step is hasTarget plus the target position.
/// A longer Step repeats that pursuit block, then a 16-byte boost (hasBoost plus linear velocity)
/// and, when present, a contact count plus each other vehicle's pose, velocity, and half extents.
/// Snapshot is pose, linear velocity, angular velocity, throttle, steering, brake, reverse, waypoint, and AI state.
/// </summary>
internal static class SimPipeCodec
{
    public const ushort Version = 1;
    public const int HeaderSize = 16;
    public const int VersionOffset = 0;
    public const int PayloadLengthOffset = 12;
    public const int MaxPayloadLength = 256 * 1024;
    public const int MinRoutePoints = 2;
    public const int MaxRoutePoints = 4096;
    public const int MaxMapNameLength = 59;
    public const int MaxErrorLength = 512;
    public const int SnapshotSize = 76;
    public const int RoutePointSize = 28;
    public const int MaxHandlingPrefixes = 8;
    public const int PursuitSize = 16;
    public const int BoostSize = 16;
    public const int ContactSize = 40;
    public const int MaxContacts = 8;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(SimPipeFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Utf8, leaveOpen: true))
            WritePayload(writer, frame);
        if (payload.Length > MaxPayloadLength)
            throw new InvalidOperationException("Sim pipe payload exceeds 256KB.");

        using var bytes = new MemoryStream(HeaderSize + (int)payload.Length);
        using (var writer = new BinaryWriter(bytes, Utf8, leaveOpen: true))
        {
            writer.Write(Version);
            writer.Write((ushort)frame.Type);
            writer.Write(frame.SessionId);
            writer.Write(frame.Tick);
            writer.Write((uint)payload.Length);
            writer.Write(payload.GetBuffer(), 0, (int)payload.Length);
        }
        return bytes.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> buffer, out SimPipeFrame frame, out SimPipeFault fault)
    {
        frame = null;
        if (buffer.Length < HeaderSize)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
        if (version != Version)
        {
            fault = SimPipeFault.Version;
            return false;
        }

        var typeRaw = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(2));
        var session = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4));
        var tick = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(8));
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(PayloadLengthOffset));
        if (payloadLength > MaxPayloadLength || !Enum.IsDefined(typeof(SimPipeMessageType), typeRaw))
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if ((ulong)buffer.Length < (ulong)HeaderSize + payloadLength)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (buffer.Length != HeaderSize + (int)payloadLength)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        return TryReadPayload((SimPipeMessageType)typeRaw, session, tick, buffer.Slice(HeaderSize), out frame, out fault);
    }

    public static bool TryAcceptReply(
        ReadOnlySpan<byte> buffer,
        uint sessionId,
        uint tick,
        SimPipeMessageType expectedType,
        out SimPipeFrame frame,
        out SimPipeFault fault)
    {
        if (!TryDecode(buffer, out frame, out fault))
            return false;
        if (frame.Type != expectedType || frame.SessionId != sessionId)
        {
            frame = null;
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (frame.Tick != tick)
        {
            frame = null;
            fault = SimPipeFault.StaleTick;
            return false;
        }

        return true;
    }

    private static void WritePayload(BinaryWriter writer, SimPipeFrame frame)
    {
        switch (frame.Type)
        {
            case SimPipeMessageType.Hello:
            case SimPipeMessageType.Ready:
            case SimPipeMessageType.Stop:
                break;
            case SimPipeMessageType.Step:
                WriteStep(writer, frame);
                break;
            case SimPipeMessageType.Start:
                WriteStart(writer, frame.Start ?? throw new ArgumentException("Start payload is required.", nameof(frame)));
                break;
            case SimPipeMessageType.Snapshot:
                WriteSnapshot(writer, frame.Snapshot ?? throw new ArgumentException("Snapshot payload is required.", nameof(frame)));
                WriteContactResults(writer, frame.ContactResults);
                break;
            case SimPipeMessageType.Error:
                WriteUtf8(writer, frame.ErrorMessage ?? string.Empty, MaxErrorLength);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(frame));
        }
    }

    private static void WriteStart(BinaryWriter writer, SimPipeStart start)
    {
        var points = start.Points ?? Array.Empty<SimPipeRoutePoint>();
        writer.Write(start.Layer);
        writer.Write((byte)(start.Reversing ? 1 : 0));
        writer.Write((ushort)0);
        writer.Write(start.TemplateId);
        writer.Write(start.ChassisCbid);
        writer.Write(start.DriverCbid);
        writer.Write(start.SourceCoid);
        writer.Write(start.RouteId);
        writer.Write(start.PatrolDistance);
        WriteVector(writer, start.Position);
        WriteQuaternion(writer, start.Orientation);
        WriteVector(writer, start.Velocity);
        writer.Write(start.Seed);
        WriteUtf8(writer, start.MapName ?? string.Empty, MaxMapNameLength);
        writer.Write((uint)points.Length);
        foreach (var point in points)
        {
            WriteVector(writer, point.Position);
            writer.Write(point.AcceptDistance);
            writer.Write(point.WaitMs);
            writer.Write(point.ReactionCoid);
        }

        var prefixes = start.Prefixes ?? Array.Empty<int>();
        if (prefixes.Length > MaxHandlingPrefixes)
            throw new ArgumentException("Too many handling prefixes.");
        if (start.WheelsetCbid < 0)
            throw new ArgumentException("Wheelset id is negative.");
        writer.Write(start.ExtraPathId);
        writer.Write((byte)(start.Road ? 1 : 0));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write(start.WheelsetCbid);
        writer.Write((ushort)prefixes.Length);
        writer.Write((ushort)0);
        foreach (var prefix in prefixes)
        {
            if (prefix <= 0 || prefix > ushort.MaxValue)
                throw new ArgumentException("Handling prefix id is out of range.");
            writer.Write(prefix);
        }
    }

    private static void WriteStep(BinaryWriter writer, SimPipeFrame frame)
    {
        var contacts = frame.Contacts ?? Array.Empty<SimPipeContact>();
        var hasBoost = frame.BoostVelocity.HasValue;
        if (frame.Pursuit == null && !hasBoost && contacts.Length == 0)
            return;
        if (contacts.Length > MaxContacts)
            throw new ArgumentException("Too many contact bodies.");

        WritePursuit(writer, frame.Pursuit ?? new SimPipePursuit());
        if (!hasBoost && contacts.Length == 0)
            return;

        var boost = frame.BoostVelocity ?? default;
        if (!Finite(boost))
            throw new ArgumentException("Boost velocity is not finite.");
        writer.Write((byte)(hasBoost ? 1 : 0));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        WriteVector(writer, boost);
        if (contacts.Length == 0)
            return;

        writer.Write((ushort)contacts.Length);
        writer.Write((ushort)0);
        foreach (var contact in contacts)
        {
            if (contact == null || !Finite(contact.Position) || !Finite(contact.Velocity) || !Finite(contact.HalfExtents))
                throw new ArgumentException("Contact body is not finite.");
            if (contact.HalfExtents.X <= 0f || contact.HalfExtents.Y <= 0f || contact.HalfExtents.Z <= 0f)
                throw new ArgumentException("Contact half extents must be positive.");
            writer.Write((byte)(contact.PlayerVehicle ? 2 : 1));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((byte)0);
            WriteVector(writer, contact.Position);
            WriteVector(writer, contact.Velocity);
            WriteVector(writer, contact.HalfExtents);
        }
    }

    private static bool TryReadStep(ref Cursor cursor, SimPipeFrame frame, out SimPipeFault fault)
    {
        if (cursor.Remaining == 0)
        {
            fault = SimPipeFault.None;
            return true;
        }

        if (!TryReadPursuit(ref cursor, out var pursuit, out fault))
            return false;
        frame.Pursuit = pursuit;
        if (cursor.Remaining == 0)
            return true;

        if (cursor.Remaining < BoostSize)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (!cursor.U8(out var hasBoost) || !cursor.U8(out var pad0) || !cursor.U8(out var pad1) || !cursor.U8(out var pad2)
            || !cursor.Vector(out var boost))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (hasBoost > 1 || pad0 != 0 || pad1 != 0 || pad2 != 0 || !Finite(boost))
        {
            fault = hasBoost > 1 || pad0 != 0 || pad1 != 0 || pad2 != 0 ? SimPipeFault.Bounds : SimPipeFault.NonFinite;
            return false;
        }

        if (hasBoost == 1)
            frame.BoostVelocity = boost;
        if (cursor.Remaining == 0)
            return true;

        if (!cursor.U16(out var count) || !cursor.U16(out var countPad))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (countPad != 0 || count > MaxContacts)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        var contacts = new SimPipeContact[count];
        for (var i = 0; i < contacts.Length; i++)
        {
            if (!cursor.U8(out var kind) || !cursor.U8(out var c0) || !cursor.U8(out var c1) || !cursor.U8(out var c2)
                || !cursor.Vector(out var position) || !cursor.Vector(out var velocity) || !cursor.Vector(out var half))
            {
                fault = SimPipeFault.Truncated;
                return false;
            }

            if ((kind != 1 && kind != 2) || c0 != 0 || c1 != 0 || c2 != 0
                || half.X <= 0f || half.Y <= 0f || half.Z <= 0f)
            {
                fault = SimPipeFault.Bounds;
                return false;
            }

            if (!Finite(position) || !Finite(velocity) || !Finite(half))
            {
                fault = SimPipeFault.NonFinite;
                return false;
            }

            contacts[i] = new SimPipeContact
            {
                PlayerVehicle = kind == 2,
                Position = position,
                Velocity = velocity,
                HalfExtents = half,
            };
        }

        if (cursor.Remaining != 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        frame.Contacts = contacts;
        fault = SimPipeFault.None;
        return true;
    }

    private static void WritePursuit(BinaryWriter writer, SimPipePursuit pursuit)
    {
        writer.Write((byte)(pursuit.HasTarget ? 1 : 0));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        WriteVector(writer, pursuit.Position);
    }

    private static void WriteSnapshot(BinaryWriter writer, SimPipeSnapshot snapshot)
    {
        WriteVector(writer, snapshot.Position);
        WriteQuaternion(writer, snapshot.Orientation);
        WriteVector(writer, snapshot.Velocity);
        WriteVector(writer, snapshot.AngularVelocity);
        writer.Write(snapshot.Throttle);
        writer.Write(snapshot.Steering);
        writer.Write(snapshot.Brake);
        writer.Write((byte)(snapshot.Reverse ? 1 : 0));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write(snapshot.Waypoint);
        writer.Write(snapshot.AiState);
    }

    private static void WriteContactResults(BinaryWriter writer, SimPipeContactResult[] results)
    {
        if (results == null || results.Length == 0)
            return;
        if (results.Length > MaxContacts)
            throw new ArgumentException("Too many contact results.");
        writer.Write((ushort)results.Length);
        writer.Write((ushort)0);
        foreach (var result in results)
        {
            if (result == null || !Finite(result.Position) || !Finite(result.Velocity))
                throw new ArgumentException("Contact result is not finite.");
            WriteVector(writer, result.Position);
            WriteVector(writer, result.Velocity);
        }
    }

    private static void WriteVector(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static void WriteQuaternion(BinaryWriter writer, Quaternion value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
        writer.Write(value.W);
    }

    private static void WriteUtf8(BinaryWriter writer, string value, int maxLength)
    {
        var bytes = Utf8.GetBytes(value);
        if (bytes.Length > maxLength)
            throw new ArgumentException("Text exceeds the pipe limit.");
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static bool TryReadPayload(
        SimPipeMessageType type,
        uint session,
        uint tick,
        ReadOnlySpan<byte> payload,
        out SimPipeFrame frame,
        out SimPipeFault fault)
    {
        frame = new SimPipeFrame
        {
            Version = Version,
            Type = type,
            SessionId = session,
            Tick = tick,
        };
        var cursor = new Cursor(payload);
        switch (type)
        {
            case SimPipeMessageType.Hello:
            case SimPipeMessageType.Ready:
            case SimPipeMessageType.Stop:
                fault = payload.Length == 0 ? SimPipeFault.None : SimPipeFault.Bounds;
                if (fault != SimPipeFault.None)
                    frame = null;
                return fault == SimPipeFault.None;
            case SimPipeMessageType.Step:
                if (!TryReadStep(ref cursor, frame, out fault))
                {
                    frame = null;
                    return false;
                }

                return true;
            case SimPipeMessageType.Start:
                if (!TryReadStart(ref cursor, out var start, out fault))
                {
                    frame = null;
                    return false;
                }
                frame.Start = start;
                return true;
            case SimPipeMessageType.Snapshot:
                if (!TryReadSnapshot(ref cursor, frame, out fault))
                {
                    frame = null;
                    return false;
                }
                return true;
            case SimPipeMessageType.Error:
                if (!TryReadText(ref cursor, MaxErrorLength, out var message, out fault))
                {
                    frame = null;
                    return false;
                }
                frame.ErrorMessage = message;
                return true;
            default:
                frame = null;
                fault = SimPipeFault.Bounds;
                return false;
        }
    }

    private static bool TryReadStart(ref Cursor cursor, out SimPipeStart start, out SimPipeFault fault)
    {
        start = null;
        if (!cursor.U8(out var layer) || !cursor.U8(out var reversing) || !cursor.U16(out var reserved)
            || !cursor.I32(out var templateId) || !cursor.I32(out var chassis) || !cursor.I32(out var driver)
            || !cursor.I64(out var source) || !cursor.I32(out var routeId) || !cursor.F32(out var patrol)
            || !cursor.Vector(out var position) || !cursor.Quaternion(out var orientation) || !cursor.Vector(out var velocity)
            || !cursor.U32(out var seed))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (reversing > 1 || reserved != 0 || templateId <= 0 || routeId <= 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (!Finite(patrol) || !Finite(position) || !Finite(orientation) || !Finite(velocity))
        {
            fault = SimPipeFault.NonFinite;
            return false;
        }

        if (patrol < 0f)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (!TryReadText(ref cursor, MaxMapNameLength, out var mapName, out fault) || !IsMapName(mapName))
        {
            if (fault == SimPipeFault.None)
                fault = SimPipeFault.Bounds;
            return false;
        }

        if (!cursor.U32(out var pointCount))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (pointCount < MinRoutePoints || pointCount > MaxRoutePoints)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        var needed = (int)pointCount * RoutePointSize;
        if (cursor.Remaining < needed)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        var points = new SimPipeRoutePoint[pointCount];
        for (var i = 0; i < points.Length; i++)
        {
            if (!cursor.Vector(out var pointPosition) || !cursor.F32(out var accept) || !cursor.I32(out var waitMs) || !cursor.I64(out var reaction))
            {
                fault = SimPipeFault.Truncated;
                return false;
            }

            if (!Finite(pointPosition) || !Finite(accept))
            {
                fault = SimPipeFault.NonFinite;
                return false;
            }

            if (accept < 0f || waitMs < 0)
            {
                fault = SimPipeFault.Bounds;
                return false;
            }

            points[i] = new SimPipeRoutePoint(pointPosition, accept, waitMs, reaction);
        }

        if (!cursor.I32(out var extraPathId) || !cursor.U8(out var road) || !cursor.U8(out var roadPad0)
            || !cursor.U8(out var roadPad1) || !cursor.U8(out var roadPad2) || !cursor.I32(out var wheelset)
            || !cursor.U16(out var prefixCount) || !cursor.U16(out var prefixPad))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (road > 1 || roadPad0 != 0 || roadPad1 != 0 || roadPad2 != 0 || wheelset < 0
            || prefixPad != 0 || prefixCount > MaxHandlingPrefixes)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        var prefixes = new int[prefixCount];
        for (var i = 0; i < prefixes.Length; i++)
        {
            if (!cursor.I32(out var prefixId))
            {
                fault = SimPipeFault.Truncated;
                return false;
            }

            if (prefixId <= 0 || prefixId > ushort.MaxValue)
            {
                fault = SimPipeFault.Bounds;
                return false;
            }

            prefixes[i] = prefixId;
        }

        if (cursor.Remaining != 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        start = new SimPipeStart
        {
            Layer = layer,
            Reversing = reversing == 1,
            TemplateId = templateId,
            ChassisCbid = chassis,
            DriverCbid = driver,
            SourceCoid = source,
            RouteId = routeId,
            PatrolDistance = patrol,
            Position = position,
            Orientation = orientation,
            Velocity = velocity,
            Seed = seed,
            MapName = mapName,
            Points = points,
            ExtraPathId = extraPathId,
            Road = road == 1,
            WheelsetCbid = wheelset,
            Prefixes = prefixes,
        };
        fault = SimPipeFault.None;
        return true;
    }

    private static bool TryReadPursuit(ref Cursor cursor, out SimPipePursuit pursuit, out SimPipeFault fault)
    {
        pursuit = null;
        if (cursor.Remaining < PursuitSize)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (!cursor.U8(out var hasTarget) || !cursor.U8(out var pad0) || !cursor.U8(out var pad1) || !cursor.U8(out var pad2)
            || !cursor.Vector(out var position))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (hasTarget > 1 || pad0 != 0 || pad1 != 0 || pad2 != 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (!Finite(position))
        {
            fault = SimPipeFault.NonFinite;
            return false;
        }

        pursuit = new SimPipePursuit
        {
            HasTarget = hasTarget == 1,
            Position = position,
        };
        fault = SimPipeFault.None;
        return true;
    }

    private static bool TryReadSnapshot(ref Cursor cursor, SimPipeFrame frame, out SimPipeFault fault)
    {
        if (cursor.Remaining < SnapshotSize)
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (!cursor.Vector(out var position) || !cursor.Quaternion(out var orientation) || !cursor.Vector(out var velocity)
            || !cursor.Vector(out var angularVelocity)
            || !cursor.F32(out var throttle) || !cursor.F32(out var steering) || !cursor.F32(out var brake)
            || !cursor.U8(out var reverse) || !cursor.U8(out var pad0) || !cursor.U8(out var pad1) || !cursor.U8(out var pad2)
            || !cursor.I32(out var waypoint) || !cursor.I32(out var aiState))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (!Finite(position) || !Finite(orientation) || !Finite(velocity) || !Finite(angularVelocity)
            || !Finite(throttle) || !Finite(steering) || !Finite(brake))
        {
            fault = SimPipeFault.NonFinite;
            return false;
        }

        if (reverse > 1 || pad0 != 0 || pad1 != 0 || pad2 != 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        frame.Snapshot = new SimPipeSnapshot
        {
            Position = position,
            Orientation = orientation,
            Velocity = velocity,
            AngularVelocity = angularVelocity,
            Throttle = throttle,
            Steering = steering,
            Brake = brake,
            Reverse = reverse == 1,
            Waypoint = waypoint,
            AiState = aiState,
        };
        if (cursor.Remaining == 0)
        {
            fault = SimPipeFault.None;
            return true;
        }

        if (!cursor.U16(out var count) || !cursor.U16(out var countPad))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (countPad != 0 || count > MaxContacts)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        var results = new SimPipeContactResult[count];
        for (var i = 0; i < results.Length; i++)
        {
            if (!cursor.Vector(out var contactPosition) || !cursor.Vector(out var contactVelocity))
            {
                fault = SimPipeFault.Truncated;
                return false;
            }

            if (!Finite(contactPosition) || !Finite(contactVelocity))
            {
                fault = SimPipeFault.NonFinite;
                return false;
            }

            results[i] = new SimPipeContactResult
            {
                Position = contactPosition,
                Velocity = contactVelocity,
            };
        }

        if (cursor.Remaining != 0)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        frame.ContactResults = results;
        fault = SimPipeFault.None;
        return true;
    }

    private static bool TryReadText(ref Cursor cursor, int maxLength, out string text, out SimPipeFault fault)
    {
        text = null;
        if (!cursor.U16(out var length))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        if (length > maxLength)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (!cursor.Bytes(length, out var bytes))
        {
            fault = SimPipeFault.Truncated;
            return false;
        }

        try
        {
            text = Utf8.GetString(bytes);
        }
        catch (ArgumentException)
        {
            fault = SimPipeFault.Bounds;
            return false;
        }

        if (cursor.Remaining != 0 && maxLength == MaxErrorLength)
        {
            fault = SimPipeFault.Bounds;
            text = null;
            return false;
        }

        fault = SimPipeFault.None;
        return true;
    }

    private static bool IsMapName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxMapNameLength)
            return false;
        foreach (var character in name)
        {
            var legal = character is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
            if (!legal)
                return false;
        }

        return true;
    }

    private static bool Finite(float value) => float.IsFinite(value);

    private static bool Finite(Vector3 value) => Finite(value.X) && Finite(value.Y) && Finite(value.Z);

    private static bool Finite(Quaternion value) => Finite(value.X) && Finite(value.Y) && Finite(value.Z) && Finite(value.W);

    private ref struct Cursor
    {
        private readonly ReadOnlySpan<byte> _span;
        private int _position;

        public Cursor(ReadOnlySpan<byte> span)
        {
            _span = span;
            _position = 0;
        }

        public int Remaining => _span.Length - _position;

        public bool U8(out byte value)
        {
            if (!Take(1, out var bytes))
            {
                value = 0;
                return false;
            }

            value = bytes[0];
            return true;
        }

        public bool U16(out ushort value)
        {
            if (!Take(2, out var bytes))
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
            return true;
        }

        public bool U32(out uint value)
        {
            if (!Take(4, out var bytes))
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return true;
        }

        public bool I32(out int value)
        {
            if (!U32(out var raw))
            {
                value = 0;
                return false;
            }

            value = unchecked((int)raw);
            return true;
        }

        public bool I64(out long value)
        {
            if (!Take(8, out var bytes))
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            return true;
        }

        public bool F32(out float value)
        {
            if (!Take(4, out var bytes))
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            return true;
        }

        public bool Vector(out Vector3 value)
        {
            if (!F32(out var x) || !F32(out var y) || !F32(out var z))
            {
                value = default;
                return false;
            }

            value = new Vector3(x, y, z);
            return true;
        }

        public bool Quaternion(out Quaternion value)
        {
            if (!F32(out var x) || !F32(out var y) || !F32(out var z) || !F32(out var w))
            {
                value = default;
                return false;
            }

            value = new Quaternion(x, y, z, w);
            return true;
        }

        public bool Bytes(int count, out ReadOnlySpan<byte> value) => Take(count, out value);

        private bool Take(int count, out ReadOnlySpan<byte> value)
        {
            if (count < 0 || Remaining < count)
            {
                value = default;
                return false;
            }

            value = _span.Slice(_position, count);
            _position += count;
            return true;
        }
    }
}
