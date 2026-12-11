// ReSharper disable ClassNeverInstantiated.Global

namespace Pure.DI.Core;

using System.Globalization;
using AiAssist;

sealed class CodeGenerator(
    IProfiler profiler,
    IExceptionHandler exceptionHandler,
    IObserversRegistry observersRegistry,
    IObserver<LogEntry> logObserver,
    IBuilder<IEnumerable<SyntaxUpdate>, IEnumerable<MdSetup>> metadataBuilder,
    Func<IBuilder<MdSetup, CompositionCode?>> codeBuilderFactory,
    IBuilder<TagContext, IEnumerable<TagCode>> tagClassBuildr,
    ISources sources,
    IGlobalProperties globalProperties,
    CancellationToken cancellationToken)
    : IBuilder<IEnumerable<SyntaxUpdate>, Unit>
{
    // The collector and the exporter are part of the generator itself rather than of its composition:
    // they depend on nothing the graph provides, and adding them to DI.Setup would make the generator
    // describe its own bookkeeping as if it were a service of the container.
    private readonly AiFactsCollector _aiFacts = new(new Information(typeof(Generator).Assembly));

    private readonly AiFactsExporter _aiFactsExporter = new(
        new AiFactsSink(new AI.Assist.Abstractions.NdJson(), new AI.Assist.Abstractions.Hashing()),
        globalProperties,
        logObserver);

    public Unit Build(IEnumerable<SyntaxUpdate> updates)
    {
        profiler.Profile();
        var culture = globalProperties.Culture;
        CultureInfo? currentCulture = null;
        if (culture is not null)
        {
            currentCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = culture;
        }

        try
        {
            using var logObserverToken = observersRegistry.Register(logObserver);
            try
            {
                // The facts report the diagnostics of the compositions they describe, so the collector
                // listens during the run and the file is written once the run is over.
                using var aiFactsObserverToken = observersRegistry.Register<LogEntry>(_aiFacts);
                exceptionHandler.SafeRun(updates, ProcessUpdates);
            }
            finally
            {
                logObserver.OnCompleted();
            }
        }
        finally
        {
            if (currentCulture is not null)
            {
                CultureInfo.CurrentUICulture = currentCulture;
            }
        }

        return Unit.Shared;
    }

    private Unit ProcessUpdates(IEnumerable<SyntaxUpdate> updates)
    {
        var compositions = new List<CompositionCode>();
        foreach (var setup in metadataBuilder.Build(updates))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (exceptionHandler.SafeRun(setup, BuildCode) is {} composition)
            {
                compositions.Add(composition);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        exceptionHandler.SafeRun(new TagContext(compositions), BuildSmartTags);

        // The facts describe what the generator did, so they are written once per run and only when
        // the hint asked for them. A failure here never fails the compilation.
        exceptionHandler.SafeRun(compositions, ExportAiFacts);
        return Unit.Shared;
    }

    private Unit ExportAiFacts(List<CompositionCode> compositions)
    {
        _aiFactsExporter.Export(compositions, _aiFacts);
        return Unit.Shared;
    }

    private Unit BuildSmartTags(TagContext tagContext)
    {
        foreach (var tagCode in tagClassBuildr.Build(tagContext))
        {
            using var rent = tagCode.Code.SaveToArray(Encoding.UTF8, out var buffer, out var size);
            sources.AddSource($"{Names.GeneratorName}.Components.Api.{tagCode.ClassName}{Names.CodeFileSuffix}", SourceText.From(buffer, size, Encoding.UTF8, SourceHashAlgorithm.Sha1, false, true));
        }

        return Unit.Shared;
    }

    private CompositionCode? BuildCode(MdSetup setup) =>
        codeBuilderFactory().Build(setup);
}