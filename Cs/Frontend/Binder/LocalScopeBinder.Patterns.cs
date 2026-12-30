using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cs
{
    // Pattern matching, fixed statements, and pinning
    internal sealed partial class LocalScopeBinder : Binder
    {
        private BoundStatement BindCheckedStatement(CheckedStatementSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            bool isChecked = node.Keyword.Kind == SyntaxKind.CheckedKeyword;
            var flags = ApplyCheckedContext(Flags, isChecked);
            var binder = WithFlags(flags);

            var statement = binder.BindStatement(node.Block, context, diagnostics);
            return isChecked
                ? new BoundCheckedStatement(node, statement)
                : new BoundUncheckedStatement(node, statement);
        }
        // Each fixed declarator produces a pinned local scoped to the embedded statement
        private BoundStatement BindFixedStatement(
            FixedStatementSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            EnsureUnsafe(node, context, diagnostics);

            var decl = node.Declaration;

            if (IsVar(decl.Type))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIXED_VAR",
                    DiagnosticSeverity.Error,
                    "Implicitly typed locals cannot be fixed.",
                    new Location(context.SemanticModel.SyntaxTree, decl.Type.Span)));
                return new BoundBadStatement(node);
            }

            var declaredPtrType = BindType(decl.Type, context, diagnostics) as PointerTypeSymbol;
            if (declaredPtrType is null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIXED001",
                    DiagnosticSeverity.Error,
                    "A fixed local must have a pointer type.",
                    new Location(context.SemanticModel.SyntaxTree, decl.Type.Span)));
                return new BoundBadStatement(node);
            }

            var scope = new LocalScopeBinder(parent: this, flags: Flags, containing: _containing);
            var decls = ImmutableArray.CreateBuilder<BoundLocalDeclarationStatement>(decl.Variables.Count);

            for (int i = 0; i < decl.Variables.Count; i++)
            {
                var v = decl.Variables[i];
                var name = v.Identifier.ValueText ?? string.Empty;

                if (name.Length == 0)
                    continue;

                if (scope.IsNameDeclaredInEnclosingScopes(name))
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_LOCAL001",
                        DiagnosticSeverity.Error,
                        $"A local named '{name}' is already declared in this scope.",
                        new Location(context.SemanticModel.SyntaxTree, v.Span)));
                }

                scope.ReportFieldKeywordDeclaration(v.Identifier, context, diagnostics);

                if (v.Initializer is null)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED002",
                        DiagnosticSeverity.Error,
                        "A fixed local must be initialized.",
                        new Location(context.SemanticModel.SyntaxTree, v.Span)));

                    continue;
                }

                var local = new LocalSymbol(
                    name: name,
                    containing: _containing,
                    type: declaredPtrType,
                    locations: ImmutableArray.Create(new Location(context.SemanticModel.SyntaxTree, v.Span)),
                    isByRef: false,
                    isConst: false,
                    isReadOnly: true);

                scope.DeclareLocal(local, v, context);

                var init = scope.BindFixedInitializer(
                    exprSyntax: v.Initializer.Value,
                    declaredPointerType: declaredPtrType,
                    diagnosticNode: v,
                    context: context,
                    diagnostics: diagnostics);

                decls.Add(new BoundLocalDeclarationStatement(v, local, init));
            }

            var body = scope.BindStatement(node.Statement, context, diagnostics);
            return new BoundFixedStatement(node, decls.ToImmutable(), body);
        }
        // Pinning accepts arrays, strings, address-of expressions, and the pinnable pattern
        private BoundExpression BindFixedInitializer(
            ExpressionSyntax exprSyntax,
            PointerTypeSymbol declaredPointerType,
            SyntaxNode diagnosticNode,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            BoundExpression result;

            if (exprSyntax is PrefixUnaryExpressionSyntax addr && addr.OperatorToken.Kind == SyntaxKind.AmpersandToken)
            {
                result = BindFixedAddressOfInitializer(addr, declaredPointerType, context, diagnostics);
                context.Recorder.RecordBound(exprSyntax, result);
                return result;
            }

            var expr = BindExpression(exprSyntax, context, diagnostics);

            // Array pinning
            if (expr.Type is ArrayTypeSymbol arrayType)
            {
                if (!GenericConstraintFacts.IsUnmanagedType(arrayType.ElementType))
                {
                    result = new BoundBadExpression(exprSyntax);
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED_INIT002",
                        DiagnosticSeverity.Error,
                        "fixed targed type must be unmanaged.",
                        new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));
                    context.Recorder.RecordBound(exprSyntax, result);
                    return result;
                }

                var elementPtr = context.Compilation.CreatePointerType(arrayType.ElementType);
                var conv = ClassifyConversion(new BoundTypeOnlyExpression(exprSyntax, elementPtr), declaredPointerType);
                if (!conv.IsImplicit)
                {
                    result = new BoundBadExpression(exprSyntax);
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED_INIT003",
                        DiagnosticSeverity.Error,
                        "fixed targed type has no implicit conversion from an element type.",
                        new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));
                    context.Recorder.RecordBound(exprSyntax, result);
                    return result;
                }

                result = new BoundFixedInitializerExpression(
                    exprSyntax,
                    declaredPointerType,
                    BoundFixedInitializerKind.Array,
                    expr,
                    arrayType.ElementType,
                    conv);

                context.Recorder.RecordBound(exprSyntax, result);
                return result;
            }

            // String pinning
            if (expr.Type.SpecialType == SpecialType.System_String)
            {
                var charType = context.Compilation.GetSpecialType(SpecialType.System_Char);
                var charPtr = context.Compilation.CreatePointerType(charType);
                var conv = ClassifyConversion(new BoundTypeOnlyExpression(exprSyntax, charPtr), declaredPointerType);
                if (!conv.IsImplicit)
                {
                    result = new BoundBadExpression(exprSyntax);
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED_INIT003",
                        DiagnosticSeverity.Error,
                        "fixed targed type has no implicit conversion from an element type.",
                        new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));
                    context.Recorder.RecordBound(exprSyntax, result);
                    return result;
                }

                result = new BoundFixedInitializerExpression(
                    exprSyntax,
                    declaredPointerType,
                    BoundFixedInitializerKind.String,
                    expr,
                    charType,
                    conv);

                context.Recorder.RecordBound(exprSyntax, result);
                return result;
            }

            // GetPinnableReference pattern
            if (TryBindFixedGetPinnableReference(exprSyntax, expr, declaredPointerType, context, diagnostics, out var fixedInit))
            {
                context.Recorder.RecordBound(exprSyntax, fixedInit);
                return fixedInit;
            }

            result = new BoundBadExpression(exprSyntax);
            diagnostics.Add(new Diagnostic(
                "CN_FIXED_INIT004",
                DiagnosticSeverity.Error,
                "Unknown fixed expression.",
                new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));
            context.Recorder.RecordBound(exprSyntax, result);
            return result;
        }
        private BoundExpression BindFixedAddressOfInitializer(
            PrefixUnaryExpressionSyntax node,
            PointerTypeSymbol declaredPointerType,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            EnsureUnsafe(node, context, diagnostics);

            var operand = BindAssignableValue(node.Operand, context, diagnostics);
            if (operand.HasErrors)
                return operand;

            if (operand is BoundLocalExpression bl && bl.Local.IsConst)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_ADDR001",
                    DiagnosticSeverity.Error,
                    "Cannot take the address of a const local.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                var bad = new BoundBadExpression(node);
                bad.SetType(declaredPointerType);
                return bad;
            }

            if (operand.Type.IsReferenceType || operand.Type is ArrayTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_ADDR002",
                    DiagnosticSeverity.Error,
                    $"Cannot take the address of managed type '{operand.Type.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                var bad = new BoundBadExpression(node);
                bad.SetType(declaredPointerType);
                return bad;
            }

            var actualPtrType = context.Compilation.CreatePointerType(operand.Type);
            var conv = ClassifyConversion(new BoundTypeOnlyExpression(node, actualPtrType), declaredPointerType);

            if (!conv.IsImplicit)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIXED_INIT003",
                    DiagnosticSeverity.Error,
                    "fixed target type has no implicit conversion from an element type.",
                    new Location(context.SemanticModel.SyntaxTree, node.Span)));

                var bad = new BoundBadExpression(node);
                bad.SetType(declaredPointerType);
                return bad;
            }

            var addr = new BoundAddressOfExpression(node, actualPtrType, operand);

            return new BoundFixedInitializerExpression(
                node,
                declaredPointerType,
                BoundFixedInitializerKind.AddressOf,
                addr,
                operand.Type,
                conv);
        }
        private bool TryBindFixedGetPinnableReference(
            ExpressionSyntax exprSyntax,
            BoundExpression receiver,
            PointerTypeSymbol declaredPointerType,
            BindingContext context,
            DiagnosticBag diagnostics,
            out BoundExpression result)
        {
            result = null!;

            var receiverType = GetReceiverTypeForMemberLookup(receiver.Type);
            if (receiverType is null)
                return false;

            var instanceCandidates = ImmutableArray.CreateBuilder<MethodSymbol>();
            var extensionCandidates = ImmutableArray.CreateBuilder<MethodSymbol>();

            static bool IsSuitableFixedPinnable(
                MethodSymbol method,
                bool expectStatic,
                bool expectSingleReceiverParam,
                BindingContext context)
            {
                if (method.IsStatic != expectStatic)
                    return false;
                if (method.TypeParameters.Length != 0)
                    return false;

                if (expectSingleReceiverParam)
                {
                    if (method.Parameters.Length != 1)
                        return false;
                }
                else if (method.Parameters.Length != 0)
                {
                    return false;
                }

                if (!expectStatic && !AccessibilityHelper.IsAccessible(method, context))
                    return false;

                if (method.ReturnType is not ByRefTypeSymbol byRef)
                    return false;

                return GenericConstraintFacts.IsUnmanagedType(byRef.ElementType);
            }

            var methods = LookupMethods(receiverType, "GetPinnableReference");
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (IsSuitableFixedPinnable(m, expectStatic: false, expectSingleReceiverParam: false, context))
                    instanceCandidates.Add(m);
            }

            MethodSymbol? chosenMethod = null;

            if (instanceCandidates.Count != 0)
            {
                if (instanceCandidates.Count != 1)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED_INIT005",
                        DiagnosticSeverity.Error,
                        "Ambiguous GetPinnableReference() for fixed initializer.",
                        new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));

                    result = new BoundBadExpression(exprSyntax);
                    return true;
                }

                chosenMethod = instanceCandidates[0];
            }
            else
            {
                var ext = LookupExtensionMethods("GetPinnableReference", receiver, context);
                for (int i = 0; i < ext.Length; i++)
                {
                    var m = ext[i];
                    if (IsSuitableFixedPinnable(m, expectStatic: true, expectSingleReceiverParam: true, context))
                        extensionCandidates.Add(m);
                }

                if (extensionCandidates.Count == 0)
                    return false;

                if (extensionCandidates.Count != 1)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_FIXED_INIT005",
                        DiagnosticSeverity.Error,
                        "Ambiguous GetPinnableReference() for fixed initializer.",
                        new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));

                    result = new BoundBadExpression(exprSyntax);
                    return true;
                }

                chosenMethod = extensionCandidates[0];
            }

            var elementType = ((ByRefTypeSymbol)chosenMethod.ReturnType).ElementType;
            var elementPtr = context.Compilation.CreatePointerType(elementType);
            var conv = ClassifyConversion(new BoundTypeOnlyExpression(exprSyntax, elementPtr), declaredPointerType);

            if (!conv.IsImplicit)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIXED_INIT003",
                    DiagnosticSeverity.Error,
                    "fixed target type has no implicit conversion from an element type.",
                    new Location(context.SemanticModel.SyntaxTree, exprSyntax.Span)));

                result = new BoundBadExpression(exprSyntax);
                return true;
            }

            result = new BoundFixedInitializerExpression(
                exprSyntax,
                declaredPointerType,
                BoundFixedInitializerKind.GetPinnableReference,
                receiver,
                elementType,
                conv,
                getPinnableReferenceMethodOpt: chosenMethod);

            return true;
        }
        private BoundExpression BindIsPatternExpression(IsPatternExpressionSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            var operand = BindExpression(node.Expression, context, diagnostics);

            if (node.Pattern is TypePatternSyntax typePattern && !TryConvertTypePatternToConstant(typePattern, context, out _))
            {
                var patternType = BindType(typePattern.Type, context, diagnostics);
                return BindIsTypePattern(
                    node,
                    operand,
                    patternType,
                    declaredLocalOpt: null,
                    isDiscard: false,
                    patternTypeSyntax: typePattern.Type,
                    diagnosticNode: typePattern,
                    requirePatternCompatibility: false,
                    context,
                    diagnostics);
            }    

            if (node.Pattern is DiscardPatternSyntax)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS003",
                    DiagnosticSeverity.Error,
                    "Discard-only patterns in 'is' expressions are not supported.",
                    new Location(context.SemanticModel.SyntaxTree, node.Pattern.Span)));
                return new BoundBadExpression(node);
            }

            return BindPatternOnInput(node, operand, node.Expression, node.Pattern, context, diagnostics);
        }
        // Complex patterns evaluate their input once into a temporary
        private BoundExpression BindPatternOnInput(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            ExpressionSyntax inputSyntax,
            PatternSyntax pattern,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (!PatternInputMayBeTestedMoreThanOnce(pattern) || !HasNaturalType(operand))
                return BindIsPatternCore(wholeSyntax, operand, pattern, context, diagnostics);

            var temp = NewTemp("$patternInput", operand.Type);

            var tempStore = new BoundExpressionStatement(
                inputSyntax,
                new BoundAssignmentExpression(
                    inputSyntax,
                    new BoundLocalExpression(inputSyntax, temp),
                    operand));

            var tempRead = new BoundLocalExpression(inputSyntax, temp);
            var value = BindIsPatternCore(wholeSyntax, tempRead, pattern, context, diagnostics);

            if (value.HasErrors)
                return value;

            return new BoundSequenceExpression(
                wholeSyntax,
                locals: ImmutableArray.Create(temp),
                sideEffects: ImmutableArray.Create<BoundStatement>(tempStore),
                value: value);
        }

        private static bool PatternInputMayBeTestedMoreThanOnce(PatternSyntax pattern)
        {
            return pattern switch
            {
                ParenthesizedPatternSyntax p =>
                    PatternInputMayBeTestedMoreThanOnce(p.Pattern),

                UnaryPatternSyntax u when u.Kind == SyntaxKind.NotPattern =>
                    PatternInputMayBeTestedMoreThanOnce(u.Pattern),

                BinaryPatternSyntax b when b.Kind is SyntaxKind.AndPattern or SyntaxKind.OrPattern =>
                    true,

                _ => false
            };
        }
        // Pattern binding returns a boolean expression and records declared locals for flow
        private BoundExpression BindIsPatternCore(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            PatternSyntax pattern,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            switch (pattern)
            {
                case ParenthesizedPatternSyntax paren:
                    return BindIsPatternCore(wholeSyntax, operand, paren.Pattern, context, diagnostics);

                case TypePatternSyntax typePattern:
                    {
                        if (TryConvertTypePatternToConstant(typePattern, context, out var constantPattern))
                            return BindConstantPatternInIs(wholeSyntax, operand, constantPattern, context, diagnostics);
                        var patternType = BindType(typePattern.Type, context, diagnostics);
                        return BindIsTypePattern(
                            wholeSyntax,
                            operand,
                            patternType,
                            declaredLocalOpt: null,
                            isDiscard: false,
                            patternTypeSyntax: typePattern.Type,
                            diagnosticNode: typePattern,
                            requirePatternCompatibility: true,
                            context,
                            diagnostics);
                    }

                case DeclarationPatternSyntax declPattern:
                    {
                        var patternType = BindType(declPattern.Type, context, diagnostics);
                        if (patternType is ErrorTypeSymbol)
                            return new BoundBadExpression(wholeSyntax);

                        if (!TryBindPatternDesignation(
                            declPattern.Designation,
                            patternType,
                            context,
                            diagnostics,
                            out var local,
                            out var isDiscard))
                        {
                            return new BoundBadExpression(wholeSyntax);
                        }

                        return BindIsTypePattern(
                            wholeSyntax,
                            operand,
                            patternType,
                            local,
                            isDiscard,
                            declPattern.Type,
                            declPattern,
                            requirePatternCompatibility: true,
                            context,
                            diagnostics);
                    }

                case ConstantPatternSyntax constantPattern:
                    return BindConstantPatternInIs(
                        wholeSyntax,
                        operand,
                        constantPattern,
                        context,
                        diagnostics);

                case RelationalPatternSyntax relationalPattern:
                    return BindRelationalPattern(
                        wholeSyntax,
                        operand,
                        relationalPattern,
                        context,
                        diagnostics);

                case BinaryPatternSyntax binaryPattern when binaryPattern.Kind is SyntaxKind.AndPattern or SyntaxKind.OrPattern:
                    {
                        var left = BindIsPatternCore(
                            wholeSyntax,
                            operand,
                            binaryPattern.Left,
                            context,
                            diagnostics);

                        LocalScopeBinder rightBinder = binaryPattern.Kind == SyntaxKind.AndPattern
                            ? CreateFlowScopeBinderForTrue(left)
                            : CreateFlowScopeBinderForFalse(left);

                        BoundExpression rightOperand = operand;
                        if (binaryPattern.Kind == SyntaxKind.AndPattern &&
                            GetNarrowedType(binaryPattern.Left, context) is TypeSymbol narrowed && !AreSameType(narrowed, operand.Type))
                        {
                            rightOperand = ApplyConversion(
                                SyntheticExpression(operand.Syntax), operand, narrowed, binaryPattern, context, new DiagnosticBag(), requireImplicit: false);
                            if (rightOperand.HasErrors)
                                rightOperand = operand;
                        }

                        var right = rightBinder.BindIsPatternCore(
                            wholeSyntax,
                            rightOperand,
                            binaryPattern.Right,
                            context,
                            diagnostics);

                        return binaryPattern.Kind == SyntaxKind.AndPattern
                            ? MakeLogicalAnd(binaryPattern, left, right, context, diagnostics)
                            : MakeLogicalOr(binaryPattern, left, right, context, diagnostics);
                    }

                case UnaryPatternSyntax unaryPattern when unaryPattern.Kind == SyntaxKind.NotPattern:
                    {
                        var inner = BindIsPatternCore(
                            wholeSyntax,
                            operand,
                            unaryPattern.Pattern,
                            context,
                            diagnostics);

                        if (inner is BoundIsPatternExpression ip)
                        {
                            return new BoundIsPatternExpression(
                                syntax: wholeSyntax,
                                operand: ip.Operand,
                                boolType: ip.Type,
                                patternKind: ip.PatternKind,
                                patternTypeOpt: ip.PatternTypeOpt,
                                constantOpt: ip.ConstantOpt,
                                comparisonTypeOpt: ip.ComparisonTypeOpt,
                                declaredLocalOpt: ip.DeclaredLocalOpt,
                                isDiscard: ip.IsDiscard,
                                isNegated: !ip.IsNegated);
                        }

                        return MakeLogicalNot(unaryPattern, inner, context, diagnostics);
                    }

                case RecursivePatternSyntax recursive:
                    return BindRecursivePattern(wholeSyntax, operand, recursive, context, diagnostics);

                case VarPatternSyntax varPattern:
                    {
                        if (varPattern.Designation is ParenthesizedVariableDesignationSyntax designation)
                            return BindRecursivePattern(wholeSyntax, operand, MakePositionalPattern(varPattern.VarKeyword, designation), context, diagnostics);

                        if (!TryBindPatternDesignation(varPattern.Designation, operand.Type, context, diagnostics, out var local, out var isDiscard))
                            return new BoundBadExpression(wholeSyntax);

                        return new BoundIsPatternExpression(
                            syntax: wholeSyntax,
                            operand: operand,
                            boolType: context.Compilation.GetSpecialType(SpecialType.System_Boolean),
                            patternKind: BoundIsPatternKind.Var,
                            declaredLocalOpt: local,
                            isDiscard: isDiscard);
                    }

                case DiscardPatternSyntax:
                    return MakeBoolLiteral(wholeSyntax, context, value: true);

                default:
                    diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS004",
                    DiagnosticSeverity.Error,
                    $"Pattern '{pattern.Kind}' is not supported in 'is' expressions.",
                    new Location(context.SemanticModel.SyntaxTree, pattern.Span)));
                    return new BoundBadExpression(wholeSyntax);
            }
        }
        // The type a value is known to have once it matches the pattern
        private TypeSymbol? GetNarrowedType(PatternSyntax pattern, BindingContext context)
        {
            switch (pattern)
            {
                case ParenthesizedPatternSyntax parenthesized:
                    return GetNarrowedType(parenthesized.Pattern, context);
                case BinaryPatternSyntax binary when binary.Kind == SyntaxKind.AndPattern:
                    return GetNarrowedType(binary.Right, context) ?? GetNarrowedType(binary.Left, context);
                case TypePatternSyntax type when !TryConvertTypePatternToConstant(type, context, out _):
                    return Bind(type.Type);
                case DeclarationPatternSyntax declaration:
                    return Bind(declaration.Type);
                case RecursivePatternSyntax recursive when recursive.Type is not null:
                    return Bind(recursive.Type);
                default:
                    return null;
            }

            TypeSymbol? Bind(TypeSyntax syntax)
            {
                TypeSymbol type = BindType(syntax, WithRecorder(context, NullBindingRecorder.Instance), new DiagnosticBag());
                return type is ErrorTypeSymbol ? null : type;
            }
        }

        // `var (x, _, (y, z))` tests what `(var x, _, var (y, z))` tests
        private static RecursivePatternSyntax MakePositionalPattern(SyntaxToken varKeyword, ParenthesizedVariableDesignationSyntax designation)
        {
            var subpatterns = new List<SyntaxNodeOrToken>(designation.Variables.Count * 2);
            foreach (VariableDesignationSyntax variable in designation.Variables)
            {
                if (subpatterns.Count != 0)
                    subpatterns.Add(new SyntaxNodeOrToken(MakeToken(SyntaxKind.CommaToken, variable.Span)));
                PatternSyntax pattern = variable is DiscardDesignationSyntax discard
                    ? new DiscardPatternSyntax(discard.UnderscoreToken)
                    : new VarPatternSyntax(varKeyword, variable);
                subpatterns.Add(new SyntaxNodeOrToken(new SubpatternSyntax(expressionColon: null, pattern)));
            }
            var clause = new PositionalPatternClauseSyntax(
                designation.OpenParenToken, new SeparatedSyntaxList<SubpatternSyntax>(subpatterns.ToArray()), designation.CloseParenToken);
            return new RecursivePatternSyntax(type: null, clause, propertyPatternClause: null, designation: null);
        }

        // `T (p, ...) { M: p, ... } d`: a type test (or a non-null test without T) that captures the value, then each
        // subpattern against an element or a member of it, all joined with &&.
        private BoundExpression BindRecursivePattern(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            RecursivePatternSyntax pattern,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            TypeSymbol valueType;
            if (pattern.Type is not null)
            {
                valueType = BindType(pattern.Type, context, diagnostics);
                if (valueType is ErrorTypeSymbol)
                    return new BoundBadExpression(wholeSyntax);
            }
            else
            {
                valueType = TryGetSystemNullableInfo(operand.Type, out _, out var underlying) ? underlying : operand.Type;
            }

            NamedTypeSymbol? indexedTuple = GetIndexedTupleType(pattern, valueType, context);
            if (indexedTuple is not null)
                valueType = indexedTuple;

            LocalSymbol? value = null;
            bool isDiscard = false;
            if (pattern.Designation is not null &&
                !TryBindPatternDesignation(pattern.Designation, valueType, context, diagnostics, out value, out isDiscard))
            {
                return new BoundBadExpression(wholeSyntax);
            }

            var subpatterns = pattern.PropertyPatternClause?.Subpatterns;
            if (value is null && (subpatterns?.Count > 0 || pattern.PositionalPatternClause is not null))
            {
                value = NewTemp("$recursivePattern", valueType);
                isDiscard = false;
            }

            var result = BindIsTypePattern(
                wholeSyntax,
                operand,
                valueType,
                value,
                isDiscard,
                pattern.Type,
                pattern,
                requirePatternCompatibility: pattern.Type is not null,
                context,
                diagnostics);

            if (pattern.PositionalPatternClause is not null && !result.HasErrors)
            {
                BoundExpression positional = CreateFlowScopeBinderForTrue(result, withinExpression: true).BindPositionalSubpatterns(
                    wholeSyntax, new BoundLocalExpression(SyntheticExpression(pattern), value!), pattern.PositionalPatternClause, indexedTuple, context, diagnostics);
                result = MakeLogicalAnd(pattern, result, positional, context, diagnostics);
            }

            if (result.HasErrors || subpatterns is null)
                return result;

            for (int i = 0; i < subpatterns.Value.Count; i++)
            {
                var subpattern = subpatterns.Value[i];
                if (subpattern.ExpressionColon is null)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_PAT_IS015",
                        DiagnosticSeverity.Error,
                        "A property subpattern requires a member name.",
                        new Location(context.SemanticModel.SyntaxTree, subpattern.Span)));
                    return new BoundBadExpression(wholeSyntax);
                }

                var memberBinder = CreateFlowScopeBinderForTrue(result, withinExpression: true);
                var member = memberBinder.BindSubpatternMember(
                    subpattern.ExpressionColon.Expression,
                    new BoundLocalExpression(subpattern.ExpressionColon.Expression, value!),
                    context,
                    diagnostics);
                if (member.HasErrors)
                    return new BoundBadExpression(wholeSyntax);

                var test = memberBinder.BindPatternOnInput(
                    wholeSyntax, member, subpattern.ExpressionColon.Expression, subpattern.Pattern, context, diagnostics);
                result = MakeLogicalAnd(subpattern, result, test, context, diagnostics);
            }

            return result;
        }

        // `object` and types that implement ITuple are matched by length and index, unless they have a Deconstruct method
        private static NamedTypeSymbol? GetIndexedTupleType(RecursivePatternSyntax pattern, TypeSymbol valueType, BindingContext context)
        {
            if (pattern.PositionalPatternClause is null || pattern.Type is not null || pattern.PropertyPatternClause is not null ||
                pattern.Designation is SingleVariableDesignationSyntax || valueType is TupleTypeSymbol)
            {
                return null;
            }
            foreach (SubpatternSyntax subpattern in pattern.PositionalPatternClause.Subpatterns)
                if (subpattern.ExpressionColon is not null)
                    return null;

            NamedTypeSymbol? tuple = GetWellKnownType(context.Compilation, "System", "Runtime", "CompilerServices", "ITuple", 0);
            if (tuple is null)
                return null;
            if (valueType.SpecialType == SpecialType.System_Object || AreSameType(valueType, tuple))
                return tuple;
            if (GetImplementedInterfaces(valueType, tuple).Length == 0 || LookupMethods((NamedTypeSymbol)valueType, "Deconstruct").Length != 0)
                return null;
            return tuple;
        }

        private BoundExpression BindPositionalSubpatterns(
            SyntaxNode wholeSyntax,
            BoundExpression value,
            PositionalPatternClauseSyntax clause,
            NamedTypeSymbol? indexedTuple,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            SeparatedSyntaxList<SubpatternSyntax> subpatterns = clause.Subpatterns;
            var locals = ImmutableArray.CreateBuilder<LocalSymbol>();
            var sideEffects = ImmutableArray.CreateBuilder<BoundStatement>();
            ImmutableArray<BoundExpression> elements;
            MethodSymbol? deconstruct = null;
            BoundExpression? result = null;
            if (indexedTuple is not null)
            {
                result = BindIndexedTupleElements(clause, value, indexedTuple, subpatterns.Count, context, out elements);
            }
            else if (!TryPrepareDeconstructionSource(
                clause, value, value.Type, subpatterns.Count, context, diagnostics, locals, sideEffects, out elements, out _, out deconstruct))
            {
                return new BoundBadExpression(wholeSyntax);
            }

            if (elements.Length != subpatterns.Count)
            {
                diagnostics.Add(new Diagnostic(
                    "CS8502",
                    DiagnosticSeverity.Error,
                    $"Matching the tuple type '{value.Type.Name}' requires '{elements.Length}' subpatterns, but '{subpatterns.Count}' subpatterns are present.",
                    new Location(context.SemanticModel.SyntaxTree, clause.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            for (int i = 0; i < subpatterns.Count; i++)
            {
                SubpatternSyntax subpattern = subpatterns[i];
                if (!CheckPositionalSubpatternName(subpattern, i, value.Type, deconstruct, context, diagnostics))
                    return new BoundBadExpression(wholeSyntax);
                LocalScopeBinder binder = result is null ? this : CreateFlowScopeBinderForTrue(result, withinExpression: true);
                BoundExpression test = binder.BindPatternOnInput(
                    wholeSyntax, elements[i], SyntheticExpression(subpattern), subpattern.Pattern, context, diagnostics);
                result = result is null ? test : MakeLogicalAnd(subpattern, result, test, context, diagnostics);
            }

            result ??= MakeBoolLiteral(clause, context, value: true);
            if (result.HasErrors || sideEffects.Count == 0)
                return result;
            return new BoundSequenceExpression(clause, locals.ToImmutable(), sideEffects.ToImmutable(), result);
        }

        private static bool CheckPositionalSubpatternName(
            SubpatternSyntax subpattern, int index, TypeSymbol valueType, MethodSymbol? deconstruct, BindingContext context, DiagnosticBag diagnostics)
        {
            if (subpattern.ExpressionColon is null)
                return true;
            string? name = subpattern.NameColon?.Name.Identifier.ValueText;
            string? parameterName = deconstruct?.Parameters[deconstruct.IsStatic ? index + 1 : index].Name;
            bool matches = deconstruct is not null
                ? parameterName == name
                : name is not null && valueType is TupleTypeSymbol tuple && (tuple.ElementNames[index] == name || TupleTypeSymbol.GetReservedPosition(name) == index + 1);
            if (!matches)
            {
                diagnostics.Add(new Diagnostic(
                    deconstruct is null ? "CS8516" : "CS8517",
                    DiagnosticSeverity.Error,
                    deconstruct is null
                        ? $"The name '{name}' does not identify tuple element 'Item{index + 1}'."
                        : $"The name '{name}' does not match the corresponding 'Deconstruct' parameter '{parameterName}'.",
                    new Location(context.SemanticModel.SyntaxTree, subpattern.ExpressionColon.Span)));
            }
            return matches;
        }

        // Yields `value.Length == count` and the reads `value[0]`, `value[1]`, ...
        private static BoundExpression BindIndexedTupleElements(
            SyntaxNode syntax, BoundExpression value, NamedTypeSymbol tuple, int count, BindingContext context, out ImmutableArray<BoundExpression> elements)
        {
            var getters = tuple.GetMembers().OfType<PropertySymbol>().Select(p => p.GetMethod!).ToImmutableArray();
            MethodSymbol getLength = getters.First(g => g.Parameters.Length == 0);
            MethodSymbol getItem = getters.First(g => g.Parameters.Length == 1);
            NamedTypeSymbol intType = context.Compilation.GetSpecialType(SpecialType.System_Int32);

            var builder = ImmutableArray.CreateBuilder<BoundExpression>(count);
            for (int i = 0; i < count; i++)
                builder.Add(new BoundCallExpression(SyntheticExpression(syntax), value, getItem, ImmutableArray.Create<BoundExpression>(new BoundLiteralExpression(syntax, intType, i))));
            elements = builder.MoveToImmutable();
            return new BoundBinaryExpression(
                syntax,
                BoundBinaryOperatorKind.Equals,
                context.Compilation.GetSpecialType(SpecialType.System_Boolean),
                new BoundCallExpression(syntax, value, getLength, ImmutableArray<BoundExpression>.Empty),
                new BoundLiteralExpression(syntax, intType, count),
                Optional<object>.None);
        }

        // `M` or, for an extended property pattern, `M.N.O` read from the matched value.
        private BoundExpression BindSubpatternMember(
            ExpressionSyntax memberSyntax,
            BoundExpression value,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            switch (memberSyntax)
            {
                case SimpleNameSyntax name:
                    return BindMemberOnBoundReceiver(name, value, name, BindValueKind.RValue, context, diagnostics);

                case MemberAccessExpressionSyntax access when access.Kind == SyntaxKind.SimpleMemberAccessExpression:
                    {
                        var receiver = BindSubpatternMember(access.Expression, value, context, diagnostics);
                        if (receiver.HasErrors)
                            return receiver;
                        return BindMemberOnBoundReceiver(access, receiver, access.Name, BindValueKind.RValue, context, diagnostics);
                    }

                default:
                    diagnostics.Add(new Diagnostic(
                        "CN_PAT_IS016",
                        DiagnosticSeverity.Error,
                        "A property subpattern must name a field or property.",
                        new Location(context.SemanticModel.SyntaxTree, memberSyntax.Span)));
                    return new BoundBadExpression(memberSyntax);
            }
        }

        private BoundExpression BindRelationalPattern(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            RelationalPatternSyntax pattern,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var constant = BindExpression(pattern.Expression, context, diagnostics);
            if (constant.HasErrors)
                return new BoundBadExpression(wholeSyntax);

            if (!constant.ConstantValueOpt.HasValue)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_REL001",
                    DiagnosticSeverity.Error,
                    "Relational pattern expression must be a compile-time constant.",
                    new Location(context.SemanticModel.SyntaxTree, pattern.Expression.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            var kind = pattern.OperatorToken.Kind switch
            {
                SyntaxKind.LessThanToken => SyntaxKind.LessThanExpression,
                SyntaxKind.LessThanEqualsToken => SyntaxKind.LessThanOrEqualExpression,
                SyntaxKind.GreaterThanToken => SyntaxKind.GreaterThanExpression,
                SyntaxKind.GreaterThanEqualsToken => SyntaxKind.GreaterThanOrEqualExpression,
                _ => SyntaxKind.None
            };

            if (kind == SyntaxKind.None)
                return new BoundBadExpression(wholeSyntax);

            if (ComparesConstantsByType(operand.Type) && IsBasicConstantPatternType(constant.Type))
                return BindTypedConstantPattern(wholeSyntax, operand, constant.Type, pattern, context, diagnostics);

            var leftSyntax = operand.Syntax as ExpressionSyntax ?? pattern.Expression;
            var binary = new BinaryExpressionSyntax(kind, leftSyntax, pattern.OperatorToken, pattern.Expression);
            return BindRelationalBinary(binary, operand, constant, context, diagnostics);
        }
        // A value of such a type matches a constant only when it holds the constant's own type
        private static bool ComparesConstantsByType(TypeSymbol inputType)
            => inputType is TypeParameterSymbol ||
               !inputType.IsValueType && inputType.SpecialType != SpecialType.System_String && inputType is NamedTypeSymbol;

        // `input is T value && value matches pattern`
        private BoundExpression BindTypedConstantPattern(
            SyntaxNode wholeSyntax, BoundExpression operand, TypeSymbol constantType, PatternSyntax pattern, BindingContext context, DiagnosticBag diagnostics)
        {
            LocalSymbol value = NewTemp("$constantPattern", constantType);
            BoundExpression test = BindIsTypePattern(
                wholeSyntax, operand, constantType, value, isDiscard: false, patternTypeSyntax: null, pattern, requirePatternCompatibility: true, context, diagnostics);
            if (test.HasErrors)
                return test;
            BoundExpression comparison = BindIsPatternCore(
                wholeSyntax, new BoundLocalExpression(SyntheticExpression(operand.Syntax), value), pattern, context, diagnostics);
            return MakeLogicalAnd(wholeSyntax, test, comparison, context, diagnostics);
        }
        private bool TryConvertTypePatternToConstant(TypePatternSyntax pattern, BindingContext context, out ConstantPatternSyntax constant)
        {
            var probeType = BindType(pattern.Type, WithRecorder(context, NullBindingRecorder.Instance), new DiagnosticBag());
            if (probeType is ErrorTypeSymbol && TryConvertPatternTypeToExpression(pattern.Type, out var expression))
            {
                constant = new ConstantPatternSyntax(expression);
                return true;
            }
            constant = null!;
            return false;
        }

        private BoundExpression BindConstantPatternInIs(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            ConstantPatternSyntax pattern,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var constant = BindExpression(pattern.Expression, context, diagnostics);
            if (constant.HasErrors)
                return new BoundBadExpression(wholeSyntax);

            if (IsNullConstantPattern(constant))
                return BindIsNullPattern(wholeSyntax, operand, pattern, context);

            if (!constant.ConstantValueOpt.HasValue)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS011",
                    DiagnosticSeverity.Error,
                    "Constant pattern expression must be a compile-time constant.",
                    new Location(context.SemanticModel.SyntaxTree, pattern.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            if (ComparesConstantsByType(operand.Type) && IsBasicConstantPatternType(constant.Type))
                return BindTypedConstantPattern(wholeSyntax, operand, constant.Type, pattern, context, diagnostics);

            var comparisonType = ChooseBasicConstantPatternComparisonType(operand, constant, context);
            if (comparisonType is null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS012",
                    DiagnosticSeverity.Error,
                    $"Constant pattern of type '{constant.Type.Name}' is not supported for operand type '{operand.Type.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, pattern.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            BoundExpression left = operand;
            if (!ReferenceEquals(left.Type, comparisonType))
            {
                left = ApplyConversion(
                    exprSyntax: (ExpressionSyntax)left.Syntax,
                    expr: left,
                    targetType: comparisonType,
                    diagnosticNode: pattern,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);

                if (left.HasErrors)
                    return new BoundBadExpression(wholeSyntax);
            }

            BoundExpression right = constant;
            if (!ReferenceEquals(right.Type, comparisonType))
            {
                right = ApplyConversion(
                    exprSyntax: pattern.Expression,
                    expr: right,
                    targetType: comparisonType,
                    diagnosticNode: pattern,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);

                if (right.HasErrors || !right.ConstantValueOpt.HasValue)
                    return new BoundBadExpression(wholeSyntax);
            }

            if (comparisonType.SpecialType == SpecialType.System_String || IsEnumType(comparisonType))
            {
                return BindSynthesizedConstantPatternEquality(
                    wholeSyntax,
                    left,
                    right,
                    pattern.Expression,
                    context,
                    diagnostics);
            }

            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);
            return new BoundIsPatternExpression(
                syntax: wholeSyntax,
                operand: left,
                boolType: boolType,
                patternKind: BoundIsPatternKind.Constant,
                constantOpt: right,
                comparisonTypeOpt: comparisonType);
        }
        private BoundExpression BindSynthesizedConstantPatternEquality(
            SyntaxNode wholeSyntax,
            BoundExpression left,
            BoundExpression right,
            ExpressionSyntax rightSyntax,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var leftSyntax = left.Syntax as ExpressionSyntax ?? rightSyntax;
            var eqToken = MakeToken(SyntaxKind.EqualsEqualsToken, wholeSyntax.Span);
            var eqSyntax = new BinaryExpressionSyntax(
                SyntaxKind.EqualsExpression,
                leftSyntax,
                eqToken,
                rightSyntax);

            return BindEqualityBinary(eqSyntax, left, right, context, diagnostics);
        }
        private TypeSymbol? ChooseBasicConstantPatternComparisonType(
            BoundExpression operand,
            BoundExpression constant,
            BindingContext context)
        {
            // A nullable operand compares lifted, so null matches no constant
            if (TryGetSystemNullableInfo(operand.Type, out _, out TypeSymbol underlying) &&
                IsBasicConstantPatternType(underlying) &&
                ClassifyConversion(constant, underlying, context).IsImplicit)
            {
                return operand.Type;
            }

            if (IsBasicConstantPatternType(operand.Type))
            {
                var constToOperand = ClassifyConversion(constant, operand.Type, context);
                if (constToOperand.IsImplicit)
                    return operand.Type;
            }

            if (IsBasicConstantPatternType(constant.Type))
            {
                var operandToConst = ClassifyConversion(operand, constant.Type, context);
                if (operandToConst.IsImplicit)
                    return constant.Type;
            }

            return null;
        }
        private static bool IsBasicConstantPatternType(TypeSymbol type)
        {
            if (IsEnumType(type))
                return true;

            return type.SpecialType is
                SpecialType.System_Boolean or
                SpecialType.System_Char or
                SpecialType.System_Int8 or
                SpecialType.System_UInt8 or
                SpecialType.System_Int16 or
                SpecialType.System_UInt16 or
                SpecialType.System_Int32 or
                SpecialType.System_UInt32 or
                SpecialType.System_Int64 or
                SpecialType.System_UInt64 or
                SpecialType.System_Single or
                SpecialType.System_Double or
                SpecialType.System_String;
        }
        private BoundExpression BindIsNullPattern(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            ConstantPatternSyntax pattern,
            BindingContext context)
        {
            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);

            BoundExpression left = operand;

            if (NeedsBoxingForNullTest(operand.Type))
            {
                var objectType = context.Compilation.GetSpecialType(SpecialType.System_Object);
                left = new BoundConversionExpression(
                    syntax: pattern.Expression,
                    type: objectType,
                    operand: operand,
                    conversion: new Conversion(ConversionKind.Boxing),
                    isChecked: false);
            }

            return new BoundIsPatternExpression(
                syntax: wholeSyntax,
                operand: left,
                boolType: boolType,
                patternKind: BoundIsPatternKind.Null,
                constantOpt: new BoundLiteralExpression(pattern.Expression, NullTypeSymbol.Instance, null));
        }
        private static bool NeedsBoxingForNullTest(TypeSymbol type)
        {
            if (type is TypeParameterSymbol tp)
                return (tp.GenericConstraint & GenericConstraintsFlags.AllowsRefStruct) == 0;

            return type.IsValueType;
        }
        private static bool IsNullConstantPattern(BoundExpression expr)
        {
            return expr.Type is NullTypeSymbol
                || (expr.ConstantValueOpt.HasValue && expr.ConstantValueOpt.Value is null);
        }
        // Designations declare locals only after a valid pattern type is known
        private bool TryBindPatternDesignation(
            VariableDesignationSyntax designation,
            TypeSymbol localType,
            BindingContext context,
            DiagnosticBag diagnostics,
            out LocalSymbol? local,
            out bool isDiscard)
        {
            switch (designation)
            {
                case DiscardDesignationSyntax:
                    local = null;
                    isDiscard = true;
                    return true;

                case SingleVariableDesignationSyntax single:
                    {
                        ReportFieldKeywordDeclaration(single.Identifier, context, diagnostics);
                        var name = single.Identifier.ValueText ?? string.Empty;
                        if (name.Length == 0)
                        {
                            local = null;
                            isDiscard = false;
                            return false;
                        }

                        if (IsNameDeclaredInEnclosingScopes(name))
                        {
                            diagnostics.Add(new Diagnostic(
                                "CN_PAT_IS005",
                                DiagnosticSeverity.Error,
                                $"A local named '{name}' is already declared in this scope.",
                                new Location(context.SemanticModel.SyntaxTree, single.Span)));
                        }

                        local = new LocalSymbol(
                            name: name,
                            containing: _containing,
                            type: localType,
                            locations: ImmutableArray.Create(new Location(context.SemanticModel.SyntaxTree, single.Span)),
                            isConst: false,
                            constantValueOpt: Optional<object>.None,
                            isByRef: false);

                        context.Recorder.RecordDeclared(single, local);
                        isDiscard = false;
                        return true;
                    }

                default:
                    diagnostics.Add(new Diagnostic(
                        "CN_PAT_IS006",
                        DiagnosticSeverity.Error,
                        "Only single-variable and discard designations are supported in patterns.",
                        new Location(context.SemanticModel.SyntaxTree, designation.Span)));
                    local = null;
                    isDiscard = false;
                    return false;
            }
        }
        private BoundExpression BindIsTypePattern(
            SyntaxNode wholeSyntax,
            BoundExpression operand,
            TypeSymbol patternType,
            LocalSymbol? declaredLocalOpt,
            bool isDiscard,
            TypeSyntax? patternTypeSyntax,
            SyntaxNode diagnosticNode,
            bool requirePatternCompatibility,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (patternType is ErrorTypeSymbol)
                return new BoundBadExpression(wholeSyntax);

            if (patternType.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS007",
                    DiagnosticSeverity.Error,
                    "Pattern type cannot be 'void'.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            if (patternTypeSyntax is NullableTypeSyntax || TryGetSystemNullableInfo(patternType, out _, out _))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS013",
                    DiagnosticSeverity.Error,
                    "Pattern type cannot be nullable.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            if (operand.HasErrors)
            {
                return new BoundIsPatternExpression(
                    syntax: wholeSyntax,
                    operand: operand,
                    boolType: context.Compilation.GetSpecialType(SpecialType.System_Boolean),
                    patternKind: BoundIsPatternKind.Type,
                    patternTypeOpt: patternType,
                    declaredLocalOpt: declaredLocalOpt,
                    isDiscard: isDiscard);
            }

            if (operand.Type is PointerTypeSymbol or FunctionPointerTypeSymbol or ByRefTypeSymbol ||
                patternType is PointerTypeSymbol or FunctionPointerTypeSymbol or ByRefTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS008",
                    DiagnosticSeverity.Error,
                    "Pattern matching cannot be applied to pointer, function pointer, or by-reference types.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            if (requirePatternCompatibility && !IsTypePatternCompatible(operand, patternType))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_PAT_IS010",
                    DiagnosticSeverity.Error,
                    $"An expression of type '{operand.Type.Name}' cannot be handled by a pattern of type '{patternType.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
                return new BoundBadExpression(wholeSyntax);
            }

            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);
            // A value already of the type needs no test
            bool alwaysMatches = patternType.IsValueType && patternType is not TypeParameterSymbol && AreSameType(operand.Type, patternType);
            return new BoundIsPatternExpression(
                syntax: wholeSyntax,
                operand: operand,
                boolType: boolType,
                patternKind: alwaysMatches ? BoundIsPatternKind.Var : BoundIsPatternKind.Type,
                patternTypeOpt: patternType,
                declaredLocalOpt: declaredLocalOpt,
                isDiscard: isDiscard);

        }

        private static bool IsTypePatternCompatible(BoundExpression operand, TypeSymbol patternType)
        {
            var inputType = operand.Type;

            if (AreSameType(inputType, patternType))
                return true;

            if (MayBeRefLikePatternType(inputType) || MayBeRefLikePatternType(patternType))
                return false;

            if (ContainsTypeParameter(inputType) || ContainsTypeParameter(patternType))
                return true;

            var conversion = ClassifyConversion(operand, patternType);
            if (IsPatternCompatibilityConversion(conversion.Kind))
                return true;

            if (TryGetSystemNullableInfo(inputType, out _, out var underlyingInput))
            {
                var underlyingOperand = new BoundTypeOnlyExpression(SyntheticExpression(operand.Syntax), underlyingInput);
                return IsPatternCompatibilityConversion(ClassifyConversion(underlyingOperand, patternType).Kind);
            }

            return false;
        }

        private static bool IsPatternCompatibilityConversion(ConversionKind kind)
            => kind is ConversionKind.Identity
                or ConversionKind.ImplicitReference
                or ConversionKind.ExplicitReference
                or ConversionKind.Boxing
                or ConversionKind.Unboxing
                or ConversionKind.NullLiteral
                or ConversionKind.ImplicitNullable
                or ConversionKind.ExplicitNullable;

        private static bool MayBeRefLikePatternType(TypeSymbol type)
            => type.IsRefLikeType ||
               type is TypeParameterSymbol tp &&
               (tp.GenericConstraint & GenericConstraintsFlags.AllowsRefStruct) != 0;

        private static bool ContainsTypeParameter(TypeSymbol type)
        {
            switch (type)
            {
                case TypeParameterSymbol:
                    return true;

                case ArrayTypeSymbol array:
                    return ContainsTypeParameter(array.ElementType);

                case PointerTypeSymbol pointer:
                    return ContainsTypeParameter(pointer.PointedAtType);

                case ByRefTypeSymbol byRef:
                    return ContainsTypeParameter(byRef.ElementType);

                case FunctionPointerTypeSymbol functionPointer:
                    if (ContainsTypeParameter(functionPointer.ReturnType))
                        return true;
                    for (int i = 0; i < functionPointer.Parameters.Length; i++)
                    {
                        if (ContainsTypeParameter(functionPointer.Parameters[i].Type))
                            return true;
                    }
                    return false;

                case NamedTypeSymbol named:
                    if (named.ContainingSymbol is NamedTypeSymbol containingType &&
                        ContainsTypeParameter(containingType))
                    {
                        return true;
                    }

                    var typeArguments = named.TypeArguments;
                    for (int i = 0; i < typeArguments.Length; i++)
                    {
                        if (ContainsTypeParameter(typeArguments[i]))
                            return true;
                    }
                    return false;

                default:
                    return false;
            }
        }
    }
}
