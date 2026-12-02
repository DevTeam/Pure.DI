using System.Text.RegularExpressions;

namespace Pure.DI.IntegrationTests;

/// <summary>
/// A factory of a shared instance may synchronize its creation by ctx.Lock.
/// The instance is checked once more under the lock, so that it is created only once
/// even when the thread safety is disabled, see #174.
/// </summary>
public partial class ContextLockTests
{
    [Theory]
    [InlineData("Singleton", "Off")]
    [InlineData("Scoped", "Off")]
    [InlineData("Singleton", "On")]
    public async Task ShouldCheckSharedInstanceUnderContextLock(string lifetime, string threadSafe)
    {
        // Given

        // When
        var result = await CreateSource(
                threadSafe,
                $".Bind<Service>().As(Lifetime.{lifetime}).To(ctx => {{ lock (ctx.Lock) {{ return new Service(); }} }})")
            .RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["True"], result);
        CountOfChecks(result, "Service").ShouldBe(2, result);
    }

    [Theory]
    [InlineData("Singleton", "Off")]
    [InlineData("Scoped", "Off")]
    [InlineData("Singleton", "On")]
    public async Task ShouldNotLockSharedInstanceTwiceWhenFactoryUsesContextLock(string lifetime, string threadSafe)
    {
        // Given

        // When
        var result = await CreateSource(
                threadSafe,
                $".Bind<Service>().As(Lifetime.{lifetime}).To(ctx => {{ lock (ctx.Lock) {{ return new Service(); }} }})")
            .RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["True"], result);
        // The generated code holds the lock of the instance, so the lock of the factory is redundant, see #205.
        CountOfLocks(result).ShouldBe(1, result);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("On")]
    public async Task ShouldKeepContextLockOfNestedLambdaWhenFactoryUsesContextLock(string threadSafe)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                                   private readonly Func<int> _factory;

                                   public Service(Func<int> factory) => _factory = factory;

                                   public int GetValue() => _factory();
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.Singleton).To(ctx =>
                                           {
                                               // The lambda runs after the instance is created, so it needs the lock of its own.
                                               Func<int> factory = () =>
                                               {
                                                   lock (ctx.Lock)
                                                   {
                                                       return 33;
                                                   }
                                               };

                                               return new Service(factory);
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.GetValue());
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["33"], result);
        // The lock of the instance is held only while the instance is created, and the lambda runs later.
        CountOfLocks(result).ShouldBe(2, result);
    }

    [Fact]
    public async Task ShouldFoldConditionOnIsLockRequired()
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               interface IService
                               {
                                   bool Locked { get; }
                               }

                               class Service : IService
                               {
                                   private readonly bool _lockRequired;

                                   public Service(bool lockRequired) => _lockRequired = lockRequired;

                                   public bool Locked => _lockRequired;
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "On")
                                           .Bind().To(ctx =>
                                           {
                                               if (ctx.IsLockRequired)
                                               {
                                                   lock (ctx.Lock)
                                                   {
                                                       return new Service(ctx.IsLockRequired);
                                                   }
                                               }

                                               return new Service(ctx.IsLockRequired);
                                           })
                                           .Bind(Tag.Single).As(Lifetime.Singleton).To((IService service) => service)
                                           .Root<IService>("Service")
                                           .Root<IService>("SingletonService", Tag.Single);
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Service.Locked);
                                       Console.WriteLine(composition.SingletonService.Locked);
                                   }
                               }
                           }
                           """.RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["True", "False"], result);
        // A condition that is a constant after the rewrite of ctx.IsLockRequired is folded, see #205.
        result.GeneratedCode.ShouldNotContain("if (true)", Case.Sensitive, result);
        result.GeneratedCode.ShouldNotContain("if (false)", Case.Sensitive, result);
        // The lock of the factory that is no longer required is removed with the branch,
        // but the lock of the transient root that the factory uses as ctx.Lock stays.
        result.GeneratedCode.ShouldNotContain("lock (transientServiceLock)", Case.Sensitive, result);
    }

    // The generated code holds the lock of the instance, so a condition that mixes the check with a call
    // keeps the call: C# evaluates it, so removing the condition would drop its side effect, see #205.
    [Theory]
    [InlineData("Off")]
    [InlineData("On")]
    public async Task ShouldKeepSideEffectOfConditionOperandWhenFoldingIsLockRequired(string threadSafe)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                                   private readonly bool _locked;

                                   public Service(bool locked) => _locked = locked;

                                   public bool Locked => _locked;
                               }

                               static class Probe
                               {
                                   public static int Count;

                                   public static bool IsLockRequired()
                                   {
                                       Count++;
                                       return false;
                                   }
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.Singleton).To(ctx =>
                                           {
                                               // The call is an operand of the condition, so it is evaluated.
                                               if (Probe.IsLockRequired() && ctx.IsLockRequired)
                                               {
                                                   return new Service(true);
                                               }

                                               return new Service(false);
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.Locked);
                                       Console.WriteLine(Probe.Count);
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        // The operand is evaluated once, as C# does it.
        result.StdOut.ShouldBe(["False", "1"], result);
        // The condition is not a constant, so the check it contains is not folded away.
        result.GeneratedCode.ShouldNotContain("if (false)", Case.Sensitive, result);
    }

    // C# does not evaluate an operand that follows a short-circuited one, so folding it away is safe.
    [Theory]
    [InlineData("Off")]
    [InlineData("On")]
    public async Task ShouldNotEvaluateOperandAfterShortCircuitWhenFoldingIsLockRequired(string threadSafe)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                               }

                               static class Probe
                               {
                                   public static int Count;

                                   public static bool IsLockRequired()
                                   {
                                       Count++;
                                       return true;
                                   }
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.Singleton).To(ctx =>
                                           {
                                               if (ctx.IsLockRequired && Probe.IsLockRequired())
                                               {
                                                   return new Service();
                                               }

                                               return new Service();
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root is null);
                                       Console.WriteLine(Probe.Count);
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        // The generated code holds the lock of the instance, so the operand is never evaluated,
        // exactly as in the code written by the user.
        result.StdOut.ShouldBe(["False", "0"], result);
        result.GeneratedCode.ShouldNotContain("if (false)", Case.Sensitive, result);
    }

    [Theory]
    [InlineData("Singleton", "Off", "False")]
    [InlineData("Singleton", "On", "False")]
    [InlineData("Transient", "Off", "False")]
    [InlineData("Transient", "On", "True")]
    public async Task ShouldFoldConditionOnIsLockRequiredDeepInUserCode(string lifetime, string threadSafe, string expected)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                                   private readonly bool _lockRequired;

                                   public Service(bool lockRequired) => _lockRequired = lockRequired;

                                   public bool LockRequired => _lockRequired;
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.#lifetime#).To(ctx =>
                                           {
                                               bool lockRequired = false;
                                               // The check is deep in the code of the factory, in nested blocks.
                                               {
                                                   {
                                                       if (ctx.IsLockRequired)
                                                       {
                                                           lock (ctx.Lock)
                                                           {
                                                               lockRequired = true;
                                                           }
                                                       }
                                                   }
                                               }

                                               return new Service(lockRequired);
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.LockRequired);
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).Replace("#lifetime#", lifetime).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe([expected], result);
        // The condition is folded at any depth of the factory body.
        result.GeneratedCode.ShouldNotContain("if (true)", Case.Sensitive, result);
        result.GeneratedCode.ShouldNotContain("if (false)", Case.Sensitive, result);
    }

    // A lambda and a local function of the factory run when they are called, that is, after the generated code
    // released the lock of the instance, so they answer the question the deferred code asks itself, see #205.
    [Theory]
    [InlineData("Off", "False")]
    [InlineData("On", "True")]
    public async Task ShouldEvaluateIsLockRequiredOfDeferredLambda(string threadSafe, string expected)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                                   private readonly Func<bool> _isLockRequired;

                                   public Service(Func<bool> isLockRequired) => _isLockRequired = isLockRequired;

                                   public bool IsLockRequired() => _isLockRequired();
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.Singleton).To(ctx =>
                                           {
                                               // The lambda runs later, when the instance is created.
                                               Func<bool> isLockRequired = () => ctx.IsLockRequired;
                                               return new Service(isLockRequired);
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.IsLockRequired());
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe([expected], result);
    }

    [Theory]
    [InlineData("Off", "False")]
    [InlineData("On", "True")]
    public async Task ShouldEvaluateIsLockRequiredOfDeferredLocalFunction(string threadSafe, string expected)
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               class Service
                               {
                                   private readonly Func<bool> _isLockRequired;

                                   public Service(Func<bool> isLockRequired) => _isLockRequired = isLockRequired;

                                   public bool IsLockRequired() => _isLockRequired();
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "#threadSafe#")
                                           .Bind<Service>().As(Lifetime.Singleton).To(ctx =>
                                           {
                                               // The local function runs later, when the instance is created.
                                               bool IsLockRequired() => ctx.IsLockRequired;
                                               return new Service(IsLockRequired);
                                           })
                                           .Root<Service>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.IsLockRequired());
                                   }
                               }
                           }
                           """.Replace("#threadSafe#", threadSafe).RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe([expected], result);
    }

    [Fact]
    public async Task ShouldCheckSharedInstanceUnderContextLockWhenContextHasOtherName()
    {
        // Given

        // When
        var result = await CreateSource(
                "Off",
                ".Bind<Service>().As(Lifetime.Singleton).To(context => { lock (context.Lock) { return new Service(); } })")
            .RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["True"], result);
        CountOfChecks(result, "Service").ShouldBe(2, result);
    }

    [Fact]
    public async Task ShouldCheckSharedValueUnderContextLock()
    {
        // Given

        // When
        var result = await """
                           using System;
                           using Pure.DI;

                           namespace Sample
                           {
                               struct Value
                               {
                                   public int Id;
                               }

                               partial class Composition
                               {
                                   private static void Setup() =>
                                       DI.Setup()
                                           .Hint(Hint.ThreadSafe, "Off")
                                           .Bind<Value>().As(Lifetime.Singleton).To(ctx => { lock (ctx.Lock) { return new Value { Id = 7 }; } })
                                           .Root<Value>("Root");
                               }

                               public class Program
                               {
                                   public static void Main()
                                   {
                                       var composition = new Composition();
                                       Console.WriteLine(composition.Root.Id);
                                   }
                               }
                           }
                           """.RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["7"], result);
        SingleInstanceCheckPattern().Count(result.GeneratedCode).ShouldBe(2, result);
        result.GeneratedCode.ShouldContain("Threading.Thread.MemoryBarrier();", Case.Sensitive, result);
    }

    [Fact]
    public async Task ShouldNotCheckSharedInstanceTwiceWithoutContextLock()
    {
        // Given

        // When
        var result = await CreateSource(
                "Off",
                ".Bind<Service>().As(Lifetime.Singleton).To(ctx => new Service())")
            .RunAsync(new Options(LanguageVersion.CSharp10));

        // Then
        result.Success.ShouldBeTrue(result);
        result.StdOut.ShouldBe(["True"], result);
        CountOfChecks(result, "Service").ShouldBe(1, result);
    }

    private static int CountOfChecks(Result result, string typeName) =>
        Regex.Count(result.GeneratedCode, $@"if \(_(singleton|scoped){typeName}\w* is null\)");

    // Only the locks of the composition count: the generated API contains a lock of its own,
    // and the XML documentation of the API mentions lock (ctx.Lock).
    private static int CountOfLocks(Result result) =>
        LockPattern().Count(result.GeneratedCode);

    private static string CreateSource(string threadSafe, string binding) =>
        """
        using System;
        using Pure.DI;

        namespace Sample
        {
            class Service
            {
            }

            partial class Composition
            {
                private static void Setup() =>
                    DI.Setup()
                        .Hint(Hint.ThreadSafe, "#threadSafe#")
                        #binding#
                        .Root<Service>("Root");
            }

            public class Program
            {
                public static void Main()
                {
                    var composition = new Composition();
                    Console.WriteLine(ReferenceEquals(composition.Root, composition.Root));
                }
            }
        }
        """.Replace("#threadSafe#", threadSafe).Replace("#binding#", binding);

    // The code checks a shared instance before it enters the lock.
    [GeneratedRegex(@"if \(!_singletonValue\w*Created\)")]
    private static partial Regex SingleInstanceCheckPattern();

    [GeneratedRegex(@"^\s*lock \((?:EnsureLock\w*\(ref [^)]*\)|[A-Za-z_]\w*[Ll]ock\w*)\)", RegexOptions.Multiline)]
    private static partial Regex LockPattern();
}
