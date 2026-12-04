namespace AutoCore.Sim.Worker;

/// <summary>
/// Opt-in for the native vehicle worker. Default off, so a sector that never calls
/// <see cref="SimHost.ConfigureWorker"/> keeps the existing simulation.
/// </summary>
internal static class WorkerPipeSettings
{
    public static bool Enabled { get; set; }
    public static string ExecutablePath { get; set; } = string.Empty;
    public static string GameDataPath { get; set; } = string.Empty;

    /// <summary>Test seam. Production leaves this null and spawns <see cref="SimWorkerProcess"/>.</summary>
    public static Func<ISimWorkerPeer> Connect { get; set; }

    public static bool IsConfigured =>
        Enabled && (Connect != null
            || (!string.IsNullOrWhiteSpace(ExecutablePath) && !string.IsNullOrWhiteSpace(GameDataPath)));

    public static void Reset()
    {
        Enabled = false;
        ExecutablePath = string.Empty;
        GameDataPath = string.Empty;
        Connect = null;
    }
}

internal interface ISimWorkerPeer : IDisposable
{
    /// <summary>Blocking exchange. Null means the worker died or the frame was rejected.</summary>
    SimPipeFrame Transact(SimPipeFrame request);

    /// <summary>Waits until the worker process has exited. Not called on the sector thread.</summary>
    void WaitReaped();
}
