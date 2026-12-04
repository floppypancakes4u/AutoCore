using System.Collections.Concurrent;
using System.Linq;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Sim.Npc;
using AutoCore.Utils;
using AutoCore.Utils.Reliability;

namespace AutoCore.Sim.Worker;

/// <summary>
/// One admin shadow session. The sector thread samples the source and applies a finished
/// snapshot to the ghost. Pipe exchange and process reap run on a background task.
/// </summary>
internal sealed class GhostNearbyService
{
    private const uint Seed = 123456789;
    private readonly object _gate = new();
    private BlockingCollection<SimPipeFrame> _steps = new(1);
    private int _generation;
    private Character _caller;
    private Vehicle _source;
    private Vehicle _ghost;
    private SectorMap _map;
    private byte _layer;
    private TNLConnection _connection;
    private uint _sessionId;
    private uint _nextTick;
    private uint _outstandingTick;
    private SimPipeFrame _reply;
    private bool _replyReady;
    private bool _stepInFlight;
    private bool _ready;
    private bool _failed;
    private bool _stopRequested;
    private int _exchanges;
    private int _taskFinished;
    private CancellationTokenSource _connectCancel;
    private Vector3? _pendingBoost;
    private Vehicle[] _contactBodies;

    internal Vehicle ActiveGhost
    {
        get { lock (_gate) return _ghost; }
    }

    internal int CompletedExchanges => Volatile.Read(ref _exchanges);

    public string Toggle(Character caller)
    {
        if (caller?.Map == null)
            return "No eligible route is near you.";
        if (!WorkerPipeSettings.IsConfigured)
            return "The native vehicle worker is not configured.";

        lock (_gate)
        {
            if (_caller != null)
            {
                if (!ReferenceEquals(_caller, caller))
                    return "A ghost vehicle session is already running.";
                RequestStopLocked();
                return "Ghost vehicle stopped.";
            }
        }

        var source = ShadowRouteSelector.Select(caller.Map, caller.Layer, caller.Position);
        if (source == null || !ShadowRouteSelector.TryResolve(caller.Map, source, out var route))
            return "No eligible route is near you.";

        Vehicle ghost;
        try
        {
            ghost = GhostVehicleSpawner.Spawn(source, route.ExtraPathId, route.Road);
        }
        catch (Exception ex)
        {
            Logger.WriteException(LogType.Error, "GhostNearby.Spawn", ex);
            return "The ghost vehicle could not be created.";
        }

        var sessionId = (uint)(Environment.TickCount & 0x7fffffff);
        if (sessionId == 0)
            sessionId = 1;
        var start = BuildStart(caller, source, route, sessionId);
        int generation;
        BlockingCollection<SimPipeFrame> steps;
        lock (_gate)
        {
            if (_caller != null)
            {
                GhostVehicleSpawner.Despawn(ghost);
                return ReferenceEquals(_caller, caller)
                    ? "Ghost vehicle stopped."
                    : "A ghost vehicle session is already running.";
            }

            _caller = caller;
            _source = source;
            _ghost = ghost;
            _map = caller.Map;
            _layer = caller.Layer;
            _connection = caller.OwningConnection;
            _sessionId = sessionId;
            _nextTick = 0;
            _ready = false;
            _failed = false;
            _stopRequested = false;
            _stepInFlight = false;
            _reply = null;
            _replyReady = false;
            _taskFinished = 0;
            _exchanges = 0;
            _pendingBoost = null;
            _contactBodies = null;
            _generation++;
            _steps = new BlockingCollection<SimPipeFrame>(1);
            generation = _generation;
            steps = _steps;
        }

        SafeTask.FireAndForget(Task.Run(() => RunPipe(start, steps, generation)), "GhostNearby.Pipe", _ => MarkFailed(generation, steps));
        return $"Ghost vehicle {GhostVehicleSpawner.DisplayName} is tracking coid {source.ObjectId.Coid} on route {source.CoidCurrentPath}.";
    }

