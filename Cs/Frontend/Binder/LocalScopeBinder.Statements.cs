using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cs
{
    // Structured statement binding and switch lowering
    internal sealed partial class LocalScopeBinder : Binder
    {
        // Resource acquisition is bound before the protected body and disposal lowering
        private BoundStatement BindUsingStatement(UsingStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            if (node.AwaitKeyword.Span.Length != 0)
                return BindAwaitUsingStatement(node, context, diagnostics);

            var scope = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing);

            if (node.Declaration is not null)
            {
                var declarations = scope.BindUsingResourceDeclaration(node, node.Declaration, context, diagnostics);
                var body = scope.BindStatement(node.Statement, context, diagnostics);
                return new BoundUsingStatement(node, declarations, expressionOpt: null, body);
            }

            if (node.Expression is null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING000",
                    DiagnosticSeverity.Error,
                    "A using statement requires a resource expression or resource declaration.",
                    new Location(context.SemanticModel.SyntaxTree, node.Span)));

                var body = scope.BindStatement(node.Statement, context, diagnostics);
                return new BoundUsingStatement(
                    node,
                    ImmutableArray<BoundLocalDeclarationStatement>.Empty,
                    new BoundBadExpression(node),
                    body);
            }

            var expression = BindExpression(node.Expression, context, diagnostics);
            if (expression.Type is NullTypeSymbol or DefaultLiteralTypeSymbol &&
                DeclarationBuilder.TryFindSystemType(context.Compilation.GlobalNamespace, "IDisposable", 0, out var disposableType))
            {
                expression = ApplyConversion(
                    exprSyntax: node.Expression,
                    expr: expression,
                    targetType: disposableType,
                    diagnosticNode: node.Expression,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);
            }
            ValidateUsingResource(expression.Type, node.Expression, node.Expression, context, diagnostics);

            var expressionBody = scope.BindStatement(node.Statement, context, diagnostics);
            return new BoundUsingStatement(node, ImmutableArray<BoundLocalDeclarationStatement>.Empty, expression, expressionBody);
        }
        private BoundStatement BindLockStatement(
            LockStatementSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var expression = BindExpression(node.Expression, context, diagnostics);
            bool hasErrors = expression.HasErrors;

            if (!expression.HasErrors &&
                expression.Type is not ErrorTypeSymbol &&
                !IsValidLockTargetType(expression.Type))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_LOCK001",
                    DiagnosticSeverity.Error,
                    $"'{expression.Type.Name}' is not a reference type as required by the lock statement.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));
                hasErrors = true;
            }

            if (IsSystemThreadingLockType(expression.Type))
            {
                if (!ValidateSystemThreadingLockType((NamedTypeSymbol)expression.Type, node.Expression, context, diagnostics))
                    hasErrors = true;

                if (context.ContainingSymbol is MethodSymbol methodSymbol && methodSymbol.IsAsync)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_LOCK004",
                        DiagnosticSeverity.Error,
                        "A lock statement on a value of type 'System.Threading.Lock' cannot be used in an async method or async lambda expression.",
                        new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));
                    hasErrors = true;
                }
            }

            if (IsInvalidEmbeddedStatement(node.Statement))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_STMT001",
                    DiagnosticSeverity.Error,
                    "Embedded statement cannot be a declaration or labeled statement.",
                    new Location(context.SemanticModel.SyntaxTree, node.Statement.Span)));
                hasErrors = true;
            }

            var scope = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing) { _inLockBody = true };
            var body = scope.BindStatement(node.Statement, context, diagnostics);
            return new BoundLockStatement(node, expression, body, hasErrors);
        }

        private static bool IsValidLockTargetType(TypeSymbol type)
        {
            if (type is NullTypeSymbol)
                return true;

            if (type.IsReferenceType)
                return true;

            if (type is TypeParameterSymbol typeParameter)
                return !typeParameter.IsValueType;

            return false;
        }

        private static bool IsInvalidEmbeddedStatement(StatementSyntax statement)
            => statement is LocalDeclarationStatementSyntax or LabeledStatementSyntax or LocalFunctionStatementSyntax;

        private static bool IsSystemThreadingLockType(TypeSymbol type)
        {
            if (type is not NamedTypeSymbol named)
                return false;

            var definition = named.OriginalDefinition;
            return definition.Arity == 0 &&
                   definition.Name == "Lock" &&
                   IsNamespaceFullName(definition.ContainingSymbol, "System.Threading");
        }

        private static bool ValidateSystemThreadingLockType(
            NamedTypeSymbol lockType,
            SyntaxNode diagnosticNode,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var enterScope = FindUniquePublicParameterlessInstanceMethod(lockType, "EnterScope");
            if (enterScope is null ||
                enterScope.ReturnType is not NamedTypeSymbol scopeType ||
                scopeType.Arity != 0 ||
                scopeType.Name != "Scope" ||
                scopeType.TypeKind != TypeKind.Struct ||
                !scopeType.IsRefLikeType ||
                scopeType.DeclaredAccessibility != Accessibility.Public ||
                !ReferenceEquals(scopeType.ContainingSymbol, lockType.OriginalDefinition))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_LOCK002",
                    DiagnosticSeverity.Error,
                    "Missing compiler required member 'System.Threading.Lock.EnterScope'.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return false;
            }

            var dispose = FindUniquePublicParameterlessInstanceMethod(scopeType, "Dispose");
            if (dispose is null || dispose.ReturnType.SpecialType != SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_LOCK003",
                    DiagnosticSeverity.Error,
                    "Missing compiler required member 'System.Threading.Lock.Scope.Dispose'.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return false;
            }

            return true;
        }

        private static MethodSymbol? FindUniquePublicParameterlessInstanceMethod(NamedTypeSymbol type, string name)
        {
            MethodSymbol? result = null;
            var members = type.GetMembers();
            for (int i = 0; i < members.Length; i++)
            {
                if (members[i] is not MethodSymbol method ||
                    method.Name != name ||
                    method.IsStatic ||
                    method.IsConstructor ||
                    method.DeclaredAccessibility != Accessibility.Public ||
                    method.Parameters.Length != 0 ||
                    method.TypeParameters.Length != 0)
                {
                    continue;
                }

                if (result is not null)
                    return null;

                result = method;
            }

            return result;
        }

        private ImmutableArray<BoundLocalDeclarationStatement> BindUsingResourceDeclaration(
            UsingStatementSyntax ownerSyntax,
            VariableDeclarationSyntax declaration,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var isVar = IsVar(declaration.Type);
            var isScoped = declaration.Type is ScopedTypeSyntax;
            TypeSyntax typeSyntax = declaration.Type is ScopedTypeSyntax scopedType ? scopedType.Type : declaration.Type;
            var isRefLocal = typeSyntax is RefTypeSyntax;
            if (typeSyntax is RefTypeSyntax refType)
                typeSyntax = refType.Type;

            if (isRefLocal)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING_REF000",
                    DiagnosticSeverity.Error,
                    "A using local cannot be a ref local.",
                    new Location(context.SemanticModel.SyntaxTree, declaration.Type.Span)));
            }

            TypeSymbol? explicitType = null;
            if (!isVar)
                explicitType = BindType(typeSyntax, context, diagnostics);

            var builder = ImmutableArray.CreateBuilder<BoundLocalDeclarationStatement>(declaration.Variables.Count);
            for (int i = 0; i < declaration.Variables.Count; i++)
            {
                var v = declaration.Variables[i];
                if (v.Initializer is null)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_USING_INIT000",
                        DiagnosticSeverity.Error,
                        "A using resource declaration must be initialized.",
                        new Location(context.SemanticModel.SyntaxTree, v.Span)));
                }

                var bound = BindSingleDeclarator(
                    ownerSyntax,
                    v,
                    isVar,
                    explicitType,
                    isRefLocal,
                    isConst: false,
                    isUsing: true,
                    isScoped,
                    context,
                    diagnostics);

                if (bound is BoundLocalDeclarationStatement localDeclaration)
                    builder.Add(localDeclaration);
            }

            return builder.ToImmutable();
        }
        private void ValidateUsingResource(
            TypeSymbol resourceType,
            ExpressionSyntax? resourceExpressionSyntax,
            SyntaxNode diagnosticNode,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (_awaitUsingScope)
                return;

            if (resourceType.Kind == SymbolKind.Error)
                return;

            if (resourceType.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING_DISPOSE000",
                    DiagnosticSeverity.Error,
                    "A using resource cannot be of type 'void'.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return;
            }

            if (resourceType is NamedTypeSymbol nt && nt.IsRefLikeType && FindAccessibleDisposeMethod(resourceType) is not null)
                return;

            if (!DeclarationBuilder.TryFindSystemType(context.Compilation.GlobalNamespace, "IDisposable", 0, out var disposableType))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_USING_DISPOSE001",
                    DiagnosticSeverity.Error,
                    "Type 'System.IDisposable' is required for using statements.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return;
            }

            var conversionSyntax = resourceExpressionSyntax
                ?? MakeIdentifierName(resourceType.Name, diagnosticNode.Span);
            var dummy = new BoundTypeOnlyExpression(conversionSyntax, resourceType);
            var conversion = ClassifyConversion(dummy, disposableType, context);
            if (conversion.Exists && conversion.IsImplicit)
                return;
            diagnostics.Add(new Diagnostic(
                "CN_USING_DISPOSE002",
                DiagnosticSeverity.Error,
                $"Type '{resourceType.Name}' used in a using statement must be implicitly convertible to 'System.IDisposable' " +
                $"or be a ref-like type with an accessible parameterless instance Dispose method.",
                new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
        }
        private static MethodSymbol? FindAccessibleDisposeMethod(TypeSymbol type)
        {
            var method = FindParameterlessInstanceMethod(type, "Dispose", null);
            return method is not null && method.ReturnType.SpecialType == SpecialType.System_Void
                ? method
                : null;
        }
        private static MethodSymbol? FindParameterlessInstanceMethod(TypeSymbol type, string name, TypeSymbol? returnType)
        {
            var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer<TypeSymbol>.Instance);

            MethodSymbol? Visit(TypeSymbol current)
            {
                if (!seen.Add(current))
                    return null;
                if (current is not NamedTypeSymbol nt)
                    return null;

                var members = nt.GetMembers();
                for (int i = 0; i < members.Length; i++)
                {
                    if (members[i] is not MethodSymbol method)
                        continue;
                    if (method.IsStatic)
                        continue;
                    if (method.Name != name)
                        continue;
                    if (method.TypeParameters.Length != 0)
                        continue;
                    if (method.Parameters.Length != 0)
                        continue;
                    if (returnType is not null && !ReferenceEquals(method.ReturnType, returnType))
                        continue;
                    return method;
                }

                var interfaces = nt.Interfaces;
                for (int i = 0; i < interfaces.Length; i++)
                {
                    var m = Visit(interfaces[i]);
                    if (m is not null)
                        return m;
                }

                if (nt.BaseType is TypeSymbol baseType)
                    return Visit(baseType);

                return null;
            }

            return Visit(type);
        }
        // Exception region tracking is updated while each clause is bound
        private BoundStatement BindTry(TryStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            if (node.Catches.Count == 0 && node.Finally == null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRY000",
                    DiagnosticSeverity.Error,
                    "A try statement must have at least one catch clause or a finally clause.",
                    new Location(context.SemanticModel.SyntaxTree, node.Span)));
            }
            _flow.PushTryRegion(node.Catches.Count != 0);
            BoundStatement tryStmt;
            try
            {
                tryStmt = BindStatement(node.Block, context, diagnostics);
            }
            finally
            {
                _flow.PopExceptionRegion();
            }
            var tryBlock = tryStmt as BoundBlockStatement
                ?? new BoundBlockStatement(node.Block, ImmutableArray<BoundStatement>.Empty);
            if (tryStmt is not BoundBlockStatement)
                tryBlock.SetHasErrors();

            var catchBlocks = ImmutableArray.CreateBuilder<BoundCatchBlock>(node.Catches.Count);
            var prevUnconditionalCatchTypes = new List<TypeSymbol>(Math.Max(0, node.Catches.Count));

            for (int i = 0; i < node.Catches.Count; i++)
            {
                var c = node.Catches[i];
                if (c.Declaration == null && c.Filter == null && i != node.Catches.Count - 1)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_TRY001",
                        DiagnosticSeverity.Error,
                        "A catch clause without an exception type must be the last catch clause.",
                        new Location(context.SemanticModel.SyntaxTree, c.Span)));
                }

                var boundCatch = BindCatchClause(c, context, diagnostics);
                var currentType = boundCatch.ExceptionType;
                if (currentType.Kind != SymbolKind.Error)
                {
                    for (int j = 0; j < prevUnconditionalCatchTypes.Count; j++)
                    {
                        var prev = prevUnconditionalCatchTypes[j];
                        if (prev.Kind != SymbolKind.Error)
                            continue;

                        if (IsSameOrDerivedFrom(currentType, prev))
                        {
                            diagnostics.Add(new Diagnostic(
                                "CN_TRY002",
                                DiagnosticSeverity.Error,
                                "A previous catch clause already catches all exceptions of this or of a super type.",
                                new Location(context.SemanticModel.SyntaxTree, c.Span)));
                            break;
                        }
                    }
                }

                if (c.Filter == null)
                    prevUnconditionalCatchTypes.Add(currentType);

                catchBlocks.Add(boundCatch);
            }
            BoundBlockStatement? finallyBlockOpt = null;
            if (node.Finally != null)
            {
                _flow.PushFinallyRegion();
                BoundStatement finallyStmt;
                try
                {
                    finallyStmt = BindStatement(node.Finally.Block, context, diagnostics);
                }
                finally
                {
                    _flow.PopExceptionRegion();
                }
                finallyBlockOpt = finallyStmt as BoundBlockStatement
                    ?? new BoundBlockStatement(node.Finally.Block, ImmutableArray<BoundStatement>.Empty);
                if (finallyStmt is not BoundBlockStatement)
                    finallyBlockOpt.SetHasErrors();
            }

            return new BoundTryStatement(node, tryBlock, catchBlocks.ToImmutable(), finallyBlockOpt);
        }
        private BoundCatchBlock BindCatchClause(CatchClauseSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var scope = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing);

            TypeSymbol exceptionType;
            LocalSymbol? exceptionLocalOpt = null;

            if (node.Declaration != null)
            {
                exceptionType = scope.BindType(node.Declaration.Type, context, diagnostics);
                exceptionType = scope.ValidateCatchExceptionType(exceptionType, node.Declaration.Type, context, diagnostics);
                exceptionLocalOpt = scope.DeclareCatchExceptionLocal(node.Declaration, exceptionType, context, diagnostics);
            }
            else
            {
                exceptionType = context.Compilation.GetSpecialType(SpecialType.System_Object);
            }

            BoundExpression? filterOpt = null;
            if (node.Filter != null)
            {
                var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);
                scope._inCatchFilter = true;
                var raw = scope.BindExpression(node.Filter.FilterExpression, context, diagnostics);
                scope._inCatchFilter = false;
                filterOpt = scope.ApplyConversion(
                    exprSyntax: node.Filter.FilterExpression,
                    expr: raw,
                    targetType: boolType,
                    diagnosticNode: node.Filter.FilterExpression,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);
            }

            var bodyScope = filterOpt is null ? scope : scope.CreateFlowScopeBinderForTrue(filterOpt);
            _flow.PushCatchRegion();
            BoundStatement bodyStmt;
            try
            {
                bodyStmt = bodyScope.BindStatement(node.Block, context, diagnostics);
            }
            finally
            {
                _flow.PopExceptionRegion();
            }
            var body = bodyStmt as BoundBlockStatement
                ?? new BoundBlockStatement(node.Block, ImmutableArray<BoundStatement>.Empty);
            if (bodyStmt is not BoundBlockStatement)
                body.SetHasErrors();

            var bound = new BoundCatchBlock(node, exceptionType, exceptionLocalOpt, filterOpt, body);

            context.Recorder.RecordBound(node, bound);

            return bound;
        }
        private LocalSymbol? DeclareCatchExceptionLocal(
            CatchDeclarationSyntax decl,
            TypeSymbol exceptionType,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (decl.Identifier.Span.Length == 0)
                return null;

            var name = decl.Identifier.ValueText ?? string.Empty;
            ReportFieldKeywordDeclaration(decl.Identifier, context, diagnostics);
            if (name.Length == 0)
                return null;

            if (IsNameDeclaredInEnclosingScopes(name))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CATCHVAR000",
                    DiagnosticSeverity.Error,
                    $"A local named '{name}' is already declared in this scope.",
                    new Location(context.SemanticModel.SyntaxTree, decl.Identifier.Span)));
            }

            var local = new LocalSymbol(
                name: name,
                containing: _containing,
                type: exceptionType,
                locations: ImmutableArray.Create(new Location(context.SemanticModel.SyntaxTree, decl.Identifier.Span)));

            _locals[name] = local;
            context.Recorder.RecordDeclared(decl, local);

            return local;
        }
        private TypeSymbol ValidateCatchExceptionType(
            TypeSymbol exceptionType,
            TypeSyntax typeSyntax,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (exceptionType.Kind == SymbolKind.Error)
                return exceptionType;
            if (exceptionType.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE000",
                    DiagnosticSeverity.Error,
                    "Cannot catch 'void'.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
                return new ErrorTypeSymbol("void", containing: null, ImmutableArray<Location>.Empty);
            }

            if (exceptionType is PointerTypeSymbol or FunctionPointerTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE001",
                    DiagnosticSeverity.Error,
                    "Cannot catch a pointer or function pointer type.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
                return new ErrorTypeSymbol("ptr", containing: null, ImmutableArray<Location>.Empty);
            }

            if (exceptionType is ArrayTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE002",
                    DiagnosticSeverity.Error,
                    "Cannot catch an array type.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
                return new ErrorTypeSymbol("array", containing: null, ImmutableArray<Location>.Empty);
            }

            if (exceptionType is TypeParameterSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE003",
                    DiagnosticSeverity.Error,
                    "Cannot catch a type parameter.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
                return new ErrorTypeSymbol("typeparam", containing: null, ImmutableArray<Location>.Empty);
            }

            if (exceptionType is NamedTypeSymbol nt)
            {
                if (nt.TypeKind != TypeKind.Class)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_TRYTYPE004",
                        DiagnosticSeverity.Error,
                        "The type caught must be a class type.",
                        new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
                }
            }
            else
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE004",
                    DiagnosticSeverity.Error,
                    "The type caught must be a class type.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
            }

            var sysException = GetSystemExceptionTypeOrReport(typeSyntax, context, diagnostics);
            if (sysException.Kind != SymbolKind.Error &&
                !IsSameOrDerivedFrom(exceptionType, sysException))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TRYTYPE005",
                    DiagnosticSeverity.Error,
                    "The type caught must be derived from 'System.Exception'.",
                    new Location(context.SemanticModel.SyntaxTree, typeSyntax.Span)));
            }

            return exceptionType;
        }
        private static bool IsSameOrDerivedFrom(TypeSymbol type, TypeSymbol baseType)
        {
            for (TypeSymbol? cur = type; cur != null; cur = cur.BaseType)
                if (ReferenceEquals(cur, baseType))
                    return true;

            return false;
        }

        private static NamedTypeSymbol GetSystemExceptionTypeOrReport(
            SyntaxNode diagnosticNode,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var exceptionType = context.Compilation.GetSpecialType(SpecialType.System_Exception);
            if (exceptionType.Kind == SymbolKind.Error)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_EXC000",
                    DiagnosticSeverity.Error,
                    "Core library type 'System.Exception' is required for try/catch/throw.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
            }
            return exceptionType;
        }
        private BoundStatement BindIf(IfStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);

            var condition = BindExpression(node.Condition, context, diagnostics);
            condition = ApplyConversion(
                exprSyntax: node.Condition,
                expr: condition,
                targetType: boolType,
                diagnosticNode: node.Condition,
                context: context,
                diagnostics: diagnostics,
                requireImplicit: true);

            LocalScopeBinder bodyBinder = CreateIfStatementScopeBinder(condition);
            BoundStatement thenStmt = bodyBinder.BindStatement(node.Statement, context, diagnostics);

            BoundStatement? elseStmt = null;
            if (node.Else != null)
                elseStmt = bodyBinder.BindStatement(node.Else.Statement, context, diagnostics);

            return new BoundIfStatement(node, condition, thenStmt, elseStmt);
        }
        private bool TryBindSwitchTypePatternAsConstant(
            TypePatternSyntax pattern,
            TypeSymbol governingType,
            SyntaxNode diagnosticNode,
            BindingContext context,
            DiagnosticBag diagnostics,
            out ExpressionSyntax expressionSyntax,
            out BoundExpression value)
        {
            var probeDiagnostics = new DiagnosticBag();
            var probeContext = WithRecorder(context, NullBindingRecorder.Instance);
            var probeType = BindType(pattern.Type, probeContext, probeDiagnostics);
            if (probeType is not ErrorTypeSymbol || !TryConvertPatternTypeToExpression(pattern.Type, out expressionSyntax))
            {
                expressionSyntax = null!;
                value = null!;
                return false;
            }

            value = BindExpression(expressionSyntax, context, diagnostics);
            value = ApplyConversion(
                expressionSyntax,
                value,
                governingType,
                diagnosticNode,
                context,
                diagnostics,
                requireImplicit: true);
            return true;
        }

        private static bool TryConvertPatternTypeToExpression(TypeSyntax type, out ExpressionSyntax expression)
        {
            switch (type)
            {
                case SimpleNameSyntax simpleName:
                    expression = simpleName;
                    return true;

                case QualifiedNameSyntax qualifiedName:
                    if (!TryConvertPatternTypeToExpression(qualifiedName.Left, out var left))
                    {
                        expression = null!;
                        return false;
                    }

                    expression = new MemberAccessExpressionSyntax(
                        SyntaxKind.SimpleMemberAccessExpression,
                        left,
                        qualifiedName.DotToken,
                        qualifiedName.Right);
                    return true;

                default:
                    expression = null!;
                    return false;
            }
        }

        // Case labels lower to boolean tests against one stabilized governing value
        private BoundExpression BindSwitchLabelCondition(
            SyntaxNode diagnosticNode,
            ExpressionSyntax tmpExprSyntax,
            BoundExpression tmpExpr,
            TypeSymbol governingType,
            SwitchLabelSyntax label,
            BindingContext ctx,
            DiagnosticBag diagnostics,
            out bool isFallbackLabel,
            out bool isDefaultLabel,
            out SwitchCaseKey? gotoCaseKey)
        {
            isFallbackLabel = false;
            isDefaultLabel = false;
            gotoCaseKey = null;
            var boolType = ctx.Compilation.GetSpecialType(SpecialType.System_Boolean);

            if (label is DefaultSwitchLabelSyntax)
            {
                isFallbackLabel = true;
                isDefaultLabel = true;
                return MakeBoolLiteral(label, ctx, value: true);
            }

            if (label is CaseSwitchLabelSyntax typedCase && ComparesConstantsByType(governingType))
                return BindIsPatternCore(label, tmpExpr, new ConstantPatternSyntax(typedCase.Value), ctx, diagnostics);

            if (label is CaseSwitchLabelSyntax cs)
            {
                var value = BindExpression(cs.Value, ctx, diagnostics);
                value = ApplyConversion(cs.Value, value, governingType, diagnosticNode, ctx, diagnostics, requireImplicit: true);
                if (value.HasErrors) return new BoundBadExpression(label);
                if (!value.ConstantValueOpt.HasValue)
                {
                    diagnostics.Add(new Diagnostic("CN_SWITCH000", DiagnosticSeverity.Error,
                        "A switch case label must be a constant expression.",
                        new Location(ctx.SemanticModel.SyntaxTree, cs.Value.Span)));
                    return MakeBoolLiteral(label, ctx, value: false);
                }
                gotoCaseKey = new SwitchCaseKey(value.ConstantValueOpt.Value);
                var eqTok = MakeToken(SyntaxKind.EqualsEqualsToken, cs.CaseKeyword.Span);
                var eqSyntax = new BinaryExpressionSyntax(SyntaxKind.EqualsExpression, tmpExprSyntax, eqTok, cs.Value);
                return BindEqualityBinary(eqSyntax, tmpExpr, value, ctx, diagnostics);
            }

            if (label is CasePatternSwitchLabelSyntax cps)
            {
                BoundExpression match;
                switch (cps.Pattern)
                {
                    case TypePatternSyntax typePattern when !ComparesConstantsByType(governingType):
                        {
                            if (TryBindSwitchTypePatternAsConstant(
                                typePattern,
                                governingType,
                                diagnosticNode,
                                ctx,
                                diagnostics,
                                out var constantSyntax,
                                out var value))
                            {
                                if (value.HasErrors)
                                    return new BoundBadExpression(label);
                                if (!value.ConstantValueOpt.HasValue)
                                {
                                    diagnostics.Add(new Diagnostic("CN_SWITCH000", DiagnosticSeverity.Error,
                                        "A switch case label must be a constant expression.",
                                        new Location(ctx.SemanticModel.SyntaxTree, typePattern.Span)));
                                    match = MakeBoolLiteral(label, ctx, value: false);
                                    break;
                                }
                                if (cps.WhenClause is null)
                                    gotoCaseKey = new SwitchCaseKey(value.ConstantValueOpt.Value);
                                var eqTok = MakeToken(SyntaxKind.EqualsEqualsToken, cps.CaseKeyword.Span);
                                var eqSyntax = new BinaryExpressionSyntax(SyntaxKind.EqualsExpression, tmpExprSyntax, eqTok, constantSyntax);
                                match = BindEqualityBinary(eqSyntax, tmpExpr, value, ctx, diagnostics);
                                break;
                            }

                            match = BindIsPatternCore(label, tmpExpr, cps.Pattern, ctx, diagnostics);
                            break;
                        }
                    case ConstantPatternSyntax cp when !ComparesConstantsByType(governingType):
                        {
                            var value = BindExpression(cp.Expression, ctx, diagnostics);
                            value = ApplyConversion(cp.Expression, value, governingType, diagnosticNode, ctx, diagnostics, requireImplicit: true);
                            if (value.HasErrors) return new BoundBadExpression(label);
                            if (!value.ConstantValueOpt.HasValue)
                            {
                                diagnostics.Add(new Diagnostic("CN_SWITCH000", DiagnosticSeverity.Error,
                                    "A switch case label must be a constant expression.",
                                    new Location(ctx.SemanticModel.SyntaxTree, cp.Expression.Span)));
                                match = MakeBoolLiteral(label, ctx, value: false);
                                break;
                            }
                            if (cps.WhenClause is null)
                                gotoCaseKey = new SwitchCaseKey(value.ConstantValueOpt.Value);
                            var eqTok = MakeToken(SyntaxKind.EqualsEqualsToken, cps.CaseKeyword.Span);
                            var eqSyntax = new BinaryExpressionSyntax(SyntaxKind.EqualsExpression, tmpExprSyntax, eqTok, cp.Expression);
                            match = BindEqualityBinary(eqSyntax, tmpExpr, value, ctx, diagnostics);
                            break;
                        }
                    case RelationalPatternSyntax relationalPattern:
                        match = BindIsPatternCore(label, tmpExpr, relationalPattern, ctx, diagnostics);
                        break;
                    case BinaryPatternSyntax binaryPattern when binaryPattern.Kind is SyntaxKind.AndPattern or SyntaxKind.OrPattern:
                        match = BindIsPatternCore(label, tmpExpr, binaryPattern, ctx, diagnostics);
                        break;
                    case DiscardPatternSyntax:
                        match = MakeBoolLiteral(label, ctx, value: true);
                        isFallbackLabel = cps.WhenClause is null;
                        break;
                    default:
                        match = BindIsPatternCore(label, tmpExpr, cps.Pattern, ctx, diagnostics);
                        break;
                }

                if (cps.WhenClause is null) return match;

                BoundExpression whenCond = CreateFlowScopeBinderForTrue(match, withinExpression: true).BindExpression(cps.WhenClause.Condition, ctx, diagnostics);
                whenCond = ApplyConversion(cps.WhenClause.Condition, whenCond, boolType, cps.WhenClause, ctx, diagnostics, requireImplicit: true);
                if (match.HasErrors || whenCond.HasErrors) return new BoundBadExpression(label);
                return MakeLogicalAnd(label, match, whenCond, ctx, diagnostics);
            }

            diagnostics.Add(new Diagnostic("CN_SWITCH002", DiagnosticSeverity.Error,
                $"Switch label '{label.Kind}' is not supported.",
                new Location(ctx.SemanticModel.SyntaxTree, label.Span)));
            return new BoundBadExpression(label);
        }

        private BoundExpression BindSwitchExpressionArmCondition(
            SwitchExpressionArmSyntax arm,
            ExpressionSyntax tmpExprSyntax,
            BoundExpression tmpExpr,
            TypeSymbol governingType,
            BindingContext ctx,
            DiagnosticBag diagnostics)
        {
            var boolType = ctx.Compilation.GetSpecialType(SpecialType.System_Boolean);
            BoundExpression match;
            switch (arm.Pattern)
            {
                case TypePatternSyntax typePattern when !ComparesConstantsByType(governingType):
                    {
                        if (TryBindSwitchTypePatternAsConstant(
                            typePattern,
                            governingType,
                            arm,
                            ctx,
                            diagnostics,
                            out var constantSyntax,
                            out var value))
                        {
                            if (value.HasErrors)
                                return new BoundBadExpression(arm);
                            if (!value.ConstantValueOpt.HasValue)
                            {
                                diagnostics.Add(new Diagnostic("CN_SWITCHEXPR000", DiagnosticSeverity.Error,
                                    "A switch expression arm pattern must be a constant expression.",
                                    new Location(ctx.SemanticModel.SyntaxTree, typePattern.Span)));
                                match = MakeBoolLiteral(arm, ctx, value: false);
                                break;
                            }

                            var eqTok = MakeToken(SyntaxKind.EqualsEqualsToken, arm.EqualsGreaterThanToken.Span);
                            var eqSyntax = new BinaryExpressionSyntax(SyntaxKind.EqualsExpression, tmpExprSyntax, eqTok, constantSyntax);
                            match = BindEqualityBinary(eqSyntax, tmpExpr, value, ctx, diagnostics);
                            break;
                        }

                        match = BindIsPatternCore(arm, tmpExpr, arm.Pattern, ctx, diagnostics);
                        break;
                    }
                case ConstantPatternSyntax cp when !ComparesConstantsByType(governingType):
                    {
                        var value = BindExpression(cp.Expression, ctx, diagnostics);
                        value = ApplyConversion(cp.Expression, value, governingType, arm, ctx, diagnostics, requireImplicit: true);
                        if (value.HasErrors) return new BoundBadExpression(arm);
                        if (!value.ConstantValueOpt.HasValue)
                        {
                            diagnostics.Add(new Diagnostic("CN_SWITCHEXPR000", DiagnosticSeverity.Error,
                                "A switch expression arm pattern must be a constant expression.",
                                new Location(ctx.SemanticModel.SyntaxTree, cp.Expression.Span)));
                            match = MakeBoolLiteral(arm, ctx, value: false);
                            break;
                        }

                        var eqTok = MakeToken(SyntaxKind.EqualsEqualsToken, arm.EqualsGreaterThanToken.Span);
                        var eqSyntax = new BinaryExpressionSyntax(SyntaxKind.EqualsExpression, tmpExprSyntax, eqTok, cp.Expression);
                        match = BindEqualityBinary(eqSyntax, tmpExpr, value, ctx, diagnostics);
                        break;
                    }
                case RelationalPatternSyntax relationalPattern:
                    match = BindIsPatternCore(arm, tmpExpr, relationalPattern, ctx, diagnostics);
                    break;
                case BinaryPatternSyntax binaryPattern when binaryPattern.Kind is SyntaxKind.AndPattern or SyntaxKind.OrPattern:
                    match = BindIsPatternCore(arm, tmpExpr, binaryPattern, ctx, diagnostics);
                    break;
                case DiscardPatternSyntax:
                    match = MakeBoolLiteral(arm, ctx, value: true);
                    break;
                default:
                    match = BindIsPatternCore(arm, tmpExpr, arm.Pattern, ctx, diagnostics);
                    break;
            }

            if (arm.WhenClause is null) return match;
            BoundExpression whenCond = CreateFlowScopeBinderForTrue(match, withinExpression: true).BindExpression(arm.WhenClause.Condition, ctx, diagnostics);
            whenCond = ApplyConversion(arm.WhenClause.Condition, whenCond, boolType, arm.WhenClause, ctx, diagnostics, requireImplicit: true);
            if (match.HasErrors || whenCond.HasErrors) return new BoundBadExpression(arm);
            return MakeLogicalAnd(arm, match, whenCond, ctx, diagnostics);
        }

        // Switch binding predeclares labels so goto case can target later sections
        private BoundStatement BindSwitchStatement(SwitchStatementSyntax node, BindingContext ctx, DiagnosticBag diagnostics)
        {
            var governing = BindExpression(node.Expression, ctx, diagnostics);
            if (governing.HasErrors) return new BoundBadStatement(node);
            if (governing.Type.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic("CN_SWITCH003", DiagnosticSeverity.Error,
                    "The switch expression must not be of type 'void'.",
                    new Location(ctx.SemanticModel.SyntaxTree, node.Expression.Span)));
                return new BoundBadStatement(node);
            }

            var tmp = NewTemp("$switch_tmp", governing.Type);
            var tmpSyntax = MakeIdentifierName(tmp.Name, node.Expression.Span);
            var tmpExpr = new BoundLocalExpression(tmpSyntax, tmp);
            var tmpDecl = new BoundLocalDeclarationStatement(node, tmp, governing);

            var breakLabel = _flow.NewGeneratedLabel("switch_break");
            int sectionCount = node.Sections.Count;
            var sectionLabels = new LabelSymbol[sectionCount];
            for (int i = 0; i < sectionCount; i++)
                sectionLabels[i] = _flow.NewGeneratedLabel("switch_section");

            var sectionConds = new BoundExpression[sectionCount];
            var gotoCaseLabels = new Dictionary<SwitchCaseKey, LabelSymbol>();
            LabelSymbol? gotoDefaultLabel = null;
            int fallbackSection = -1;

            for (int i = 0; i < sectionCount; i++)
            {
                var sec = node.Sections[i];
                BoundExpression? cond = null;
                bool secHasFallback = false;

                for (int l = 0; l < sec.Labels.Count; l++)
                {
                    bool isFallback;
                    bool isDefaultLabel;
                    SwitchCaseKey? gotoCaseKey;
                    var labelCond = BindSwitchLabelCondition(
                        node,
                        tmpSyntax,
                        tmpExpr,
                        governing.Type,
                        sec.Labels[l],
                        ctx,
                        diagnostics,
                        out isFallback,
                        out isDefaultLabel,
                        out gotoCaseKey);
                    if (isFallback)
                        secHasFallback = true;
                    else
                        cond = cond is null ? labelCond : MakeLogicalOr(sec, cond, labelCond, ctx, diagnostics);

                    if (isDefaultLabel)
                        gotoDefaultLabel ??= sectionLabels[i];

                    if (gotoCaseKey.HasValue && !gotoCaseLabels.ContainsKey(gotoCaseKey.Value))
                        gotoCaseLabels.Add(gotoCaseKey.Value, sectionLabels[i]);
                }

                sectionConds[i] = cond ?? MakeBoolLiteral(sec, ctx, value: false);
                if (secHasFallback)
                {
                    if (fallbackSection < 0) fallbackSection = i;
                    else
                        diagnostics.Add(new Diagnostic("CN_SWITCH004", DiagnosticSeverity.Error,
                            "Multiple default labels in switch statement.",
                            new Location(ctx.SemanticModel.SyntaxTree, sec.Span)));
                }
            }

            var stmts = ImmutableArray.CreateBuilder<BoundStatement>();
            stmts.Add(tmpDecl);

            for (int i = 0; i < sectionCount; i++)
            {
                var cond = sectionConds[i];
                if (TryGetBoolConstant(cond, out var bc) && bc == false) continue;
                if (TryGetBoolConstant(cond, out bc) && bc == true)
                {
                    stmts.Add(new BoundGotoStatement(node, sectionLabels[i]));
                    continue;
                }
                stmts.Add(new BoundConditionalGotoStatement(node, cond, sectionLabels[i], jumpIfTrue: true));
            }

            if (fallbackSection >= 0) stmts.Add(new BoundGotoStatement(node, sectionLabels[fallbackSection]));
            else stmts.Add(new BoundGotoStatement(node, breakLabel));
            var switchGotoScope = new SwitchGotoScope(governing.Type, gotoCaseLabels, gotoDefaultLabel);
            var switchBinder = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing);
            for (int i = 0; i < sectionCount; i++)
            {
                var sectionStatements = node.Sections[i].Statements.ToArray();
                switchBinder.PredeclareLocalFunctionsInStatementList(ImmutableArray.CreateRange(sectionStatements), ctx, diagnostics);
            }

            _flow.PushBreak(breakLabel);
            _flow.PushSwitchGotoScope(switchGotoScope);
            try
            {
                for (int i = 0; i < sectionCount; i++)
                {
                    var sec = node.Sections[i];

                    _flow.RegisterLabelDefinition(sectionLabels[i]);
                    stmts.Add(new BoundLabelStatement(sec, sectionLabels[i]));

                    var sectionBinder = new LocalScopeBinder(parent: switchBinder.CreateFlowScopeBinderForTrue(sectionConds[i]), flags: Flags, containing: _containing);
                    var secStatements = sec.Statements.ToArray();

                    var boundSecStmts = ImmutableArray.CreateBuilder<BoundStatement>(secStatements.Length);
                    for (int s = 0; s < secStatements.Length; s++)
                        boundSecStmts.Add(sectionBinder.BindStatement(secStatements[s], ctx, diagnostics));

                    stmts.Add(new BoundBlockStatement(sec, boundSecStmts.ToImmutable()));
                    stmts.Add(new BoundGotoStatement(sec, breakLabel)); // End the section when control reaches its boundary
                }
            }
            finally
            {
                _flow.PopSwitchGotoScope();
                _flow.PopBreak();
            }

            stmts.Add(new BoundLabelStatement(node, breakLabel));
            switchBinder.DeclareLocalFunctionDelegates(stmts, node);
            return new BoundBlockStatement(node, stmts.ToImmutable());
        }

        // Switch expressions evaluate the governing expression once before arm tests
        private BoundExpression BindSwitchExpression(SwitchExpressionSyntax node, BindingContext ctx, DiagnosticBag diagnostics)
        {
            var governing = BindExpression(node.GoverningExpression, ctx, diagnostics);
            if (governing.HasErrors) return new BoundBadExpression(node);
            if (governing.Type.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic("CN_SWITCHEXPR002", DiagnosticSeverity.Error,
                    "The switch governing expression must not be of type 'void'.",
                    new Location(ctx.SemanticModel.SyntaxTree, node.GoverningExpression.Span)));
                return new BoundBadExpression(node);
            }

            var tmp = NewTemp("$switch_expr_tmp", governing.Type);
            var tmpSyntax = MakeIdentifierName(tmp.Name, node.GoverningExpression.Span);
            var tmpExpr = new BoundLocalExpression(tmpSyntax, tmp);
            var tmpDecl = new BoundLocalDeclarationStatement(node, tmp, governing);

            var arms = node.Arms;
            int armCount = arms.Count;
            if (armCount == 0)
            {
                diagnostics.Add(new Diagnostic("CN_SWITCHEXPR003", DiagnosticSeverity.Error,
                    "A switch expression must have at least one arm.",
                    new Location(ctx.SemanticModel.SyntaxTree, node.Span)));
                return new BoundBadExpression(node);
            }

            var conditions = ImmutableArray.CreateBuilder<BoundExpression>(armCount);
            var boundArmExprs = ImmutableArray.CreateBuilder<BoundExpression>(armCount);
            for (int i = 0; i < armCount; i++)
            {
                BoundExpression condition = BindSwitchExpressionArmCondition(arms[i], tmpSyntax, tmpExpr, governing.Type, ctx, diagnostics);
                conditions.Add(condition);
                boundArmExprs.Add(CreateFlowScopeBinderForTrue(condition, withinExpression: true).BindExpression(arms[i].Expression, ctx, diagnostics));
            }

            var unbound = new BoundUnboundSwitchExpression(node, tmp, tmpDecl, conditions.MoveToImmutable(), boundArmExprs.MoveToImmutable(),
                new Diagnostic("CN_SWITCHEXPR004", DiagnosticSeverity.Error,
                    "Cannot determine a common type for switch expression arms.",
                    new Location(ctx.SemanticModel.SyntaxTree, node.Span)));
            TypeSymbol? resultType = null;
            bool hasVoidArm = false;
            for (int i = 0; i < armCount; i++)
            {
                if (arms[i].Expression is ThrowExpressionSyntax)
                    continue;
                var t = unbound.Arms[i].Type;
                if (t is ErrorTypeSymbol)
                    continue;
                hasVoidArm |= t.SpecialType == SpecialType.System_Void;
                if (resultType is null)
                {
                    resultType = t;
                    continue;
                }
                var probe = new DiagnosticBag();
                var merged = ClassifyConditionalResultType(
                    ctx.Compilation,
                    ctx.SemanticModel.SyntaxTree,
                    resultType,
                    t,
                    node,
                    probe);
                if (merged is null || merged is ErrorTypeSymbol)
                {
                    resultType = null;
                    break;
                }
                resultType = merged;
            }
            // Without a natural type the switch expression takes the type it converts to (C# 8)
            if ((resultType is null || resultType is ErrorTypeSymbol) && !hasVoidArm)
                return unbound;
            if (resultType is null || resultType is ErrorTypeSymbol || resultType.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(unbound.NoNaturalType);
                return new BoundBadExpression(node);
            }

            return BindSwitchExpressionWithType(unbound, resultType, ctx, diagnostics);
        }
        private BoundStatement MakeUnmatchedSwitchThrow(SwitchExpressionSyntax node, LocalSymbol governing, BindingContext ctx, DiagnosticBag diagnostics)
        {
            NamedTypeSymbol exceptionType = GetWellKnownType(ctx.Compilation, "System", "Runtime", "CompilerServices", "SwitchExpressionException", 0)
                ?? throw new InvalidOperationException("Required type 'System.Runtime.CompilerServices.SwitchExpressionException' was not found.");
            NamedTypeSymbol objectType = ctx.Compilation.GetSpecialType(SpecialType.System_Object);
            var value = new BoundLocalExpression(node.GoverningExpression, governing);
            bool passesValue = ClassifyConversion(value, objectType, ctx).IsImplicit;
            MethodSymbol constructor = LookupConstructors(exceptionType).First(c => passesValue
                ? c.Parameters.Length == 1 && c.Parameters[0].Type.SpecialType == SpecialType.System_Object
                : c.Parameters.Length == 0);
            ImmutableArray<BoundExpression> arguments = passesValue
                ? ImmutableArray.Create(ApplyConversion(node.GoverningExpression, value, objectType, node, WithRecorder(ctx, NullBindingRecorder.Instance), diagnostics, requireImplicit: true))
                : ImmutableArray<BoundExpression>.Empty;
            return new BoundThrowStatement(node, new BoundObjectCreationExpression(node, exceptionType, constructor, arguments));
        }
        private BoundExpression BindSwitchExpressionWithType(BoundUnboundSwitchExpression unbound, TypeSymbol resultType, BindingContext ctx, DiagnosticBag diagnostics)
        {
            var node = (SwitchExpressionSyntax)unbound.Syntax;
            var arms = node.Arms;
            int armCount = arms.Count;
            var resultLocal = NewTemp("$switch_expr_result", resultType);
            var resultSyntax = MakeIdentifierName(resultLocal.Name, node.SwitchKeyword.Span);
            var resultLocalExpr = new BoundLocalExpression(resultSyntax, resultLocal);
            var resultDecl = new BoundLocalDeclarationStatement(node, resultLocal, initializer: null);

            var endLabel = _flow.NewGeneratedLabel("switch_expr_end");
            var armLabels = new LabelSymbol[armCount];
            for (int i = 0; i < armCount; i++)
                armLabels[i] = _flow.NewGeneratedLabel("switch_expr_arm");

            var sideEffects = ImmutableArray.CreateBuilder<BoundStatement>();
            sideEffects.Add(unbound.GoverningDeclaration);
            sideEffects.Add(resultDecl);

            for (int i = 0; i < armCount; i++)
            {
                var arm = arms[i];
                var cond = unbound.Conditions[i];
                if (TryGetBoolConstant(cond, out var bc) && bc == false) continue;
                if (TryGetBoolConstant(cond, out bc) && bc == true)
                {
                    sideEffects.Add(new BoundGotoStatement(arm, armLabels[i]));
                    continue;
                }
                sideEffects.Add(new BoundConditionalGotoStatement(arm, cond, armLabels[i], jumpIfTrue: true));
            }

            if (!unbound.Conditions.Any(c => TryGetBoolConstant(c, out bool matches) && matches))
                sideEffects.Add(MakeUnmatchedSwitchThrow(node, unbound.Governing, ctx, diagnostics));

            for (int i = 0; i < armCount; i++)
            {
                var arm = arms[i];
                sideEffects.Add(new BoundLabelStatement(arm, armLabels[i]));
                var armValue = unbound.Arms[i];
                if (arm.Expression is not ThrowExpressionSyntax && !armValue.HasErrors)
                {
                    armValue = CreateFlowScopeBinderForTrue(unbound.Conditions[i], withinExpression: true).ApplyConversion(arm.Expression, armValue, resultType, arm, ctx, diagnostics, requireImplicit: true);
                }
                else if (armValue is BoundBadExpression bad)
                {
                    bad.SetType(resultType);
                }
                var assign = new BoundAssignmentExpression(arm, resultLocalExpr, armValue);
                sideEffects.Add(new BoundExpressionStatement(arm, assign));
                sideEffects.Add(new BoundGotoStatement(arm, endLabel));
            }

            sideEffects.Add(new BoundLabelStatement(node, endLabel));

            return new BoundSequenceExpression(
                node,
                locals: ImmutableArray.Create(unbound.Governing, resultLocal),
                sideEffects: sideEffects.ToImmutable(),
                value: resultLocalExpr);
        }
        private BoundStatement BindWhile(WhileStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);

            var breakLabel = _flow.NewGeneratedLabel("break");
            var continueLabel = _flow.NewGeneratedLabel("continue");

            var condition = BindExpression(node.Condition, context, diagnostics);
            condition = ApplyConversion(
                exprSyntax: node.Condition,
                expr: condition,
                targetType: boolType,
                diagnosticNode: node.Condition,
                context: context,
                diagnostics: diagnostics,
                requireImplicit: true);

            var bodyBinder = CreateFlowScopeBinderForTrue(condition);
            _flow.PushLoop(breakLabel, continueLabel);
            BoundStatement body;
            try
            {
                body = bodyBinder.BindStatement(node.Statement, context, diagnostics);
            }
            finally
            {
                _flow.PopLoop();
            }
            return new BoundWhileStatement(node, condition, body, breakLabel, continueLabel);
        }
        private BoundStatement BindDoWhile(DoStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var breakLabel = _flow.NewGeneratedLabel("break");
            var continueLabel = _flow.NewGeneratedLabel("continue");

            _flow.PushLoop(breakLabel, continueLabel);
            BoundStatement body;
            try
            {
                body = BindStatement(node.Statement, context, diagnostics);
            }
            finally
            {
                _flow.PopLoop();
            }

            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);
            var condition = BindExpression(node.Condition, context, diagnostics);
            condition = ApplyConversion(
                exprSyntax: node.Condition,
                expr: condition,
                targetType: boolType,
                diagnosticNode: node.Condition,
                context: context,
                diagnostics: diagnostics,
                requireImplicit: true);

            return new BoundDoWhileStatement(node, body, condition, breakLabel, continueLabel);
        }
        private BoundStatement BindFor(ForStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var scope = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing);
            var initializers = ImmutableArray.CreateBuilder<BoundStatement>();

            var breakLabel = _flow.NewGeneratedLabel("break");
            var continueLabel = _flow.NewGeneratedLabel("continue");

            if (node.Declaration != null)
                initializers.AddRange(scope.BindForVariableDeclaration(node.Declaration, node.Declaration, context, diagnostics));

            for (int i = 0; i < node.Initializers.Count; i++)
            {
                var initSyntax = node.Initializers[i];
                var initExpr = scope.BindDiscardedExpression(initSyntax, context, diagnostics);
                initializers.Add(new BoundExpressionStatement(initSyntax, initExpr));
            }

            BoundExpression? conditionOpt = null;
            if (node.Condition != null)
            {
                var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);
                var cond = scope.BindExpression(node.Condition, context, diagnostics);
                conditionOpt = scope.ApplyConversion(
                    exprSyntax: node.Condition,
                    expr: cond,
                    targetType: boolType,
                    diagnosticNode: node.Condition,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);
            }

            var incrementors = ImmutableArray.CreateBuilder<BoundStatement>();
            for (int i = 0; i < node.Incrementors.Count; i++)
            {
                var incSyntax = node.Incrementors[i];
                var incExpr = scope.BindDiscardedExpression(incSyntax, context, diagnostics);
                incrementors.Add(new BoundExpressionStatement(incSyntax, incExpr));
            }
            _flow.PushLoop(breakLabel, continueLabel);
            BoundStatement body;
            try
            {
                body = scope.BindStatement(node.Statement, context, diagnostics);
            }
            finally
            {
                _flow.PopLoop();
            }

            return new BoundForStatement(node, initializers.ToImmutable(), conditionOpt, incrementors.ToImmutable(), body, breakLabel, continueLabel);
        }
    }
}
