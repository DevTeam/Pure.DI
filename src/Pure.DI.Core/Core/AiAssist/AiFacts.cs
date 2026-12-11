// ReSharper disable NotAccessedPositionalProperty.Global
// The records are read by the exporter that renders them, so a property that looks unread here is
// read one layer above; keeping them as separate types is what stops the graph walk from depending
// on the format assembly.
namespace Pure.DI.Core.AiAssist;

using Models;

/// <summary>One entry point of a composition, with the members a consumer can ask for.</summary>
sealed class AiRoot(string name, string type, bool isPublic, int args)
{
    public string Name { get; } = name;

    public string Type { get; } = type;

    public bool IsPublic { get; } = isPublic;

    public int Args { get; } = args;
}

/// <summary>One binding of a composition: the contracts it answers and what it creates.</summary>
sealed class AiBinding(int id, IReadOnlyCollection<string> contracts, string? tag, string lifetime, string implementation, string source)
{
    public int Id { get; } = id;

    public IReadOnlyCollection<string> Contracts { get; } = contracts;

    public string? Tag { get; } = tag;

    public string Lifetime { get; } = lifetime;

    public string Implementation { get; } = implementation;

    public string Source { get; } = source;
}

/// <summary>One injection: what a consumer asks for and what the container supplies.</summary>
sealed class AiEdge(string consumer, string injection, string? tag, string dependency, int? position)
{
    public string Consumer { get; } = consumer;

    public string Injection { get; } = injection;

    public string? Tag { get; } = tag;

    public string Dependency { get; } = dependency;

    public int? Position { get; } = position;
}

/// <summary>A diagnostic the generator reported while building the compositions.</summary>
sealed class AiDiagnostic(string id, string message)
{
    public string Id { get; } = id;

    public string Message { get; } = message;
}

/// <summary>The facts of one composition, as plain data.</summary>
sealed class AiComposition(string name)
{
    public string Name { get; } = name;

    public List<AiRoot> Roots { get; } = [];

    public List<AiBinding> Bindings { get; } = [];

    public List<AiEdge> Edges { get; } = [];
}

/// <summary>Everything a writer needs to render a facts file, already independent of Roslyn.</summary>
sealed class AiFactsPayload(
    string generatorVersion,
    string assembly,
    IReadOnlyList<AiComposition> compositions,
    IReadOnlyList<AiDiagnostic> diagnostics)
{
    public string GeneratorVersion { get; } = generatorVersion;

    public string Assembly { get; } = assembly;

    public IReadOnlyList<AiComposition> Compositions { get; } = compositions;

    public IReadOnlyList<AiDiagnostic> Diagnostics { get; } = diagnostics;
}

/// <summary>
/// Collects the facts of every composition of one generation run. It is the only place that knows how
/// a <see cref="CompositionCode"/> maps to a root, a binding or an edge, and it deliberately knows
/// nothing about the file format: a sink renders what this class gathered.
/// </summary>
sealed class AiFactsCollector(IInformation information)
    : IObserver<LogEntry>
{
    private readonly List<AiComposition> _compositions = [];

    private readonly List<AiDiagnostic> _diagnostics = [];

    /// <summary>
    /// Clears what an earlier run gathered. The generator may be reused for several compilations in one
    /// process, and facts of two compilations in one file would describe neither of them.
    /// </summary>
    public void Reset()
    {
        _compositions.Clear();
        _diagnostics.Clear();
        Assembly = string.Empty;
    }

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)
        .WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public string Assembly { get; private set; } = string.Empty;

    public string GeneratorVersion => information.Version;

    /// <summary>True when a run described no composition at all, so nothing about the graph is known.</summary>
    public bool IsEmpty => _compositions.Count == 0;

    /// <summary>Keeps a diagnostic the generator reported while building a composition.</summary>
    public void OnNext(LogEntry value) =>
        AddDiagnostic(value);

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    /// <summary>Keeps a diagnostic the generator reported while building a composition.</summary>
    public void AddDiagnostic(in LogEntry entry)
    {
        // A message without an id is a note about the toolchain rather than a statement about the
        // graph, and an information message is not a fact a reader of the composition needs.
        if (entry.Id is not { Length: > 0 } id || entry.Severity < DiagnosticSeverity.Warning)
        {
            return;
        }

        _diagnostics.Add(new AiDiagnostic(id, entry.Message));
    }

    /// <summary>Gathers the facts of one composition.</summary>
    public void Collect(CompositionCode composition)
    {
        var setup = composition.Setup;
        Assembly = setup.SemanticModel.Compilation.AssemblyName ?? string.Empty;

        var facts = new AiComposition(setup.Name.FullName);
        var graph = composition.Source.Graph;

        // The roots of the graph carry the anonymous ones too, and a consumer that asks by name only
        // sees the public ones; the flag says which is which, so both are worth reporting.
        var roots = composition.Source.Roots.IsDefaultOrEmpty ? composition.PublicRoots : composition.Source.Roots;
        foreach (var root in roots)
        {
            facts.Roots.Add(new AiRoot(
                root.IsPublic ? root.Name : string.Empty,
                TypeName(root.Injection.Type),
                root.IsPublic,
                root.RootArgs.Length));
        }

        // A node is listed once per binding, however many paths reach it: the facts describe the
        // container, not the number of places a consumer happens to ask for an instance.
        var bindings = new HashSet<int>();
        foreach (var node in graph.Vertices)
        {
            if (!bindings.Add(node.BindingId))
            {
                continue;
            }

            facts.Bindings.Add(new AiBinding(
                node.BindingId,
                Contracts(node),
                BindingTag(node),
                node.Lifetime.ToString(),
                TypeName(node.Type),
                SourceOf(node)));
        }

        foreach (var edge in graph.Edges)
        {
            facts.Edges.Add(new AiEdge(
                TypeName(edge.Source.Type),
                TypeName(edge.Injection.Type),
                TagOf(edge.Injection.Tag),
                TypeName(edge.Target.Type),
                edge.Position));
        }

        _compositions.Add(facts);
    }

    /// <summary>The payload of one run, in the order the compositions were generated.</summary>
    public AiFactsPayload ToPayload() =>
        new(GeneratorVersion, Assembly, _compositions, _diagnostics);

    private List<string> Contracts(DependencyNode node)
    {
        var contracts = new List<string>();
        foreach (var contract in node.Binding.Contracts)
        {
            if (contract.ContractType is {} type)
            {
                contracts.Add(TypeName(type));
            }
        }

        contracts.Sort(StringComparer.Ordinal);
        return contracts;
    }

    /// <summary>
    /// The name of a type as a reader of the facts sees it: the namespaces are kept, the
    /// <c>global::</c> prefix is not, and a nullable reference type keeps its <c>?</c>. The generator
    /// prints a type this way in the comments of the generated code, so a reader matches the facts
    /// with the code by the same spelling.
    /// </summary>
    private static string TypeName(ITypeSymbol type)
    {
        var name = type.ToDisplayString(TypeFormat);
        return name.StartsWith(Names.GlobalNamespacePrefix, StringComparison.Ordinal)
            ? name.Substring(Names.GlobalNamespacePrefix.Length)
            : name;
    }

    private static string SourceOf(DependencyNode node) =>
        node.Arg is not null ? "argument"
        : node.Factory is not null ? "factory"
        : node.Implementation is not null ? "constructor"
        : "implementation";

    /// <summary>The tag of the binding itself, which is the first tag the binding was declared with.</summary>
    private static string? BindingTag(DependencyNode node) =>
        node.Binding.Tags.IsDefaultOrEmpty ? null : TagOf(node.Binding.Tags[0].Value);

    /// <summary>
    /// The tag as a reader sees it. A tag declared on injection sites is not a tag of a binding, so it
    /// is reported as no tag at all rather than as the object the generator uses internally.
    /// </summary>
    private static string? TagOf(object? tag) =>
        tag switch
        {
            null => null,
            string text => text,
            MdTagOnSites => null,
            _ => tag.ToString()
        };
}

