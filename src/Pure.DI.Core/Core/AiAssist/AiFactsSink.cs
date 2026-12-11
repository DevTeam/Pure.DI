namespace Pure.DI.Core.AiAssist;

using AI.Assist.Abstractions;

/// <summary>
/// Renders the collected facts with the writer of the format assembly and writes them through it. The
/// writer owns the line order, the fingerprint and the atomic replacement, so the generator never
/// repeats a rule of the format and two writers of the same facts produce the same bytes.
/// </summary>
sealed class AiFactsSink(INdJson ndJson, IHashing hashing) : IAiFactsSink
{
    private readonly DiFactsWriter _writer = new(ndJson, hashing);

    public void Write(string path, AiFactsPayload payload) =>
        _writer.Write(path, Convert(payload));

    /// <summary>
    /// The payload as the records of the format. A list of the format keeps its own order, and the
    /// writer sorts the lines, so the order of the graph never reaches the file.
    /// </summary>
    private static DiFacts Convert(AiFactsPayload payload)
    {
        var facts = new DiFacts
        {
            GeneratorVersion = payload.GeneratorVersion,
            Assembly = payload.Assembly
        };

        foreach (var composition in payload.Compositions)
        {
            facts.Setups.Add(new DiSetup { Composition = composition.Name });

            foreach (var root in composition.Roots)
            {
                facts.Roots.Add(new DiRoot
                {
                    Composition = composition.Name,
                    Name = root.Name,
                    Type = root.Type,
                    IsPublic = root.IsPublic,
                    Args = root.Args
                });
            }

            foreach (var binding in composition.Bindings)
            {
                facts.Bindings.Add(new DiBinding
                {
                    Composition = composition.Name,
                    Id = binding.Id,
                    Contracts = ToArray(binding.Contracts),
                    Tag = binding.Tag,
                    Lifetime = binding.Lifetime,
                    Implementation = binding.Implementation,
                    Source = binding.Source
                });
            }

            foreach (var edge in composition.Edges)
            {
                facts.Edges.Add(new DiEdge
                {
                    Composition = composition.Name,
                    Consumer = edge.Consumer,
                    Injection = edge.Injection,
                    Tag = edge.Tag,
                    Dependency = edge.Dependency,
                    Position = edge.Position
                });
            }
        }

        foreach (var diagnostic in payload.Diagnostics)
        {
            facts.Diagnostics.Add(new DiDiagnostic
            {
                // A diagnostic is reported before any composition is built, so it cannot name one.
                // The first composition is the best answer available, and an empty name would make
                // the record look like it belongs to nothing.
                Composition = payload.Compositions.Count > 0 ? payload.Compositions[0].Name : string.Empty,
                Id = diagnostic.Id,
                Message = diagnostic.Message
            });
        }

        return facts;
    }

    private static string[] ToArray(IReadOnlyCollection<string> values)
    {
        var result = new string[values.Count];
        var index = 0;
        foreach (var value in values)
        {
            result[index++] = value;
        }

        return result;
    }
}
