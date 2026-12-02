// ReSharper disable UseCollectionExpression
namespace Pure.DI.Core.Code;

using System.Collections;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using static LinesExtensions;

sealed class FactoryCodeBuilder(
    Func<IBuilder<CodeContext, IEnumerator>> variablesCodeBuilderFactory,
    IBuildTools buildTools,
    ITypeResolver typeResolver,
    ISymbolNames symbolNames,
    Func<DpFactory, IFactoryValidator> factoryValidatorFactory,
    Func<InitializersWalkerContext, IInitializersWalker> initializersWalkerFactory,
    Func<FactoryRewriterContext, IFactoryRewriter> factoryRewriterFactory,
    ILocationProvider locationProvider,
    ILocks locks,
    IAccumulators accumulators,
    INameProvider nameProvider,
    IOverridesRegistry overridesRegistry,
    INodeTools nodeTools,
    IRefSafety refSafety,
    IUniqueNameProvider uniqueNameProvider)
    : IBuilder<CodeBuilderContext, IEnumerator>
{
    private static readonly string InjectionStatement = $"{Names.InjectionMarker};";
    private static readonly string InitializationStatement = $"{Names.InitializationMarker};";
    private static readonly string OverrideStatement = $"{Names.OverrideMarker};";

    public IEnumerator Build(CodeBuilderContext data)
    {
        var (ctx, varInjections) = data;
        var varInjection = ctx.VarInjection;
        var var = varInjection.Var;
        var lines = ctx.Lines;
        var factory = var.AbstractNode.Node.Factory!;
        var setup = ctx.RootContext.Graph.Source;
        var varsMap = ctx.VarsMap;
        var originalLambda = factory.Source.Factory;
        var hasRefLikeDependencies = factory.Resolvers.Any(i => refSafety.IsMaybeRefLike(i.Injection.Type));

        // Simple factory
        if (factory.Source.IsSimpleFactory)
        {
            var block = new List<StatementSyntax>();
            foreach (var resolver in factory.Source.Resolvers)
            {
                if (resolver.ArgumentType is not {} argumentType || resolver.Parameter is not {} parameter)
                {
                    continue;
                }

                var valueDeclaration = SyntaxFactory.DeclarationExpression(
                    argumentType,
                    SyntaxFactory.SingleVariableDesignation(parameter.Identifier));

                var valueArg =
                    SyntaxFactory.Argument(valueDeclaration)
                        .WithRefOrOutKeyword(SyntaxFactory.Token(SyntaxKind.OutKeyword));

                var injection = SyntaxFactory.InvocationExpression(
                        SyntaxFactory.MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            SyntaxFactory.IdentifierName(RootBuilder.DefaultCtxParameter.Identifier),
                            SyntaxFactory.IdentifierName(nameof(IContext.Inject))))
                    .AddArgumentListArguments(valueArg);

                block.Add(SyntaxFactory.ExpressionStatement(injection));
            }

            if (factory.Source.MemberResolver is { Member: {} member, TypeConstructor: {} typeConstructor } memberResolver)
            {
                ExpressionSyntax? value = null;
                var type = memberResolver.ContractType;
                var instance = member.IsStatic
                    ? SyntaxFactory.ParseTypeName(symbolNames.GetGlobalName(type))
                    : SyntaxFactory.IdentifierName(Names.DefaultInstanceValueName);

                switch (member)
                {
                    case IFieldSymbol:
                    case IPropertySymbol:
                        value = SyntaxFactory.MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            instance,
                            SyntaxFactory.IdentifierName(member.Name));
                        break;

                    case IMethodSymbol methodSymbol:
                        var args = methodSymbol.Parameters
                            .Select(i => SyntaxFactory.Argument(SyntaxFactory.IdentifierName(i.Name)))
                            .ToArray();

                        if (methodSymbol.IsGenericMethod)
                        {
                            var binding = var.AbstractNode.Binding;
                            var typeArgs = new List<TypeSyntax>();
                            // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator
                            // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
                            foreach (var typeArg in methodSymbol.TypeArguments)
                            {
                                var argType = typeConstructor.ConstructReversed(typeArg);
                                if (binding.TypeConstructor is {} bindingTypeConstructor)
                                {
                                    argType = bindingTypeConstructor.Construct(setup, argType);
                                }

                                var typeName = symbolNames.GetGlobalName(argType);
                                typeArgs.Add(SyntaxFactory.ParseTypeName(typeName));
                            }

                            value = SyntaxFactory.MemberAccessExpression(
                                SyntaxKind.SimpleMemberAccessExpression,
                                instance,
                                SyntaxFactory.GenericName(member.Name).AddTypeArgumentListArguments(typeArgs.ToArray()));
                        }
                        else
                        {
                            value = SyntaxFactory.MemberAccessExpression(
                                SyntaxKind.SimpleMemberAccessExpression,
                                instance,
                                SyntaxFactory.IdentifierName(member.Name));
                        }

                        value = SyntaxFactory
                            .InvocationExpression(value)
                            .AddArgumentListArguments(args);

                        break;
                }

                if (value is not null)
                {
                    block.Add(SyntaxFactory.ReturnStatement(value));
                }
            }
            else
            {
                if (originalLambda.Block is {} lambdaBlock)
                {
                    block.AddRange(lambdaBlock.Statements);
                }
                else
                {
                    if (originalLambda.ExpressionBody is {} body)
                    {
                        block.Add(SyntaxFactory.ReturnStatement(body));
                    }
                }
            }

            originalLambda = SyntaxFactory.SimpleLambdaExpression(RootBuilder.DefaultCtxParameter)
                .WithBlock(SyntaxFactory.Block(block));
        }
        else
        {
            ctx = ctx with { IsFactory = true };
        }

        // ctx.Lock is the lock of the instance that the factory creates. An instance that is not shared
        // has a lock of its own, which the lambdas created by the factory share, see #206.
        string? localInstanceLock = null;
        if (ctx.InstanceLock is null
            && !ctx.RootContext.Root.IsStatic
            && nodeTools.UsesContextLock(var.AbstractNode.Node))
        {
            localInstanceLock = uniqueNameProvider.GetUniqueName($"{var.Declaration.Name}{Names.InstanceLockSuffix}");
            ctx = ctx with { InstanceLock = localInstanceLock };
        }

        // Rewrites syntax tree
        var finishLabel = $"{var.Declaration.Name}Finish";
        var localVariableRenamingRewriter = factory.Source.LocalVariableRenamingRewriter.Clone();
        // The factory can be declared in another setup and in another file than the composition, see #197.
        var factoryExpression = (LambdaExpressionSyntax)localVariableRenamingRewriter.Rewrite(factory.Source.SemanticModel, false, originalLambda);
        var injections = new List<FactoryRewriter.Injection>();
        var inits = new List<FactoryRewriter.Initializer>();
        var rewriterContext = new FactoryRewriterContext(factory, varInjection, finishLabel, injections, inits);
        var factoryRewriter = factoryRewriterFactory(rewriterContext);
        var lambda = factoryRewriter.Rewrite(ctx, factoryExpression);
        factoryValidatorFactory(factory).Visit(lambda);
        // A lock that is not used by the code that is left, for example because the rewrite removed a branch
        // that takes it, would be an unused local variable, see #205.
        if (localInstanceLock is not null && ContainsIdentifier(lambda, localInstanceLock))
        {
            locks.AddLocalLockDeclaration(lines, localInstanceLock);
        }
        SyntaxNode syntaxNode = lambda.Block is not null ? lambda.Block : SyntaxFactory.ExpressionStatement((ExpressionSyntax)lambda.Body);
        var hasOverrides = factory.HasOverrides;
        if (hasOverrides)
        {
            ctx = ctx with { HasOverrides = true };
        }

        if (!var.Declaration.IsDeclared && (var.HasCycle ?? false))
        {
            lines.AppendLine($"var {var.Name} = default({typeResolver.Resolve(ctx.RootContext.Graph.Source, var.InstanceType)});");
            var.Declaration.IsDeclared = true;
        }

        var linePrefixes = new List<LinePrefix>();
        var hasOverridesLock = false;
        var isLazy = nodeTools.IsLazy(var.AbstractNode.Node, ctx.RootContext.Graph);
        // A root that is not static creates each single instance under its own lock, so the overrides need no lock, see #206.
        if (hasOverrides && ctx.IsLockRequired && !isLazy && ctx.RootContext.Root.IsStatic)
        {
            if (!var.Declaration.IsDeclared)
            {
                lines.AppendLine($"{GetFactoryResultDeclaration()}{var.Name};");
                var.Declaration.IsDeclared = true;
            }

            if (!ctx.RootContext.Root.IsStatic)
            {
                ctx.RootContext.LockIsInUse = true;
            }

            locks.AddLockStatements(ctx.RootContext.Root.IsStatic, lines, false);
            lines.AppendLine(BlockStart);
            lines.IncIndent();
            // The lock block is a scope of its own, so the overridden values declared in it are not seen after it, see #180.
            ctx = ctx with { IsLockRequired = false, Overrides = [..ctx.Overrides], VisibleOverrides = new Dictionary<string, string?>(ctx.VisibleOverrides, StringComparer.Ordinal) };
            hasOverridesLock = true;
        }

        var fixFirstLinePrefix = false;
        if (syntaxNode is BlockSyntax curBlock)
        {
            if (!var.Declaration.IsDeclared)
            {
                lines.AppendLine($"{GetFactoryResultDeclaration()}{var.Name};");
                var.Declaration.IsDeclared = true;
            }

            foreach (var text in curBlock.Statements.Select(statement => statement.GetText()))
            {
                AddLinePrefixes(text, linePrefixes);
            }
        }
        else
        {
            var leadingTrivia = syntaxNode.GetLeadingTrivia().ToFullString().TrimStart();
            if (!string.IsNullOrEmpty(leadingTrivia))
            {
                lines.Append(leadingTrivia);
            }
            else
            {
                fixFirstLinePrefix = true;
            }

            if (!var.Declaration.IsDeclared)
            {
                lines.Append($"{GetFactoryResultDeclaration()}{var.Name} = ");
                var.Declaration.IsDeclared = true;
            }
            else
            {
                lines.Append($"{var.Name} = ");
            }

            var text = syntaxNode.WithoutTrivia().GetText();
            AddLinePrefixes(text, linePrefixes);
        }

        List<VarInjection>? injectionArgs = null;
        List<VarInjection>? initializationArgs = null;
        if (ctx.RootContext.Graph.Graph.TryGetInEdges(var.AbstractNode.Node, out var dependencies))
        {
            if (varInjections is List<VarInjection> varList)
            {
                var desiredCapacity = varList.Count + dependencies.Count;
                if (varList.Capacity < desiredCapacity)
                {
                    varList.Capacity = desiredCapacity;
                }
            }

            foreach (var dependency in dependencies)
            {
                var dependencyVar = varsMap.GetInjection(ctx.RootContext.Graph, dependency.Injection, dependency.Source);
                varInjections.Add(dependencyVar);
                if (dependencyVar.Injection.Kind is InjectionKind.FactoryInjection)
                {
                    (injectionArgs ??= new List<VarInjection>(dependencies.Count)).Add(dependencyVar);
                }
                else
                {
                    (initializationArgs ??= new List<VarInjection>(dependencies.Count)).Add(dependencyVar);
                }
            }
        }
        injectionArgs ??= [];
        initializationArgs ??= [];
            
        if (injections.Count != factory.Resolvers.Length
            || injections.Count != injectionArgs.Count)
        {
            throw new CompileErrorException(
                string.Format(Strings.Error_Template_LifetimeDoesNotSupportCyclicDependencies, var.AbstractNode.ActualLifetime),
                ImmutableArray.Create(locationProvider.GetLocation(factory.Source.Source)),
                LogId.ErrorLifetimeDoesNotSupportCyclicDependencies,
                nameof(Strings.Error_Template_LifetimeDoesNotSupportCyclicDependencies));
        }

        if (factory.Initializers.Length != inits.Count)
        {
            throw new CompileErrorException(
                Strings.Error_InvalidNumberOfInitializers,
                ImmutableArray.Create(locationProvider.GetLocation(factory.Source.Source)),
                LogId.ErrorInvalidNumberOfInitializers,
                nameof(Strings.Error_InvalidNumberOfInitializers));
        }

        var resolversCount = injections.Count;
        var initsCount = inits.Count;
        var resolversIdx = 0;
        var initsIdx = 0;
        var accumulatorsBuilt = false;
        var initializationArgsIdx = new StrongBox<int>(0);
        if (fixFirstLinePrefix && linePrefixes.Count > 1)
        {
            linePrefixes[0] = linePrefixes[0] with { PrefixLength = linePrefixes[1].PrefixLength };
        }

        var indents = new Dictionary<int, int>();
        var indentIndex = 0;
        foreach (var linePrefix in linePrefixes.OrderBy(i => i.PrefixLength))
        {
            if (indents.ContainsKey(linePrefix.PrefixLength))
            {
                continue;
            }

            indents.Add(linePrefix.PrefixLength, indentIndex++);
        }

        for (var i = 0; i < linePrefixes.Count; i++)
        {
            var linePrefix = linePrefixes[i];
            if (!indents.TryGetValue(linePrefix.PrefixLength, out var indent))
            {
                indent = 0;
            }

            using (lines.Indent(indent))
            {
                var lineSpan = linePrefix.Line.Span;
                var marker = lineSpan.Trim();
                // Replaces injection markers by injection code
                if (marker.SequenceEqual(InjectionStatement.AsSpan()) && resolversIdx < resolversCount)
                {
                    if (isLazy && !accumulatorsBuilt)
                    {
                        accumulators.BuildAccumulators(ctx);
                        accumulatorsBuilt = true;
                    }

                    // When an injection marker
                    var (injection, argument) = (injections[resolversIdx], injectionArgs[resolversIdx]);
                    var resolver = factory.Resolvers[resolversIdx];
                    resolversIdx++;
                    // A preceding injection in a nested statement can forget a PerBlock variable, see VarsMap.NestedStatement.
                    if (argument.Var.AbstractNode.ActualLifetime == Lifetime.PerBlock)
                    {
                        argument = varsMap.GetInjection(ctx.RootContext.Graph, argument.Injection, argument.Var.AbstractNode);
                    }

                    // The variables declared by an injection in a branch or a loop of the factory are not seen after it, see #201.
                    // The code of a lambda is isolated by the lambda itself.
                    using var nestedStatementToken = !isLazy
                                                     && !factory.Source.IsSimpleFactory
                                                     && factory.Source.Factory.Body is BlockSyntax
                                                     && !RootUseSiteCounter.IsStatementOfBody(factory.Source, resolver.Source)
                        ? varsMap.NestedStatement(lines)
                        : Disposables.Empty;

                    var injectionCtx = ctx;
                    if (hasOverrides)
                    {
                        BuildOverrides(ctx, factory, localVariableRenamingRewriter, resolver.Overrides, lines);
                    }

                    // An overridden value is visible to the injections that follow it, and the accumulators
                    // of a lambda are declared inside it, so the local functions that refer to them are declared
                    // next to each injection.
                    if (hasOverrides || isLazy)
                    {
                        injectionCtx = ctx with { LocalFunctionScope = new LocalFunctionScope(ctx.Accumulators) };
                    }

                    yield return variablesCodeBuilderFactory().Build(injectionCtx.CreateChild(argument));
                    AppendLocalFunctions(injectionCtx, ctx, lines);

                    var canInlineReturn =
                        injection.DeclarationRequired
                        && i + 1 < linePrefixes.Count
                        && IsReturnOfVariable(linePrefixes[i + 1].Line.Span, injection.VariableName);

                    if (canInlineReturn)
                    {
                        lines.AppendLine($"return {buildTools.OnInjected(ctx, argument)};");
                        i++; // Skip the return line
                    }
                    else
                    {
                        var scoped = injection.DeclarationRequired && refSafety.IsMaybeRefLike(argument.Injection.Type) ? "scoped " : "";
                        lines.AppendLine($"{(injection.DeclarationRequired ? $"{scoped}{typeResolver.Resolve(setup, argument.Injection.Type)} " : "")}{injection.VariableName} = {buildTools.OnInjected(ctx, argument)};");
                    }

                    continue;
                }

                // Replaces initialization markers by initialization code
                if (marker.SequenceEqual(InitializationStatement.AsSpan()) && initsIdx < initsCount)
                {
                    if (isLazy && !accumulatorsBuilt)
                    {
                        accumulators.BuildAccumulators(ctx);
                        accumulatorsBuilt = true;
                    }

                    var (initialization, initializer) = (inits[initsIdx], factory.Initializers[initsIdx]);
                    initsIdx++;
                        
                    var initCtx = ctx;
                    if (hasOverrides)
                    {
                        BuildOverrides(ctx, factory, localVariableRenamingRewriter, initializer.Overrides, lines);
                    }

                    if (hasOverrides || isLazy)
                    {
                        initCtx = ctx with { LocalFunctionScope = new LocalFunctionScope(ctx.Accumulators) };
                    }

                    var initializersWalker = initializersWalkerFactory(
                        new InitializersWalkerContext(
                            injection => variablesCodeBuilderFactory().Build(initCtx.CreateChild(injection)),
                            initialization.VariableName,
                            new FactoryInitializationArgsEnumerator(initializationArgs, initializationArgsIdx)));
                    yield return initializersWalker.VisitInitializer(initCtx, initializer);
                    AppendLocalFunctions(initCtx, ctx, lines);
                    continue;
                }

                if (marker.SequenceEqual(OverrideStatement.AsSpan()))
                {
                    continue;
                }

                lines.AppendLine(lineSpan.ToString());
            }
        }

        if (factoryRewriter.IsFinishMarkRequired)
        {
            lines.AppendLine($"{finishLabel}:;");
        }

        lines.AppendLines(buildTools.OnCreated(ctx, varInjection));

        // ReSharper disable once InvertIf
        if (hasOverridesLock)
        {
            lines.DecIndent();
            lines.AppendLine(BlockFinish);
        }

        yield break;

        string GetFactoryResultDeclaration() =>
            $"{(hasRefLikeDependencies && refSafety.IsMaybeRefLike(var.InstanceType) ? "scoped " : "")}{buildTools.GetDeclaration(ctx, var.Declaration)}";
    }

    private static bool ContainsIdentifier(SyntaxNode node, string name)
    {
        foreach (var descendant in node.DescendantNodes())
        {
            if (descendant is IdentifierNameSyntax identifier
                && string.Equals(identifier.Identifier.Text, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendLocalFunctions(CodeContext injectionCtx, CodeContext ctx, Lines lines)
    {
        if (ReferenceEquals(injectionCtx.LocalFunctionScope, ctx.LocalFunctionScope))
        {
            return;
        }

        foreach (var localFunction in injectionCtx.LocalFunctionScope.Functions)
        {
            lines.AppendLine();
            lines.AppendLines(localFunction);
        }
    }

    private void BuildOverrides(CodeContext ctx, DpFactory factory, ILocalVariableRenamingRewriter localVariableRenamingRewriter, ImmutableArray<DpOverride> overrides, Lines lines)
    {
        foreach (var @override in overrides.OrderBy(i => i.Source.Position).Select(i => factory.ResolveOverride(i)))
        {
            var name = nameProvider.GetOverrideVariableName(@override.Source);
            var isDeclared = !ctx.Overrides.Add(name);
            ctx.VisibleOverrides[name] = null;
            var valueExpression = localVariableRenamingRewriter.Clone().Rewrite(ctx.RootContext.Graph.Source.SemanticModel, false, @override.Source.ValueExpression);
            lines.AppendLine($"{(isDeclared ? "" : $"{typeResolver.Resolve(ctx.RootContext.Graph.Source, @override.Source.ContractType)} ")}{name} = {valueExpression};");
            overridesRegistry.Register(ctx.RootContext.Root, @override);
        }
    }

    private static bool IsReturnOfVariable(ReadOnlySpan<char> line, string variableName)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith("return ", StringComparison.Ordinal) || !trimmed.EndsWith(";", StringComparison.Ordinal))
        {
            return false;
        }

        var nameSpan = trimmed["return ".Length..^1].Trim();
        return nameSpan.SequenceEqual(variableName.AsSpan());
    }

    private class FactoryInitializationArgsEnumerator(
        List<VarInjection> args,
        StrongBox<int> index)
        : IEnumerator<VarInjection>
    {
        public bool MoveNext()
        {
            if (index.Value >= args.Count)
            {
                return false;
            }

            Current = args[index.Value++];
            return true;

        }

        public void Reset() => throw new NotSupportedException();

        public VarInjection Current { get; private set; } = null!;

        object IEnumerator.Current => Current;

        public void Dispose()
        {
        }
    }

    private record struct LinePrefix(ReadOnlyMemory<char> Line, int PrefixLength);

    private static void AddLinePrefixes(SourceText text, List<LinePrefix> linePrefixes)
    {
        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var textLine in text.Lines)
        {
            var line = text.ToString(textLine.Span);
            var lineSpan = line.AsSpan();
            var length = 0;
            while (length < lineSpan.Length && char.IsWhiteSpace(lineSpan[length]))
            {
                length++;
            }

            var prefixLength = 0;
            for (var i = 0; i < length; i++)
            {
                switch (lineSpan[i])
                {
                    case '\t':
                        prefixLength += 4;
                        break;

                    default:
                        prefixLength++;
                        break;
                }
            }

            var contentSpan = lineSpan[length..];
            if (contentSpan.IsWhiteSpace())
            {
                continue;
            }

            linePrefixes.Add(new LinePrefix(line.AsMemory(length), prefixLength >> 1));
        }
    }
}
