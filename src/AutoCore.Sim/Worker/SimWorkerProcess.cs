using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace AutoCore.Sim.Worker;

/// <summary>
/// Local named-pipe client session. AutoCore is the pipe server; the x86 worker connects
/// with <c>--pipe \\.\pipe\name game-data-root</c>. Reads and process waits stay on the
/// caller, which is the ghost session task, not the sector thread.
/// </summary>
internal sealed class SimWorkerProcess : ISimWorkerPeer
{
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly StringBuilder _errors;
    private int _disposed;

    internal string RecentErrors
    {
        get { lock (_errors) return _errors.ToString(); }
    }

    private SimWorkerProcess(Process process, NamedPipeServerStream pipe, StringBuilder errors)
    {
        _process = process;
        _pipe = pipe;
        _errors = errors;
    }

    public static SimWorkerProcess Start(string executable, string gameData, CancellationToken cancellation)
    {
        var pipeName = "aa-ghost-" + Guid.NewGuid().ToString("N");
        var errors = new StringBuilder();
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
            EnableRaisingEvents = true,
        };
        process.StartInfo.ArgumentList.Add("--pipe");
        process.StartInfo.ArgumentList.Add(@"\\.\pipe\" + pipeName);
        process.StartInfo.ArgumentList.Add(gameData);
        // Static imports (PhysX, vorbis, D3DX9, the VC7.1 CRT) live in the game's exe folder.
        // The loader searches that directory only when it is the working directory or on PATH.
        var runtime = Path.Combine(gameData, "exe");
        if (Directory.Exists(runtime))
        {
            process.StartInfo.WorkingDirectory = runtime;
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            process.StartInfo.Environment["PATH"] = runtime + Path.PathSeparator + path;
        }
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The native vehicle worker did not start.");
        }
        catch
        {
            ClosePipe(pipe);
            throw;
        }

        try
        {
            process.ErrorDataReceived += (_, args) => AppendError(errors, args.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            WaitUntilConnected(pipe, process, cancellation);
        }
        catch
        {
            // The peer does not exist yet, so the session task cannot Dispose it.
            // Reap here or a failed connect leaks the process and blocks this task forever.
            Reap(process);
            ClosePipe(pipe);
            throw;
        }

        return new SimWorkerProcess(process, pipe, errors);
    }

    public static SimWorkerProcess Start(string executable, string gameData)
        => Start(executable, gameData, CancellationToken.None);

    public SimPipeFrame Transact(SimPipeFrame request)
    {
        var bytes = SimPipeCodec.Encode(request);
        _pipe.Write(bytes, 0, bytes.Length);
        _pipe.Flush();
        var header = ReadExact(SimPipeCodec.HeaderSize);
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(SimPipeCodec.PayloadLengthOffset));
        if (payloadLength > SimPipeCodec.MaxPayloadLength)
            return null;
        var payload = payloadLength == 0 ? Array.Empty<byte>() : ReadExact((int)payloadLength);
        var frame = new byte[header.Length + payload.Length];
        Buffer.BlockCopy(header, 0, frame, 0, header.Length);
        if (payload.Length > 0)
            Buffer.BlockCopy(payload, 0, frame, header.Length, payload.Length);
        if (!SimPipeCodec.TryDecode(frame, out var decoded, out _))
            return null;
        if (request.Type == SimPipeMessageType.Step &&
            !SimPipeCodec.TryAcceptReply(frame, request.SessionId, request.Tick, SimPipeMessageType.Snapshot, out decoded, out _))
            return null;
        return decoded;
    }

    public void WaitReaped()
    {
        try
        {
            if (_process != null && !_process.HasExited)
                _process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _pipe.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void WaitUntilConnected(NamedPipeServerStream pipe, Process process, CancellationToken cancellation)
    {
        Exception connectError = null;
        var connect = Task.Run(() =>
        {
            try
            {
                pipe.WaitForConnection();
            }
            catch (Exception ex)
            {
                connectError = ex;
            }
        });

        while (!connect.Wait(20))
        {
            if (!process.HasExited && !cancellation.IsCancellationRequested)
                continue;
            // WaitForConnection has no timeout. Closing the server unblocks it.
            ClosePipe(pipe);
            connect.Wait(2000);
            if (process.HasExited)
                throw new IOException("The native vehicle worker exited before connecting.");
            throw new OperationCanceledException(cancellation);
        }

        if (cancellation.IsCancellationRequested)
            throw new OperationCanceledException(cancellation);
        if (process.HasExited)
            throw new IOException("The native vehicle worker exited before connecting.");
        if (connectError != null)
            throw new IOException("The native vehicle worker did not connect.", connectError);
    }

    private static void AppendError(StringBuilder errors, string line)
    {
        if (string.IsNullOrEmpty(line))
            return;
        lock (errors)
        {
            if (errors.Length > 4000)
                errors.Remove(0, errors.Length - 2000);
            errors.AppendLine(line);
        }
    }

    private static void Reap(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void ClosePipe(NamedPipeServerStream pipe)
    {
        try
        {
            pipe.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private byte[] ReadExact(int count)
    {
        var buffer = new byte[count];
        var got = 0;
        while (got < count)
        {
            var read = _pipe.Read(buffer, got, count - got);
            if (read <= 0)
                throw new IOException("The native vehicle worker closed the pipe.");
            got += read;
        }

        return buffer;
    }
}
