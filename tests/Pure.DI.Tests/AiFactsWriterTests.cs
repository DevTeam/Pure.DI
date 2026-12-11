namespace Pure.DI.Tests;

using AI.Assist.Abstractions;
using Core;
using Core.AiAssist;

/// <summary>
/// The bytes of the facts file. The file is read by another tool, so a test that only compared the
/// objects the generator holds would miss a broken escape or an unstable order. The strongest check
/// here feeds the text to the reader of the format and renders it back: a difference of a single
/// character shows up as a difference of two strings.
/// </summary>
public class AiFactsWriterTests
{
    [Fact]
    public void ShouldWriteTheMetaLineFirstWithTheNumberOfSetups()
    {
        // Given
        var payload = Payload(Composition("Sample.App.Composition"));

        // When
        var lines = Lines(Render(payload));

        // Then
        lines[0].ShouldContain("\"kind\":\"meta\"");
        lines[0].ShouldContain("\"schema\":1");
        lines[0].ShouldContain("\"generator\":\"Pure.DI\"");
        lines[0].ShouldContain("\"generatorVersion\":\"2.5.11\"");
        lines[0].ShouldContain("\"assembly\":\"Sample\"");
        lines[0].ShouldContain("\"setups\":1");
        lines[0].ShouldContain("\"fingerprint\":\"");
    }

    [Fact]
    public void ShouldWriteOnlyTheMetaLineWhenThereIsNoComposition()
    {
        // Given
        var payload = new AiFactsPayload("2.5.11", "Sample", [], []);

        // When
        var lines = Lines(Render(payload));

        // Then
        lines.Count.ShouldBe(1);
        lines[0].ShouldContain("\"setups\":0");
    }

    /// <summary>
    /// The records of the agreement: an anonymous root, a root with arguments, an untagged and a
    /// tagged binding, two edges and a diagnostic. The test spells the lines out, because a change of
    /// a field name or of the order of the fields is a change of the format.
    /// </summary>
    [Fact]
    public void ShouldWriteTheRecordsOfOneComposition()
    {
        // Given
        var composition = Composition("Sample.App.Composition");
        composition.Roots.Add(new AiRoot("Root", "Sample.IService", true, 0));
        composition.Roots.Add(new AiRoot(string.Empty, "Sample.IAnonymous", false, 0));
        composition.Roots.Add(new AiRoot("Build", "Sample.IService", true, 2));
        composition.Bindings.Add(new AiBinding(1, ["Sample.IService"], null, "Singleton", "Sample.Service", "constructor"));
        composition.Bindings.Add(new AiBinding(2, ["Sample.IDep", "Sample.IService"], "a", "Transient", "Sample.OtherService", "factory"));
        composition.Edges.Add(new AiEdge("Sample.Service", "Sample.IDep", null, "Sample.Dep", 0));
        composition.Edges.Add(new AiEdge("Sample.Service", "Sample.IDep", "a", "Sample.Dep", 1));
        var payload = Payload(composition, new AiDiagnostic("DIE000", "Something is wrong."));

        // When
        var records = Lines(Render(payload)).Skip(1).ToList();

        // Then
        records.Count.ShouldBe(1 + 3 + 2 + 2 + 1);
        records.ShouldContain("{\"kind\":\"setup\",\"composition\":\"Sample.App.Composition\"}");
        records.ShouldContain("{\"kind\":\"root\",\"composition\":\"Sample.App.Composition\",\"name\":\"Root\",\"type\":\"Sample.IService\",\"isPublic\":true,\"args\":0}");
        records.ShouldContain("{\"kind\":\"root\",\"composition\":\"Sample.App.Composition\",\"name\":\"\",\"type\":\"Sample.IAnonymous\",\"isPublic\":false,\"args\":0}");
        records.ShouldContain("{\"kind\":\"root\",\"composition\":\"Sample.App.Composition\",\"name\":\"Build\",\"type\":\"Sample.IService\",\"isPublic\":true,\"args\":2}");
        records.ShouldContain("{\"kind\":\"binding\",\"composition\":\"Sample.App.Composition\",\"id\":1,\"contracts\":[\"Sample.IService\"],\"tag\":null,\"lifetime\":\"Singleton\",\"implementation\":\"Sample.Service\",\"source\":\"constructor\"}");
        records.ShouldContain("{\"kind\":\"binding\",\"composition\":\"Sample.App.Composition\",\"id\":2,\"contracts\":[\"Sample.IDep\",\"Sample.IService\"],\"tag\":\"a\",\"lifetime\":\"Transient\",\"implementation\":\"Sample.OtherService\",\"source\":\"factory\"}");
        records.ShouldContain("{\"kind\":\"edge\",\"composition\":\"Sample.App.Composition\",\"consumer\":\"Sample.Service\",\"injection\":\"Sample.IDep\",\"tag\":null,\"dependency\":\"Sample.Dep\",\"position\":0}");
        records.ShouldContain("{\"kind\":\"edge\",\"composition\":\"Sample.App.Composition\",\"consumer\":\"Sample.Service\",\"injection\":\"Sample.IDep\",\"tag\":\"a\",\"dependency\":\"Sample.Dep\",\"position\":1}");
        records.ShouldContain("{\"kind\":\"diagnostic\",\"composition\":\"Sample.App.Composition\",\"id\":\"DIE000\",\"message\":\"Something is wrong.\"}");
    }

