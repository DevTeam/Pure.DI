// ReSharper disable UseCollectionExpression
// ReSharper disable ConvertClosureToMethodGroup
// The lambdas pass an index to the name provider on purpose: a method group would need a cast to
// a delegate type whose signature differs, so the allocations are the same while the intent is clearer.
namespace Pure.DI.Core.Code;

using System.Collections;
using static CodeBuilderKind;
using static Lifetime;
using static LinesExtensions;

sealed class RootCodeBuilder(
    [Tag(Implementation)] IBuilder<CodeBuilderContext, IEnumerator> implementationBuilder,
    [Tag(Factory)] IBuilder<CodeBuilderContext, IEnumerator> factoryBuilder,
    [Tag(Construct)] IBuilder<CodeBuilderContext, IEnumerator> constructBuilder,
    IBuildTools buildTools,
    IAccumulators accumulators,
    ILocks locks,
    ICompilations compilations,
    IUniqueNameProvider uniqueNameProvider,
    INameFormatter nameFormatter,
    ITypeResolver typeResolver,
    ILocalFunctions localFunctions,
    INodeTools nodeTools,
    IConstructors constructors,
    INameProvider nameProvider)
    : IBuilder<CodeContext, IEnumerator>
{
    public IEnumerator Build(CodeContext parentCtx)
    {
        var (var, injection) = parentCtx.VarInjection;
        var localFunctionScope = localFunctions.GetScope(parentCtx);
        var localFunctionKey = localFunctions.GetKey(parentCtx);
        var hasLocalFunction = localFunctionScope.TryGetName(localFunctionKey, out var localFunctionName);
        if (var.IsCreated)
        {
            // A factory may reach a shared instance only in a branch, so it ensures the instance exists.
            // A created PerBlock instance, for example, a local function parameter, is already available.
            if (parentCtx.IsFactory && hasLocalFunction && nodeTools.IsBlock(var.AbstractNode))
            {
                parentCtx.Lines.AppendLine($"{localFunctionName}();");
            }

            yield break;
        }

        // The call order of the branches is the order of the generated code, so a switch over the pair of flags
        // would restate the same sequence in a harder to read form.
        // ReSharper disable once ConvertIfStatementToSwitchStatement
        if (hasLocalFunction && !nodeTools.IsBlock(var.AbstractNode))
        {
            var arguments = GetPerBlockArguments(parentCtx);
            foreach (var argument in arguments)
            {
                yield return Build(parentCtx.CreateChild(argument));
            }
            // A transient instance is created by each call of its local function.
            var.CodeExpression = $"{localFunctionName}({GetArguments(parentCtx, localFunctions.GetOverrideArguments(parentCtx), localFunctions.GetAccumulatorArguments(parentCtx), arguments)})";
            yield break;
        }

        if (hasLocalFunction)
        {
            if (parentCtx.IsFactory)
            {
                parentCtx.Lines.AppendLine($"{localFunctionName}();");
            }
            else if (!var.IsLocalFunctionCalled)
            {
                parentCtx.Lines.AppendLine($"{localFunctionName}();");
                var.IsLocalFunctionCalled = true;
            }
            var.IsCreated = true;
            var.Declaration.IsDeclared = true;
            yield break;
        }

        var lines = new Lines();
        var currentTag = ReferenceEquals(injection.Tag, MdTag.ContextTag) ? parentCtx.ContextTag : injection.Tag;
        var varCtx = parentCtx with
        {
            Lines = lines,
            ContextTag = currentTag
        };

        var varsMap = varCtx.VarsMap;
        var isBlock = nodeTools.IsBlock(var.AbstractNode);
        var isLazy = nodeTools.IsLazy(var.AbstractNode.Node, parentCtx.RootContext.Graph);
        var isRootNode = var.AbstractNode.Node.Equals(parentCtx.RootContext.Root.Node);
        var boundaryAccumulators = !isRootNode
            ? accumulators.GetBoundaryAccumulators(varCtx.RootContext.Graph, var.AbstractNode).ToImmutableArray()
            : ImmutableArray<(MdAccumulator, Dependency)>.Empty;
        var isAccumulatorBoundary = boundaryAccumulators.Length > 0;
        var nestedBoundaryAccumulatorTypes = isLazy
            ? accumulators.GetNestedBoundaryAccumulatorTypes(varCtx.RootContext.Graph, var.AbstractNode)
                .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
                .ToImmutableArray()
            : ImmutableArray<ITypeSymbol>.Empty;
        var acc = isAccumulatorBoundary
            ? boundaryAccumulators
            : isLazy
                ? accumulators.GetAccumulators(varCtx.RootContext.Graph, var.AbstractNode)
                    .Where(i => !nestedBoundaryAccumulatorTypes.Contains(i.Item1.AccumulatorType, SymbolEqualityComparer.Default))
                    .ToImmutableArray()
                : ImmutableArray<(MdAccumulator, Dependency)>.Empty;
        var isolatedAccumulatorTypes = ImmutableArray<ITypeSymbol>.Empty;
        var accumulatorBindingIds = ImmutableArray<int>.Empty;
        if (isLazy || isAccumulatorBoundary)
        {
            isolatedAccumulatorTypes = acc
                .Select(i => i.Item1.AccumulatorType)
                .Where(i => !ContainsType(var.InstanceType, i))
                .ToImmutableArray();
            // Accumulators detached by an enclosing shared instance are still in the vars map,
            // so a nested boundary isolates them too and creates its own accumulators.
            accumulatorBindingIds = parentCtx.Accumulators
                .AddRange(GetDetachedAccumulators(parentCtx))
                .Where(i => isolatedAccumulatorTypes.Contains(i.VarInjection.Var.InstanceType, SymbolEqualityComparer.Default))
                .Select(i => i.VarInjection.Var.AbstractNode.BindingId)
                .Distinct()
                .ToImmutableArray();
        }

        // A shared instance is created once and outlives the resolve that happens to create it first,
        // so its construction does not feed the per-resolve accumulators of that resolve (an Owned<T>, for example).
        if (!isAccumulatorBoundary
            && !varCtx.Accumulators.IsDefaultOrEmpty
            && nodeTools.IsSharedInstance(var.AbstractNode.Node, varCtx.RootContext.Graph))
        {
            varCtx = varCtx with
            {
                Accumulators = varCtx.Accumulators
                    .Where(i => i.Lifetime is Singleton or Scoped)
                    .ToImmutableArray(),
                DetachedAccumulators = GetDetachedAccumulators(varCtx)
                    .AddRange(varCtx.Accumulators.Where(i => i.Lifetime is not (Singleton or Scoped)))
            };
        }

        // A local function may be declared at the root level, so it cannot read a detached accumulator
        // declared inside a lambda when the instance injects it directly (IOwned, for example).
        var isLocalFunction = localFunctions.UseFor(varCtx)
                              && (varCtx.DetachedAccumulators.IsDefaultOrEmpty
                                  || !accumulators.InjectsAccumulator(
                                      varCtx.RootContext.Graph,
                                      var.AbstractNode,
                                      varCtx.DetachedAccumulators
                                          .Select(i => i.VarInjection.Var.AbstractNode.BindingId)
                                          .ToImmutableHashSet()));
        var overrideArguments = isLocalFunction && !isBlock
            ? localFunctions.GetOverrideArguments(varCtx)
            : ImmutableArray<MdOverride>.Empty;
        // A repeated transient may share PerBlock values with its siblings. Supply those values
        // from the caller's block instead of creating them again inside its helper, see #188.
        var perBlockArguments = isLocalFunction && !isBlock ? GetPerBlockArguments(varCtx) : ImmutableArray<VarInjection>.Empty;
        foreach (var argument in perBlockArguments)
        {
            yield return Build(parentCtx.CreateChild(argument));
        }

        // An instance on a cycle through lambdas adds to the accumulators of its caller, which it gets as arguments, see #192.
        var accumulatorArguments = isLocalFunction && !isBlock
            ? localFunctions.GetAccumulatorArguments(varCtx)
            : ImmutableArray<Accumulator>.Empty;
        var accumulatorParameters = accumulatorArguments.Select(accumulator =>
        {
            var parameter = accumulator.VarInjection.Var with
            {
                Declaration = accumulator.VarInjection.Var.Declaration with { },
                NameOverride = uniqueNameProvider.GetUniqueName("accumulator")
            };
            parameter.CodeExpression = parameter.Name;
            parameter.Declaration.IsDeclared = true;
            return accumulator with { VarInjection = accumulator.VarInjection with { Var = parameter } };
        }).ToImmutableArray();
        if (!accumulatorParameters.IsEmpty)
        {
            varCtx = varCtx with
            {
                Accumulators = varCtx.Accumulators
                    .Select(accumulator =>
                    {
                        for (var index = 0; index < accumulatorArguments.Length; index++)
                        {
                            if (ReferenceEquals(accumulatorArguments[index], accumulator))
                            {
                                return accumulatorParameters[index];
                            }
                        }

                        return accumulator;
                    })
                    .ToImmutableArray()
            };
        }

        var perBlockParameters = perBlockArguments.Select(argument =>
        {
            var parameter = argument.Var with
            {
                Declaration = argument.Var.Declaration with { },
                NameOverride = uniqueNameProvider.GetUniqueName("perBlockArgument")
            };
            parameter.CodeExpression = parameter.Name;
            return argument with { Var = parameter };
        }).ToImmutableArray();
        if (!overrideArguments.IsEmpty)
        {
            // The overridden values are the parameters of the local function, so its code declares only the values it overrides itself.
            var ctxForOverrides = varCtx;
            varCtx = varCtx with
            {
                Overrides = [..overrideArguments.Select(i => nameProvider.GetOverrideVariableName(i))],
                VisibleOverrides = overrideArguments.ToDictionary(
                    i => nameProvider.GetOverrideVariableName(i),
                    i => IsMaybeOverride(ctxForOverrides, i) ? MaybeOverrideCodeBuilder.GetPresenceName(nameProvider.GetOverrideVariableName(i)) : null,
                    StringComparer.Ordinal)
            };
        }
        else if (isLocalFunction || isBlock)
        {
            // A local function and the check of a single instance are scopes of their own,
            // so the overridden values declared in them are not seen after them, see #180.
            varCtx = varCtx with { Overrides = [..varCtx.Overrides], VisibleOverrides = new Dictionary<string, string?>(varCtx.VisibleOverrides, StringComparer.Ordinal) };
        }

        // The local function of an instance on a cycle through lambdas is registered before its code is built,
        // so the lambdas in it that lead back to the instance call the function, see #192.
        string? reservedLocalFunctionName = null;
        if (isLocalFunction && !isBlock && localFunctions.IsDeferredCycle(varCtx))
        {
            reservedLocalFunctionName = uniqueNameProvider.GetUniqueName($"Create{nameFormatter.Format("{type}{tag}", var.InstanceType, currentTag)}{Names.Salt}");
            localFunctionScope.Reserve(localFunctionKey, reservedLocalFunctionName);
        }

        // The local functions generated in the code of a shared instance do not count it as created, since they can run
        // before it is created, so the function of the instance is registered before its code is built for them to call, see #202.
        if (isLocalFunction && isBlock && var.AbstractNode.ActualLifetime is Singleton or Scoped)
        {
            reservedLocalFunctionName = uniqueNameProvider.GetUniqueName($"Ensure{nameFormatter.Format("{type}{tag}", var.InstanceType, currentTag)}Exists{Names.Salt}");
            localFunctionScope.Reserve(localFunctionKey, reservedLocalFunctionName);
        }

        var mapToken =
            isLocalFunction
                ? varsMap.LocalFunction(var, lines, perBlockParameters.AddRange(accumulatorParameters.Select(i => i.VarInjection)))
                : isLazy
                    ? varsMap.Lazy(var, lines, accumulatorBindingIds, GetOverrideIsolation(varCtx))
                    : isBlock
                        ? varsMap.Block(var, lines)
                        : Disposables.Empty;
        var accumulatorBoundaryToken = isAccumulatorBoundary
            ? varsMap.AccumulatorBoundary(var, lines, accumulatorBindingIds)
            : Disposables.Empty;

        if (isLocalFunction || isLazy || isAccumulatorBoundary)
        {
            // The code of a local function and of a lambda runs when it is called, so it does not see the lock
            // that the code of the instance holds while it is created, see #205.
            varCtx = varCtx with { IsLockRequired = varCtx.RootContext.IsThreadSafeEnabled, HeldLock = null };
        }

        // The code of a local function that returns an instance is a scope of its own. Its caller may be a lambda,
        // whose local functions the function, declared at the level of its root, cannot see, and the local functions
        // created by its code may read its parameters, such as the overridden values, see #193.
        LocalFunctionScope? bodyScope = null;
        if (isLocalFunction && !isBlock)
        {
            bodyScope = new LocalFunctionScope(localFunctionScope);
            bodyScope.AddVisibleAccumulators(accumulatorParameters);
            varCtx = varCtx with { LocalFunctionScope = bodyScope };
        }

        // #174 A factory that synchronizes the creation of a shared instance by ctx.Lock
        // gets the double-checked locking even when the thread safety is disabled.
        var isContextLockUsed = isBlock
                                && var.AbstractNode.ActualLifetime is Singleton or Scoped
                                && nodeTools.UsesContextLock(var.AbstractNode.Node);
        // A single instance of a root that is not static is created under a lock of its own,
        // so creating it waits only for the instances it depends on, see #206.
        var isInstanceLock = isBlock && !varCtx.RootContext.Root.IsStatic;
        var isInstanceLockRequired = isInstanceLock && (varCtx.RootContext.IsThreadSafeEnabled || isContextLockUsed);
        string? instanceLock = null;
        if (isInstanceLock && (isInstanceLockRequired || nodeTools.UsesContextLock(var.AbstractNode.Node)))
        {
            instanceLock = GetInstanceLock(varCtx, var);
        }

        if (isBlock)
        {
            StartSingleInstanceCheck(
                varCtx with { Lines = lines, IsLockRequired = isInstanceLock ? isInstanceLockRequired : varCtx.IsLockRequired || isContextLockUsed },
                isInstanceLockRequired ? instanceLock : null);
            // The generated code holds the lock of the instance while the body of the factory runs,
            // so a lock (ctx.Lock) in the factory is redundant, see #205.
            varCtx = varCtx with
            {
                IsLockRequired = false,
                InstanceLock = instanceLock,
                HeldLock = isInstanceLockRequired && instanceLock is not null ? instanceLock : null
            };
        }

        var ctx = varCtx;
        LocalFunctionScope? accumulatorsScope = null;
        if (isLazy || isAccumulatorBoundary)
        {
            var inheritedAccumulators = ctx.Accumulators
                .Where(i => !accumulatorBindingIds.Contains(i.VarInjection.Var.AbstractNode.BindingId))
                .ToImmutableArray();
            var createdAccumulators = accumulators.CreateAccumulators(varCtx.RootContext.Graph, var.AbstractNode, acc, varsMap).ToImmutableArray();
            // The local functions of the nodes created under these accumulators are not shared with other code.
            // They are declared after this node, which declares its accumulators in its own code,
            // unless the accumulators are declared inside a lambda or inside the check of a single instance.
            accumulatorsScope = new LocalFunctionScope(inheritedAccumulators);
            if (!isLazy && !isBlock)
            {
                accumulatorsScope.AddVisibleAccumulators(createdAccumulators);
            }

            ctx = ctx with
            {
                Accumulators = inheritedAccumulators.AddRange(createdAccumulators),
                // An isolated accumulator is created anew inside the boundary, so it is no longer detached.
                DetachedAccumulators = GetDetachedAccumulators(ctx)
                    .Where(i => !accumulatorBindingIds.Contains(i.VarInjection.Var.AbstractNode.BindingId))
                    .ToImmutableArray(),
                IsFactory = !isLazy && ctx.IsFactory,
                IsDeferred = isLazy || ctx.IsDeferred,
                LocalFunctionScope = accumulatorsScope
            };
            if (isLazy)
            {
                // A lambda declares the overridden values again, and the code after it still sees the values declared before it.
                ctx = ctx with { Overrides = [], VisibleOverrides = new Dictionary<string, string?>(ctx.VisibleOverrides, StringComparer.Ordinal) };
                accumulators.BuildAccumulators(ctx with
                {
                    Accumulators = ctx.Accumulators
                        .Where(i => !isolatedAccumulatorTypes.Contains(i.VarInjection.Var.InstanceType, SymbolEqualityComparer.Default))
                        .ToImmutableArray()
                });
            }
            else
            {
                if (!ctx.IsDeferred)
                {
                    foreach (var accumulator in createdAccumulators)
                    {
                        if (accumulator.IsEmpty)
                        {
                            continue;
                        }

                        var accumulatorVar = accumulator.VarInjection.Var;
                        if (parentCtx.RootContext.ConstructionFailureAccumulators.Any(i => ReferenceEquals(i, accumulatorVar)))
                        {
                            continue;
                        }

                        var accumulatorType = typeResolver.Resolve(
                            parentCtx.RootContext.Graph.Source,
                            accumulatorVar.InstanceType);
                        parentCtx.RootContext.Lines.AppendLine(
                            $"{accumulatorType} {accumulatorVar.Name} = default({accumulatorType});");
                        accumulatorVar.Declaration.IsDeclared = true;
                        parentCtx.RootContext.ConstructionFailureAccumulators.Add(accumulatorVar);
                    }
                }

                accumulators.BuildAccumulators(
                    ctx with { Accumulators = createdAccumulators },
                    !ctx.IsDeferred);
            }
        }

        var varInjections = new List<VarInjection>();
        var.IsCreated = true;

        var builder = var.AbstractNode.Node switch
        {
            { Implementation: not null } => implementationBuilder.Build(new CodeBuilderContext(ctx, varInjections)),
            { Factory: not null } => factoryBuilder.Build(new CodeBuilderContext(ctx, varInjections)),
            _ => var.AbstractNode.Construct is not null ? constructBuilder.Build(new CodeBuilderContext(ctx, varInjections)) : null
        };

        if (builder is not null)
        {
            while (builder.MoveNext())
            {
                yield return builder.Current;
            }
        }

        if (isBlock)
        {
            FinishSingleInstanceCheck(
                varCtx with { IsLockRequired = isInstanceLock ? isInstanceLockRequired : parentCtx.IsLockRequired || isContextLockUsed },
                isContextLockUsed,
                isInstanceLockRequired);
        }

        accumulatorBoundaryToken.Dispose();
        mapToken.Dispose();

        if (accumulatorsScope is not null)
        {
            foreach (var function in accumulatorsScope.Functions)
            {
                lines.AppendLine();
                lines.AppendLines(function);
            }
        }

        // A transient instance and a shared one are emitted by two different shapes of a local function,
        // so the two branches stay guards in the order of the generated declarations.
        // ReSharper disable once ConvertIfStatementToSwitchStatement
        if (isLocalFunction && !isBlock)
        {
            // A transient instance is returned by a local function. The JIT can still inline it,
            // so the instances it creates can stay on the stack when they do not escape.
            var baseName = nameFormatter.Format("{type}{tag}", varCtx.VarInjection.Var.InstanceType, currentTag);
            var localFunction = new Lines();
            if (compilations.GetLanguageVersion(varCtx.RootContext.Graph.Source.SemanticModel.Compilation) >= LanguageVersion.CSharp9)
            {
                buildTools.AddAggressiveInlining(localFunction);
            }

            localFunctionName = reservedLocalFunctionName ?? uniqueNameProvider.GetUniqueName($"Create{baseName}{Names.Salt}");
            var parameters = string.Join(", ", overrideArguments.Select(i => GetParameter(varCtx, i))
                .Concat(accumulatorParameters.Select(i => $"{typeResolver.Resolve(varCtx.RootContext.Graph.Source, i.VarInjection.Var.InstanceType)} {i.VarInjection.Var.Name}"))
                .Concat(perBlockParameters.Select(i => $"{typeResolver.Resolve(varCtx.RootContext.Graph.Source, i.Var.InstanceType)} {i.Var.Name}")));
            localFunction.AppendLine($"{typeResolver.Resolve(varCtx.RootContext.Graph.Source, var.InstanceType)} {localFunctionName}({parameters})");
            using (localFunction.CreateBlock())
            {
                localFunction.AppendLines(lines);
                localFunction.AppendLine($"return {var.CodeExpression};");
                foreach (var function in bodyScope?.Functions ?? [])
                {
                    localFunction.AppendLine();
                    localFunction.AppendLines(function);
                }
            }

            localFunctionScope.Add(localFunctionKey, localFunctionName, localFunction);
            lines = new Lines();
            var.CodeExpression = $"{localFunctionName}({GetArguments(parentCtx, overrideArguments, accumulatorArguments, perBlockArguments)})";
        }
        else if (isLocalFunction)
        {
            var baseName = nameFormatter.Format("{type}{tag}", varCtx.VarInjection.Var.InstanceType, currentTag);
            var localFunction = new Lines();
            if (compilations.GetLanguageVersion(varCtx.RootContext.Graph.Source.SemanticModel.Compilation) >= LanguageVersion.CSharp9)
            {
                buildTools.AddAggressiveInlining(localFunction);
            }

            localFunctionName = reservedLocalFunctionName ?? uniqueNameProvider.GetUniqueName($"Ensure{baseName}Exists{Names.Salt}");
            localFunction.AppendLine($"void {localFunctionName}()");
            using (localFunction.CreateBlock())
            {
                localFunction.AppendLines(lines);
            }

            localFunctionScope.Add(localFunctionKey, localFunctionName, localFunction);
            lines = new Lines();
            lines.AppendLine($"{localFunctionName}();");
        }

        parentCtx.Lines.AppendLines(lines);
        var.Declaration.IsDeclared = true;
    }

    // A lambda that overrides a value, such as Func<T1, T>, creates anew the PerBlock instances that read the value,
    // because the instances created around the lambda read the value of that code. For example, the same code reads
    // a value that may be overridden where a lambda overrides it and where none does, and the local function of
    // an instance that reads an overridden value creates the lambdas that override it again.
    private static Func<Var, bool>? GetOverrideIsolation(CodeContext ctx)
    {
        HashSet<int>? overrideIds = null;
        foreach (var (_, id) in RootUseSiteCounter.GetDeclaredOverrides(ctx.VarInjection.Var.AbstractNode.Node))
        {
            (overrideIds ??= []).Add(id);
        }

        if (overrideIds is null)
        {
            return null;
        }

        var freeOverrides = ctx.RootContext.UseSites.FreeOverrides;
        return var => freeOverrides.TryGetValue(var.AbstractNode.BindingId, out var overrides)
                      && overrides.Any(i => overrideIds.Contains(i.Id));
    }

    private ImmutableArray<VarInjection> GetPerBlockArguments(CodeContext ctx) =>
        localFunctions.GetPerBlockArguments(ctx).Select(dependency =>
            ctx.VarsMap.GetInjection(ctx.RootContext.Graph, dependency.Injection, dependency.Source)).ToImmutableArray();

    private string GetArguments(
        CodeContext ctx,
        ImmutableArray<MdOverride> overrideArguments,
        ImmutableArray<Accumulator> accumulatorArguments,
        ImmutableArray<VarInjection> perBlockArguments) =>
        string.Join(", ", overrideArguments.Select(i => GetArgument(ctx, i))
            .Concat(accumulatorArguments.Select(i => i.VarInjection.Var.Name))
            .Concat(perBlockArguments.Select(i => i.Var.CodeExpression)));

    // A value that may be overridden is passed with whether the caller overrides it, see MaybeOverrideCodeBuilder.
    private string GetArgument(CodeContext ctx, MdOverride @override)
    {
        var name = nameProvider.GetOverrideVariableName(@override);
        if (!IsMaybeOverride(ctx, @override))
        {
            return name;
        }

        return ctx.VisibleOverrides.TryGetValue(name, out var presence)
            ? $"{name}, {presence ?? "true"}"
            : $"default({typeResolver.Resolve(ctx.RootContext.Graph.Source, @override.ContractType)}), false";
    }

    private string GetParameter(CodeContext ctx, MdOverride @override)
    {
        var name = nameProvider.GetOverrideVariableName(@override);
        var parameter = $"{typeResolver.Resolve(ctx.RootContext.Graph.Source, @override.ContractType)} {name}";
        return IsMaybeOverride(ctx, @override) ? $"{parameter}, bool {MaybeOverrideCodeBuilder.GetPresenceName(name)}" : parameter;
    }

    private static bool IsMaybeOverride(CodeContext ctx, MdOverride @override) =>
        ctx.RootContext.UseSites.MaybeOverrides.Contains(@override.Id);

    private static ImmutableArray<Accumulator> GetDetachedAccumulators(CodeContext ctx) =>
        ctx.DetachedAccumulators.IsDefault ? ImmutableArray<Accumulator>.Empty : ctx.DetachedAccumulators;

    private static bool ContainsType(ITypeSymbol type, ITypeSymbol expectedType)
    {
        if (SymbolEqualityComparer.Default.Equals(type, expectedType))
        {
            return true;
        }

        return type switch
        {
            IArrayTypeSymbol arrayType => ContainsType(arrayType.ElementType, expectedType),
            IPointerTypeSymbol pointerType => ContainsType(pointerType.PointedAtType, expectedType),
            INamedTypeSymbol namedType => namedType.TypeArguments.Any(i => ContainsType(i, expectedType)),
            _ => false
        };
    }

    private string GetInstanceLock(CodeContext ctx, Var var)
    {
        if (var.AbstractNode.ActualLifetime == PerResolve)
        {
            ctx.RootContext.PerResolveLocks.Add(var.Name);
        }
        else
        {
            ctx.RootContext.InstanceLockIsInUse = true;
        }

        return locks.GetInstanceLock(var);
    }

    private void StartSingleInstanceCheck(CodeContext ctx, string? instanceLock)
    {
        var isLockRequired = ctx.IsLockRequired;
        var var = ctx.VarInjection.Var;
        var lines = ctx.Lines;
        var compilation = var.AbstractNode.Binding.SemanticModel.Compilation;
        var checkExpression = var.InstanceType.IsValueType
            ? $"!{var.Name}{Names.CreatedValueNameSuffix}"
            : buildTools.NullCheck(compilation, var.Name);

        lines.AppendLine($"if ({checkExpression})");
        if (isLockRequired)
        {
            if (instanceLock is null && !ctx.RootContext.Root.IsStatic)
            {
                ctx.RootContext.LockIsInUse = true;
            }

            lines.IncIndent();
            if (instanceLock is not null)
            {
                locks.AddInstanceLockStatements(instanceLock, lines);
            }
            else
            {
                locks.AddLockStatements(ctx.RootContext.Root.IsStatic, lines, false);
            }

            lines.IncIndent();
            lines.AppendLine($"if ({checkExpression})");
        }

        lines.AppendLine(BlockStart);
        lines.IncIndent();
    }

    private void FinishSingleInstanceCheck(CodeContext ctx, bool isContextLockUsed, bool isInstanceLockHeld)
    {
        var var = ctx.VarInjection.Var;
        var lines = ctx.Lines;
        if (var.AbstractNode.ActualLifetime is Singleton or Scoped && nodeTools.IsDisposableAny(var.AbstractNode.Node))
        {
            var parent = "";
            if (var.AbstractNode.ActualLifetime == Singleton && constructors.IsEnabled(ctx.RootContext.Graph))
            {
                parent = string.IsNullOrWhiteSpace(ctx.RootContext.Graph.Source.Hints.ScopeMethodName)
                    ? $"{Names.RootFieldName}."
                    : $"{Names.RootVarName}.";
            }

            // The lock of the instance does not guard the disposables shared by the instances of the composition.
            if (isInstanceLockHeld)
            {
                ctx.RootContext.LockIsInUse = true;
                locks.AddLockStatements(false, lines, false);
                lines.AppendLine(BlockStart);
                lines.IncIndent();
            }

            if (var.AbstractNode.ActualLifetime == Scoped)
            {
                // A scope has no array of disposables until it creates its first scoped disposable instance.
                lines.AppendLine($"if ({Names.DisposablesFieldName} == null) {Names.DisposablesFieldName} = new object[{Names.ScopedDisposablesCountConstName}];");
            }

            lines.AppendLine($"{parent}{Names.DisposablesFieldName}[{parent}{Names.DisposeIndexFieldName}++] = {var.Name};");
            if (isInstanceLockHeld)
            {
                lines.DecIndent();
                lines.AppendLine(BlockFinish);
            }
        }

        if (var.InstanceType.IsValueType)
        {
            if (var.AbstractNode.ActualLifetime is not Transient and not PerBlock && (ctx.RootContext.IsThreadSafeEnabled || isContextLockUsed))
            {
                lines.AppendLine($"{Names.SystemNamespace}Threading.Thread.MemoryBarrier();");
            }

            lines.AppendLine($"{var.Name}{Names.CreatedValueNameSuffix} = true;");
        }

        lines.DecIndent();
        lines.AppendLine(BlockFinish);
        if (ctx.IsLockRequired)
        {
            lines.DecIndent();
            lines.DecIndent();
        }

        lines.AppendLine();
    }
}
