// ReSharper disable StringLiteralTypo
// ReSharper disable HeapView.ObjectAllocation
// ReSharper disable HeapView.ImplicitCapture
// ReSharper disable HeapView.ObjectAllocation.Evident
// ReSharper disable HeapView.DelegateAllocation
// ReSharper disable HeapView.ClosureAllocation
// ReSharper disable HeapView.ObjectAllocation.Possible
// ReSharper disable HeapView.BoxingAllocation

// ReSharper disable UnusedMethodReturnValue.Local
// ReSharper disable UseCollectionExpression
// The helpers stay classic extension methods: the tests are compiled with the Roslyn versions the generator targets,
// and only the newest of them supports extension blocks.
// ReSharper disable ConvertToExtensionBlock
namespace Pure.DI.IntegrationTests;

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.Loader;
using Core;
// ReSharper disable MethodHasAsyncOverload
// ReSharper disable MethodSupportsCancellation
// The helper waits for the generation task instead of awaiting it: the race against the timeout
// must not depend on the token, and a cancellation passes through to the caller.
using Core.Models;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Moq;
using Generator=Generator;

public static partial class TestExtensions
{
    private static readonly AsyncLocal<StringWriter?> OutputWriter = new();

    static TestExtensions()
    {
        var initialOut = Console.Out;
        Console.SetOut(new ThreadSafeConsoleWriter(initialOut));
        var initialError = Console.Error;
        Console.SetError(new ThreadSafeConsoleWriter(initialError));
    }

    private class ThreadSafeConsoleWriter(TextWriter initialOut) : TextWriter
    {
        public override Encoding Encoding => initialOut.Encoding;

        public override void Write(char value)
        {
            OutputWriter.Value?.Write(value);
            initialOut.Write(value);
        }

        public override void Write(char[]? buffer, int index, int count)
        {
            if (buffer == null)
            {
                return;
            }

            OutputWriter.Value?.Write(buffer, index, count);
            initialOut.Write(buffer, index, count);
        }

        public override void Write(string? value)
        {
            OutputWriter.Value?.Write(value);
            initialOut.Write(value);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            OutputWriter.Value?.Write(buffer);
            initialOut.Write(buffer);
        }

        public override void WriteLine()
        {
            OutputWriter.Value?.WriteLine();
            initialOut.WriteLine();
        }

        public override void WriteLine(string? value)
        {
            OutputWriter.Value?.WriteLine(value);
            initialOut.WriteLine(value);
        }

        public override void WriteLine(ReadOnlySpan<char> buffer)
        {
            OutputWriter.Value?.WriteLine(buffer);
            initialOut.WriteLine(buffer);
        }
    }

    // The generation and the run are synchronous, so they are done by another thread to stop waiting for them.
    // The generation is canceled too, otherwise it would keep a processor busy during the tests that follow.
    internal static async Task<Result> RunAsync(this string setupCode, Options options, TimeSpan timeout)
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        // Only the struct token is captured, so the closure cannot reach the canceled and disposed source.
        var cancellationToken = cancellationTokenSource.Token;
        var run = Task.Run(() => setupCode.RunAsync(options with { CancellationToken = cancellationToken }));
        // The timer is canceled once the race is over, so that a finished test leaves no timer behind.
        using var timeoutCancellationTokenSource = new CancellationTokenSource();
        try
        {
            if (await Task.WhenAny(run, Task.Delay(timeout, timeoutCancellationTokenSource.Token)) == run)
            {
                return await run;
            }
        }
        finally
        {
            timeoutCancellationTokenSource.Cancel();
        }

