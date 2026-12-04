using System.Diagnostics;

namespace AutoCore.Sim.Tests.Worker;

internal static class GhostWorkerStubBuild
{
    private static readonly object Gate = new();
    private static string _exe;

    public static string Executable()
    {
        lock (Gate)
        {
            if (_exe != null && File.Exists(_exe))
                return _exe;

            var project = FindProject();
            var outDir = Path.Combine(Path.GetDirectoryName(project)!, "bin", "stub-publish");
            var start = new ProcessStartInfo("dotnet", $"publish \"{project}\" -c Release -o \"{outDir}\" --nologo")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new TimeoutException("dotnet publish of the worker stub timed out.");
            }

            var stdoutText = stdout.GetAwaiter().GetResult();
            var stderrText = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Worker stub publish failed ({process.ExitCode}).{Environment.NewLine}{stdoutText}{stderrText}");

            var exe = Path.Combine(outDir, "GhostWorkerStub.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException("Worker stub publish did not write GhostWorkerStub.exe." + Environment.NewLine + stdoutText + stderrText);
            _exe = exe;
            return exe;
        }
    }

    private static string FindProject()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "AutoCore.Sim.Tests.Stub", "GhostWorkerStub.csproj");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("GhostWorkerStub.csproj was not found above " + AppContext.BaseDirectory);
    }
}
