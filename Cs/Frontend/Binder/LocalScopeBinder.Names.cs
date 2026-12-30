using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cs
{
    // Names, member access, conditional access, and inline array indexing
    internal sealed partial class LocalScopeBinder : Binder
    {
        private BoundExpression BindTupleExpression(TupleExpressionSyntax te, BindingContext context, DiagnosticBag diagnostics)
        {
            var args = te.Arguments;
            if (args.Count < 2)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_TUPEXPR000",
                    DiagnosticSeverity.Error,
                    "A tuple expression must contain at least two elements.",
                    new Location(context.SemanticModel.SyntaxTree, te.Span)));
                return new BoundBadExpression(te);
            }

            var elements = ImmutableArray.CreateBuilder<BoundExpression>(args.Count);
            var names = new string?[args.Count];
            var nameIsExplicit = new bool[args.Count];
            var types = ImmutableArray.CreateBuilder<TypeSymbol>(args.Count);
            var explicitNames = new HashSet<string>(StringComparer.Ordinal);
            bool hasErrors = false;

            for (int i = 0; i < args.Count; i++)
            {
                var a = args[i];
                var e = BindExpression(a.Expression, context, diagnostics);

                elements.Add(e);
                types.Add(e.Type);

                if (e.Type.SpecialType == SpecialType.System_Void)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_TUPEXPR001",
                        DiagnosticSeverity.Error,
                        "Tuple elements may not be of type 'void'.",
                        new Location(context.SemanticModel.SyntaxTree, a.Expression.Span)));
                    hasErrors = true;
                }

                bool isExplicitName = a.NameColon != null;
                string? name = isExplicitName
                    ? a.NameColon!.Name.Identifier.ValueText
                    : AnonymousTypeBuilder.InferMemberName(a.Expression);

                if (!string.IsNullOrEmpty(name) && isExplicitName)
                {
                    if (!TypeBinder.CheckTupleElementName(name, i, a.NameColon!.Span, context, diagnostics))
                    {
                        name = null;
                        hasErrors = true;
                    }
                    else if (!explicitNames.Add(name))
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_TUPNAME000",
                            DiagnosticSeverity.Error,
                            $"Tuple element name '{name}' is a duplicate.",
                            new Location(context.SemanticModel.SyntaxTree, a.NameColon!.Span)));
                        name = null;
                        isExplicitName = false;
                        hasErrors = true;
                    }
                }

                names[i] = name;
                nameIsExplicit[i] = isExplicitName && !string.IsNullOrEmpty(name);
            }
            var inferredNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                var name = names[i];
                if (nameIsExplicit[i] || string.IsNullOrEmpty(name) || explicitNames.Contains(name!))
                    continue;

                inferredNameCounts.TryGetValue(name!, out int count);
                inferredNameCounts[name!] = count + 1;
            }
            for (int i = 0; i < names.Length; i++)
            {
                var name = names[i];
                if (nameIsExplicit[i] || string.IsNullOrEmpty(name))
                    continue;

                if (explicitNames.Contains(name!) || inferredNameCounts[name!] != 1 || TupleTypeSymbol.GetReservedPosition(name!) >= 0)
                    names[i] = null;
            }
            var elementNames = ImmutableArray.CreateRange(names);
            var tupleType = context.Compilation.CreateTupleType(types.ToImmutable(), elementNames);
            return new BoundTupleExpression(te, tupleType, elements.ToImmutable(), elementNames, hasErrors);
        }

        private BoundExpression BindAnonymousObjectCreation(AnonymousObjectCreationExpressionSyntax node, BindingContext context, DiagnosticBag diagnostics)
        {
            ImmutableArray<string> names = AnonymousTypeBuilder.GetMemberNames(node);
            var values = ImmutableArray.CreateBuilder<BoundExpression>(names.Length);
            var types = ImmutableArray.CreateBuilder<TypeSymbol>(names.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool hasErrors = false;
            for (int i = 0; i < names.Length; i++)
            {
                AnonymousObjectMemberDeclaratorSyntax member = node.Initializers[i];
                BoundExpression value = BindExpression(member.Expression, context, diagnostics);
                values.Add(value);
                types.Add(value.Type);
                hasErrors |= value.HasErrors;
                if (names[i].Length == 0)
                    Report("CS0746", "Invalid anonymous type member declarator. Anonymous type members must be declared with a member assignment, simple name or member access.");
                else if (!seen.Add(names[i]))
                    Report("CS0833", $"An anonymous type cannot have multiple properties with the same name '{names[i]}'.");
                if (!value.HasErrors &&
                    (!HasNaturalType(value) || value.Type.IsRefLikeType || value.Type is PointerTypeSymbol or FunctionPointerTypeSymbol ||
                     value.Type is TupleTypeSymbol tuple && TupleHasUninferableElements(tuple)))
                {
                    Report("CS0828", $"Cannot assign a value of type '{value.Type.Name}' to an anonymous type property.");
                }

                void Report(string code, string message)
                {
                    diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, new Location(context.SemanticModel.SyntaxTree, member.Span)));
                    hasErrors = true;
                }
            }
            if (hasErrors)
                return new BoundBadExpression(node);

            string typeName = context.Compilation.AnonymousTypeNames[AnonymousTypeBuilder.GetKey(names)];
            NamedTypeSymbol type = context.Compilation.SourceGlobalNamespace.GetTypeMembers(typeName, names.Length)[0];
            if (names.Length != 0)
                type = context.Compilation.ConstructNamedType(type, types.MoveToImmutable());
            return new BoundObjectCreationExpression(node, type, LookupConstructors(type)[0], values.MoveToImmutable());
        }
        private static bool TupleHasUninferableElements(TupleTypeSymbol tupleType)
        {
            var elems = tupleType.ElementTypes;
            for (int i = 0; i < elems.Length; i++)
            {
                var t = elems[i];
                if (t is NullTypeSymbol)
                    return true;
                if (t.SpecialType == SpecialType.System_Void)
                    return true;
                if (t is ErrorTypeSymbol)
                    return true;
            }
            return false;
        }
        // Bind writable storage separately from its optional read expression
        private LValue BindLValue(
            ExpressionSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics,
            bool requireReadable = false,
            bool allowEvent = false)
        {
            BoundExpression target = BindAssignableValue(node, context, diagnostics, allowEvent);

            if (!requireReadable || target.HasErrors)
                return new LValue(target, target);

            if (node is MemberAccessExpressionSyntax ma &&
                target is BoundMemberAccessExpression memberAccess && memberAccess.Member is PropertySymbol)
            {
                var read = BindMemberAccess(ma, BindValueKind.RValue, context, diagnostics);
                return new LValue(target, read);
            }

            if (node is ElementAccessExpressionSyntax ea &&
                target is BoundIndexerAccessExpression)
            {
                var read = BindElementAccess(ea, BindValueKind.RValue, context, diagnostics);
                return new LValue(target, read);
            }

            return new LValue(target, target);
        }

        // An event whose field is out of reach exists only as the target of += and -=, which BindAssignmentToLValue turns into accessor calls
        private static BoundExpression BindAccessorOnlyEvent(
            ExpressionSyntax syntax,
            BoundExpression? receiver,
            EventSymbol accessorOnlyEvent,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics,
            TypeSymbol? constrainedTo = null)
        {
            if (accessorOnlyEvent.IsStatic == receiver is not null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_MEMACC032",
                    DiagnosticSeverity.Error,
                    accessorOnlyEvent.IsStatic
                        ? $"Static event '{accessorOnlyEvent.Name}' cannot be accessed with an instance reference."
                        : $"An object reference is required for the non-static event '{accessorOnlyEvent.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (valueKind == BindValueKind.LValue)
                return new BoundMemberAccessExpression(syntax, receiver, accessorOnlyEvent, accessorOnlyEvent.Type, isLValue: false, constrainedToTypeOpt: constrainedTo);

            ReportEventOutsideAssignment(syntax, accessorOnlyEvent, context, diagnostics);
            return new BoundBadExpression(syntax);
        }

        private static void ReportEventOutsideAssignment(SyntaxNode syntax, EventSymbol accessorOnlyEvent, BindingContext context, DiagnosticBag diagnostics)
            => diagnostics.Add(new Diagnostic(
                "CN_EVENT004",
                DiagnosticSeverity.Error,
                $"The event '{accessorOnlyEvent.Name}' can only appear on the left hand side of += or -=.",
                new Location(context.SemanticModel.SyntaxTree, syntax.Span)));

        private static BoundExpression BindParameterReference(IdentifierNameSyntax syntax, ParameterSymbol parameter, BindingContext context)
        {
            if (parameter.ContainingSymbol is MethodSymbol method &&
                method.ContainingSymbol is SourceNamedTypeSymbol type && type.PrimaryConstructorInfo is PrimaryConstructorInfo primary &&
                primary.Captures.TryGetValue(parameter, out SynthesizedBackingFieldSymbol? field))
            {
                return new BoundMemberAccessExpression(syntax, new BoundThisExpression(syntax, type), field, field.Type,
                    isLValue: !field.IsReadOnly || ReferenceEquals(context.ContainingSymbol, primary.Constructor));
            }
            return new BoundParameterExpression(syntax, parameter);
        }

        private bool TryBindPrimaryParameter(IdentifierNameSyntax syntax, SourceNamedTypeSymbol type, NamedTypeSymbol innermostType,
            BindValueKind valueKind, BindingContext context, DiagnosticBag diagnostics, out BoundExpression expression)
        {
            expression = null!;
            if (type.PrimaryConstructorInfo is not PrimaryConstructorInfo primary || type.TypeParameters.Any(p => p.Name == syntax.Identifier.ValueText))
                return false;
            ParameterSymbol? parameter = primary.Constructor.Parameters.FirstOrDefault(p => p.Name == syntax.Identifier.ValueText);
            if (parameter is null)
                return false;
            Symbol? member = context.ContainingSymbol;
            while (member is LambdaMethodSymbol or LocalFunctionSymbol)
                member = member.ContainingSymbol;
            string? error = null;
            string code = "CS9105";
            if (!ReferenceEquals(type, innermostType) || HasNoThis(context.ContainingSymbol) || member is not MethodSymbol method || method.IsConstructor)
                error = $"Primary constructor parameter '{parameter.Name}' cannot be used in this context.";
            else if (parameter.RefKind != ParameterRefKind.None || parameter.Type is ByRefTypeSymbol)
            {
                code = "CS9109";
                error = "A ref, out, or in primary constructor parameter cannot be captured by an instance member.";
            }
            else if (parameter.Type.IsRefLikeType)
            {
                code = "CS9110";
                error = "A primary constructor parameter with a ref-like type cannot be captured by an instance member.";
            }
            if (error is not null)
            {
                diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, error, new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                expression = new BoundBadExpression(syntax);
                return true;
            }
            if (ReportThisInStructFunction(syntax, context, diagnostics))
            {
                expression = new BoundBadExpression(syntax);
                return true;
            }
            SynthesizedBackingFieldSymbol field = primary.Capture(parameter);
            var receiver = new BoundThisExpression(syntax, type);
            bool writable = !field.IsReadOnly && !IsReadOnlyStructThisReceiver(receiver, context);
            if (valueKind == BindValueKind.LValue && !writable)
            {
                diagnostics.Add(new Diagnostic("CS9114", DiagnosticSeverity.Error,
                    "A captured primary constructor parameter is readonly in this context.", new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                expression = new BoundBadExpression(syntax);
                return true;
            }
            expression = new BoundMemberAccessExpression(syntax, receiver, field, field.Type, isLValue: writable);
            return true;
        }

        private bool TryBindSimpleValue(IdentifierNameSyntax id, BindingContext context, out BoundExpression value)
        {
            var name = id.Identifier.ValueText ?? "";

            if (TryGetLocalOrParameterFromEnclosingScopes(name, out var local, out var param))
            {
                value = local is not null ? new BoundLocalExpression(id, local) : BindParameterReference(id, param!, context);
                return true;
            }

            value = null!;
            return false;
        }

        private static string GetSimpleName(SimpleNameSyntax name)
        {
            return name switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText ?? "",
                GenericNameSyntax g => g.Identifier.ValueText ?? "",
                _ => ""
            };
        }
        private BoundExpression BindFieldExpression(
            FieldExpressionSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var property = GetAssociatedSourceProperty(context.ContainingSymbol);
            if (property is null)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIELD003",
                    DiagnosticSeverity.Error,
                    "The 'field' keyword is only valid within a property accessor or expression body.",
                    new Location(context.SemanticModel.SyntaxTree, node.Span)));
                return new BoundBadExpression(node);
            }

            if (property.Type is ByRefTypeSymbol)
                return new BoundBadExpression(node);

            if (WouldFieldBindToDifferentSymbol(node, context))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_FIELD9258",
                    DiagnosticSeverity.Warning,
                    "In this language version, the 'field' keyword binds to a synthesized backing field for the property. To avoid generating a synthesized backing field, and to refer to the existing member, use 'this.field' or '@field' instead.",
                    new Location(context.SemanticModel.SyntaxTree, node.Span)));
            }

            var backingField = property.BackingFieldOpt ?? property.EnsureBackingField(IsBackingFieldReadOnly(property));
            BoundExpression? receiver = null;

            if (!backingField.IsStatic)
            {
                if (IsInStaticMember(context.ContainingSymbol))
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_MEMACC011",
                        DiagnosticSeverity.Error,
                        $"An object reference is required for the backing field of property '{property.Name}'.",
                        new Location(context.SemanticModel.SyntaxTree, node.Span)));
                    return new BoundBadExpression(node);
                }

                if (property.ContainingSymbol is not NamedTypeSymbol containingType)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_FIELD004",
                        DiagnosticSeverity.Error,
                        "Cannot resolve the containing type for the synthesized backing field.",
                        new Location(context.SemanticModel.SyntaxTree, node.Span)));
                    return new BoundBadExpression(node);
                }

                if (ReportThisInStructFunction(node, context, diagnostics))
                    return new BoundBadExpression(node);

                receiver = new BoundThisExpression(node, containingType);
            }

            return new BoundMemberAccessExpression(
                node,
                receiver,
                backingField,
                backingField.Type,
                isLValue: !backingField.IsReadOnly,
                constantValueOpt: Optional<object>.None);
        }

        private bool WouldFieldBindToDifferentSymbol(FieldExpressionSyntax node, BindingContext context)
        {
            var identifier = new IdentifierNameSyntax(node.Token);
            return BindIdentifier(identifier, context, new DiagnosticBag()) is not BoundBadExpression;
        }

        private static SourcePropertySymbol? GetAssociatedSourceProperty(Symbol? symbol)
        {
            for (var current = symbol; current is not null; current = current.ContainingSymbol)
            {
                if (current is SourceMethodSymbol method && method.AssociatedProperty is SourcePropertySymbol property)
                    return property;
            }

            return null;
        }

        private void ReportFieldKeywordDeclaration(
            SyntaxToken identifier,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (identifier.Kind != SyntaxKind.IdentifierToken || identifier.ContextualKind != SyntaxKind.FieldKeyword)
                return;

            if (GetAssociatedSourceProperty(context.ContainingSymbol) is null)
                return;

            diagnostics.Add(new Diagnostic(
                "CN_FIELD9272",
                DiagnosticSeverity.Error,
                "'field' is a keyword within a property accessor. Rename the variable or use the identifier '@field' instead.",
                new Location(context.SemanticModel.SyntaxTree, identifier.Span)));
        }

        private void ReportFieldKeywordDeclaration(
            VariableDesignationSyntax designation,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            switch (designation)
            {
                case SingleVariableDesignationSyntax single:
                    ReportFieldKeywordDeclaration(single.Identifier, context, diagnostics);
                    break;
                case ParenthesizedVariableDesignationSyntax parenthesized:
                    for (int i = 0; i < parenthesized.Variables.Count; i++)
                        ReportFieldKeywordDeclaration(parenthesized.Variables[i], context, diagnostics);
                    break;
            }
        }

        private static bool IsBackingFieldReadOnly(SourcePropertySymbol property)
        {
            if (property.ContainingSymbol is not NamedTypeSymbol containingType || !containingType.IsValueType)
                return false;

            if (containingType.IsReadOnlyStruct)
                return true;

            var refs = property.DeclaringSyntaxReferences;
            for (int i = 0; i < refs.Length; i++)
            {
                if (refs[i].Node is PropertyDeclarationSyntax declaration &&
                    HasModifier(declaration.Modifiers, SyntaxKind.ReadOnlyKeyword))
                {
                    return true;
                }
            }

            return false;
        }

        private BoundExpression BindIdentifier(IdentifierNameSyntax id, BindingContext context, DiagnosticBag diagnostics)
        {
            var name = id.Identifier.ValueText ?? "";

            if (TryGetLocalOrParameterFromEnclosingScopes(name, out var local, out var param))
                return local is not null ? new BoundLocalExpression(id, local) : BindParameterReference(id, param!, context);

            if (TryBindUnqualifiedMember(id, name, BindValueKind.RValue, context, diagnostics, out var memberExpr))
                return memberExpr;

            if (TryBindImportedStaticMember(id, name, BindValueKind.RValue, context, diagnostics, out var staticMemberExpr))
                return staticMemberExpr;

            if (TryBindUnqualifiedMethodGroup(id, name, context, diagnostics, out var methodGroup))
                return methodGroup;

            diagnostics.Add(new Diagnostic("CN_BIND003", DiagnosticSeverity.Error,
                $"Use of undeclared identifier '{name}'.",
                new Location(context.SemanticModel.SyntaxTree, id.Span)));

            return new BoundBadExpression(id);
        }
        private BoundExpression BindGenericMethodGroup(
            GenericNameSyntax nameSyntax,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var name = nameSyntax.Identifier.ValueText ?? "";
            if (TryBindUnqualifiedMethodGroup(nameSyntax, name, context, diagnostics, out var group))
                return group;

            diagnostics.Add(new Diagnostic(
                "CN_BIND_METHODGROUP001",
                DiagnosticSeverity.Error,
                $"No method group '{name}' found.",
                new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

            return new BoundBadExpression(nameSyntax);
        }

        private bool TryBindUnqualifiedMethodGroup(
            SimpleNameSyntax nameSyntax,
            string name,
            BindingContext context,
            DiagnosticBag diagnostics,
            out BoundExpression result)
        {
            result = null!;

            if (string.IsNullOrEmpty(name))
                return false;

            if (TryGetLocalFunctionFromEnclosingScopes(name, out var localFunc) && localFunc is not null)
            {
                var localMethods = ApplyExplicitTypeArgumentsToMethodGroup(
                    nameSyntax,
                    ImmutableArray.Create<MethodSymbol>(localFunc),
                    context,
                    diagnostics,
                    out bool localHadArityMatch);

                if (localMethods.IsDefaultOrEmpty)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_MG_ARITY001",
                        DiagnosticSeverity.Error,
                        localHadArityMatch
                            ? $"No overload of '{name}' satisfies the supplied type arguments."
                            : $"No overload of '{name}' has the supplied number of type arguments.",
                        new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

                    result = new BoundBadExpression(nameSyntax);
                    return true;
                }

                result = new BoundMethodGroupExpression(nameSyntax, name, receiverOpt: null, localMethods);
                return true;
            }

            NamedTypeSymbol? containingType = null;
            for (Symbol? s = context.ContainingSymbol; s != null; s = s.ContainingSymbol)
            {
                if (s is NamedTypeSymbol nt)
                {
                    containingType = nt;
                    break;
                }
            }

            bool inStaticContext = IsInStaticMember(context.ContainingSymbol);

            ImmutableArray<MethodSymbol> candidates = ImmutableArray<MethodSymbol>.Empty;
            BoundExpression? receiver = null;
            bool foundInContainingType = false;

            if (containingType is not null)
            {
                var typeCandidates = LookupMethods(containingType, name);
                // An enclosing type's static methods are in scope; its instance methods have no receiver here
                for (var outer = containingType.ContainingSymbol as NamedTypeSymbol; typeCandidates.IsDefaultOrEmpty && outer is not null; outer = outer.ContainingSymbol as NamedTypeSymbol)
                {
                    typeCandidates = LookupMethods(outer, name).Where(m => m.IsStatic).ToImmutableArray();
                    inStaticContext |= !typeCandidates.IsDefaultOrEmpty;
                }
                if (!typeCandidates.IsDefaultOrEmpty)
                {
                    foundInContainingType = true;
                    typeCandidates = typeCandidates
                        .Where(m => AccessibilityHelper.IsAccessible(m, context))
                        .ToImmutableArray();

                    if (typeCandidates.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_CALL_ACC_MG001",
                            DiagnosticSeverity.Error,
                            $"No accessible overload of '{name}' found in type '{containingType.Name}'.",
                            new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

                        result = new BoundBadExpression(nameSyntax);
                        return true;
                    }

                    if (inStaticContext)
                        typeCandidates = typeCandidates.Where(m => m.IsStatic).ToImmutableArray();

                    if (typeCandidates.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MG_STATIC001",
                            DiagnosticSeverity.Error,
                            "An object reference is required for the non-static method group.",
                            new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

                        result = new BoundBadExpression(nameSyntax);
                        return true;
                    }

                    candidates = ApplyExplicitTypeArgumentsToMethodGroup(
                        nameSyntax,
                        typeCandidates,
                        context,
                        diagnostics,
                        out bool typeHadArityMatch);

                    if (candidates.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MG_ARITY002",
                            DiagnosticSeverity.Error,
                            typeHadArityMatch
                                ? $"No overload of '{name}' satisfies the supplied type arguments."
                                : $"No overload of '{name}' has the supplied number of type arguments.",
                            new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

                        result = new BoundBadExpression(nameSyntax);
                        return true;
                    }

                    if (candidates.All(m => !m.IsStatic) && ReportThisInStructFunction(nameSyntax, context, diagnostics))
                    {
                        result = new BoundBadExpression(nameSyntax);
                        return true;
                    }

                    if (candidates.Any(m => !m.IsStatic))
                        receiver = new BoundThisExpression(nameSyntax, containingType);
                }
            }

            if (candidates.IsDefaultOrEmpty && !foundInContainingType)
            {
                var importedStatic = LookupImportedStaticMethods(name, context);
                if (!importedStatic.IsDefaultOrEmpty)
                {
                    candidates = ApplyExplicitTypeArgumentsToMethodGroup(
                        nameSyntax,
                        importedStatic,
                        context,
                        diagnostics,
                        out bool importedHadArityMatch);

                    if (candidates.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MG_ARITY003",
                            DiagnosticSeverity.Error,
                            importedHadArityMatch
                                ? $"No imported overload of '{name}' satisfies the supplied type arguments."
                                : $"No imported overload of '{name}' has the supplied number of type arguments.",
                            new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));

                        result = new BoundBadExpression(nameSyntax);
                        return true;
                    }
                }
            }

            if (candidates.IsDefaultOrEmpty)
                return false;

            result = new BoundMethodGroupExpression(nameSyntax, name, receiver, candidates);
            return true;
        }

        private ImmutableArray<MethodSymbol> ApplyExplicitTypeArgumentsToMethodGroup(
            SimpleNameSyntax nameSyntax,
            ImmutableArray<MethodSymbol> candidates,
            BindingContext context,
            DiagnosticBag diagnostics,
            out bool hadArityMatch)
        {
            hadArityMatch = true;
            if (nameSyntax is not GenericNameSyntax genericName)
                return candidates;

            var explicitTypeArgs = BindTypeArguments(genericName.TypeArgumentList.Arguments, context, diagnostics);
            int arity = explicitTypeArgs.Length;
            var arityMatches = candidates.Where(m => m.TypeParameters.Length == arity).ToImmutableArray();
            hadArityMatch = !arityMatches.IsDefaultOrEmpty;
            if (arityMatches.IsDefaultOrEmpty)
                return ImmutableArray<MethodSymbol>.Empty;

            return ConstructWithExplicitTypeArguments(arityMatches, explicitTypeArgs, genericName.TypeArgumentList, context, diagnostics);
        }

        private bool TryBindUnqualifiedMember(
            IdentifierNameSyntax id,
            string name,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics,
            out BoundExpression result,
            bool allowIdenticalTypeName = false)
        {
            result = null!;

            // Each enclosing type is searched in turn; an outer type's instance members have no receiver here
            NamedTypeSymbol? innermostType = null;
            NamedTypeSymbol? containingType = null;
            var members = ImmutableArray<Symbol>.Empty;
            for (Symbol? s = context.ContainingSymbol; s != null; s = s.ContainingSymbol)
            {
                if (s is not NamedTypeSymbol nt)
                    continue;
                innermostType ??= nt;
                members = LookupMembers(nt, name);
                if (!members.IsDefaultOrEmpty)
                {
                    containingType = nt;
                    break;
                }
                if (nt is SourceNamedTypeSymbol sourceType &&
                    TryBindPrimaryParameter(id, sourceType, innermostType, valueKind, context, diagnostics, out result))
                    return true;
            }
            if (containingType is null)
                return false;

            bool inStaticContext = !ReferenceEquals(containingType, innermostType) || IsInStaticMember(context.ContainingSymbol);

            var accessibleMembers = FilterAccessibleMembers(members, context);
            if (accessibleMembers.IsDefaultOrEmpty)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_ACC001",
                    DiagnosticSeverity.Error,
                    $"Member '{name}' is inaccessible due to its protection level.",
                    new Location(context.SemanticModel.SyntaxTree, id.Span)));

                result = new BoundBadExpression(id);
                return true;
            }

            members = accessibleMembers;

            FieldSymbol? field = null;
            PropertySymbol? prop = null;

            for (int i = 0; i < members.Length; i++)
            {
                switch (members[i])
                {
                    case EventSymbol accessorOnlyEvent:
                        if (!accessorOnlyEvent.IsStatic && inStaticContext)
                        {
                            diagnostics.Add(new Diagnostic("CN_MEMACC031", DiagnosticSeverity.Error,
                                $"An object reference is required for the non-static event '{accessorOnlyEvent.Name}'.",
                                new Location(context.SemanticModel.SyntaxTree, id.Span)));
                            result = new BoundBadExpression(id);
                            return true;
                        }

                        result = BindAccessorOnlyEvent(
                            id,
                            accessorOnlyEvent.IsStatic ? null : new BoundThisExpression(id, containingType),
                            accessorOnlyEvent,
                            valueKind,
                            context,
                            diagnostics);
                        return true;

                    case FieldSymbol fs:
                        if (field is not null || prop is not null)
                        {
                            diagnostics.Add(new Diagnostic("CN_BIND_MEM001", DiagnosticSeverity.Error,
                                $"Member name '{name}' is ambiguous.",
                                new Location(context.SemanticModel.SyntaxTree, id.Span)));
                            result = new BoundBadExpression(id);
                            return true;
                        }
                        field = fs;
                        break;

                    case PropertySymbol ps:
                        if (prop is not null || field is not null)
                        {
                            diagnostics.Add(new Diagnostic("CN_BIND_MEM001", DiagnosticSeverity.Error,
                                $"Member name '{name}' is ambiguous.",
                                new Location(context.SemanticModel.SyntaxTree, id.Span)));
                            result = new BoundBadExpression(id);
                            return true;
                        }
                        prop = ps;
                        break;
                }
            }
            if (field is null && prop is null)
                return false;

            TypeSymbol? instanceMemberType = field is FieldSymbol instanceField && !instanceField.IsStatic
                ? GetFieldValueType(instanceField)
                : prop is PropertySymbol instanceProperty && !instanceProperty.IsStatic ? instanceProperty.Type : null;
            if (allowIdenticalTypeName && inStaticContext && instanceMemberType is not null)
            {
                BindingContext probeContext = WithRecorder(context, NullBindingRecorder.Instance);
                if (BindNamespaceOrType(id, probeContext, new DiagnosticBag()) is TypeSymbol typeMeaning &&
                    AreSameType(instanceMemberType, typeMeaning))
                    return false;
            }

            // Bind the selected field
            if (field is not null)
            {

                if (!field.IsStatic && inStaticContext)
                {
                    diagnostics.Add(new Diagnostic("CN_MEMACC011", DiagnosticSeverity.Error,
                        $"An object reference is required for the non-static field '{field.Name}'.",
                        new Location(context.SemanticModel.SyntaxTree, id.Span)));
                    result = new BoundBadExpression(id);
                    return true;
                }

                if (!field.IsStatic && ReportThisInStructFunction(id, context, diagnostics))
                {
                    result = new BoundBadExpression(id);
                    return true;
                }

                BoundExpression? receiver = field.IsStatic ? null : new BoundThisExpression(id, containingType);

                bool isRefField = field.Type is ByRefTypeSymbol;
                TypeSymbol fieldValueType = GetFieldValueType(field);
                if (valueKind == BindValueKind.LValue &&
                    !field.IsStatic &&
                    IsReadOnlyStructThisReceiver(receiver, context) &&
                    !isRefField)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_READONLY_THIS001",
                        DiagnosticSeverity.Error,
                        "Cannot assign to instance members of 'this' in a readonly struct instance member.",
                        new Location(context.SemanticModel.SyntaxTree, id.Span)));

                    result = new BoundBadExpression(id);
                    return true;
                }
                bool allowCtorReadonlyWrite =
                    valueKind == BindValueKind.LValue &&
                    field.IsReadOnly &&
                    CanAssignReadOnlyFieldInConstructor(field, receiver, context);

                bool canWriteField = !field.IsConst && (isRefField || !field.IsReadOnly || allowCtorReadonlyWrite);

                var cv = field.IsConst ? field.ConstantValueOpt : Optional<object>.None;
                result = new BoundMemberAccessExpression(id, receiver, field, fieldValueType, isLValue: canWriteField, constantValueOpt: cv);
                return true;
            }
            // Bind the selected property
            if (!prop!.IsStatic && inStaticContext)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC021", DiagnosticSeverity.Error,
                    $"An object reference is required for the non-static property '{prop.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, id.Span)));
                result = new BoundBadExpression(id);
                return true;
            }
            if (!prop.IsStatic && ReportThisInStructFunction(id, context, diagnostics))
            {
                result = new BoundBadExpression(id);
                return true;
            }
            BoundExpression? propReceiver = prop.IsStatic ? null : new BoundThisExpression(id, containingType);
            bool canReadProperty =
                prop.GetMethod is not null &&
                AccessibilityHelper.IsAccessible(prop.GetMethod, context);

            bool canWriteProperty =
                prop.SetMethod is not null &&
                AccessibilityHelper.IsAccessible(prop.SetMethod, context) &&
                (!prop.SetMethod.IsInitOnly || CanAssignInitOnlyProperty(propReceiver, context));
            if (prop.GetMethod is MethodSymbol refGetter && refGetter.ReturnType is ByRefTypeSymbol && canReadProperty)
            {
                result = new BoundCallExpression(id, propReceiver, refGetter, ImmutableArray<BoundExpression>.Empty);
                return true;
            }
            if (valueKind == BindValueKind.LValue &&
                !prop.IsStatic &&
                IsReadOnlyStructThisReceiver(propReceiver, context))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_READONLY_THIS002",
                    DiagnosticSeverity.Error,
                    "Cannot assign to instance properties of 'this' in a readonly struct instance member.",
                    new Location(context.SemanticModel.SyntaxTree, id.Span)));

                result = new BoundBadExpression(id);
                return true;
            }
            if (valueKind == BindValueKind.RValue && !canReadProperty)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC020", DiagnosticSeverity.Error,
                    $"Property '{prop.Name}' has no accessible getter.",
                    new Location(context.SemanticModel.SyntaxTree, id.Span)));
                result = new BoundBadExpression(id);
                return true;
            }

            bool allowCtorAutoPropWrite =
                valueKind == BindValueKind.LValue &&
                !canWriteProperty &&
                CanAssignReadOnlyAutoPropertyInConstructor(prop, propReceiver, context);

            if (valueKind == BindValueKind.LValue && !canWriteProperty && !allowCtorAutoPropWrite)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC021", DiagnosticSeverity.Error,
                    $"Property '{prop.Name}' has no accessible setter.",
                    new Location(context.SemanticModel.SyntaxTree, id.Span)));
                result = new BoundBadExpression(id);
                return true;
            }

            result = new BoundMemberAccessExpression(
                id,
                propReceiver,
                prop,
                prop.Type,
                isLValue: canWriteProperty || allowCtorAutoPropWrite);

            return true;
        }
        private BoundExpression BindRefExpression(
            RefExpressionSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var operand = BindAssignableValue(node.Expression, context, diagnostics);
            if (operand.HasErrors)
                return operand;

            if (!operand.IsLValue &&
                !(operand is BoundConditionalExpression ce && ce.Type is ByRefTypeSymbol) &&
                !(operand is BoundSequenceExpression sequence && sequence.Value.IsLValue))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_REF000",
                    DiagnosticSeverity.Error,
                    "The operand of 'ref' must be an assignable variable.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));

                return new BoundBadExpression(node);
            }

            if (operand is BoundLocalExpression bl && bl.Local.IsConst)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_REF001",
                    DiagnosticSeverity.Error,
                    "Cannot create a ref to a const local.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));

                return new BoundBadExpression(node);
            }

            if (IsNonRefReturningPropertyTarget(operand))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_REF002",
                    DiagnosticSeverity.Error,
                    "A property cannot be used as a ref value here.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));

                return new BoundBadExpression(node);
            }

            if (IsReadOnlyRefReturnTarget(operand))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_REF004",
                    DiagnosticSeverity.Error,
                    "Cannot use a 'ref readonly' return value as a writable ref.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));

                return new BoundBadExpression(node);
            }

            if (operand is BoundParameterExpression pe &&
                pe.Parameter.IsReadOnlyRef &&
                !IsInsideIntrinsicMethod(context))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_REF003",
                    DiagnosticSeverity.Error,
                    "Cannot use a readonly by-ref parameter as a writable ref.",
                    new Location(context.SemanticModel.SyntaxTree, node.Expression.Span)));

                return new BoundBadExpression(node);
            }

            var refElementType = operand.Type is ByRefTypeSymbol br ? br.ElementType : operand.Type;
            var byRefType = context.Compilation.CreateByRefType(refElementType);
            return new BoundRefExpression(node, byRefType, operand);
        }

        // Address-of accepts static method groups or assignable unmanaged storage in an unsafe context
        private BoundExpression BindAddressOf(
            PrefixUnaryExpressionSyntax node, BoundExpression operand, BindingContext context, DiagnosticBag diagnostics)
        {
            EnsureUnsafe(node, context, diagnostics);

            if (operand is BoundMethodGroupExpression methodGroup)
            {
                var candidates = methodGroup.Methods.Where(m => m.IsStatic && !m.IsConstructor).ToImmutableArray();
                if (candidates.Length != 0)
                    return new BoundFunctionPointerMethodGroupExpression(node, methodGroup);

                diagnostics.Add(new Diagnostic(
                    "CN_FNPTR_ADDR001",
                    DiagnosticSeverity.Error,
                    "The address-of operator for a function pointer requires a static method.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));
                return new BoundBadExpression(node);
            }

            if (!operand.IsLValue)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_ADDR000",
                    DiagnosticSeverity.Error,
                    "The operand of '&' must be an assignable variable.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                return new BoundBadExpression(node);
            }

            if (operand is BoundLocalExpression bl)
            {
                if (bl.Local.IsConst)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_ADDR001",
                        DiagnosticSeverity.Error,
                        "Cannot take the address of a const local.",
                        new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                    var bad = new BoundBadExpression(node);
                    bad.SetType(context.Compilation.CreatePointerType(operand.Type));
                    return bad;
                }
                else if (bl.Local.IsReadOnly)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_ADDR_READONLYLOCAL",
                        DiagnosticSeverity.Error,
                        "Cannot take the address of a readonly local.",
                        new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                    var bad = new BoundBadExpression(node);
                    bad.SetType(context.Compilation.CreatePointerType(operand.Type));
                    return bad;
                }
            }



            if (operand.Type.IsReferenceType || operand.Type is ArrayTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_ADDR002",
                    DiagnosticSeverity.Warning,
                    $"This takes the address of the managed type '{operand.Type.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));
            }

            var ptrType = context.Compilation.CreatePointerType(operand.Type);
            return new BoundAddressOfExpression(node, ptrType, operand);
        }

        // Function pointer conversion requires matching reference kinds and compatible signature types
        private bool TryResolveFunctionPointerMethodGroup(
            BoundFunctionPointerMethodGroupExpression expression,
            FunctionPointerTypeSymbol targetType,
            BindingContext context,
            out MethodSymbol? method)
        {
            method = null;

            var candidates = expression.MethodGroup.Methods
                .Where(candidate =>
                    candidate.IsStatic &&
                    !candidate.IsConstructor &&
                    candidate.Parameters.Length == targetType.Parameters.Length)
                .ToImmutableArray();

            if (candidates.IsDefaultOrEmpty)
                return false;

            var arguments = ImmutableArray.CreateBuilder<BoundExpression>(targetType.Parameters.Length);
            var refKindTokens = new SyntaxToken?[targetType.Parameters.Length];
            var expressionSyntax = (ExpressionSyntax)expression.Syntax;

            for (int i = 0; i < targetType.Parameters.Length; i++)
            {
                var parameter = targetType.Parameters[i];
                BoundExpression argument = new BoundTypeOnlyExpression(expressionSyntax, parameter.Type);
                if (parameter.RefKind != FunctionPointerRefKind.None)
                {
                    argument = new BoundRefExpression(
                        expression.Syntax,
                        context.Compilation.CreateByRefType(parameter.Type),
                        argument);

                    var tokenKind = parameter.RefKind switch
                    {
                        FunctionPointerRefKind.Ref => SyntaxKind.RefKeyword,
                        FunctionPointerRefKind.Out => SyntaxKind.OutKeyword,
                        FunctionPointerRefKind.In or FunctionPointerRefKind.RefReadOnly => SyntaxKind.InKeyword,
                        _ => SyntaxKind.None
                    };

                    if (tokenKind != SyntaxKind.None)
                    {
                        refKindTokens[i] = new SyntaxToken(
                            tokenKind,
                            expression.Syntax.Span,
                            valueText: null,
                            value: null,
                            leadingTrivia: Array.Empty<SyntaxTrivia>(),
                            trailingTrivia: Array.Empty<SyntaxTrivia>());
                    }
                }

                arguments.Add(argument);
            }

            var probeDiagnostics = new DiagnosticBag();
            if (!TryResolveOverload(
                candidates: candidates,
                args: arguments.ToImmutable(),
                getArgExprSyntax: _ => expressionSyntax,
                chosen: out var selected,
                convertedArgs: out _,
                context: context,
                diagnostics: probeDiagnostics,
                diagnosticNode: expression.Syntax,
                getArgRefKindKeyword: i => refKindTokens[i],
                allowParamsExpansion: false))
            {
                return false;
            }

            if (selected is null || !FunctionPointerSignatureMatches(selected, targetType))
                return false;

            method = selected;
            return true;
        }

        private static FunctionPointerRefKind GetFunctionPointerRefKind(
            TypeSymbol type,
            ParameterRefKind refKind,
            bool isReadOnlyRef)
        {
            return refKind switch
            {
                ParameterRefKind.Ref => isReadOnlyRef ? FunctionPointerRefKind.RefReadOnly : FunctionPointerRefKind.Ref,
                ParameterRefKind.Out => FunctionPointerRefKind.Out,
                ParameterRefKind.In => FunctionPointerRefKind.In,
                _ => type is ByRefTypeSymbol
                    ? isReadOnlyRef ? FunctionPointerRefKind.RefReadOnly : FunctionPointerRefKind.Ref
                    : FunctionPointerRefKind.None
            };
        }

        private static bool FunctionPointerSignatureMatches(MethodSymbol method, FunctionPointerTypeSymbol type)
        {
            if (type.CallingConvention != FunctionPointerCallingConvention.Managed ||
                method.Parameters.Length != type.Parameters.Length)
                return false;

            var methodReturnType = method.ReturnType is ByRefTypeSymbol returnByRef ? returnByRef.ElementType : method.ReturnType;
            var methodReturnRefKind = GetFunctionPointerRefKind(
                method.ReturnType,
                ParameterRefKind.None,
                method.ReturnsByRefReadonly);
            if (methodReturnRefKind != type.ReturnRefKind)
                return false;

            if (methodReturnRefKind == FunctionPointerRefKind.None)
            {
                if (!HasFunctionPointerSignatureTypeConversion(type.ReturnType, methodReturnType))
                    return false;
            }
            else if (!AreSameType(methodReturnType, type.ReturnType))
            {
                return false;
            }

            for (int i = 0; i < method.Parameters.Length; i++)
            {
                var parameter = method.Parameters[i];
                var parameterType = parameter.Type is ByRefTypeSymbol byRef ? byRef.ElementType : parameter.Type;
                var parameterRefKind = GetFunctionPointerRefKind(parameter.Type, parameter.RefKind, parameter.IsReadOnlyRef);
                if (parameterRefKind != type.Parameters[i].RefKind)
                    return false;

                if (parameterRefKind == FunctionPointerRefKind.None)
                {
                    if (!HasFunctionPointerSignatureTypeConversion(parameterType, type.Parameters[i].Type))
                        return false;
                }
                else if (!AreSameType(parameterType, type.Parameters[i].Type))
                {
                    return false;
                }
            }

            return true;
        }

        private BoundExpression BindPointerIndirection(
            PrefixUnaryExpressionSyntax node, BoundExpression operand, BindingContext context, DiagnosticBag diagnostics)
        {
            EnsureUnsafe(node, context, diagnostics);

            if (operand.Type is not PointerTypeSymbol pt)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_DEREF000",
                    DiagnosticSeverity.Error,
                    "The operand of '*' must be a pointer.",
                    new Location(context.SemanticModel.SyntaxTree, node.Operand.Span)));

                return new BoundBadExpression(node);
            }

            return new BoundPointerIndirectionExpression(node, pt.PointedAtType, operand);
        }

        private bool TryBindConditionalAccessExpressionStatement(
            ExpressionSyntax expression,
            BindingContext context,
            DiagnosticBag diagnostics,
            out BoundStatement statement)
        {
            if (expression is ParenthesizedExpressionSyntax paren)
                return TryBindConditionalAccessExpressionStatement(paren.Expression, context, diagnostics, out statement);

            if (expression is AssignmentExpressionSyntax assignment &&
                assignment.Left is ConditionalAccessExpressionSyntax conditionalLeft)
            {
                statement = BindConditionalAssignmentStatement(assignment, conditionalLeft, context, diagnostics);
                return true;
            }

            if (expression is ConditionalAccessExpressionSyntax conditionalAccess)
            {
                statement = BindConditionalAccessStatement(conditionalAccess, context, diagnostics);
                return true;
            }

            statement = null!;
            return false;
        }

        // An expression body of a void member is an expression statement
        internal BoundStatement BindVoidExpressionBody(SyntaxNode node, ExpressionSyntax expression, BindingContext context, DiagnosticBag diagnostics)
            => TryBindConditionalAccessExpressionStatement(expression, context, diagnostics, out BoundStatement statement)
                ? statement
                : new BoundExpressionStatement(node, BindExpression(expression, context, diagnostics));

        private BoundStatement BindConditionalAccessStatement(
            ConditionalAccessExpressionSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var receiver = BindExpression(node.Expression, context, diagnostics);
            if (receiver.HasErrors)
                return new BoundExpressionStatement(node, new BoundBadExpression(node));

            return BindConditionalAccessStatementCore(node, receiver, context, diagnostics);
        }

        private BoundStatement BindConditionalAccessStatementCore(
            ConditionalAccessExpressionSyntax node,
            BoundExpression receiver,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (!TryPrepareConditionalReceiver(node, receiver, allowNullableValueTypeReceiver: true, context, diagnostics,
                    out var receiverTemp, out var receiverDecl, out var accessReceiver, out var condition))
            {
                return new BoundExpressionStatement(node, new BoundBadExpression(node));
            }

            BoundStatement thenStatement;
            if (node.WhenNotNull is ConditionalAccessExpressionSyntax nested)
            {
                BoundExpression nestedReceiver = BindConditionalWhenNotNull(nested.Expression, accessReceiver, BindValueKind.RValue, context, diagnostics);
                thenStatement = nestedReceiver.HasErrors
                    ? new BoundExpressionStatement(nested, new BoundBadExpression(nested))
                    : BindConditionalAccessStatementCore(nested, nestedReceiver, context, diagnostics);
            }
            else
            {
                BoundExpression whenNotNull = BindConditionalWhenNotNull(node.WhenNotNull, accessReceiver, BindValueKind.RValue, context, diagnostics);
                if (whenNotNull is BoundMethodGroupExpression)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_CONDACCESS_MG001",
                        DiagnosticSeverity.Error,
                        "Conditional access to a method group must be invoked or converted to a delegate.",
                        new Location(context.SemanticModel.SyntaxTree, node.WhenNotNull.Span)));
                    whenNotNull = new BoundBadExpression(node.WhenNotNull);
                }

                thenStatement = new BoundExpressionStatement(node.WhenNotNull, whenNotNull);
            }
            var ifStatement = new BoundIfStatement(node, condition, thenStatement, elseOpt: null);

            return new BoundBlockStatement(
                node,
                ImmutableArray.Create<BoundStatement>(receiverDecl, ifStatement));
        }

        private BoundStatement BindConditionalAssignmentStatement(
            AssignmentExpressionSyntax assignment,
            ConditionalAccessExpressionSyntax conditionalLeft,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var receiver = BindExpression(conditionalLeft.Expression, context, diagnostics);
            if (receiver.HasErrors)
                return new BoundExpressionStatement(assignment, new BoundBadExpression(assignment));

            return BindConditionalAssignmentStatementCore(assignment, conditionalLeft, receiver, context, diagnostics);
        }

        private BoundStatement BindConditionalAssignmentStatementCore(
            AssignmentExpressionSyntax assignment,
            ConditionalAccessExpressionSyntax conditionalLeft,
            BoundExpression receiver,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (!TryPrepareConditionalReceiver(conditionalLeft, receiver, allowNullableValueTypeReceiver: false, context, diagnostics,
                    out var receiverTemp, out var receiverDecl, out var accessReceiver, out var condition))
            {
                return new BoundExpressionStatement(assignment, new BoundBadExpression(assignment));
            }

            BoundStatement thenStatement;
            if (conditionalLeft.WhenNotNull is ConditionalAccessExpressionSyntax nested)
            {
                var nestedReceiver = BindConditionalWhenNotNull(nested.Expression, accessReceiver, BindValueKind.RValue, context, diagnostics);
                thenStatement = BindConditionalAssignmentStatementCore(assignment, nested, nestedReceiver, context, diagnostics);
            }
            else
            {
                var lv = BindConditionalLValue(
                    conditionalLeft.WhenNotNull,
                    accessReceiver,
                    requireReadable: assignment.Kind != SyntaxKind.SimpleAssignmentExpression,
                    context,
                    diagnostics);

                var right = BindExpression(assignment.Right, context, diagnostics);
                var boundAssignment = BindAssignmentToLValue(assignment, lv, right, context, diagnostics);
                thenStatement = new BoundExpressionStatement(assignment, boundAssignment);
            }

            var ifStatement = new BoundIfStatement(conditionalLeft, condition, thenStatement, elseOpt: null);
            return new BoundBlockStatement(
                conditionalLeft,
                ImmutableArray.Create<BoundStatement>(receiverDecl, ifStatement));
        }

        private BoundExpression BindConditionalAccess(
            ConditionalAccessExpressionSyntax node,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var receiver = BindExpression(node.Expression, context, diagnostics);
            if (receiver.HasErrors)
                return new BoundBadExpression(node);

            return BindConditionalAccessCore(
                node,
                receiver,
                accessReceiver => BindConditionalWhenNotNull(node.WhenNotNull, accessReceiver, BindValueKind.RValue, context, diagnostics),
                context,
                diagnostics);
        }

        private BoundExpression BindConditionalAssignment(
            AssignmentExpressionSyntax assignment,
            ConditionalAccessExpressionSyntax conditionalLeft,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var receiver = BindExpression(conditionalLeft.Expression, context, diagnostics);
            if (receiver.HasErrors)
                return new BoundBadExpression(assignment);

            return BindConditionalAssignmentCore(assignment, conditionalLeft, receiver, context, diagnostics);
        }

        private BoundExpression BindConditionalAssignmentCore(
            AssignmentExpressionSyntax assignment,
            ConditionalAccessExpressionSyntax conditionalLeft,
            BoundExpression receiver,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            return BindConditionalAccessCore(
                conditionalLeft,
                receiver,
                accessReceiver =>
                {
                    if (conditionalLeft.WhenNotNull is ConditionalAccessExpressionSyntax nested)
                    {
                        var nestedReceiver = BindConditionalWhenNotNull(nested.Expression, accessReceiver, BindValueKind.RValue, context, diagnostics);
                        return BindConditionalAssignmentCore(assignment, nested, nestedReceiver, context, diagnostics);
                    }

                    var lv = BindConditionalLValue(
                        conditionalLeft.WhenNotNull,
                        accessReceiver,
                        requireReadable: assignment.Kind != SyntaxKind.SimpleAssignmentExpression,
                        context,
                        diagnostics);

                    var right = BindExpression(assignment.Right, context, diagnostics);
                    return BindAssignmentToLValue(assignment, lv, right, context, diagnostics);
                },
                context,
                diagnostics,
                allowNullableValueTypeReceiver: false,
                diagnosticNode: assignment);
        }

        // Evaluate the receiver once and merge null and non-null result paths
        private BoundExpression BindConditionalAccessCore(
            SyntaxNode syntax,
            BoundExpression receiver,
            Func<BoundExpression, BoundExpression> bindWhenNotNull,
            BindingContext context,
            DiagnosticBag diagnostics,
            bool allowNullableValueTypeReceiver = true,
            SyntaxNode? diagnosticNode = null)
        {
            diagnosticNode ??= syntax;

            if (!TryPrepareConditionalReceiver(diagnosticNode, receiver, allowNullableValueTypeReceiver, context, diagnostics,
                    out var receiverTemp, out var receiverDecl, out var accessReceiver, out var condition))
            {
                return new BoundBadExpression(syntax);
            }

            var whenNotNull = bindWhenNotNull(accessReceiver);
            if (whenNotNull.HasErrors)
                return new BoundBadExpression(syntax);

            if (whenNotNull is BoundMethodGroupExpression)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CONDACCESS_MG001",
                    DiagnosticSeverity.Error,
                    "Conditional access to a method group must be invoked or converted to a delegate.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            var resultType = GetConditionalAccessResultType(syntax, whenNotNull.Type, context, diagnostics);
            if (resultType is null || resultType is ErrorTypeSymbol)
                return new BoundBadExpression(syntax);

            var whenTrue = ApplyConversion(
                exprSyntax: (ExpressionSyntax)whenNotNull.Syntax,
                expr: whenNotNull,
                targetType: resultType,
                diagnosticNode: syntax,
                context: context,
                diagnostics: diagnostics,
                requireImplicit: true);

            var whenFalse = MakeNullConditionalDefaultValue(syntax, resultType, context, diagnostics);
            if (whenTrue.HasErrors || whenFalse.HasErrors)
                return new BoundBadExpression(syntax);

            var conditional = new BoundConditionalExpression(
                syntax,
                resultType,
                condition,
                whenTrue,
                whenFalse,
                Optional<object>.None);

            return new BoundSequenceExpression(
                syntax,
                ImmutableArray.Create(receiverTemp),
                ImmutableArray.Create<BoundStatement>(receiverDecl),
                conditional);
        }

        private bool TryPrepareConditionalReceiver(
            SyntaxNode syntax,
            BoundExpression receiver,
            bool allowNullableValueTypeReceiver,
            BindingContext context,
            DiagnosticBag diagnostics,
            out LocalSymbol receiverTemp,
            out BoundLocalDeclarationStatement receiverDecl,
            out BoundExpression accessReceiver,
            out BoundExpression condition)
        {
            receiverTemp = null!;
            receiverDecl = null!;
            accessReceiver = null!;
            condition = null!;

            if (receiver.Type.SpecialType == SpecialType.System_Void || receiver.Type is PointerTypeSymbol or ByRefTypeSymbol or FunctionPointerTypeSymbol)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CONDACCESS001",
                    DiagnosticSeverity.Error,
                    $"Operator '?' cannot be applied to operand of type '{receiver.Type.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return false;
            }

            bool isNullableReceiver = TryGetSystemNullableInfo(receiver.Type, out var nullableReceiverType, out var nullableUnderlyingType);
            if (receiver.Type.IsValueType && !isNullableReceiver)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CONDACCESS001",
                    DiagnosticSeverity.Error,
                    $"Operator '?' cannot be applied to operand of type '{receiver.Type.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return false;
            }

            if (isNullableReceiver && !allowNullableValueTypeReceiver)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CONDASG_NULLABLE001",
                    DiagnosticSeverity.Error,
                    "The receiver of a null-conditional assignment cannot be a nullable value type because the unwrapped value is not a variable.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return false;
            }

            receiverTemp = NewTemp("$cond_recv", receiver.Type);
            receiverDecl = new BoundLocalDeclarationStatement(syntax, receiverTemp, receiver);
            var receiverTempExpr = new BoundLocalExpression(syntax, receiverTemp);
            var boolType = context.Compilation.GetSpecialType(SpecialType.System_Boolean);

            if (isNullableReceiver)
            {
                var hasValue = FindNullableHasValueGetter(nullableReceiverType);
                var getValueOrDefault = FindNullableGetValueOrDefault(nullableReceiverType, nullableUnderlyingType);
                if (hasValue is null || getValueOrDefault is null)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_CONDACCESS_NULLABLE000",
                        DiagnosticSeverity.Error,
                        "Missing Nullable<T> members (HasValue / GetValueOrDefault).",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return false;
                }

                condition = new BoundCallExpression(syntax, receiverTempExpr, hasValue, ImmutableArray<BoundExpression>.Empty);
                accessReceiver = new BoundCallExpression(syntax, receiverTempExpr, getValueOrDefault, ImmutableArray<BoundExpression>.Empty);
                return true;
            }
            BoundExpression conditionReceiver = receiverTempExpr;
            if (receiver.Type is TypeParameterSymbol tp &&
                (tp.GenericConstraint & GenericConstraintsFlags.AllowsRefStruct) == 0)
            {
                var objectType = context.Compilation.GetSpecialType(SpecialType.System_Object);
                conditionReceiver = new BoundConversionExpression(
                    syntax: syntax,
                    type: objectType,
                    operand: receiverTempExpr,
                    conversion: new Conversion(ConversionKind.Boxing),
                    isChecked: false);
            }
            condition = new BoundBinaryExpression(
                syntax,
                BoundBinaryOperatorKind.NotEquals,
                boolType,
                conditionReceiver,
                new BoundLiteralExpression(syntax, NullTypeSymbol.Instance, null),
                Optional<object>.None);
            accessReceiver = receiverTempExpr;
            return true;
        }

        private TypeSymbol? GetConditionalAccessResultType(
            SyntaxNode syntax,
            TypeSymbol whenNotNullType,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (whenNotNullType.SpecialType == SpecialType.System_Void)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_CONDACCESS_VOID001",
                    DiagnosticSeverity.Error,
                    "A null-conditional access to a void-returning member can only be used as an expression statement.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return null;
            }

            if (whenNotNullType.IsReferenceType || TryGetSystemNullableInfo(whenNotNullType, out _, out _))
                return whenNotNullType;

            if (whenNotNullType.IsValueType)
                return MakeNullableType(syntax, whenNotNullType, context, diagnostics);

            diagnostics.Add(new Diagnostic(
                "CN_CONDACCESS_TYPE001",
                DiagnosticSeverity.Error,
                $"The result type '{whenNotNullType.Name}' of a conditional access cannot be made nullable.",
                new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
            return null;
        }

        private BoundExpression MakeNullConditionalDefaultValue(
            SyntaxNode syntax,
            TypeSymbol resultType,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (TryGetSystemNullableInfo(resultType, out _, out _))
                return MakeDefaultValue(syntax, resultType);

            var nullLiteral = new BoundLiteralExpression(syntax, NullTypeSymbol.Instance, null);
            return ApplyConversion(
                exprSyntax: (ExpressionSyntax)syntax,
                expr: nullLiteral,
                targetType: resultType,
                diagnosticNode: syntax,
                context: context,
                diagnostics: diagnostics,
                requireImplicit: true);
        }

        private NamedTypeSymbol MakeNullableType(
            SyntaxNode syntax,
            TypeSymbol underlyingType,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var nullableDefinition = TypeBinder.GetSystemNullableDefinitionOrReport(context, diagnostics, syntax);
            if (nullableDefinition.Kind == SymbolKind.Error)
                return (NamedTypeSymbol)nullableDefinition;

            var args = ImmutableArray.Create(underlyingType);
            var nullableType = context.Compilation.ConstructNamedType(nullableDefinition, args);
            GenericConstraintChecker.CheckNamedTypeInstantiation(
                nullableType,
                args,
                _ => syntax.Span,
                context,
                diagnostics);
            return nullableType;
        }

        private LValue BindConditionalLValue(
            ExpressionSyntax syntax,
            BoundExpression receiver,
            bool requireReadable,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var target = BindConditionalWhenNotNull(syntax, receiver, BindValueKind.LValue, context, diagnostics);
            if (!requireReadable || target.HasErrors)
                return new LValue(target, target);

            if (target is BoundMemberAccessExpression memberAccess && memberAccess.Member is PropertySymbol)
            {
                var read = BindConditionalWhenNotNull(syntax, receiver, BindValueKind.RValue, context, diagnostics);
                return new LValue(target, read);
            }

            if (target is BoundIndexerAccessExpression)
            {
                var read = BindConditionalWhenNotNull(syntax, receiver, BindValueKind.RValue, context, diagnostics);
                return new LValue(target, read);
            }

            return new LValue(target, target);
        }

        private BoundExpression BindConditionalWhenNotNull(
            ExpressionSyntax syntax,
            BoundExpression receiver,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            switch (syntax)
            {
                case MemberBindingExpressionSyntax memberBinding:
                    return BindMemberOnBoundReceiver(memberBinding, receiver, memberBinding.Name, valueKind, context, diagnostics);

                case ElementBindingExpressionSyntax elementBinding:
                    return BindElementOnBoundReceiver(elementBinding, receiver, elementBinding.ArgumentList, valueKind, context, diagnostics);

                case MemberAccessExpressionSyntax memberAccess:
                    {
                        var boundReceiver = BindConditionalWhenNotNull(memberAccess.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        if (boundReceiver.HasErrors)
                            return new BoundBadExpression(memberAccess);
                        return BindMemberOnBoundReceiver(memberAccess, boundReceiver, memberAccess.Name, valueKind, context, diagnostics);
                    }

                case ElementAccessExpressionSyntax elementAccess:
                    {
                        var boundReceiver = BindConditionalWhenNotNull(elementAccess.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        if (boundReceiver.HasErrors)
                            return new BoundBadExpression(elementAccess);
                        return BindElementOnBoundReceiver(elementAccess, boundReceiver, elementAccess.ArgumentList, valueKind, context, diagnostics);
                    }

                case InvocationExpressionSyntax invocation:
                    return BindConditionalInvocation(invocation, receiver, context, diagnostics);

                case ConditionalAccessExpressionSyntax nestedConditional:
                    {
                        var nestedReceiver = BindConditionalWhenNotNull(nestedConditional.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        if (nestedReceiver.HasErrors)
                            return new BoundBadExpression(nestedConditional);
                        return BindConditionalAccessCore(
                            nestedConditional,
                            nestedReceiver,
                            accessReceiver => BindConditionalWhenNotNull(nestedConditional.WhenNotNull, accessReceiver, BindValueKind.RValue, context, diagnostics),
                            context,
                            diagnostics);
                    }

                default:
                    diagnostics.Add(new Diagnostic(
                        "CN_CONDACCESS002",
                        DiagnosticSeverity.Error,
                        $"Unsupported expression in conditional access: {syntax.Kind}.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
            }
        }

        private BoundExpression BindConditionalInvocation(
            InvocationExpressionSyntax invocation,
            BoundExpression receiver,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var argSyntaxes = invocation.ArgumentList.Arguments;
            var args = ImmutableArray.CreateBuilder<BoundExpression>(argSyntaxes.Count);
            for (int i = 0; i < argSyntaxes.Count; i++)
                args.Add(BindCallArgument(argSyntaxes[i], context, diagnostics));
            var boundArgs = args.ToImmutable();

            switch (invocation.Expression)
            {
                case MemberBindingExpressionSyntax memberBinding:
                    return BindMemberInvocationOnBoundReceiver(invocation, receiver, memberBinding.Name, argSyntaxes, boundArgs, context, diagnostics);

                case MemberAccessExpressionSyntax memberAccess:
                    {
                        var boundReceiver = BindConditionalWhenNotNull(memberAccess.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        if (boundReceiver.HasErrors)
                            return new BoundBadExpression(invocation);
                        return BindMemberInvocationOnBoundReceiver(invocation, boundReceiver, memberAccess.Name, argSyntaxes, boundArgs, context, diagnostics);
                    }

                case ElementBindingExpressionSyntax elementBinding:
                    {
                        var delegateValue = BindElementOnBoundReceiver(elementBinding, receiver, elementBinding.ArgumentList, BindValueKind.RValue, context, diagnostics);
                        return BindDelegateInvocation(invocation, delegateValue, argSyntaxes, boundArgs, context, diagnostics);
                    }

                case ElementAccessExpressionSyntax elementAccess:
                    {
                        var boundReceiver = BindConditionalWhenNotNull(elementAccess.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        if (boundReceiver.HasErrors)
                            return new BoundBadExpression(invocation);
                        var delegateValue = BindElementOnBoundReceiver(elementAccess, boundReceiver, elementAccess.ArgumentList, BindValueKind.RValue, context, diagnostics);
                        return BindDelegateInvocation(invocation, delegateValue, argSyntaxes, boundArgs, context, diagnostics);
                    }

                default:
                    {
                        var delegateValue = BindConditionalWhenNotNull(invocation.Expression, receiver, BindValueKind.RValue, context, diagnostics);
                        return BindDelegateInvocation(invocation, delegateValue, argSyntaxes, boundArgs, context, diagnostics);
                    }
            }
        }

        private BoundExpression BindMemberInvocationOnBoundReceiver(
            InvocationExpressionSyntax invocation,
            BoundExpression receiver,
            SimpleNameSyntax nameSyntax,
            SeparatedSyntaxList<ArgumentSyntax> argSyntaxes,
            ImmutableArray<BoundExpression> args,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var name = GetSimpleName(nameSyntax);
            if (string.IsNullOrEmpty(name))
            {
                diagnostics.Add(new Diagnostic("CN_CALL020", DiagnosticSeverity.Error,
                    "Invalid member name in invocation.",
                    new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
                return new BoundBadExpression(invocation);
            }

            var receiverTypeParameter = receiver.Type as TypeParameterSymbol;
            var receiverType = GetReceiverTypeForMemberLookup(receiver.Type);
            if (receiverType is null && receiverTypeParameter is null)
            {
                diagnostics.Add(new Diagnostic("CN_CALL021", DiagnosticSeverity.Error,
                    "Receiver is not a type or a value with members.",
                    new Location(context.SemanticModel.SyntaxTree, invocation.Expression.Span)));
                return new BoundBadExpression(invocation);
            }

            var candidates = receiverTypeParameter is not null
                ? LookupInstanceMethods(receiverTypeParameter, name, context)
                : LookupMethods(receiverType!, name).Where(m => !m.IsStatic).ToImmutableArray();
            candidates = candidates
                .Where(m => AccessibilityHelper.IsAccessible(m, context))
                .ToImmutableArray();

            if (!candidates.IsDefaultOrEmpty)
            {
                if (nameSyntax is GenericNameSyntax genericName)
                {
                    var explicitTypeArgs = BindTypeArguments(genericName.TypeArgumentList.Arguments, context, diagnostics);
                    var arity = explicitTypeArgs.Length;
                    var arityMatches = candidates.Where(m => m.TypeParameters.Length == arity).ToImmutableArray();
                    if (arityMatches.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_CALLG010",
                            DiagnosticSeverity.Error,
                            $"No overload of '{name}' has {arity} type parameter(s).",
                            new Location(context.SemanticModel.SyntaxTree, genericName.Span)));
                        return new BoundBadExpression(invocation);
                    }

                    candidates = ConstructWithExplicitTypeArguments(arityMatches, explicitTypeArgs, genericName.TypeArgumentList, context, diagnostics);
                }

                if (TryResolveOverload(
                    candidates: candidates,
                    args: args,
                    getArgExprSyntax: i => argSyntaxes[i].Expression,
                    getArgRefKindKeyword: i => argSyntaxes[i].RefKindKeyword,
                    getArgName: i => argSyntaxes[i].NameColon?.Name.Identifier.ValueText,
                    chosen: out var chosen,
                    convertedArgs: out var convertedArgs,
                    context: context,
                    diagnostics: diagnostics,
                    diagnosticNode: invocation))
                {
                    var callReceiver = PrepareReceiverForResolvedMemberCall(
                        invocation.Expression,
                        receiver,
                        chosen!,
                        context);
                    return new BoundCallExpression(invocation, callReceiver, chosen!, convertedArgs);
                }

                return new BoundBadExpression(invocation);
            }

            var extensionCandidates = LookupExtensionMethods(name, receiver, context);
            if (!extensionCandidates.IsDefaultOrEmpty)
            {
                var extArgsBuilder = ImmutableArray.CreateBuilder<BoundExpression>(args.Length + 1);
                extArgsBuilder.Add(receiver);
                extArgsBuilder.AddRange(args);
                var extArgs = extArgsBuilder.ToImmutable();

                if (TryResolveOverload(
                    candidates: extensionCandidates,
                    args: extArgs,
                    getArgExprSyntax: i => i == 0 ? invocation.Expression : argSyntaxes[i - 1].Expression,
                    getArgRefKindKeyword: i => i == 0 ? null : argSyntaxes[i - 1].RefKindKeyword,
                    getArgName: i => i == 0 ? null : argSyntaxes[i - 1].NameColon?.Name.Identifier.ValueText,
                    chosen: out var chosen,
                    convertedArgs: out var convertedArgs,
                    context: context,
                    diagnostics: diagnostics,
                    diagnosticNode: invocation))
                {
                    return new BoundCallExpression(invocation, receiverOpt: null, method: chosen!, arguments: convertedArgs);
                }

                return new BoundBadExpression(invocation);
            }

            var memberValue = BindMemberOnBoundReceiver(invocation.Expression, receiver, nameSyntax, BindValueKind.RValue, context, diagnostics);
            if (!memberValue.HasErrors && TryGetDelegateInvokeMethod(memberValue.Type, out _, out _))
                return BindDelegateInvocation(invocation, memberValue, argSyntaxes, args, context, diagnostics);

            diagnostics.Add(new Diagnostic("CN_CALL022", DiagnosticSeverity.Error,
                $"No method '{name}' found on type '{receiverTypeParameter?.Name ?? receiverType!.Name}'.",
                new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
            return new BoundBadExpression(invocation);
        }

        private BoundExpression BindMemberOnBoundReceiver(
            ExpressionSyntax syntax,
            BoundExpression receiver,
            SimpleNameSyntax nameSyntax,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            var name = GetSimpleName(nameSyntax);
            if (string.IsNullOrEmpty(name))
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC000", DiagnosticSeverity.Error,
                    "Invalid member name in member access.",
                    new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
                return new BoundBadExpression(syntax);
            }

            var receiverType = GetReceiverTypeForMemberLookup(receiver.Type, context);
            if (receiverType is null)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC001", DiagnosticSeverity.Error,
                    "Receiver is not a type or a value with members.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            var members = FilterAccessibleMembers(LookupMembers(receiverType, name), context);
            if (members.IsDefaultOrEmpty)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC002", DiagnosticSeverity.Error,
                    $"No member '{name}' found on type '{receiverType.Name}'.",
                    new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
                return new BoundBadExpression(syntax);
            }

            FieldSymbol? field = null;
            PropertySymbol? prop = null;
            EventSymbol? accessorOnlyEvent = null;
            bool hasMethod = false;
            bool hasType = false;
            for (int i = 0; i < members.Length; i++)
            {
                switch (members[i])
                {
                    case FieldSymbol f: field ??= f; break;
                    case PropertySymbol p: prop ??= p; break;
                    case EventSymbol e: accessorOnlyEvent ??= e; break;
                    case MethodSymbol: hasMethod = true; break;
                    case NamedTypeSymbol: hasType = true; break;
                }
            }

            if (accessorOnlyEvent is not null)
                return BindAccessorOnlyEvent(syntax, receiver, accessorOnlyEvent, valueKind, context, diagnostics);

            if (field is null && prop is null)
            {
                if (hasMethod)
                {
                    var methodBuilder = ImmutableArray.CreateBuilder<MethodSymbol>();
                    for (int i = 0; i < members.Length; i++)
                        if (members[i] is MethodSymbol method && !method.IsStatic)
                            methodBuilder.Add(method);

                    var methods = ApplyExplicitTypeArgumentsToMethodGroup(
                        nameSyntax,
                        methodBuilder.ToImmutable(),
                        context,
                        diagnostics,
                        out bool hadArityMatch);

                    if (methods.IsDefaultOrEmpty)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MEMACC_MG001",
                            DiagnosticSeverity.Error,
                            hadArityMatch
                                ? $"No overload of '{name}' satisfies the supplied type arguments or receiver kind."
                                : $"No overload of '{name}' has the supplied number of type arguments.",
                            new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
                        return new BoundBadExpression(syntax);
                    }

                    return new BoundMethodGroupExpression(syntax, name, receiver, methods);
                }

                diagnostics.Add(new Diagnostic(
                    hasType ? "CN_MEMACC004" : "CN_MEMACC005",
                    DiagnosticSeverity.Error,
                    hasType ? "A type name is not a value." : "Member access does not resolve to a value member.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (field is not null && prop is not null)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC006", DiagnosticSeverity.Error,
                    $"Member name '{name}' is ambiguous between a field and a property.",
                    new Location(context.SemanticModel.SyntaxTree, nameSyntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (field is not null)
            {
                if (valueKind == BindValueKind.LValue && field.IsConst)
                {
                    diagnostics.Add(new Diagnostic("CN_MEMACC010", DiagnosticSeverity.Error,
                        "Cannot assign to a const field.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }

                if (field.IsStatic)
                {
                    diagnostics.Add(new Diagnostic("CN_MEMACC012", DiagnosticSeverity.Error,
                        "A static field cannot be accessed with an instance reference.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }

                bool isRefField = field.Type is ByRefTypeSymbol;
                TypeSymbol fieldValueType = isRefField ? ((ByRefTypeSymbol)field.Type).ElementType : field.Type;

                if (valueKind == BindValueKind.LValue && IsReadOnlyValueReceiver(receiver, context) && !isRefField)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_READONLY_THIS001",
                        DiagnosticSeverity.Error,
                        "Cannot assign to instance members of 'this' in a readonly struct instance member.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }

                bool allowCtorReadonlyWrite =
                    valueKind == BindValueKind.LValue &&
                    field.IsReadOnly &&
                    CanAssignReadOnlyFieldInConstructor(field, receiver, context);

                if (valueKind == BindValueKind.LValue && field.IsReadOnly && !allowCtorReadonlyWrite && !isRefField)
                {
                    diagnostics.Add(new Diagnostic("CN_MEMACC013", DiagnosticSeverity.Error,
                        "Cannot assign to a readonly field except in a constructor of the same type.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }

                bool canWriteField = !field.IsConst && (isRefField || !field.IsReadOnly || allowCtorReadonlyWrite);
                return new BoundMemberAccessExpression(
                    syntax,
                    receiver,
                    field,
                    fieldValueType,
                    isLValue: canWriteField,
                    constantValueOpt: field.IsConst ? field.ConstantValueOpt : Optional<object>.None);
            }

            bool canReadProperty = prop!.GetMethod is not null && AccessibilityHelper.IsAccessible(prop.GetMethod, context);
            bool canWriteProperty = prop.SetMethod is not null && AccessibilityHelper.IsAccessible(prop.SetMethod, context) &&
                (!prop.SetMethod.IsInitOnly || CanAssignInitOnlyProperty(receiver, context));

            if (!prop.IsStatic && canReadProperty && prop.GetMethod is MethodSymbol refGetter && refGetter.ReturnType is ByRefTypeSymbol)
                return new BoundCallExpression(syntax, receiver, refGetter, ImmutableArray<BoundExpression>.Empty);

            if (valueKind == BindValueKind.RValue && !canReadProperty)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC020", DiagnosticSeverity.Error,
                    "Property has no accessible getter.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            bool allowCtorAutoPropWrite =
                valueKind == BindValueKind.LValue &&
                !canWriteProperty &&
                CanAssignReadOnlyAutoPropertyInConstructor(prop, receiver, context);

            if (valueKind == BindValueKind.LValue && !canWriteProperty && !allowCtorAutoPropWrite)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC021", DiagnosticSeverity.Error,
                    "Property has no accessible setter.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (prop.IsStatic)
            {
                diagnostics.Add(new Diagnostic("CN_MEMACC023", DiagnosticSeverity.Error,
                    "A static property cannot be accessed with an instance reference.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (valueKind == BindValueKind.LValue && IsReadOnlyValueReceiver(receiver, context))
            {
                diagnostics.Add(new Diagnostic(
                    "CN_READONLY_THIS002",
                    DiagnosticSeverity.Error,
                    "Cannot assign to instance properties of 'this' in a readonly struct instance member.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            return new BoundMemberAccessExpression(
                syntax,
                receiver,
                prop,
                prop.Type,
                isLValue: canWriteProperty || allowCtorAutoPropWrite);
        }

        // Inline array access lowers through synthesized by-reference element helpers
        private BoundExpression BindInlineArrayElementAccess(
            ExpressionSyntax syntax,
            BoundExpression receiver,
            BracketedArgumentListSyntax argumentList,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics,
            InlineArrayFacts.InlineArrayInfo info)
        {
            if (argumentList.Arguments.Count != 1)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_INLINEARRAY010",
                    DiagnosticSeverity.Error,
                    "Inline array element access expects exactly one index argument.",
                    new Location(context.SemanticModel.SyntaxTree, argumentList.Span)));
                return new BoundBadExpression(syntax);
            }

            var argSyntax = argumentList.Arguments[0].Expression;
            if (argSyntax is RangeExpressionSyntax)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_INLINEARRAY011",
                    DiagnosticSeverity.Error,
                    valueKind == BindValueKind.LValue
                        ? "Cannot assign to an inline array slice."
                        : "Inline array slicing is not implemented.",
                    new Location(context.SemanticModel.SyntaxTree, argSyntax.Span)));
                return new BoundBadExpression(syntax);
            }

            var intType = context.Compilation.GetSpecialType(SpecialType.System_Int32);
            BoundExpression index;
            if (argSyntax is PrefixUnaryExpressionSyntax pre && pre.Kind == SyntaxKind.IndexExpression)
            {
                var value = BindExpression(pre.Operand, context, diagnostics);
                value = ApplyConversion(
                    exprSyntax: pre.Operand,
                    expr: value,
                    targetType: intType,
                    diagnosticNode: syntax,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);

                Optional<object> constantIndexOpt = Optional<object>.None;
                if (!value.HasErrors && TryGetInt32Constant(value, out int fromEndOffset))
                {
                    long actualIndex = (long)info.Length - fromEndOffset;
                    if (!ValidateInlineArrayConstantIndex(
                        argSyntax,
                        actualIndex,
                        info.Length,
                        context,
                        diagnostics))
                    {
                        return new BoundBadExpression(syntax);
                    }

                    constantIndexOpt = new Optional<object>((int)actualIndex);
                }

                index = new BoundBinaryExpression(
                    syntax,
                    BoundBinaryOperatorKind.Subtract,
                    intType,
                    new BoundLiteralExpression(syntax, intType, info.Length),
                    value,
                    constantIndexOpt,
                    isChecked: false);
            }
            else
            {
                index = BindExpression(argSyntax, context, diagnostics);
                index = ApplyConversion(
                    exprSyntax: argSyntax,
                    expr: index,
                    targetType: intType,
                    diagnosticNode: syntax,
                    context: context,
                    diagnostics: diagnostics,
                    requireImplicit: true);

                if (!index.HasErrors && TryGetInt32Constant(index, out int constantIndex) &&
                    !ValidateInlineArrayConstantIndex(
                        argSyntax,
                        constantIndex,
                        info.Length,
                        context,
                        diagnostics))
                {
                    return new BoundBadExpression(syntax);
                }
            }

            if (index.HasErrors)
                return new BoundBadExpression(syntax);

            if (valueKind == BindValueKind.LValue)
            {
                if (!receiver.IsLValue)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_INLINEARRAY012",
                        DiagnosticSeverity.Error,
                        "Cannot assign to an inline array element because the receiver is not a variable.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }

                if (IsReadOnlyValueReceiver(receiver, context))
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_INLINEARRAY013",
                        DiagnosticSeverity.Error,
                        "Cannot assign to an inline array element through a readonly receiver.",
                        new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                    return new BoundBadExpression(syntax);
                }
            }

            return new BoundInlineArrayElementAccessExpression(
                syntax,
                receiver,
                info.ElementField,
                index,
                info.Length,
                isLValue: receiver.IsLValue);
        }

        private static bool ValidateInlineArrayConstantIndex(
            SyntaxNode diagnosticNode,
            long index,
            int length,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (length > 0 && (ulong)index < (uint)length)
                return true;

            diagnostics.Add(new Diagnostic(
                "CN_INLINEARRAY014",
                DiagnosticSeverity.Error,
                "Index is outside the bounds of the inline array.",
                new Location(context.SemanticModel.SyntaxTree, diagnosticNode.Span)));
            return false;
        }

        private static bool TryGetInt32Constant(BoundExpression expression, out int value)
        {
            value = 0;
            if (!expression.ConstantValueOpt.HasValue || expression.ConstantValueOpt.Value is null)
                return false;

            switch (expression.ConstantValueOpt.Value)
            {
                case int i:
                    value = i;
                    return true;
                case sbyte i:
                    value = i;
                    return true;
                case byte i:
                    value = i;
                    return true;
                case short i:
                    value = i;
                    return true;
                case ushort i:
                    value = i;
                    return true;
            }

            return false;
        }

        private BoundExpression BindElementOnBoundReceiver(
            ExpressionSyntax syntax,
            BoundExpression receiver,
            BracketedArgumentListSyntax argumentList,
            BindValueKind valueKind,
            BindingContext context,
            DiagnosticBag diagnostics)
        {
            if (argumentList.Arguments.Count == 1 && argumentList.Arguments[0].Expression is RangeExpressionSyntax)
            {
                diagnostics.Add(new Diagnostic(
                    "CN_SLICE000",
                    DiagnosticSeverity.Error,
                    valueKind == BindValueKind.LValue ? "Cannot assign to a slice." : "Conditional slicing is not implemented.",
                    new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                return new BoundBadExpression(syntax);
            }

            if (receiver.Type is ArrayTypeSymbol arrayType)
            {
                if (argumentList.Arguments.Count != arrayType.Rank)
                {
                    diagnostics.Add(new Diagnostic(
                        "CN_ELEM002",
                        DiagnosticSeverity.Error,
                        arrayType.Rank == 1
                            ? "Array element access expects exactly one index argument."
                            : $"Array element access expects exactly {arrayType.Rank} index arguments.",
                        new Location(context.SemanticModel.SyntaxTree, argumentList.Span)));
                    return new BoundBadExpression(syntax);
                }

                var intType = context.Compilation.GetSpecialType(SpecialType.System_Int32);
                var indices = ImmutableArray.CreateBuilder<BoundExpression>(argumentList.Arguments.Count);
                for (int i = 0; i < argumentList.Arguments.Count; i++)
                {
                    var arg = argumentList.Arguments[i];
                    var index = BindExpression(arg.Expression, context, diagnostics);
                    index = ApplyConversion(arg.Expression, index, intType, syntax, context, diagnostics, requireImplicit: true);
                    indices.Add(index);
                }

                return new BoundArrayElementAccessExpression(syntax, arrayType.ElementType, receiver, indices.ToImmutable());
            }

            if (InlineArrayFacts.TryGetInfo(receiver.Type, out var inlineArray))
                return BindInlineArrayElementAccess(syntax, receiver, argumentList, valueKind, context, diagnostics, inlineArray);

            var receiverType = GetReceiverTypeForMemberLookup(receiver.Type);
            if (receiverType is not null || receiver.Type is TypeParameterSymbol)
            {
                var indexerCandidates = receiver.Type is TypeParameterSymbol typeParameter
                    ? LookupConstraintIndexers(typeParameter)
                    : LookupIndexers(receiverType!);
                var indexers = FilterAccessibleIndexers(indexerCandidates, context)
                    .Where(p => !p.IsStatic)
                    .ToImmutableArray();

                if (!indexers.IsDefaultOrEmpty)
                {
                    var rawArgs = ImmutableArray.CreateBuilder<BoundExpression>(argumentList.Arguments.Count);
                    bool hasArgErrors = false;
                    for (int i = 0; i < argumentList.Arguments.Count; i++)
                    {
                        var arg = BindExpression(argumentList.Arguments[i].Expression, context, diagnostics);
                        rawArgs.Add(arg);
                        if (arg.HasErrors)
                            hasArgErrors = true;
                    }

                    if (hasArgErrors)
                        return new BoundBadExpression(syntax);

                    var fakeSyntax = new ElementAccessExpressionSyntax((ExpressionSyntax)receiver.Syntax, argumentList);
                    if (!TryResolveIndexerOverload(indexers, fakeSyntax, rawArgs.ToImmutable(), context, diagnostics,
                            out var chosenIndexer, out var convertedArgs))
                    {
                        return new BoundBadExpression(syntax);
                    }

                    bool canReadIndexer = chosenIndexer!.GetMethod is not null && AccessibilityHelper.IsAccessible(chosenIndexer.GetMethod, context);
                    bool canWriteIndexer = chosenIndexer.SetMethod is not null && AccessibilityHelper.IsAccessible(chosenIndexer.SetMethod, context);
                    bool isRefReturnIndexer = chosenIndexer.GetMethod is MethodSymbol getMethod && getMethod.ReturnType is ByRefTypeSymbol;

                    if (valueKind == BindValueKind.RValue && !canReadIndexer)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MEMACC024",
                            DiagnosticSeverity.Error,
                            "Indexer has no accessible getter.",
                            new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                        return new BoundBadExpression(syntax);
                    }

                    if (valueKind == BindValueKind.LValue && isRefReturnIndexer && !canReadIndexer)
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MEMACC024",
                            DiagnosticSeverity.Error,
                            "Indexer has no accessible getter.",
                            new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                        return new BoundBadExpression(syntax);
                    }

                    if (valueKind == BindValueKind.LValue && IsReadOnlyValueReceiver(receiver, context))
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_READONLY_THIS002",
                            DiagnosticSeverity.Error,
                            "Cannot assign to instance properties of 'this' in a readonly struct instance member.",
                            new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                        return new BoundBadExpression(syntax);
                    }

                    bool allowCtorAutoPropWrite =
                        valueKind == BindValueKind.LValue &&
                        !canWriteIndexer &&
                        CanAssignReadOnlyAutoPropertyInConstructor(chosenIndexer, receiver, context);

                    if (valueKind == BindValueKind.LValue &&
                        !canWriteIndexer &&
                        !allowCtorAutoPropWrite &&
                        !(isRefReturnIndexer && canReadIndexer))
                    {
                        diagnostics.Add(new Diagnostic(
                            "CN_MEMACC025",
                            DiagnosticSeverity.Error,
                            "Indexer has no accessible setter.",
                            new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
                        return new BoundBadExpression(syntax);
                    }

                    return new BoundIndexerAccessExpression(
                        syntax,
                        receiver,
                        chosenIndexer,
                        convertedArgs,
                        isLValue: canWriteIndexer || allowCtorAutoPropWrite || (isRefReturnIndexer && canReadIndexer));
                }
            }

            diagnostics.Add(new Diagnostic(
                "CN_ELEM000",
                DiagnosticSeverity.Error,
                "Element access is not implemented for this type.",
                new Location(context.SemanticModel.SyntaxTree, syntax.Span)));
            return new BoundBadExpression(syntax);
        }

    }
}
