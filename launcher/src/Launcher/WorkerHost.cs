using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace RunnerAgent;

/// <summary>Starts Agent.Worker the way the listener does (two anonymous pipes) and relays a cancel.</summary>
public class WorkerHost
{
    const int NewJobRequest = 1, CancelRequest = 2;
    AnonymousPipeServerStream? _toWorker;
    string _jobId = "";

    static byte[] Frame(int type, string body)
    {
        var b = Encoding.Unicode.GetBytes(body);
        var f = new byte[8 + b.Length];
        BitConverter.GetBytes(type).CopyTo(f, 0);
        BitConverter.GetBytes(b.Length).CopyTo(f, 4);
        b.CopyTo(f, 8);
        return f;
    }

    public static byte[] JobFrame(string messageJson) => Frame(NewJobRequest, messageJson);
    public static byte[] CancelFrame(string jobId) => Frame(CancelRequest, new JsonObject { ["jobId"] = jobId, ["timeout"] = "00:01:00" }.ToJsonString());

    public async Task<int> RunAsync(string agentDir, string messageJson, string jobId, CancellationToken ct = default)
    {
        _jobId = jobId;
        _toWorker = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var fromWorker = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var psi = new ProcessStartInfo(AgentCache.WorkerPath(agentDir))
        {
            WorkingDirectory = Path.Combine(agentDir, "bin"), UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, // drained and dropped: step output goes only to Azure DevOps
        };
        psi.ArgumentList.Add("spawnclient");
        psi.ArgumentList.Add(_toWorker.GetClientHandleAsString());
        psi.ArgumentList.Add(fromWorker.GetClientHandleAsString());
        using var p = Process.Start(psi)!;
        var diag = new List<string>();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (diag) diag.Add(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (diag) diag.Add(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        _toWorker.DisposeLocalCopyOfClientHandle();
        fromWorker.DisposeLocalCopyOfClientHandle();
        var frame = JobFrame(messageJson);
        await _toWorker.WriteAsync(frame, ct);
        await _toWorker.FlushAsync(ct);
        var drain = Task.Run(async () => { var buf = new byte[4096]; try { while (await fromWorker.ReadAsync(buf) > 0) { } } catch { } });
        await p.WaitForExitAsync(ct);
        if (p.ExitCode is < 100 or > 104)
        {
            // Unusual exit: show the worker's own console lines and error lines of its diag log (not step output).
            lock (diag) foreach (var l in diag.TakeLast(15)) Console.WriteLine("worker: " + l);
            var dd = Path.Combine(agentDir, "_diag");
            if (Directory.Exists(dd))
                foreach (var f in Directory.GetFiles(dd, "Worker_*.log").OrderBy(x => x).TakeLast(1))
                    foreach (var l in File.ReadLines(f).Where(x => x.Contains("ERR") || x.Contains("xception")).Take(15)) Console.WriteLine("diag: " + l[..Math.Min(l.Length, 300)]);
        }
        return p.ExitCode;
    }

    public async Task CancelAsync()
    {
        if (_toWorker is null) return;
        try { await _toWorker.WriteAsync(CancelFrame(_jobId)); await _toWorker.FlushAsync(); } catch { }
    }
}
