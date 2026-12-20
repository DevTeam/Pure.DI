namespace Pure.DI.IntegrationTests;

using Core;

/// <summary>
/// The facts a composition reports to an AI agent. The files are read from the disk a test named, so
/// the tests check the bytes the generator actually writes rather than the objects it holds.
/// </summary>
public class AiAssistFactsTests
{
    [Fact]
    public async Task ShouldNotWriteTheFactsWhenTheHintIsOff()
    {
        // Given
        var directory = Directory();
        const string source = """
                     using Pure.DI;

                     namespace Sample
                     {
                         public interface IService { }

                         public class Service : IService { }

                         public partial class Composition
                         {
                             private static void Setup() =>
                                 DI.Setup(nameof(Composition))
                                     .Bind<IService>().To<Service>()
                                     .Root<IService>("Root");

                             public static void Main() => Setup();
                         }
                     }
                     """;

        // When
        var result = await source.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));

        // Then
        result.Success.ShouldBeTrue(result);
        File.Exists(Path.Combine(directory, Const.AiAssistFactsFileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task ShouldWriteTheCompositionTheRootsAndTheBindings()
    {
        // Given
        var directory = Directory();
        const string source = """
                     using Pure.DI;

                     namespace Sample
                     {
                         public interface IService { }

                         public interface IDep { }

                         public class Dep : IDep { }

                         public class Service : IService
                         {
                             public Service(IDep dep) { }
                         }

                         public partial class Composition
                         {
                             private static void Setup() =>
                                 DI.Setup(nameof(Composition))
                                     .Hint(Hint.AiAssist, "On")
                                     .Bind<IDep>().To<Dep>()
                                     .Bind<IService>().To<Service>()
                                     .Root<IService>("Root");

                             public static void Main() => Setup();
                         }
                     }
                     """;

        // When
        var result = await source.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));

        // Then
        result.Success.ShouldBeTrue(result);
        var lines = Lines(directory);

        // The first line is the meta line of the format, and it counts the compositions of the run.
        lines[0].ShouldContain("\"kind\":\"meta\"");
        lines[0].ShouldContain("\"schema\":1");
        lines[0].ShouldContain("\"generator\":\"Pure.DI\"");
        lines[0].ShouldContain("\"setups\":1");

        // The rest describe one composition of the sample, and the file is sorted by line.
        lines.Skip(1).ShouldBe([.. lines.Skip(1).OrderBy(i => i, StringComparer.Ordinal)]);
        lines.ShouldContain(i => i.StartsWith("{\"kind\":\"setup\",\"composition\":\"Sample.Composition\"", StringComparison.Ordinal));
        lines.ShouldContain(i => i.Contains("\"kind\":\"root\"", StringComparison.Ordinal)
                                 && i.Contains("\"name\":\"Root\"", StringComparison.Ordinal)
                                 && i.Contains("\"type\":\"Sample.IService\"", StringComparison.Ordinal)
                                 && i.Contains("\"isPublic\":true", StringComparison.Ordinal)
                                 && i.Contains("\"args\":0", StringComparison.Ordinal));
        lines.ShouldContain(i => i.Contains("\"kind\":\"binding\"", StringComparison.Ordinal)
                                 && i.Contains("\"contracts\":[\"Sample.IService\"]", StringComparison.Ordinal)
                                 && i.Contains("\"tag\":null", StringComparison.Ordinal)
                                 && i.Contains("\"implementation\":\"Sample.Service\"", StringComparison.Ordinal));
        lines.ShouldContain(i => i.Contains("\"kind\":\"edge\"", StringComparison.Ordinal)
                                 && i.Contains("\"consumer\":\"Sample.Service\"", StringComparison.Ordinal)
                                 && i.Contains("\"injection\":\"Sample.IDep\"", StringComparison.Ordinal)
                                 && i.Contains("\"dependency\":\"Sample.Dep\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShouldWriteTheTagOfABindingAndTheArgumentsOfARoot()
    {
        // Given
        var directory = Directory();
        const string source = """
                     using Pure.DI;

                     namespace Sample
                     {
                         public interface IService { }

                         public class First : IService { }

                         public class Second : IService
                         {
                             // The argument of the root is used by the binding, which is what makes it part
                             // of the signature of the root method.
                             public Second(int count) { }
                         }

                         public partial class Composition
                         {
                             private static void Setup() =>
                                 DI.Setup(nameof(Composition))
                                     .Hint(Hint.AiAssist, "On")
                                     // A root method with arguments cannot be served by the resolve
                                     // methods of the composition, and the generator warns about it.
                                     .Hint(Hint.Resolve, "Off")
                                     .Bind<IService>("a").To<First>()
                                     .Bind<IService>("b").To<Second>()
                                     .Root<IService>("Root", "a")
                                     .RootArg<int>("count")
                                     .Root<IService>("Build", "b", RootKinds.Method);

                             public static void Main()
                             {
                                 var composition = new Composition();
                                 composition.Build(0);
                             }
                         }
                     }
                     """;

        // When
        var result = await source.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));

        // Then
        result.Success.ShouldBeTrue(result);
        var lines = Lines(directory);
        lines.ShouldContain(i => i.Contains("\"tag\":\"a\"", StringComparison.Ordinal), string.Join(Environment.NewLine, lines));
        lines.ShouldContain(i => i.Contains("\"tag\":\"b\"", StringComparison.Ordinal), string.Join(Environment.NewLine, lines));
        lines.ShouldContain(i => i.Contains("\"kind\":\"root\"", StringComparison.Ordinal)
                                 && i.Contains("\"name\":\"Build\"", StringComparison.Ordinal)
                                 && i.Contains("\"args\":1", StringComparison.Ordinal), string.Join(Environment.NewLine, lines));
    }

    /// <summary>
    /// A path that cannot be written must not fail the compilation, otherwise a container that writes
    /// facts for an agent would break the build of a project on a read-only drive.
    /// </summary>
    [Fact]
    public async Task ShouldNotFailTheBuildWhenTheFactsCannotBeWritten()
    {
        // Given
        // A file where a directory is expected makes every attempt to create the directory fail.
        var path = Path.Combine(Path.GetTempPath(), "puredi-ai-facts-file-" + Guid.NewGuid().ToString("N")[..8]);
        await File.WriteAllTextAsync(path, "not a directory");
        try
        {
            const string source = """
                         using Pure.DI;

                         namespace Sample
                         {
                             public interface IService { }

                             public class Service : IService { }

                             public partial class Composition
                             {
                                 private static void Setup() =>
                                     DI.Setup(nameof(Composition))
                                         .Hint(Hint.AiAssist, "On")
                                         .Bind<IService>().To<Service>()
                                         .Root<IService>("Root");

                                 public static void Main() => Setup();
                             }
                         }
                         """;

            // When
            var result = await source.RunAsync(new Options(AiAssistFactsPath: path));

            // Then
            result.Success.ShouldBeTrue(result);
            result.Errors.ShouldBeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A setup without a root still described a composition, so the file reports the composition and
    /// nothing else: an empty file would be indistinguishable from a build that never ran.
    /// </summary>
    [Fact]
    public async Task ShouldWriteTheCompositionOfASetupWithoutRoots()
    {
        // Given
        // A setup with a root that is not exported still describes a composition, so the file reports
        // the composition and the binding it declares.
        var directory = Directory();
        const string setup = """
                    using Pure.DI;

                    namespace Sample
                    {
                        public class Service { }

                        public partial class Composition
                        {
                            private static void Setup() =>
                                DI.Setup(nameof(Composition))
                                    .Hint(Hint.AiAssist, "On")
                                    .Bind<Service>().To<Service>()
                                    .Root<Service>("Root", default, RootKinds.Internal);

                            public static void Main()
                            {
                                var composition = new Composition();
                                composition.Resolve<Service>();
                            }
                        }
                    }
                    """;

        // When
        var result = await setup.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));

        // Then
        result.Success.ShouldBeTrue(result);
        var lines = Lines(directory);
        lines[0].ShouldContain("\"setups\":1");
        lines.ShouldContain(i => i.Contains("\"kind\":\"setup\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShouldOverwriteTheFactsOfAnEarlierRun()
    {
        // Given
        var directory = Directory();
        const string first = """
                    using Pure.DI;

                    namespace Sample
                    {
                        public interface IFirst { }

                        public class FirstImpl : IFirst { }

                        public partial class Composition
                        {
                            private static void Setup() =>
                                DI.Setup(nameof(Composition))
                                    .Hint(Hint.AiAssist, "On")
                                    .Bind<IFirst>().To<FirstImpl>()
                                    .Root<IFirst>("Root");

                            public static void Main() => Setup();
                        }
                    }
                    """;
        const string second = """
                     using Pure.DI;

                     namespace Sample
                     {
                         public interface ISecond { }

                         public class SecondImpl : ISecond { }

                         public partial class Composition
                         {
                             private static void Setup() =>
                                 DI.Setup(nameof(Composition))
                                     .Hint(Hint.AiAssist, "On")
                                     .Bind<ISecond>().To<SecondImpl>()
                                     .Root<ISecond>("Root");

                             public static void Main() => Setup();
                         }
                     }
                     """;

        // When
        var result = await first.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));
        result.Success.ShouldBeTrue(result);
        var resultOfSecond = await second.RunAsync(new Options(AiAssistFactsPath: FactsFile(directory)));

        // Then
        resultOfSecond.Success.ShouldBeTrue(resultOfSecond);
        var text = await File.ReadAllTextAsync(Path.Combine(directory, Const.AiAssistFactsFileName));
        text.ShouldContain("Sample.ISecond");
        text.ShouldNotContain("Sample.IFirst");
    }

    private static string Directory()
    {
        var path = Path.Combine(Path.GetTempPath(), "puredi-ai-facts-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    // The build property names the facts file, not its folder.
    private static string FactsFile(string directory) =>
        Path.Combine(directory, Const.AiAssistFactsFileName);

    private static List<string> Lines(string directory) =>
        [.. File.ReadAllText(Path.Combine(directory, Const.AiAssistFactsFileName))
            .Split('\n')
            .Where(i => i.Length > 0)];
}
