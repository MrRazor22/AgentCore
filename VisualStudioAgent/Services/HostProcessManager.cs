using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using StreamJsonRpc;
using VisualStudioAgent.Abstractions;

namespace VisualStudioAgent.Services;

public sealed class HostProcessManager(VsAdapter adapter) : IHostProcessManager
{
    private Process? _process;
    private NamedPipeServerStream? _pipeServer;
    private JsonRpc? _jsonRpc;
    private IAgentHostRpc? _hostRpc;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HostProcessManager() : this(new VsAdapter(new VsEditorService(), new VsSearchService(), new VsTerminalService(), new TodoManager()))
    {
    }

    public bool IsRunning => _process != null && !_process.HasExited;

    public async Task StartAsync(Func<string, Task> onMessageReceived)
    {
        if (IsRunning) return;

        string? exe = FindHostExecutable();
        if (exe == null || !File.Exists(exe)) return;

        adapter.AgentEventReceived += onMessageReceived;
        string pipeName = $"AgentCore_{Guid.NewGuid():N}";
        _pipeServer = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        _process = Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--pipe {pipeName}",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            CreateNoWindow = true,
            UseShellExecute = false
        });

        if (_process == null)
        {
            _pipeServer.Dispose();
            _pipeServer = null;
            return;
        }

        await _pipeServer.WaitForConnectionAsync();

        _jsonRpc = new JsonRpc(_pipeServer);
        _jsonRpc.AddLocalRpcTarget(adapter);
        _hostRpc = _jsonRpc.Attach<IAgentHostRpc>();
        _jsonRpc.StartListening();
    }

    public async Task SendAsync(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || _hostRpc == null) return;
        await _gate.WaitAsync();
        try
        {
            await _hostRpc.PostClientMessageAsync(message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Stop()
    {
        try { _jsonRpc?.Dispose(); } catch { }
        try { _pipeServer?.Dispose(); } catch { }
        try { _process?.Kill(); } catch { }
        _jsonRpc = null;
        _hostRpc = null;
        _pipeServer = null;
        _process = null;
    }

    public void Dispose() => Stop();

    private static string? FindHostExecutable()
    {
        string? env = Environment.GetEnvironmentVariable("AGENTCORE_HOST_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        string baseDir = Path.GetDirectoryName(typeof(HostProcessManager).Assembly.Location) ?? "";
        string local = Path.Combine(baseDir, "AgentCore.Host.exe");
        if (File.Exists(local)) return local;

        for (var dir = new DirectoryInfo(baseDir); dir != null; dir = dir.Parent)
        {
            string candidateDebug = Path.Combine(dir.FullName, "AgentCore.Host", "bin", "Debug", "net10.0", "AgentCore.Host.exe");
            if (File.Exists(candidateDebug)) return candidateDebug;

            string candidateRelease = Path.Combine(dir.FullName, "AgentCore.Host", "bin", "Release", "net10.0", "AgentCore.Host.exe");
            if (File.Exists(candidateRelease)) return candidateRelease;
        }

        return null;
    }
}
