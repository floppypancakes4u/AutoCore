using System.Collections.Concurrent;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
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
        SimPipeSnapshot snapshot = null;
        SimPipeFrame step = null;
        BlockingCollection<SimPipeFrame> steps = null;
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
            var pursuit = CapturePursuit(_source);
            snapshot = TakeSnapshot(out var accepted);
            if (!accepted)
            {
                RequestStopLocked();
                return;
            }

            if (_ready && !_stepInFlight && _steps != null && _steps.Count == 0)
            {
                step = new SimPipeFrame
                {
                    Version = SimPipeCodec.Version,
                    Type = SimPipeMessageType.Step,
                    SessionId = _sessionId,
                    Tick = _nextTick,
                    Pursuit = pursuit,
                };
                _outstandingTick = _nextTick;
                _nextTick++;
                _stepInFlight = true;
                steps = _steps;
            }
        }

        if (step != null)
            steps.TryAdd(step);
        if (snapshot == null || ghost == null || ghost.Map == null)
            return;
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

    private SimPipeSnapshot TakeSnapshot(out bool accepted)
    {
        accepted = true;
        if (!_replyReady)
            return null;
        _replyReady = false;
        var reply = _reply;
        _reply = null;
        if (reply == null)
        {
            accepted = false;
            return null;
        }
        var bytes = SimPipeCodec.Encode(reply);
        if (!SimPipeCodec.TryAcceptReply(bytes, _sessionId, _outstandingTick, SimPipeMessageType.Snapshot, out var frame, out _))
        {
            accepted = false;
            return null;
        }

        return frame.Snapshot;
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