    public void Tick()
    {
        Vehicle ghost;
        Vehicle source;
        SimPipeSnapshot snapshot = null;
        SimPipePursuit pursuit = null;
        var queue = false;
        lock (_gate)
        {
            if (_caller == null)
                return;
            if (_stopRequested || _failed || SourceLost() || CallerLost())
            {
                RequestStopLocked();
                return;
            }

            ghost = _ghost;
            source = _source;
            pursuit = CapturePursuit(source);
            snapshot = TakeSnapshot(out var accepted, out var contactResults);
            if (contactResults != null)
                ApplyContactResults(_contactBodies, contactResults);
            if (!accepted)
            {
                RequestStopLocked();
                return;
            }

            queue = _ready && !_stepInFlight && _steps != null && _steps.Count == 0;
        }

        if (snapshot != null && ghost != null && ghost.Map != null)
        {
            if (_pendingBoost is Vector3 pending && Speed(snapshot.Velocity) + 0.05f < Speed(pending))
                snapshot.Velocity = pending;
            else if (_pendingBoost is Vector3 confirmed && Speed(snapshot.Velocity) + 0.05f >= Speed(confirmed))
                _pendingBoost = null;

            // Worker brake is the native handbrake (speed and a large heading error). The client
            // applies that bit between pose packs. Leaving it clear makes the corner arrive as a snap.
            var sharpTurn = (byte)(snapshot.Brake >= 0.5f ? 1 : 0);
            // Same fields GhostVehicle::packUpdate writes. The client PredictFuture integrates this
            // linear and angular velocity between packs. Zeroing either one holds the body, then the
            // next absolute pose pops it forward.
            ghost.ApplyServerMove(
                snapshot.Position,
                snapshot.Orientation,
                snapshot.Velocity,
                0.05f,
                snapshot.Throttle,
                snapshot.Steering,
                sharpTurn,
                snapshot.AngularVelocity);
        }

        if (ghost?.Map != null)
        {
            var before = Speed(ghost.Velocity);
            TriggerManager.Instance.CheckTriggersFor(ghost);
            var after = ghost.Velocity;
            if (Speed(after) > before + 0.05f)
                _pendingBoost = after;
        }

        if (!queue)
            return;

        SimPipeFrame step;
        BlockingCollection<SimPipeFrame> steps;
        lock (_gate)
        {
            if (_caller == null || _stopRequested || _failed || SourceLost() || CallerLost())
                return;
            if (!_ready || _stepInFlight || _steps == null || _steps.Count != 0)
                return;
            step = new SimPipeFrame
            {
                Version = SimPipeCodec.Version,
                Type = SimPipeMessageType.Step,
                SessionId = _sessionId,
                Tick = _nextTick,
                Pursuit = pursuit,
                BoostVelocity = _pendingBoost,
                Contacts = CaptureContacts(ghost, source, out var bodies),
            };
            _contactBodies = bodies;
            _outstandingTick = _nextTick;
            _nextTick++;
            _stepInFlight = true;
            steps = _steps;
        }

        steps.TryAdd(step);
    }

    public void Shutdown()
    {
        lock (_gate)
            RequestStopLocked();
    }

    internal void WaitForExchanges(int count)
    {
        var until = Environment.TickCount64 + 5000;
        while (Volatile.Read(ref _exchanges) < count && Volatile.Read(ref _taskFinished) == 0)
        {
            if (Environment.TickCount64 > until)
                throw new TimeoutException($"Ghost pipe stalled at {Volatile.Read(ref _exchanges)} exchanges.");
            Thread.Sleep(1);
        }
    }

    private void RunPipe(SimPipeFrame start, BlockingCollection<SimPipeFrame> steps, int generation)
    {
        ISimWorkerPeer peer = null;
        CancellationTokenSource connectCancel = null;
        try
        {
            if (WorkerPipeSettings.Connect != null)
            {
                peer = WorkerPipeSettings.Connect();
            }
            else
            {
                connectCancel = new CancellationTokenSource();
                lock (_gate)
                {
                    if (generation != _generation || _stopRequested || _failed)
                        return;
                    _connectCancel = connectCancel;
                }

                peer = SimWorkerProcess.Start(
                    WorkerPipeSettings.ExecutablePath,
                    WorkerPipeSettings.GameDataPath,
                    connectCancel.Token);
            }
            var sessionId = start.SessionId;
            var hello = peer.Transact(new SimPipeFrame
            {
                Version = SimPipeCodec.Version,
                Type = SimPipeMessageType.Hello,
                SessionId = sessionId,
                Tick = 0,
            });
            NoteExchange();
            if (hello == null || hello.Type != SimPipeMessageType.Hello || hello.SessionId != sessionId)
            {
                LogRejected("hello", hello, peer);
                MarkFailed(generation, steps);
                return;
            }

            var ready = peer.Transact(start);
            NoteExchange();
            if (ready == null || ready.Type != SimPipeMessageType.Ready || ready.SessionId != sessionId)
            {
                LogRejected("ready", ready, peer);
                MarkFailed(generation, steps);
                return;
            }

            lock (_gate)
            {
                if (generation == _generation)
                    _ready = true;
            }

            while (!Stopped(generation))
            {
                if (!steps.TryTake(out var step, 50))
                    continue;
                if (step == null || _stopRequested)
                    break;
                SimPipeFrame reply = null;
                try
                {
                    reply = peer.Transact(step);
                }
                catch (Exception ex)
                {
                    Logger.WriteException(LogType.Error, "GhostNearby.Step", ex);
                }

                NoteExchange();
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _reply = reply;
                        _replyReady = true;
                        _stepInFlight = false;
                    }
                }
            }

