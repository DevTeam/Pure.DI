// ReSharper disable ConvertIfStatementToReturnStatement
// ReSharper disable InvertIf

// ReSharper disable UseCollectionExpression
namespace Pure.DI.Core.Code;

sealed class FactoryRewriter(
    IArguments arguments,
    ICompilations compilations,
    ITypeResolver typeResolver,
    ILocks locks,
    FactoryRewriterContext ctx)
    : CSharpSyntaxRewriter, IFactoryRewriter
{
    private static readonly AttributeListSyntax MethodImplAttribute = SyntaxFactory.AttributeList().AddAttributes(
        SyntaxFactory.Attribute(
            SyntaxFactory.IdentifierName(Names.MethodImplAttributeName),
            SyntaxFactory.AttributeArgumentList().AddArguments(
                    SyntaxFactory.AttributeArgument(
                        SyntaxFactory.CastExpression(SyntaxFactory.ParseTypeName($"{Names.MethodImplOptionsName}"), SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(256)))))
                .WithTrailingTrivia(SyntaxTriviaList.Create(SyntaxFactory.SyntaxTrivia(SyntaxKind.WhitespaceTrivia, " ")))));

    private static readonly IdentifierNameSyntax InjectionMarkerExpression = SyntaxFactory.IdentifierName(Names.InjectionMarker);
    private static readonly IdentifierNameSyntax InitializationMarkerExpression = SyntaxFactory.IdentifierName(Names.InitializationMarker);
    private static readonly IdentifierNameSyntax OverrideMarkerExpression = SyntaxFactory.IdentifierName(Names.OverrideMarker);
    private readonly IParameterSymbol? _contextSymbol = ctx.Factory.Source.Context.SyntaxTree == ctx.Factory.Source.SemanticModel.SyntaxTree
        ? ctx.Factory.Source.SemanticModel.GetDeclaredSymbol(ctx.Factory.Source.Context)
        : null;
    private LambdaExpressionSyntax? _rootLambda;
    private CodeContext? _ctx;
    private int _nestedBlockCounter;
    private int _nestedFunctionCounter;

    public bool IsFinishMarkRequired { get; private set; }

    public LambdaExpressionSyntax Rewrite(CodeContext codeCtx, LambdaExpressionSyntax lambda)
    {
        _ctx = codeCtx;
        _rootLambda = lambda;
        var rewritten = (LambdaExpressionSyntax)Visit(lambda);
        // The finish label is emitted only when the code that is left jumps to it, because the rewrite
        // can remove a branch of the factory, see #205.
        IsFinishMarkRequired = HasFinishMark(rewritten);
        return rewritten;
    }

    private bool HasFinishMark(SyntaxNode node)
    {
        foreach (var descendant in node.DescendantNodes())
        {
            if (descendant is GotoStatementSyntax { Expression: IdentifierNameSyntax label }
                && string.Equals(label.Identifier.Text, ctx.FinishLabel, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        _nestedFunctionCounter++;
        try
        {
            node = ReplaceByBlockLambdaIfNeeded(node);
            return base.VisitSimpleLambdaExpression(node);
        }
        finally
        {
            _nestedFunctionCounter--;
        }
    }

    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        try
        {
            _nestedFunctionCounter++;
            node = ReplaceByBlockLambdaIfNeeded(node);
            var processedNode = base.VisitParenthesizedLambdaExpression(node);
            if (_nestedBlockCounter > 0
                || processedNode is not ParenthesizedLambdaExpressionSyntax lambda
                || compilations.GetLanguageVersion(ctx.Factory.Source.SemanticModel.Compilation) < LanguageVersion.CSharp10)
            {
                return processedNode;
            }

            return lambda.AddAttributeLists(MethodImplAttribute);
        }
        finally
        {
            _nestedFunctionCounter--;
        }
    }

    // The return statements of a local function or of an anonymous method in a factory belong to them, not to the factory
    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        _nestedFunctionCounter++;
        try
        {
            return base.VisitLocalFunctionStatement(node);
        }
        finally
        {
            _nestedFunctionCounter--;
        }
    }

    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
    {
        _nestedFunctionCounter++;
        try
        {
            return base.VisitAnonymousMethodExpression(node);
        }
        finally
        {
            _nestedFunctionCounter--;
        }
    }

    // The generated code already holds the lock of the instance while the factory runs,
    // so a lock (ctx.Lock) in the body of the factory adds nothing, see #205.
    public override SyntaxNode? VisitLockStatement(LockStatementSyntax node)
    {
        // A nested lambda or a local function runs later, outside the lock that is held now, so its own lock stays.
        if (_nestedFunctionCounter != 1
            || node.Expression is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax identifierName,
                Name.Identifier.Text: nameof(IContext.Lock)
            }
            || !IsContextIdentifier(identifierName))
        {
            return base.VisitLockStatement(node);
        }

        var heldLock = _ctx?.HeldLock;
        if (heldLock is null || !string.Equals(GetLockName(), heldLock, StringComparison.Ordinal))
        {
            return base.VisitLockStatement(node);
        }

        // The lock is redundant, so only its body stays, but the body is rewritten as usual.
        var visited = (LockStatementSyntax)base.VisitLockStatement(node)!;
        return visited.Statement
            .WithLeadingTrivia(node.GetLeadingTrivia())
            .WithTrailingTrivia(node.GetTrailingTrivia());
    }

    // A condition that is a constant after the rewrite of ctx.IsLockRequired is folded, see #205.
    public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
    {
        var statement = (IfStatementSyntax)base.VisitIfStatement(node)!;
        var condition = GetConstantCondition(statement.Condition);
        if (condition is null)
        {
            return statement;
        }

        var branch = condition.Value ? statement.Statement : statement.Else?.Statement;
        var removed = condition.Value ? statement.Else?.Statement : statement.Statement;
        // The injections and overrides of the removed branch are recorded in the order of the factory,
        // so a branch that performs them cannot be removed without breaking the order, see #205.
        if (removed is not null && HasContextActions(removed))
        {
            return statement;
        }

        if (branch is null)
        {
            // An if statement without an else branch and with a false condition has no effect,
            // so it is removed from the enclosing list of statements, if any. The rewritten statement
            // is not attached to the tree, so the parent of the original one tells about the list.
            return node.Parent is BlockSyntax or SwitchSectionSyntax
                ? null
                : SyntaxFactory.EmptyStatement()
                    .WithLeadingTrivia(statement.GetLeadingTrivia())
                    .WithTrailingTrivia(statement.GetTrailingTrivia());
        }

        return branch
            .WithLeadingTrivia(statement.GetLeadingTrivia())
            .WithTrailingTrivia(statement.GetTrailingTrivia());
    }

    // The expression is folded only when it is a conditional expression, so the result is never null.
    public override SyntaxNode VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var expression = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        var condition = GetConstantCondition(expression.Condition);
        if (condition is null)
        {
            return expression;
        }

        var branch = condition.Value ? expression.WhenTrue : expression.WhenFalse;
        var removed = condition.Value ? expression.WhenFalse : expression.WhenTrue;
        if (HasContextActions(removed))
        {
            return expression;
        }

        return branch
            .WithLeadingTrivia(expression.GetLeadingTrivia())
            .WithTrailingTrivia(expression.GetTrailingTrivia());
    }

    // Tells whether the code performs an action that the factory builder places by its order in the factory.
    private static bool HasContextActions(SyntaxNode node)
    {
        foreach (var descendant in node.DescendantNodes())
        {
            if (descendant is not IdentifierNameSyntax identifier)
            {
                continue;
            }

            var name = identifier.Identifier.Text;
            if (name == Names.InjectionMarker
                || name == Names.InitializationMarker
                || name == Names.OverrideMarker)
            {
                return true;
            }
        }

        return false;
    }

    // Gets the value of a condition that consists of boolean literals only. A non-constant operand
    // that C# would evaluate is never dropped, because it can have a side effect, see #205.
    private static bool? GetConstantCondition(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.TrueLiteralExpression }:
                    return true;

                case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.FalseLiteralExpression }:
                    return false;

                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    continue;

                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } notExpression:
                    return GetConstantCondition(notExpression.Operand) switch
                    {
                        true => false,
                        false => true,
                        _ => null
                    };

                case BinaryExpressionSyntax binaryExpression:
                    var left = GetConstantCondition(binaryExpression.Left);
                    var right = GetConstantCondition(binaryExpression.Right);
                    return binaryExpression.Kind() switch
                    {
                        SyntaxKind.LogicalAndExpression => left switch
                        {
                            // The right operand is not evaluated by C# either.
                            false => false,
                            true => right,
                            // The value of the left operand decides whether it is evaluated, so it stays.
                            _ => null
                        },
                        SyntaxKind.LogicalOrExpression => left switch
                        {
                            // The right operand is not evaluated by C# either.
                            true => true,
                            false => right,
                            // The value of the left operand decides whether it is evaluated, so it stays.
                            _ => null
                        },
                        _ => null
                    };

                default:
                    return null;
            }
        }
    }

    public override SyntaxNode? VisitBlock(BlockSyntax block)
    {
        _nestedBlockCounter++;
        try
        {
            if (_nestedFunctionCounter == 1 && _nestedBlockCounter == 1)
            {
                var statements = new List<StatementSyntax>(block.Statements.Count);
                foreach (var statement in block.Statements)
                {
                    var curStatement = statement;
                    if (curStatement is ReturnStatementSyntax { Expression: {} returnBody })
                    {
                        curStatement = CreateAssignmentExpression(returnBody)
                            .WithLeadingTrivia(statement.GetLeadingTrivia())
                            .WithTrailingTrivia(statement.GetTrailingTrivia());
                    }
                    else
                    {
                        // A statement can be removed by the rewrite, for example an if statement
                        // whose condition is a constant after the rewrite of ctx.IsLockRequired, see #205.
                        if (Visit(curStatement) is not StatementSyntax visited)
                        {
                            continue;
                        }

                        curStatement = visited;
                    }

                    statements.Add(curStatement);
                }

                return SyntaxFactory.Block(statements);
            }
            else
            {
                return base.VisitBlock(block);
            }
        }
        finally
        {
            _nestedBlockCounter--;
        }
    }

    private T ReplaceByBlockLambdaIfNeeded<T>(T node) where T: LambdaExpressionSyntax
    {
        if (_nestedFunctionCounter > 1 && node.ExpressionBody is {} expressionBody && GetContextAction(expressionBody) is not null)
        {
            node = (T)node.WithExpressionBody(null).WithBlock(
                SyntaxFactory.Block(
                    SyntaxFactory.ExpressionStatement(expressionBody).WithLeadingTrivia(SyntaxFactory.LineFeed).WithTrailingTrivia(SyntaxFactory.LineFeed)
                )
            );
        }

        return node;
    }

    public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
    {
        if (_nestedFunctionCounter == 1 && node.Expression is {} returnBody)
        {
            var prefix = GetPrefix(node);
            return SyntaxFactory.Block(
                    CreateAssignmentExpression(returnBody)
                        .WithLeadingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).Add(prefix).Add(SyntaxFactory.Tab)),
                    SyntaxFactory.GotoStatement(
                        SyntaxKind.GotoStatement,
                        SyntaxFactory.IdentifierName(ctx.FinishLabel).WithLeadingTrivia(SyntaxFactory.Space))
                        .WithLeadingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).Add(prefix).Add(SyntaxFactory.Tab))
                        .WithTrailingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).Add(prefix))
                )
                .WithLeadingTrivia(prefix)
                .WithTrailingTrivia(SyntaxFactory.LineFeed);
        }

        return base.VisitReturnStatement(node);
    }

    private ExpressionStatementSyntax CreateAssignmentExpression(SyntaxNode returnBody) =>
        SyntaxFactory.ExpressionStatement(
            SyntaxFactory.AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                SyntaxFactory.IdentifierName(ctx.VarInjection.Var.Name).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space),
                (ExpressionSyntax)Visit(returnBody).WithLeadingTrivia(SyntaxFactory.Space)));

    private (InvocationExpressionSyntax invocation, string name)? GetContextAction(ExpressionSyntax expression)
    {
        if (expression is not InvocationExpressionSyntax
            {
                ArgumentList.Arguments.Count: > 0,
                Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax context } memberAccessExpression
            } invocation
            || !IsContextIdentifier(context))
        {
            return null;
        }

        return memberAccessExpression.Name switch
        {
            GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } genericName => (invocation, genericName.Identifier.Text),
            IdentifierNameSyntax identifierName => (invocation, identifierName.Identifier.Text),
            _ => null
        };
    }

    public override SyntaxNode VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        node = (ExpressionStatementSyntax)base.VisitExpressionStatement(node)!;
        if (GetContextAction(node.Expression) is not var (invocation, name))
        {
            return node;
        }

        ExpressionSyntax? expressionSyntax = null;
        var processed = name switch
        {
            nameof(IContext.Inject) => TryInject(invocation, out expressionSyntax),
            nameof(IContext.BuildUp) => TryInitialize(invocation, out expressionSyntax),
            nameof(IContext.Override) or nameof(IContext.Let) => TryOverride(invocation, out expressionSyntax),
            _ => false
        };

        if (!processed || expressionSyntax is null)
        {
            return node;
        }

        SyntaxNode newNode;
        if (node.Parent is null or BlockSyntax)
        {
            newNode = SyntaxFactory.ExpressionStatement(expressionSyntax)
                .WithLeadingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).AddRange(node.GetLeadingTrivia()))
                .WithTrailingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).AddRange(node.GetTrailingTrivia()));
        }
        else
        {
            var firstAncestor = node.Ancestors().FirstOrDefault();
            var prefix = firstAncestor?.GetLeadingTrivia() ?? new SyntaxTriviaList().Add(SyntaxFactory.LineFeed);
            newNode = SyntaxFactory.Block().AddStatements(
                    SyntaxFactory.ExpressionStatement(expressionSyntax)
                        .WithLeadingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).AddRange(node.GetLeadingTrivia()))
                        .WithTrailingTrivia(new SyntaxTriviaList().Add(SyntaxFactory.LineFeed).AddRange(prefix)))
                .WithLeadingTrivia(prefix)
                .WithTrailingTrivia(node.GetTrailingTrivia());
        }

        return newNode;
    }

    public override SyntaxNode? VisitSwitchSection(SwitchSectionSyntax node)
    {
        var visited = (SwitchSectionSyntax?)base.VisitSwitchSection(node);
        if (visited is null)
        {
            return null;
        }

        // When ctx.Inject (or similar context action) is used directly inside a switch
        // case without an explicit block, VisitExpressionStatement wraps the inject call
        // in a new Block to keep the local variable in scope. However, this leaves any
        // following statements (such as `return workerA;`) outside the new block, which
        // causes a compile error: the local variable is not visible outside the block.
        // To fix this, if any statement in the section became a Block, we merge all
        // statements into a single Block so they share the same scope.
        if (visited.Statements.Count > 1 && visited.Statements.Any(s => s is BlockSyntax))
        {
            var mergedStatements = new List<StatementSyntax>(visited.Statements.Count);
            foreach (var statement in visited.Statements)
            {
                if (statement is BlockSyntax innerBlock)
                {
                    mergedStatements.AddRange(innerBlock.Statements);
                }
                else
                {
                    mergedStatements.Add(statement);
                }
            }

            var firstStatement = visited.Statements[0];
            var lastStatement = visited.Statements[^1];
            var mergedBlock = SyntaxFactory.Block(mergedStatements)
                .WithLeadingTrivia(firstStatement.GetLeadingTrivia())
                .WithTrailingTrivia(lastStatement.GetTrailingTrivia());

            return visited.WithStatements(new SyntaxList<StatementSyntax>(mergedBlock));
        }

        return visited;
    }

    private static SyntaxTrivia GetPrefix(SyntaxNode node)
    {
        var leadingTrivia = node.GetLeadingTrivia();
        for (var i = leadingTrivia.Count - 1; i >= 0; i--)
        {
            var trivia = leadingTrivia[i];
            if (trivia.IsKind(SyntaxKind.WhitespaceTrivia))
            {
                return trivia;
            }
        }

        return SyntaxFactory.Tab;
    }

    private bool TryInject(
        InvocationExpressionSyntax invocation,
        [NotNullWhen(true)] out ExpressionSyntax? expressionSyntax)
    {
        var value = invocation.ArgumentList.Arguments.Count switch
        {
            1 => invocation.ArgumentList.Arguments[0].Expression,
            2 => arguments.GetArgs(invocation.ArgumentList, "tag", "value").Last()?.Expression,
            _ => null
        };

        switch (value)
        {
            case IdentifierNameSyntax identifierName:
                ctx.Injections.Add(new Injection(identifierName.Identifier.Text, false));
            {
                expressionSyntax = InjectionMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
                return true;
            }

            case DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax singleVariableDesignationSyntax }:
                ctx.Injections.Add(new Injection(singleVariableDesignationSyntax.Identifier.Text, true));
            {
                expressionSyntax = InjectionMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
                return true;
            }

            case DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax }:
                ctx.Injections.Add(new Injection("_", false));
            {
                expressionSyntax = InjectionMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
                return true;
            }
        }

        expressionSyntax = null;
        return false;
    }

    private bool TryInitialize(
        InvocationExpressionSyntax invocation,
        [NotNullWhen(true)] out ExpressionSyntax? expressionSyntax)
    {
        var value = invocation.ArgumentList.Arguments.Count switch
        {
            1 => invocation.ArgumentList.Arguments[0].Expression,
            _ => null
        };

        switch (value)
        {
            case IdentifierNameSyntax identifierName:
                ctx.Initializers.Add(new Initializer(identifierName.Identifier.Text));
            {
                expressionSyntax = InitializationMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
                return true;
            }

            case DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax singleVariableDesignationSyntax }:
                ctx.Initializers.Add(new Initializer(singleVariableDesignationSyntax.Identifier.Text));
            {
                expressionSyntax = InitializationMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
                return true;
            }
        }

        expressionSyntax = null;
        return false;
    }

    private static bool TryOverride(InvocationExpressionSyntax invocation, out ExpressionSyntax? expressionSyntax)
    {
        var value = invocation.ArgumentList.Arguments.Count > 0 ? invocation.ArgumentList.Arguments[0].Expression : null;
        if (value == null)
        {
            expressionSyntax = null;
            return false;
        }

        expressionSyntax = OverrideMarkerExpression.WithLeadingTrivia(invocation.GetLeadingTrivia()).WithTrailingTrivia(invocation.GetTrailingTrivia());
        return true;
    }

    private bool IsContextIdentifier(IdentifierNameSyntax identifierName)
    {
        if (identifierName.Identifier.Text != ctx.Factory.Source.Context.Identifier.Text)
        {
            return false;
        }

        var semanticModel = ctx.Factory.Source.SemanticModel;
        var nearestLocalFunction = identifierName
            .Ancestors()
            .OfType<LocalFunctionStatementSyntax>()
            .FirstOrDefault(localFunction => localFunction.ParameterList.Parameters.Any(parameter => parameter.Identifier.Text == identifierName.Identifier.Text));

        if (nearestLocalFunction is not null)
        {
            return false;
        }

        var nearestLambda = identifierName
            .AncestorsAndSelf()
            .OfType<LambdaExpressionSyntax>()
            .FirstOrDefault(lambda => LambdaDeclaresParameter(lambda, identifierName.Identifier.Text));

        if (nearestLambda is not null && !ReferenceEquals(nearestLambda, _rootLambda))
        {
            return false;
        }

        if (_contextSymbol is not null && identifierName.SyntaxTree == semanticModel.SyntaxTree)
        {
            var symbol = semanticModel.GetSymbolInfo(identifierName).Symbol;
            return symbol is not null && SymbolEqualityComparer.Default.Equals(symbol, _contextSymbol);
        }

        if (_rootLambda is null)
        {
            return false;
        }

        return nearestLambda is null || ReferenceEquals(nearestLambda, _rootLambda);
    }

    // The name of the lock that describes ctx.Lock in the factory, see #206.
    private string GetLockName()
    {
        switch (_ctx)
        {
            // ctx.Lock is the lock of the instance that the factory creates.
            case { InstanceLock: {} instanceLock, RootContext.Root.IsStatic: false }:
                return instanceLock;

            case {} codeCtx:
                codeCtx.RootContext.LockIsInUse = true;
                break;
        }

        return locks.GetContextLockName(_ctx?.RootContext.Root.IsStatic == true);
    }

    private static bool LambdaDeclaresParameter(LambdaExpressionSyntax lambda, string name) =>
        lambda switch
        {
            SimpleLambdaExpressionSyntax { Parameter.Identifier.Text: var parameterName } => parameterName == name,
            ParenthesizedLambdaExpressionSyntax parenthesized => parenthesized.ParameterList.Parameters.Any(parameter => parameter.Identifier.Text == name),
            _ => false
        };

    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        if (node.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            && node is { Expression: IdentifierNameSyntax identifierName }
            && IsContextIdentifier(identifierName))
        {
            switch (node.Name.Identifier.Text)
            {
                case nameof(IContext.Tag):
                    return SyntaxFactory.ParseExpression($"{ctx.VarInjection.Injection.Tag.ValueToString()}");

                case nameof(IContext.ConsumerTypes):
                    var consumers = GetConsumers(_ctx!.RootContext.Graph.Source).ToList();
                    return SyntaxFactory.ParseExpression($"new {Names.SystemNamespace}Type[{consumers.Count}]{{{string.Join(", ", consumers)}}}");

                case nameof(IContext.ConsumerType):
                    var consumer = GetConsumers(_ctx!.RootContext.Graph.Source).First();
                    return SyntaxFactory.ParseExpression(consumer);

                case nameof(IContext.Lock):
                    return SyntaxFactory.ParseExpression(GetLockName());

                case nameof(IContext.DependencyCount):
                    var dependencyCount = _ctx!.RootContext.Graph.Graph.TryGetInEdges(_ctx.VarInjection.Var.AbstractNode.Node, out var edges)
                        ? edges.Count
                        : 0;
                    return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(dependencyCount));

                case nameof(IContext.IsLockRequired):
                    // A nested lambda or a local function runs when it is called, that is, after the lock of the instance
                    // is released, so it answers the same question the code of such a function asks itself, see #205.
                    var isLockRequired = _nestedFunctionCounter > 1
                        ? _ctx?.RootContext.IsThreadSafeEnabled == true
                        : _ctx?.IsLockRequired == true;
                    return isLockRequired
                        ? SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression,  SyntaxFactory.Token(SyntaxKind.TrueKeyword))
                        : SyntaxFactory.LiteralExpression(SyntaxKind.FalseLiteralExpression, SyntaxFactory.Token(SyntaxKind.FalseKeyword));

                case nameof(IContext.RootType):
                    {
                        // #154 When a user root's per-block lambda body is generated inside a wrapping lightweight
                        // root (LightweightKind.RootsProvider), the surrounding RootContext points to the wrapping
                        // instance and ctx.RootType would otherwise be the lightweight root type. The user expects
                        // ctx.RootType to match the type passed to Resolve<T>(), so we look up the actual user root.
                        var rootContext = _ctx!.RootContext;
                        var rootType = GetOwningRoot()?.Injection.Type ?? rootContext.Root.Injection.Type;
                        return SyntaxFactory.ParseExpression($"typeof({typeResolver.ResolveRuntime(rootContext.Graph.Source, rootType)})");
                    }

                case nameof(IContext.RootName):
                    {
                        // #154 The name has to describe the user root the same way ctx.RootType does: an anonymous
                        // root has no name of its own, so the name of its type is used instead of the generated
                        // member name (RootNN/LightRootNN).
                        var owningRoot = GetOwningRoot() ?? _ctx!.RootContext.Root;
                        var rootName = owningRoot.IsPublic
                            ? owningRoot.Name
                            : owningRoot.Injection.Type.Name;
                        if (rootName.Length == 0)
                        {
                            rootName = owningRoot.DisplayName;
                        }

                        return SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(rootName));
                    }
            }
        }

        return base.VisitMemberAccessExpression(node);
    }

    // #154 Returns the user root which is being resolved from the current factory. When the factory body is
    // generated inside a wrapping lightweight root (LightweightKind.RootsProvider), the RootContext describes
    // that wrapper, so the actual user root is looked up by matching a non-wrapper root type against a node in
    // the Parents chain or the current variable. Returns null when the RootContext already describes the user root.
    private Root? GetOwningRoot()
    {
        var rootContext = _ctx!.RootContext;
        if (rootContext.Root.Source.LightweightKind != LightweightKind.RootsProvider)
        {
            return null;
        }

        foreach (var candidate in rootContext.Graph.Roots)
        {
            if (candidate.Source.LightweightKind == LightweightKind.RootsProvider)
            {
                continue;
            }

            var candidateType = candidate.Injection.Type;
            if (_ctx.Parents.Any(parent => SymbolEqualityComparer.Default.Equals(parent.Var.AbstractNode.Node.Type, candidateType))
                || SymbolEqualityComparer.Default.Equals(_ctx.VarInjection.Var.AbstractNode.Node.Type, candidateType))
            {
                return candidate;
            }
        }

        return null;
    }

    internal record Injection(string VariableName, bool DeclarationRequired);

    internal record Initializer(string VariableName);

    private IEnumerable<string> GetConsumers(MdSetup setup)
    {
        foreach (var parent in _ctx?.Parents.Reverse() ?? [])
        {
            yield return $"typeof({typeResolver.ResolveRuntime(setup, parent.Var.InstanceType)})";
        }

        yield return $"typeof({_ctx!.RootContext.Graph.Source.Name.FullName})";
    }
}
