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
sealed class AiFactsCollector(
    ITypeResolver typeResolver,
    IFastBuilder<ContractsBuildContext, ISet<Injection>> contractsBuilder,
    IInformation information)
{
    private readonly List<AiComposition> _compositions = [];

    private readonly List<AiDiagnostic> _diagnostics = [];

    public string Assembly { get; private set; } = string.Empty;

    public string GeneratorVersion => information.Version;

    /// <summary>True when a run described no composition at all, so nothing about the graph is known.</summary>
    public bool IsEmpty => _compositions.Count == 0;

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
                TypeName(setup, root.Injection.Type),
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
                Contracts(setup, node),
                BindingTag(node),
                node.Lifetime.ToString(),
                TypeName(setup, node.Type),
                SourceOf(node)));
        }

        foreach (var edge in graph.Edges)
        {
            facts.Edges.Add(new AiEdge(
                TypeName(setup, edge.Source.Type),
                TypeName(setup, edge.Injection.Type),
                TagOf(edge.Injection.Tag),
                TypeName(setup, edge.Target.Type),
                edge.Position));
        }

        _compositions.Add(facts);
    }

    /// <summary>The payload of one run, in the order the compositions were generated.</summary>
    public AiFactsPayload ToPayload() =>
        new(GeneratorVersion, Assembly, _compositions, _diagnostics);

    private List<string> Contracts(MdSetup setup, DependencyNode node)
    {
        var contracts = new List<string>();
        foreach (var contract in contractsBuilder.Build(new ContractsBuildContext(node.Binding, MdTag.ContextTag, null)))
        {
            contracts.Add(TypeName(setup, contract.Type));
        }

        contracts.Sort(StringComparer.Ordinal);
        return contracts;
    }

    private string TypeName(MdSetup setup, ITypeSymbol type)
    {
        var name = typeResolver.Resolve(setup, type).Name;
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
    ILogger logger)
{
    /// <summary>
    /// Writes the facts that <paramref name="collector"/> gathered. A failure of the file system never
    /// fails the compilation: the facts are a convenience, the generated code is the product.
    /// </summary>
    public void Export(AiFactsCollector collector, IReadOnlyList<CompositionCode> compositions)
    {
        var directory = Directory(collector, compositions);
        if (directory.Length == 0)
        {
            return;
        }

        try
        {
            sink.Write(Path.Combine(directory, Const.AiAssistFactsFileName), collector.ToPayload());
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            // A locked or read-only directory is not a defect of the composition, so the message is
            // informational and names the directory, which is what makes a wrong path discoverable.
            logger.Log(new LogEntry
            {
                Message = $"Unable to write the AI facts to \"{directory}\": {exception.Message}",
                Severity = DiagnosticSeverity.Info
            });
        }
    }

    private string Directory(AiFactsCollector collector, IReadOnlyList<CompositionCode> compositions)
    {
        if (globalProperties.TryGetAiAssistFactsPath(out var configured))
        {
            return configured;
        }

        // Nothing was configured, so a project without a composition would need a guess: writing
        // nothing is the honest answer, because no source file names a directory to write next to.
        if (collector.IsEmpty)
        {
            return string.Empty;
        }

        return DefaultDirectory(compositions);
    }

    /// <summary>
    /// The directory the facts go to when the build did not name one: <c>obj/ai</c> next to the file
    /// that declares the setup. A source generator knows the directory of a source file and nothing
    /// about the intermediate output of the project, so the source is the only anchor it has.
    /// </summary>
    private static string DefaultDirectory(IReadOnlyList<CompositionCode> compositions)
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
