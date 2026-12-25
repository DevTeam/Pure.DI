namespace Build.Core;

/// <summary>
/// Checks that the copies of the agent guidance in the project templates match the reference
/// files in <c>agent-context</c>, so that a change of the skill or its references is not
/// forgotten in a template.
/// </summary>
class AgentGuidanceCheck(Env env)
{
    public const string ContextDirectoryName = "agent-context";

    private const string SkillsDirectoryName = "skills";

    private static readonly string[] TemplateDirectories =
    [
        Path.Combine("src", "Pure.DI.Templates", "Templates", "Pure.DI.Template.ClassLibrary"),
        Path.Combine("src", "Pure.DI.Templates", "Templates", "Pure.DI.Template.ConsoleApp")
    ];

    public void EnsureSynchronized()
    {
        var warnings = new List<string>();
        var mismatches = FindMismatches(warnings);
        foreach (var warning in warnings)
        {
            Warning(warning);
        }

        if (mismatches.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"The agent guidance copies in the templates are out of sync with {ContextDirectoryName} ({mismatches.Count}):{Environment.NewLine}{string.Join(Environment.NewLine, mismatches)}");
    }

    // Compares every reference file with its copies in the templates and returns every mismatch,
    // so that a single run reports all files that have to be updated. Files in the template skill
    // directories that are absent in the reference are reported as warnings, because templates may
    // carry additional files of their own.
    public IReadOnlyList<string> FindMismatches(IList<string>? warnings = null)
    {
        var solutionDirectory = env.GetPath(PathType.SolutionDirectory);
        var contextRoot = Path.Combine(solutionDirectory, ContextDirectoryName);
        if (!Directory.Exists(contextRoot))
        {
            return [$"The reference agent guidance directory was not found: {contextRoot}."];
        }

        var sourceFiles = Directory.EnumerateFiles(contextRoot, "*", SearchOption.AllDirectories)
            .OrderBy(i => i, StringComparer.Ordinal)
            .ToList();
        if (sourceFiles.Count == 0)
        {
            return [$"The reference agent guidance directory is empty: {contextRoot}."];
        }

        var mismatches = new List<string>();
        foreach (var templateDirectory in TemplateDirectories)
        {
            var template = Path.Combine(solutionDirectory, templateDirectory);
            if (!Directory.Exists(template))
            {
                mismatches.Add($"The template directory was not found: {template}.");
                continue;
            }

            foreach (var source in sourceFiles)
            {
                var relative = Path.GetRelativePath(contextRoot, source);
                foreach (var target in GetTargets(template, relative))
                {
                    if (!File.Exists(target))
                    {
                        mismatches.Add($"missing: {target} (copy it from {source})");
                        continue;
                    }

                    if (!File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                    {
                        mismatches.Add($"out of sync: {target} (copy it from {source})");
                    }
                }
            }

            if (warnings is not null)
            {
                FindExtraSkills(contextRoot, template, warnings);
            }
        }

        return mismatches;
    }

    private static IEnumerable<string> GetTargets(string template, string relative)
    {
        if (relative.StartsWith($"{SkillsDirectoryName}{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            yield return Path.Combine(template, ".agents", relative);
            yield return Path.Combine(template, ".claude", relative);
            yield break;
        }

        yield return Path.Combine(template, relative);
    }

    private static void FindExtraSkills(string contextRoot, string template, IList<string> warnings)
    {
        var referenceSkills = Path.Combine(contextRoot, SkillsDirectoryName);
        foreach (var agentDirectory in new[] { ".agents", ".claude" })
        {
            var skillsDirectory = Path.Combine(template, agentDirectory, SkillsDirectoryName);
            if (!Directory.Exists(skillsDirectory))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(skillsDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(skillsDirectory, file);
                if (!File.Exists(Path.Combine(referenceSkills, relative)))
                {
                    warnings.Add($"The template skill file is absent in {ContextDirectoryName}: {file}.");
                }
            }
        }
    }
}