            try
            {
                peer.Transact(new SimPipeFrame
                {
                    Version = SimPipeCodec.Version,
                    Type = SimPipeMessageType.Stop,
                    SessionId = sessionId,
                    Tick = 0,
                });
            }
            catch (Exception ex)
            {
                Logger.WriteException(LogType.Error, "GhostNearby.Stop", ex);
            }
        }
        catch (Exception ex)
        {
            Logger.WriteException(LogType.Error, "GhostNearby.Pipe", ex);
            MarkFailed(generation, steps);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connectCancel, connectCancel))
                    _connectCancel = null;
            }

            try
            {
                connectCancel?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            if (peer != null)
            {
                try { peer.Dispose(); } catch (Exception ex) { Logger.WriteException(LogType.Error, "GhostNearby.Reap", ex); }
                try { peer.WaitReaped(); } catch (Exception ex) { Logger.WriteException(LogType.Error, "GhostNearby.Reap", ex); }
            }

            Interlocked.Exchange(ref _taskFinished, 1);
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _ready = false;
                    if (_stopRequested || _failed)
                        DespawnLocked();
                }
            }
        }
    }

    private SimPipeSnapshot TakeSnapshot(out bool accepted, out SimPipeContactResult[] contactResults)
    {
        accepted = true;
        contactResults = null;
        if (!_replyReady)
            return null;
        _replyReady = false;
        var reply = _reply;
        _reply = null;
        if (reply == null)
        {
            accepted = false;
            Logger.WriteLog(LogType.Error, "GhostNearby.Pipe snapshot rejected: reply=none");
            return null;
        }
        var bytes = SimPipeCodec.Encode(reply);
        if (!SimPipeCodec.TryAcceptReply(bytes, _sessionId, _outstandingTick, SimPipeMessageType.Snapshot, out var frame, out _))
        {
            accepted = false;
            Logger.WriteLog(
                LogType.Error,
                "GhostNearby.Pipe snapshot rejected: reply={0} error={1}",
                reply.Type,
                reply.ErrorMessage ?? string.Empty);
            return null;
        }

        contactResults = frame.ContactResults;
        return frame.Snapshot;
    }

    private static void ApplyContactResults(Vehicle[] bodies, SimPipeContactResult[] results)
    {
        if (bodies == null || results == null || bodies.Length != results.Length)
            return;
        for (var i = 0; i < bodies.Length; i++)
        {
            var vehicle = bodies[i];
            var result = results[i];
            if (vehicle?.Map == null || result == null)
                continue;
            var velocityDelta = Speed(new Vector3(
                result.Velocity.X - vehicle.Velocity.X,
                result.Velocity.Y - vehicle.Velocity.Y,
                result.Velocity.Z - vehicle.Velocity.Z));
            var dx = result.Position.X - vehicle.Position.X;
            var dz = result.Position.Z - vehicle.Position.Z;
            if (velocityDelta < 0.05f && (dx * dx) + (dz * dz) < 0.0025f)
                continue;
            vehicle.Position = result.Position;
            vehicle.SetLinearVelocity(result.Velocity);
            vehicle.Ghost?.SetMaskBits(GhostObject.PositionMask);
        }
    }

    private bool SourceLost()
    {
        return _source == null || _source.IsCorpse || _source.Map != _map || _source.Layer != _layer;
    }

    private bool CallerLost()
    {
        if (_caller == null || _caller.Map != _map || _caller.Layer != _layer)
            return true;
        return _connection != null && _caller.OwningConnection != _connection;
    }

    private void DespawnLocked()
    {
        var ghost = _ghost;
        _ghost = null;
        _caller = null;
        _source = null;
        _map = null;
        _connection = null;
        _ready = false;
        if (ghost != null)
            GhostVehicleSpawner.Despawn(ghost);
    }

    private void RequestStopLocked()
    {
        _generation++;
        _stopRequested = true;
        try
        {
            _connectCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _steps?.TryAdd(null);
        DespawnLocked();
    }

    private bool Stopped(int generation)
    {
        lock (_gate)
            return generation != _generation || _stopRequested || _failed;
    }

    private static void LogRejected(string stage, SimPipeFrame reply, ISimWorkerPeer peer)
    {
        var stderr = peer is SimWorkerProcess worker ? worker.RecentErrors : string.Empty;
        if (stderr.Length > 1500)
            stderr = stderr.Substring(stderr.Length - 1500);
        Logger.WriteLog(
            LogType.Error,
            "GhostNearby.Pipe worker rejected {0}: reply={1} error={2} stderr={3}",
            stage,
            reply == null ? "none" : reply.Type.ToString(),
            reply?.ErrorMessage ?? string.Empty,
            stderr.Replace('\r', ' ').Replace('\n', ' '));
    }

    private void MarkFailed(int generation, BlockingCollection<SimPipeFrame> steps)
    {
        lock (_gate)
        {
            if (generation != _generation)
                return;
            _failed = true;
        }

        steps?.TryAdd(null);
    }

    private void NoteExchange() => Interlocked.Increment(ref _exchanges);

    private static SimPipeFrame BuildStart(Character caller, Vehicle source, RouteChoice route, uint sessionId)
    {
        return new SimPipeFrame
        {
            Version = SimPipeCodec.Version,
            Type = SimPipeMessageType.Start,
            SessionId = sessionId,
            Tick = 0,
            Start = new SimPipeStart
            {
                Layer = caller.Layer,
                Reversing = source.PathReversing,
                TemplateId = source.TemplateId,
                ChassisCbid = source.CBID,
                DriverCbid = source.Owner?.CBID ?? 0,
                SourceCoid = source.ObjectId.Coid,
                RouteId = (int)source.CoidCurrentPath,
                PatrolDistance = source.PatrolDistance,
                Position = source.Position,
                Orientation = source.Rotation,
                Velocity = source.Velocity,
                Seed = Seed,
                MapName = caller.Map.ContinentObject.MapFileName,
                Points = route.Points,
                ExtraPathId = route.ExtraPathId,
                Road = route.Road,
                WheelsetCbid = source.WheelSet?.CBID ?? 0,
                Prefixes = source.HandlingPrefixes,
            },
        };
    }

    private static float Speed(Vector3 velocity)
        => MathF.Sqrt((velocity.X * velocity.X) + (velocity.Y * velocity.Y) + (velocity.Z * velocity.Z));

    private static SimPipeContact[] CaptureContacts(Vehicle ghost, Vehicle source, out Vehicle[] bodies)
    {
        bodies = null;
        var map = ghost?.Map;
        if (map == null)
            return null;

        var found = new List<(float Distance, Vehicle Vehicle, SimPipeContact Contact)>();
        foreach (var obj in map.Objects.Values)
        {
            if (obj is not Vehicle other || ReferenceEquals(other, ghost) || other.IsCorpse || other.Layer != ghost.Layer)
                continue;
            // The ghost is spawned on this vehicle and follows its route. A contact box on it
            // is recreated inside the clone every step, so Havok shoves the clone back and the
            // next pose snaps it home.
            if (ReferenceEquals(other, source))
                continue;
            var dx = other.Position.X - ghost.Position.X;
            var dy = other.Position.Y - ghost.Position.Y;
            var dz = other.Position.Z - ghost.Position.Z;
            var distance = (dx * dx) + (dy * dy) + (dz * dz);
            if (distance > 40f * 40f)
                continue;
            // A dynamic box whose center is inside the ghost fails the first Havok step.
            // A vehicle the ghost is only touching stays in the step.
            if (CenterInsideGhost(ghost.Position, other.Position))
                continue;
            var player = other.Owner?.GetAsCharacter()?.OwningConnection != null;
            found.Add((distance, other, new SimPipeContact
            {
                PlayerVehicle = player,
                Position = other.Position,
                Velocity = other.Velocity,
                HalfExtents = new Vector3(2.2f, 0.9f, 3.6f),
            }));
        }

        if (found.Count == 0)
            return null;
        var nearest = found.OrderBy(item => item.Distance).Take(SimPipeCodec.MaxContacts).ToArray();
        bodies = nearest.Select(item => item.Vehicle).ToArray();
        return nearest.Select(item => item.Contact).ToArray();
    }

    private static bool CenterInsideGhost(Vector3 ghost, Vector3 other)
    {
        return MathF.Abs(other.X - ghost.X) < 2.2f
            && MathF.Abs(other.Y - ghost.Y) < 0.9f
            && MathF.Abs(other.Z - ghost.Z) < 3.6f;
    }

    private static SimPipePursuit CapturePursuit(Vehicle source)
    {
        if (!IsChasing(source))
            return null;
        return new SimPipePursuit
        {
            HasTarget = true,
            Position = source.Target.Position,
        };
    }

    private static bool IsChasing(Vehicle source)
    {
        var target = source?.Target;
        if (target == null || target.IsCorpse || source.NpcAi == null)
            return false;
        if (target.Map != source.Map || target.Layer != source.Layer)
            return false;
        return source.NpcAi.CombatState != HBAICombatState.IdlePatrol || source.NpcAi.PursuingThisTick;
    }
}
