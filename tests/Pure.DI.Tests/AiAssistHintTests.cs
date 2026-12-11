namespace Pure.DI.Tests;

using Core;
using Core.Code;
using Microsoft.CodeAnalysis;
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

    private static GlobalProperties Options(string key, string? value)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (value is not null)
        {
            values[key] = value;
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
