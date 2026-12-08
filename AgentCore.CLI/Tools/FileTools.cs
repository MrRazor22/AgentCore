using System.ComponentModel;
using System.Text;
using AgentCore.Tool.Tools;

namespace AgentCore.CLI.Tools;

public sealed class FileTools(string rootDirectory)
{
    private readonly string _root = Path.GetFullPath(rootDirectory ?? throw new ArgumentNullException(nameof(rootDirectory)));

    [Tool("ReadFile", "Read the contents of a file, optionally bounded by line range.")]
    public async Task<string> ReadFile(
        [Description("Relative or absolute path within the workspace.")] string path,
        [Description("1-based start line (optional).")] int? startLine = null,
        [Description("1-based inclusive end line (optional).")] int? endLine = null,
        CancellationToken ct = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var error)) return error!;
        if (!File.Exists(fullPath)) return $"Error: File not found: {path}";

        var lines = await File.ReadAllLinesAsync(fullPath, ct).ConfigureAwait(false);
        int start = Math.Max(1, startLine ?? 1);
        int end = Math.Min(lines.Length, endLine ?? lines.Length);
        if (start > end || lines.Length == 0) return string.Empty;

        var sb = new StringBuilder();
        for (int i = start - 1; i < end; i++)
            sb.AppendLine($"{i + 1}: {lines[i]}");
        return Truncate(sb.ToString().TrimEnd(), 24_000);
    }

    [Tool("WriteFile", "Create or overwrite a file with the specified content.")]
    public async Task<string> WriteFile(
        [Description("Relative or absolute path within the workspace.")] string path,
        [Description("Full file content to write.")] string content,
        CancellationToken ct = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var error)) return error!;
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(fullPath, content ?? string.Empty, Encoding.UTF8, ct).ConfigureAwait(false);
        return $"Wrote {path} ({(content ?? string.Empty).Length} chars).";
    }

    [Tool("EditFile", "Replace an exact target substring in a file.")]
    public async Task<string> EditFile(
        [Description("Relative or absolute path within the workspace.")] string path,
        [Description("Exact existing text to replace.")] string target,
        [Description("Replacement text.")] string replacement,
        CancellationToken ct = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var error)) return error!;
        if (!File.Exists(fullPath)) return $"Error: File not found: {path}";
        if (string.IsNullOrEmpty(target)) return "Error: target cannot be empty.";

        var text = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        int idx = text.IndexOf(target, StringComparison.Ordinal);
        if (idx < 0) return $"Error: target text not found in {path}.";
        if (text.IndexOf(target, idx + target.Length, StringComparison.Ordinal) >= 0)
            return $"Error: target text matched multiple locations in {path}; provide more context.";

        var updated = string.Concat(text.AsSpan(0, idx), replacement ?? string.Empty, text.AsSpan(idx + target.Length));
        await File.WriteAllTextAsync(fullPath, updated, Encoding.UTF8, ct).ConfigureAwait(false);
        return $"Edited {path}.";
    }

    [Tool("ListDirectory", "List files and subdirectories in a workspace directory.")]
    public string ListDirectory(
        [Description("Relative or absolute directory path (defaults to workspace root).")] string? path = null)
    {
        if (!TryResolvePath(string.IsNullOrWhiteSpace(path) ? "." : path, out var fullPath, out var error)) return error!;
        if (!Directory.Exists(fullPath)) return $"Error: Directory not found: {path}";

        var entries = Directory.EnumerateFileSystemEntries(fullPath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .Select(p => (Directory.Exists(p) ? "[dir]  " : "[file] ") + Path.GetFileName(p));
        return string.Join(Environment.NewLine, entries);
    }

    private bool TryResolvePath(string rawPath, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath)) { error = "Error: path cannot be empty."; return false; }

        var combined = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(_root, rawPath);
        fullPath = Path.GetFullPath(combined);

        var rootWithSep = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        if (!fullPath.Equals(_root, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Error: Path '{rawPath}' escapes workspace root.";
            return false;
        }
        return true;
    }

    internal static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int head = (int)(maxChars * 0.7);
        int tail = maxChars - head;
        return $"{text[..head]}\n... [truncated {text.Length - maxChars} chars] ...\n{text[^tail..]}";
    }
}
