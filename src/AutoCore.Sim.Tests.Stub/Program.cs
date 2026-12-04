// Stand-in for aa_sim_worker. It never connects to the pipe.
// AA_GHOST_STUB=exit leaves before connect. Anything else sleeps until killed.
string pidPath = Environment.GetEnvironmentVariable("AA_GHOST_STUB_PID");
if (!string.IsNullOrEmpty(pidPath))
    File.WriteAllText(pidPath, Environment.ProcessId.ToString());

if (string.Equals(Environment.GetEnvironmentVariable("AA_GHOST_STUB"), "exit", StringComparison.OrdinalIgnoreCase))
    return 3;

Thread.Sleep(Timeout.Infinite);
return 0;
