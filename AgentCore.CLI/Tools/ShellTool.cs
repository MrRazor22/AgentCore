using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentCore.Tool.Tools;

namespace AgentCore.CLI.Tools;

public sealed class ShellTool(string workingDirectory, TimeSpan? timeout = null)
{
    private readonly string _workingDirectory = Path.GetFullPath(workingDirectory ?? throw new ArgumentNullException(nameof(workingDirectory)));
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(60);

    [Tool("RunCommand", "Execute a shell command in the workspace and return stdout/stderr and exit code.")]
    public async Task<string> RunCommand(
        [Description("The shell command to execute.")] string command,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command)) return "Error: command cannot be empty.";

        bool isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = _workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (isWindows)
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return $"Error: Command timed out after {_timeout.TotalSeconds:0.#}s.";
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var result = new StringBuilder();
        result.AppendLine($"ExitCode: {process.ExitCode}");
        if (stdout.Length > 0) result.AppendLine("--- stdout ---").Append(stdout);
        if (stderr.Length > 0) result.AppendLine("--- stderr ---").Append(stderr);
        return FileTools.Truncate(result.ToString().TrimEnd(), 16_000);
    }
}