        cancellationTokenSource.Cancel();
        throw new TimeoutException($"The code is not generated and run in {timeout}.");
    }

    [SuppressMessage("Performance", "CA1806:Не игнорируйте результаты метода")]
    internal static Task<Result> RunAsync(this string setupCode, Options? options = null)
    {
        return new[] { setupCode }.RunAsync(options);
    }

    [SuppressMessage("Performance", "CA1806:Не игнорируйте результаты метода")]
    internal static Task<Result> RunAsync(this IEnumerable<string> sourceTexts, Options? options = null)
    {
        var stdOut = new List<string>();
        var sourceList = sourceTexts.ToList();
        if (sourceList.Count == 0)
        {
            // ReSharper disable once LocalizableElement
            throw new ArgumentException("At least one source is required.", nameof(sourceTexts));
        }

        var runOptions = options ?? new Options();
        var parseOptions = CSharpParseOptions.Default
            .WithLanguageVersion(runOptions.LanguageVersion);

        parseOptions = runOptions.PreprocessorSymbols.IsDefaultOrEmpty
            ? parseOptions.WithPreprocessorSymbols("NET", "NET6_0_OR_GREATER", "NET5_0_OR_GREATER")
            : parseOptions.WithPreprocessorSymbols(runOptions.PreprocessorSymbols);

        var generator = new Generator();
        var compilation = CreateCompilation()
            .WithOptions(new CSharpCompilationOptions(OutputKind.ConsoleApplication).WithNullableContextOptions(runOptions.NullableContextOptions))
            .AddSyntaxTrees(GetApiSyntaxTrees(parseOptions, runOptions))
            .AddSyntaxTrees(sourceList.Select(source => CSharpSyntaxTree.ParseText(source, parseOptions)));
        if (!runOptions.MetadataReferences.IsDefaultOrEmpty)
        {
            compilation = compilation.AddReferences(runOptions.MetadataReferences);
        }

        var globalOptionsMap = new Dictionary<string, string>
        {
            { Const.SeverityProperty, nameof(DiagnosticSeverity.Info) },
            { Const.LogFileProperty, ".logs\\IntegrationTests.log" },
            { Const.CultureProperty, options?.Culture ?? CultureInfo.CurrentUICulture.Name }
        };

        // The facts of a composition go next to the setup when the build names no directory, and the
        // sources of a test have no path, so a test that reads the facts has to name a directory.
        if (runOptions.AiAssistFactsPath is { Length: > 0 } aiAssistFactsPath)
        {
            globalOptionsMap[Const.AiAssistFactsPathProperty] = aiAssistFactsPath;
        }

        var globalOptions = new TestAnalyzerConfigOptions(globalOptionsMap);

        var generatedSources = new List<Source>();
        var contextOptions = new Mock<IGeneratorOptions>();
        contextOptions.SetupGet(i => i.GlobalOptions).Returns(() => globalOptions);
        var sources = new Mock<ISources>();
        var contextDiagnostic = new Mock<IGeneratorDiagnostic>();
        sources.Setup(i => i.AddSource(It.IsAny<string>(), It.IsAny<SourceText>()))
            .Callback<string, SourceText>((hintName, sourceText) => { generatedSources.Add(new Source(hintName, sourceText)); });

        var compilationCopy = compilation;
        var updates = compilationCopy.SyntaxTrees.Select(i => CreateUpdate(i, compilationCopy));

        var dependencyGraphObserver = new Observer<DependencyGraph>();
        using var dependencyGraphObserverToken = generator.Observers.Register(dependencyGraphObserver);

        var logEntryObserver = new Observer<LogEntry>();
        using var logEntryObserverToken = generator.Observers.Register(logEntryObserver);

        // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
        generator.Generate(contextOptions.Object, sources.Object, contextDiagnostic.Object, [..updates], runOptions.CancellationToken);

        if (sourceList.Any(source => source.Contains("GenerateInterface", StringComparison.Ordinal)))
        {
            generatedSources.AddRange(GenerateInterfaceSources(compilation));
        }

        var logs = logEntryObserver.Values;
        var errors = logs.Where(i => i.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var warnings = logs.Where(i => i.Severity == DiagnosticSeverity.Warning).ToImmutableArray();
        if (errors.Any())
        {
            return Task.FromResult(new Result(
                false,
                [..stdOut],
                logs,
                errors,
                warnings,
                dependencyGraphObserver.Values,
                string.Empty));
        }

        var generatedTrees = generatedSources.Select(i => CSharpSyntaxTree.ParseText(i.SourceText, parseOptions)).ToArray();
        compilation = compilation.AddSyntaxTrees(generatedTrees);

        DumpGeneratedCode(sourceList, runOptions, generatedSources);
        // Some tests check the API sources as a part of the generated code, so the generated code of a test
        // includes them, as it did before the API sources were cached.
        generatedSources.AddRange(ApiSources.Value);
        var generatedCode = string.Join(Environment.NewLine, generatedSources.Select(i => i.SourceText));

        // Emit checks the compilation itself and reports the same errors and warnings as GetDiagnostics,
        // so the compilation is checked once instead of twice.
        using var assemblyStream = new MemoryStream();
        var emitResult = compilation.Emit(assemblyStream);
        var diagnostics = emitResult.Diagnostics
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToList();
        AddDiagnostics(stdOut, diagnostics, compilation);
        if (options?.CheckCompilationErrors ?? true)
        {
            Assert.True(diagnostics.Count == 0, string.Join(Environment.NewLine, stdOut));
            var duplicates = DuplicateLocalFunctions.Find(compilation, generatedTrees);
            Assert.True(duplicates.Count == 0, $"The same local functions are declared more than once:{Environment.NewLine}{string.Join(Environment.NewLine, duplicates)}{Environment.NewLine}{generatedCode}");
            Assert.True(emitResult.Success);
        }

        if (!emitResult.Success)
        {
            return Task.FromResult(new Result(
                false,
                [..stdOut],
                logs,
                errors,
                warnings,
                dependencyGraphObserver.Values,
                generatedCode));
        }

        assemblyStream.Seek(0, SeekOrigin.Begin);
        var assemblyLoadContext = new AssemblyLoadContext("RunContext", true);
        var isExecutionSuccess = true;
        try
        {
            var assembly = assemblyLoadContext.LoadFromStream(assemblyStream);
            var entryPoint = assembly.EntryPoint;
            if (entryPoint == null)
            {
                return Task.FromResult(new Result(
                    false,
                    ["No entry point found."],
                    logs,
                    errors,
                    warnings,
                    dependencyGraphObserver.Values,
                    generatedCode));
            }

            try
            {
                using var stringWriter = new StringWriter();
                OutputWriter.Value = stringWriter;
                try
                {
                    object?[]? args = entryPoint.GetParameters().Length > 0 ? [Array.Empty<string>()] : null;
                    entryPoint.Invoke(null, args);
                }
                catch (System.Reflection.TargetInvocationException ex)
                {
                    isExecutionSuccess = false;
                    stdOut.Add(ex.InnerException?.ToString() ?? ex.ToString());
                }
                catch (Exception ex)
                {
                    isExecutionSuccess = false;
                    stdOut.Add(ex.ToString());
                }
                finally
                {
                    stringWriter.Flush();
                    var output = stringWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                    stdOut.AddRange(output);
                }
            }
            finally
            {
                OutputWriter.Value = null;
            }
        }
        finally
        {
            assemblyLoadContext.Unload();
        }

        return Task.FromResult(new Result(
            isExecutionSuccess && !errors.Any() && !warnings.Any(),
            [..stdOut],
            logs,
            errors,
            warnings,
            dependencyGraphObserver.Values,
            generatedCode));
    }

    // When the PUREDI_DUMP_DIR environment variable names a directory, the code generated for each test
    // is written there, so the generated code of two versions of the generator can be compared file by file.
    // A file is named after a hash of the test sources and options, which does not depend on line endings,
    // and the commit hashes in the generated code are replaced, so only the changes of the generator remain.
    // A 40-character lowercase hex commit hash is replaced by a placeholder, so the dump does not depend on the commit.
    [GeneratedRegex("[0-9a-f]{40}")]
    private static partial Regex CommitHashPattern();

    private static void DumpGeneratedCode(IReadOnlyCollection<string> sources, Options options, IEnumerable<Source> generatedSources)
    {
        var dumpDirectory = Environment.GetEnvironmentVariable("PUREDI_DUMP_DIR");
        if (string.IsNullOrWhiteSpace(dumpDirectory))
        {
            return;
        }

        var key = string.Join("\n---\n", sources).Replace("\r", "")
                  + options.LanguageVersion
                  + options.NullableContextOptions
                  + string.Join(",", options.PreprocessorSymbols.IsDefault ? [] : options.PreprocessorSymbols);
        var fileName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16] + ".cs";
        var code = CommitHashPattern().Replace(string.Join(Environment.NewLine, generatedSources.Select(i => i.SourceText)), "HASH");
        try
        {
            Directory.CreateDirectory(dumpDirectory);
            File.WriteAllText(Path.Combine(dumpDirectory, fileName), code);
        }
        catch (IOException)
        {
            // Tests with the same sources run in parallel and write the same code.
        }
    }

    private static SyntaxUpdate CreateUpdate(SyntaxTree syntaxTree, Compilation compilation)
    {
        var rootNode = syntaxTree.GetRoot();
        return new SyntaxUpdate(rootNode, compilation.GetSemanticModel(syntaxTree));
    }

    private static IEnumerable<Source> GenerateInterfaceSources(CSharpCompilation compilation)
    {
        var parseOptions = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
        var driver = CSharpGeneratorDriver.Create([new SourceGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var runResult = driver.RunGenerators(compilation).GetRunResult();
        foreach (var generated in from result in runResult.Results
                 from generated in result.GeneratedSources
                 where generated.HintName.EndsWith(".Interface.g.cs", StringComparison.Ordinal)
                 select generated)
        {
            yield return new Source(generated.HintName, generated.SourceText);
        }
    }

    private static CSharpCompilation CreateCompilation() =>
        CSharpCompilation
            .Create("Sample")
            .AddReferences(References.Value);

    // The API sources of the generator do not depend on a test, so they are read once, and their syntax
    // trees are parsed once for each parse options: a test only compiles them again. The trees are immutable,
    // so several compilations can share them, as they share the metadata references.
    private static readonly Lazy<Source[]> ApiSources = new(() => new Generator().Api.ToArray());

    private static readonly ConcurrentDictionary<string, SyntaxTree[]> ApiSyntaxTrees = new();

    private static SyntaxTree[] GetApiSyntaxTrees(CSharpParseOptions parseOptions, Options options)
    {
        var symbols = options.PreprocessorSymbols.IsDefaultOrEmpty
            ? "NET,NET6_0_OR_GREATER,NET5_0_OR_GREATER"
            : string.Join(",", options.PreprocessorSymbols);
        var key = $"{parseOptions.LanguageVersion};{symbols}";
        return ApiSyntaxTrees.GetOrAdd(
            key,
            _ => ApiSources.Value.Select(api => CSharpSyntaxTree.ParseText(api.SourceText, parseOptions)).ToArray());
    }

    // Shared by all tests: Roslyn reads and binds the metadata of a reference once per reference instance.
    internal static readonly Lazy<MetadataReference[]> References = new(() =>
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(GetSystemAssemblyPathByName("netstandard.dll")),
                MetadataReference.CreateFromFile(GetSystemAssemblyPathByName("System.Runtime.dll")),
                MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IList<object>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IImmutableList<object>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(SortedSet<object>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ConcurrentBag<object>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Regex).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Security.Cryptography.RandomNumberGenerator).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Text.Json.JsonSerializerOptions).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(TimeProvider).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IAsyncEnumerable<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(INotifyPropertyChanged).Assembly.Location)
            ]);

    private static void AddDiagnostics(List<string> output, IReadOnlyCollection<Diagnostic> diagnostics, CSharpCompilation compilation)
    {
        if (diagnostics.Count == 0)
        {
            return;
        }

        output.Add($"Language version is {compilation.LanguageVersion}");
        output.Add(Environment.NewLine);
        foreach (var diagnosticsBySourceTree in diagnostics.GroupBy(i => i.Location.SourceTree))
        {
            output.AddRange(diagnosticsBySourceTree.Select(diagnostic => diagnostic.ToString()));
            output.Add(Environment.NewLine);

            if (diagnosticsBySourceTree.Key is not {} sourceTree)
            {
                continue;
            }

            var sourceCode = sourceTree.ToString();
            output.AddRange(AddLineNumbers(sourceCode));
            output.Add(Environment.NewLine);
        }
    }

    public static string GetSource(this Location? location)
    {
        if (location is null || !location.IsInSource)
        {
            return "unknown";
        }

        var source = location.SourceTree.ToString();
        return source.Substring(location.SourceSpan.Start, location.SourceSpan.Length);
    }

    private static IEnumerable<string> AddLineNumbers(string source) =>
        source.Split(Environment.NewLine).Select((line, number) => $"/*{number + 1:0000}*/ {line}");

    private static string GetSystemAssemblyPathByName(string assemblyName) =>
        Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location) ?? string.Empty, assemblyName);

    private class TestAnalyzerConfigOptions(IDictionary<string, string> options)
        : AnalyzerConfigOptions
    {
#pragma warning disable CS8765
        public override bool TryGetValue(string key, [UnscopedRef] out string? value)
#pragma warning restore CS8765
            => options.TryGetValue(key, out value);
    }

    private class Observer<T> : IObserver<T>
    {
        private readonly List<T> _values = [];

        public IReadOnlyList<T> Values => _values;

        public void OnNext(T value) => _values.Add(value);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
