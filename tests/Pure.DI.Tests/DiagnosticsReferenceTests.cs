namespace Pure.DI.Tests;

using System.Reflection;
using System.Text.RegularExpressions;
using Core;

/// <summary>
/// Checks that the diagnostics reference in DIAGNOSTICS.md stays consistent with the diagnostic IDs
/// declared in LogId and that every readme page it links to exists.
/// </summary>
public partial class DiagnosticsReferenceTests
{
    private static readonly Regex DiagnosticHeadingRegex = DiagnosticHeading();
    private static readonly Regex LinkRegex = Link();

    [GeneratedRegex(@"^###\s+(DI[EWI]\d{3})\s*$", RegexOptions.Multiline)]
    private static partial Regex DiagnosticHeading();

    [GeneratedRegex(@"\]\(([^)]+)\)")]
    private static partial Regex Link();

    [Fact]
    public void ShouldDocumentEveryDiagnosticId()
    {
        // Given
        var declaredIds = GetDeclaredDiagnosticIds();
        declaredIds.ShouldNotBeEmpty("LogId declares no diagnostic IDs.");

        // When
        var documentedIds = GetDocumentedDiagnosticIds();

        // Then
        var missingIds = declaredIds.Except(documentedIds).OrderBy(id => id, StringComparer.Ordinal).ToList();
        missingIds.ShouldBeEmpty($"DIAGNOSTICS.md is missing diagnostic IDs: {string.Join(", ", missingIds)}");
    }

    [Fact]
    public void ShouldNotDocumentUnknownDiagnosticIds()
    {
        // Given
        var declaredIds = GetDeclaredDiagnosticIds();

        // When
        var documentedIds = GetDocumentedDiagnosticIds();

        // Then
        var extraIds = documentedIds.Except(declaredIds).OrderBy(id => id, StringComparer.Ordinal).ToList();
        extraIds.ShouldBeEmpty($"DIAGNOSTICS.md contains diagnostic IDs absent in LogId: {string.Join(", ", extraIds)}");
    }

    [Fact]
    public void ShouldNotHaveDuplicateDiagnosticHeadings()
    {
        // Given

        // When
        var headings = DiagnosticHeadingRegex.Matches(ReadDiagnosticsReference()).Select(match => match.Groups[1].Value).ToList();

        // Then
        var duplicates = headings.GroupBy(id => id, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).OrderBy(id => id, StringComparer.Ordinal).ToList();
        duplicates.ShouldBeEmpty($"DIAGNOSTICS.md contains duplicate diagnostic headings: {string.Join(", ", duplicates)}");
    }

    [Fact]
    public void ShouldLinkOnlyToExistingReadmePages()
    {
        // Given
        var solutionDirectory = GetSolutionDirectory();
        var document = ReadDiagnosticsReference();

        // When
        var missingPages = new List<string>();
        foreach (Match match in LinkRegex.Matches(document))
        {
            var target = match.Groups[1].Value.Trim();
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith('#'))
            {
                continue;
            }

            var anchorIndex = target.IndexOf('#');
            var path = anchorIndex >= 0 ? target[..anchorIndex] : target;
            path = path.Replace('/', Path.DirectorySeparatorChar);
            if (!path.StartsWith("readme" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            if (!File.Exists(Path.Combine(solutionDirectory, path)))
            {
                missingPages.Add(target);
            }
        }

        // Then
        missingPages.Distinct(StringComparer.Ordinal).OrderBy(link => link, StringComparer.Ordinal).ShouldBeEmpty(
            $"DIAGNOSTICS.md links to pages that do not exist: {string.Join(", ", missingPages.Distinct(StringComparer.Ordinal).OrderBy(link => link, StringComparer.Ordinal))}");
    }

    private static HashSet<string> GetDeclaredDiagnosticIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in typeof(LogId).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            if (!field.IsLiteral || field.FieldType != typeof(string))
            {
                continue;
            }

            if (field.GetRawConstantValue() is string id && DiagnosticHeadingRegex.IsMatch($"### {id}"))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static HashSet<string> GetDocumentedDiagnosticIds() =>
        DiagnosticHeadingRegex.Matches(ReadDiagnosticsReference())
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    private static string ReadDiagnosticsReference() =>
        File.ReadAllText(Path.Combine(GetSolutionDirectory(), "DIAGNOSTICS.md"));

    private static string GetSolutionDirectory()
    {
        var path = AppContext.BaseDirectory;
        while (path is not null && !File.Exists(Path.Combine(path, "Pure.DI.slnx")))
        {
            path = Path.GetDirectoryName(path);
        }

        return path ?? throw new InvalidOperationException("Cannot find the solution directory containing Pure.DI.slnx.");
    }
}
