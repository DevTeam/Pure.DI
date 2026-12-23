namespace Pure.DI.Tests;

using Core;
using Core.Code;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Moq;

public class AiAssistHintTests
{
    [Fact]
    public void ShouldBeOffByDefault()
    {
        // Given
        var hints = new Hints();

        // When
        var isEnabled = hints.IsAiAssistEnabled;

        // Then
        isEnabled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("On", true)]
    [InlineData("on", true)]
    [InlineData("Off", false)]
    [InlineData("", false)]
    public void ShouldReadTheHintValue(string value, bool expectedResult)
    {
        // Given
        var hints = new Hints();
        hints.GetOrAdd(Hint.AiAssist, _ => new LinkedList<string>()).AddLast(value);

        // When
        var isEnabled = hints.IsAiAssistEnabled;

        // Then
        isEnabled.ShouldBe(expectedResult);
    }

    /// <summary>
    /// The hints of a setup may also be written in a comment, and that reader builds its expression
    /// from the names of the enum. A new hint therefore has to be accepted there too, otherwise the
    /// same setting would work through the API and be silently ignored in a comment.
    /// </summary>
    [Fact]
    public void ShouldReadTheHintFromAComment()
    {
        // Given
        var comments = new Comments();
        var source = new[] { "AiAssist = On" };

        // When
        var hints = comments.GetHints(source);

        // Then
        hints.IsAiAssistEnabled.ShouldBeTrue();
    }

    [Fact]
    public void ShouldKeepTheHintOutOfTheDocumentation()
    {
        // Given
        var comments = new Comments();
        var source = new[] { "AiAssist = On", "A composition of the application." };

        // When
        var text = comments.FilterHints(source).ToList();

        // Then
        text.ShouldBe(["A composition of the application."]);
    }

    [Fact]
    public void ShouldReadTheFactsPathOfTheProject()
    {
        // Given
        var options = Options(Const.AiAssistFactsPathProperty, "c:/facts");

        // When
        var isSet = options.TryGetAiAssistFactsPath(out var path);

        // Then
        isSet.ShouldBeTrue();
        path.ShouldBe("c:/facts");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ShouldReportNoFactsPathWhenThePropertyIsAbsent(string? value)
    {
        // Given
        var options = Options(Const.AiAssistFactsPathProperty, value);

        // When
        var isSet = options.TryGetAiAssistFactsPath(out var path);

        // Then
        isSet.ShouldBeFalse();
        path.ShouldBeEmpty();
    }

    /// <summary>
    /// Without the AI tool the path is derived from the project: the intermediate output directory,
    /// then <c>ai</c>, then the project name, which is the second place the reader looks in.
    /// </summary>
    [Fact]
    public void ShouldDeriveTheFactsPathFromTheProject()
    {
        // Given
        var options = Options(
            (Const.ProjectDirProperty, "d:/repo/src/App/"),
            (Const.IntermediateOutputPathProperty, "obj/Debug/net9.0/"),
            (Const.ProjectNameProperty, "App"));

        // When
        var isSet = options.TryGetAiAssistFallbackPath(out var path);

        // Then
        isSet.ShouldBeTrue();
        path.Replace('\\', '/').ShouldBe("d:/repo/src/App/obj/Debug/net9.0/ai/App/di.ndjson");
    }

    /// <summary>
    /// A project built for several frameworks compiles the facts of each framework separately, so the
    /// derived path has to name the framework. Without it every framework wrote the same
    /// <c>di.ndjson</c> and the last build won, which made the graph a reader saw depend on the order
    /// the frameworks finished in.
    /// </summary>
    [Fact]
    public void ShouldDeriveTheFactsPathPerFramework()
    {
        // Given
        var options = Options(
            (Const.ProjectDirProperty, "d:/repo/src/App/"),
            (Const.IntermediateOutputPathProperty, "obj/"),
            (Const.ProjectNameProperty, "App"),
            (Const.TargetFrameworkProperty, "net8.0"));

        // When
        var isSet = options.TryGetAiAssistFallbackPath(out var path);

        // Then
        isSet.ShouldBeTrue();
        path.Replace('\\', '/').ShouldBe("d:/repo/src/App/obj/ai/App/net8.0/di.ndjson");
    }

    [Fact]
    public void ShouldUseAnAbsoluteIntermediatePathAsIs()
    {
        // Given
        // A rooted path with a leading separator is rooted on Windows and on Unix alike, while a drive
        // letter like d:/ is rooted only on Windows and would make the test fail on a Linux runner.
        var options = Options(
            (Const.ProjectDirProperty, "d:/repo/src/App/"),
            (Const.IntermediateOutputPathProperty, "/build/artifacts/obj/App/"),
            (Const.ProjectNameProperty, "App"));

        // When
        var isSet = options.TryGetAiAssistFallbackPath(out var path);

        // Then
        isSet.ShouldBeTrue();
        path.Replace('\\', '/').ShouldBe("/build/artifacts/obj/App/ai/App/di.ndjson");
    }

    [Theory]
    [InlineData(Const.ProjectDirProperty)]
    [InlineData(Const.IntermediateOutputPathProperty)]
    [InlineData(Const.ProjectNameProperty)]
    public void ShouldNotGuessTheFactsPathWhenAPropertyIsMissing(string missing)
    {
        // Given
        var pairs = new List<(string, string)>
        {
            (Const.ProjectDirProperty, "d:/repo/src/App/"),
            (Const.IntermediateOutputPathProperty, "obj/"),
            (Const.ProjectNameProperty, "App")
        };
        pairs.RemoveAll(i => i.Item1 == missing);
        var options = Options([..pairs]);

        // When
        var isSet = options.TryGetAiAssistFallbackPath(out var path);

        // Then
        isSet.ShouldBeFalse();
        path.ShouldBeEmpty();
    }

    private static GlobalProperties Options(string key, string? value) =>
        Options(value is null ? [] : [(key, value)]);

    private static GlobalProperties Options(params (string Key, string? Value)[] pairs)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            if (value is not null)
            {
                values[key] = value;
            }
        }

        var globalOptions = new Mock<AnalyzerConfigOptions>();
        string? found;
        globalOptions
            .Setup(i => i.TryGetValue(It.IsAny<string>(), out found))
            .Returns((string name, out string? result) => {
                var success = values.TryGetValue(name, out var stored);
                result = stored;
                return success;
            });

        var provider = new Mock<AnalyzerConfigOptionsProvider>();
        provider.Setup(i => i.GlobalOptions).Returns(globalOptions.Object);

        var generatorOptions = new Mock<IGeneratorOptions>();
        generatorOptions.Setup(i => i.GlobalOptions).Returns(globalOptions.Object);
        generatorOptions.Setup(i => i.ParseOptions).Returns(CSharpParseOptions.Default);

        return new GlobalProperties(generatorOptions.Object);
    }
}