/// <summary>
/// The destination of the collected facts. The exporter decides what the facts are and where they go;
/// a sink decides only how they reach the disk, so the graph walk and the choice of a path can be
/// checked without the format assembly, which is the only thing that knows the file layout.
/// </summary>
interface IAiFactsSink
{
    /// <summary>Writes the facts of one generation run. One project keeps one facts file.</summary>
    void Write(string path, AiFactsPayload payload);
}

/// <summary>
/// Writes the facts of the compositions of one generation run. The class owns two decisions the format
/// must not make: whether to write at all and which directory the file goes to.
/// </summary>
sealed class AiFactsExporter(
    IAiFactsSink sink,
    IGlobalProperties globalProperties,
    IObserver<LogEntry> logObserver)
{
    /// <summary>
    /// Writes the facts that <paramref name="collector"/> gathered. A failure of the file system never
    /// fails the compilation: the facts are a convenience, the generated code is the product.
    /// </summary>
    public void Export(IReadOnlyCollection<CompositionCode> compositions, AiFactsCollector collector)
    {
        // The hint belongs to a setup, not to a project, so a run exports when at least one of the
        // compositions asked for the facts. Nothing is written and nothing is deleted otherwise: a
        // file left by an earlier build with the hint on stays as it was.
        if (!IsRequested(compositions))
        {
            return;
        }

        var directory = Directory(compositions);
        if (directory.Length == 0)
        {
            return;
        }

        try
        {
            collector.Reset();
            foreach (var composition in compositions)
            {
                collector.Collect(composition);
            }

            sink.Write(Path.Combine(directory, Const.AiAssistFactsFileName), collector.ToPayload());
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            // A locked or read-only directory is not a defect of the composition, so the message is
            // informational and names the directory, which is what makes a wrong path discoverable.
            logObserver.OnNext(new LogEntry
            {
                Message = $"Unable to write the AI facts to \"{directory}\": {exception.Message}",
                Severity = DiagnosticSeverity.Info
            });
        }
    }

    private static bool IsRequested(IReadOnlyCollection<CompositionCode> compositions)
    {
        foreach (var composition in compositions)
        {
            if (composition.Hints.IsAiAssistEnabled)
            {
                return true;
            }
        }

        return false;
    }

    private string Directory(IReadOnlyCollection<CompositionCode> compositions)
    {
        if (globalProperties.TryGetAiAssistFactsPath(out var configured))
        {
            return configured;
        }

        return DefaultDirectory(compositions);
    }

    /// <summary>
    /// The directory the facts go to when the build did not name one: <c>obj/ai</c> next to the file
    /// that declares the setup. A source generator knows the directory of a source file and nothing
    /// about the intermediate output of the project, so the source is the only anchor it has.
    /// </summary>
    private static string DefaultDirectory(IReadOnlyCollection<CompositionCode> compositions)
    {
        foreach (var composition in compositions)
        {
            var path = composition.Setup.Source.SyntaxTree.FilePath;
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            var fileDirectory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(fileDirectory))
            {
                return Path.Combine(fileDirectory!, Const.AiAssistFactsDirectory);
            }
        }

        return string.Empty;
    }
}
