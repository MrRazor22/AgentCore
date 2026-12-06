using System.Text;

namespace CodeSharp.Skills;

public sealed class SkillManager
{
    private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);

    public SkillManager(string? workspaceRoot = null, IEnumerable<string>? additionalSearchPaths = null)
    {
        var searchDirs = new List<string>();
        var builtinDir = Path.Combine(AppContext.BaseDirectory, "skills");
        if (Directory.Exists(builtinDir)) searchDirs.Add(builtinDir);

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var globalDir = Path.Combine(userProfile, ".codesharp", "skills");
            if (Directory.Exists(globalDir)) searchDirs.Add(globalDir);
        }

        if (additionalSearchPaths != null)
            foreach (var path in additionalSearchPaths)
                if (Directory.Exists(path)) searchDirs.Add(path);

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var wsCodesharpSkills = Path.Combine(workspaceRoot, ".codesharp", "skills");
            if (Directory.Exists(wsCodesharpSkills)) searchDirs.Add(wsCodesharpSkills);
            var wsSkills = Path.Combine(workspaceRoot, ".skills");
            if (Directory.Exists(wsSkills)) searchDirs.Add(wsSkills);
        }

        foreach (var dir in searchDirs)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
                    if (ParseSkill(file) is { } s) _skills[s.Name] = s;

                foreach (var subDir in Directory.EnumerateDirectories(dir))
                {
                    var skillMd = Path.Combine(subDir, "SKILL.md");
                    if (File.Exists(skillMd) && ParseSkill(skillMd, Path.GetFileName(subDir)) is { } s)
                        _skills[s.Name] = s;
                }
            }
            catch { }
        }
    }

    public IReadOnlyCollection<Skill> AvailableSkills => _skills.Values;

    public Skill? GetSkill(string name) =>
        string.IsNullOrWhiteSpace(name) ? null : (_skills.TryGetValue(name.Trim(), out var skill) ? skill : null);

    public string LoadSkillContent(string name)
    {
        var skill = GetSkill(name);
        if (skill == null)
        {
            var available = _skills.Count > 0 ? string.Join(", ", _skills.Keys) : "(none)";
            return $"Error: Skill '{name}' not found. Available skills: {available}";
        }
        try { return File.ReadAllText(skill.FilePath, Encoding.UTF8); }
        catch (Exception ex) { return $"Error reading skill '{name}': {ex.Message}"; }
    }

    public string FormatIndex()
    {
        if (_skills.Count == 0) return "(No skills available)";
        var sb = new StringBuilder();
        foreach (var skill in _skills.Values)
            sb.AppendLine($"- {skill.Name}: {skill.Description}");
        return sb.ToString().TrimEnd();
    }

    private static Skill? ParseSkill(string filePath, string? fallbackName = null)
    {
        try
        {
            var name = fallbackName ?? Path.GetFileNameWithoutExtension(filePath);
            var description = string.Empty;
            var lines = File.ReadAllLines(filePath);
            var inFrontmatter = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (i == 0 && line == "---") { inFrontmatter = true; continue; }
                if (inFrontmatter)
                {
                    if (line == "---") { inFrontmatter = false; continue; }
                    if (line.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["name:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(val)) name = val;
                    }
                    else if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["description:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrEmpty(val)) description = val;
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(description))
                    {
                        if (line.StartsWith('#'))
                        {
                            var heading = line.TrimStart('#').Trim();
                            if (!string.IsNullOrEmpty(heading)) description = heading;
                        }
                        else if (!string.IsNullOrEmpty(line))
                            description = line;
                    }
                    if (!string.IsNullOrEmpty(description)) break;
                }
            }
            if (string.IsNullOrEmpty(description)) description = $"Skill for {name}";
            return new Skill(name, description, Path.GetFullPath(filePath));
        }
        catch { return null; }
    }
}