    [Fact]
    public void ShouldOrderTheRecordsByTheWholeLine()
    {
        // Given
        var zeta = Composition("Sample.Zeta");
        zeta.Roots.Add(new AiRoot("Root", "Sample.IService", true, 0));
        var alpha = Composition("Sample.Alpha");
        alpha.Roots.Add(new AiRoot("Root", "Sample.IService", true, 0));

        // When
        var records = Lines(Render(Payload(zeta, alpha))).Skip(1).ToList();

        // Then
        records.ShouldBe(records.OrderBy(i => i, StringComparer.Ordinal).ToList());
        records[0].ShouldBe("{\"kind\":\"root\",\"composition\":\"Sample.Alpha\",\"name\":\"Root\",\"type\":\"Sample.IService\",\"isPublic\":true,\"args\":0}");
    }

    /// <summary>
    /// The reader of the format parses the text and renders it back. The two strings have to be equal
    /// to the character: an escape that differs, a field that the reader does not keep, or an order it
    /// would change all make them differ.
    /// </summary>
    [Fact]
    public void ShouldBeReadBackByTheFormat()
    {
        // Given
        var composition = Composition("Sample.App.Composition");
        composition.Roots.Add(new AiRoot("Root", "Sample.IService", true, 0));
        composition.Bindings.Add(new AiBinding(1, ["Sample.IService"], "a\"b\\c", "Singleton", "Sample.Service", "constructor"));
        composition.Edges.Add(new AiEdge("Sample.Service", "Sample.IDep", "тег", "Sample.Dep", 0));
        var text = Render(Payload(composition, new AiDiagnostic("DIE000", "Сломанное \"правило\"\nвторая строка\tтаб.")));

        // When
        var parsed = new DiFactsWriter(new NdJson(), new Hashing()).Parse(text, "Sample");

        // Then
        parsed.Accepted.ShouldBeTrue(parsed.Reason);
        parsed.Facts.Setups.Count.ShouldBe(1);
        parsed.Facts.Roots.Count.ShouldBe(1);
        parsed.Facts.Bindings.Count.ShouldBe(1);
        parsed.Facts.Edges.Count.ShouldBe(1);
        parsed.Facts.Diagnostics.Count.ShouldBe(1);
        new DiFactsWriter(new NdJson(), new Hashing()).Render(parsed.Facts).ShouldBe(text);
    }

    [Fact]
    public void ShouldHashTheRecordLinesWithoutTheMetaLine()
    {
        // Given
        var payload = Payload(Composition("Sample.App.Composition"));

        // When
        var lines = Lines(Render(payload));
        var fingerprint = new Hashing().Sha256(string.Join("\n", lines.Skip(1)));

        // Then
        lines[0].ShouldContain($"\"fingerprint\":\"{fingerprint}\"");
    }

    [Fact]
    public void ShouldReplaceTheFileWhole()
    {
        // Given
        var path = Files.Path();
        var writer = new AiFactsWriter();
        writer.Write(path, writer.Render(Payload(Composition("Sample.First"))));
        var first = File.ReadAllText(path);

        // When
        writer.Write(path, writer.Render(Payload(Composition("Sample.Second"))));

        // Then
        var second = File.ReadAllText(path);
        second.ShouldNotBe(first);
        second.ShouldContain("Sample.Second");
        second.ShouldNotContain("Sample.First");
    }

    [Fact]
    public void ShouldWriteUtf8WithoutAByteOrderMarkAndWithLfLineBreaks()
    {
        // Given
        var path = Files.Path();
        var writer = new AiFactsWriter();

        // When
        writer.Write(path, writer.Render(Payload(Composition("Sample.App.Composition"))));

        // Then
        var bytes = File.ReadAllBytes(path);
        bytes[0].ShouldBe((byte)'{');
        File.ReadAllText(path).ShouldNotContain("\r");
    }

    /// <summary>
    /// Two runs over the same facts must produce the same bytes: a diff of the file is the whole point
    /// of the format, and an unstable order would make every build a change.
    /// </summary>
    [Fact]
    public void ShouldProduceTheSameBytesForTheSameFacts()
    {
        // Given
        var first = Files.Path();
        var second = Files.Path();
        var writer = new AiFactsWriter();

        // When
        writer.Write(first, writer.Render(Payload(Composition("Sample.App.Composition"))));
        writer.Write(second, writer.Render(Payload(Composition("Sample.App.Composition"))));

        // Then
        File.ReadAllText(first).ShouldBe(File.ReadAllText(second));
    }

    private static string Render(AiFactsPayload payload) => new AiFactsWriter().Render(payload);

    private static AiComposition Composition(string name) => new(name);

    private static AiFactsPayload Payload(params AiComposition[] compositions) =>
        Payload(compositions, []);

    private static AiFactsPayload Payload(AiComposition composition, params AiDiagnostic[] diagnostics) =>
        Payload([composition], diagnostics);

    private static AiFactsPayload Payload(AiComposition[] compositions, AiDiagnostic[] diagnostics) =>
        new("2.5.11", "Sample", compositions, diagnostics);

    private static List<string> Lines(string text) =>
        text.Split('\n').Where(i => i.Length > 0).ToList();

    private static class Files
    {
        public static string Path() =>
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "puredi-ai-facts-" + Guid.NewGuid().ToString("N")[..8],
                Const.AiAssistFactsFileName);
    }
}
