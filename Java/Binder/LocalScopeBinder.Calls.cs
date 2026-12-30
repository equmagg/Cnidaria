using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    private BoundExpression BindInvocation(InvocationExpressionSyntax syntax)
    {
        switch (syntax.Expression)
        {
            case ThisExpressionSyntax or SuperExpressionSyntax:
                return BindConstructorCall(syntax);
            case IdentifierNameSyntax name:
                return BindSimpleCall(syntax, name);
            case MemberAccessExpressionSyntax memberAccess:
                return BindMemberCall(syntax, memberAccess);
            default:
                Report("CNJ_EXPR004", "A method name is expected here.", syntax.Expression.Span);
                BindArguments(syntax.ArgumentList);
                return Bad(syntax);
        }
    }

    private ImmutableArray<BoundExpression> BindArguments(ArgumentListSyntax syntax)
    {
        ImmutableArray<BoundExpression>.Builder arguments = ImmutableArray.CreateBuilder<BoundExpression>(syntax.Arguments.Count);
        foreach (ExpressionSyntax argument in syntax.Arguments)
            arguments.Add(BindArgument(argument));

        return arguments.MoveToImmutable();
    }

    // The parameters of the outer call can still decide the type arguments of a generic call
    private BoundExpression BindArgument(ExpressionSyntax syntax)
    {
        ExpressionSyntax inner = syntax;
        while (inner is ParenthesizedExpressionSyntax parenthesized)
            inner = parenthesized.Expression;
        if (inner is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax or LambdaExpressionSyntax or MethodReferenceExpressionSyntax))
            return CaptureArgument(BindValue(syntax));

        BoundExpression argument = BindExpressionCore(inner, target: null);
        return argument is BoundPendingCall or BoundUnboundFunction ? argument : CaptureArgument(CheckValue(syntax, Record(syntax, Record(inner, argument))));
    }

    // The type arguments of the call can refer to the captured wildcards, so all uses of the argument have to see the same ones
    private BoundExpression CaptureArgument(BoundExpression argument)
        => TypeRelations.HasWildcard(argument.Type)
            ? new BoundConversionExpression(argument.Syntax, argument, ConversionKind.Identity, Relations.Capture(argument.Type), isExplicit: false, argument.ConstantValueOpt)
            : argument;

    // The innermost class that has a method with the name decides, even when that method does not match
    private BoundExpression BindSimpleCall(InvocationExpressionSyntax syntax, IdentifierNameSyntax nameSyntax)
    {
        string name = nameSyntax.Identifier.ValueText ?? "";
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.ArgumentList);
        if (name.Length == 0)
            return Bad(syntax);

        for (SourceTypeSymbol? type = Type; type is not null; type = type.ContainingSymbol as SourceTypeSymbol)
        {
            ImmutableArray<MethodSymbol> methods = MemberLookup.FindMethods(GetThisType(type), name);
            if (methods.IsEmpty)
                continue;

            OverloadResult selected = SelectMethod(syntax, methods, arguments, type, isSuper: false, nameSyntax.Span);
            if (selected.Method is not MethodSymbol method)
                return Bad(syntax);
            if (!KnownTypes.IsInstanceMethod(method))
                return CreateCall(syntax, receiver: null, selected, arguments);
            if (IsStaticIn(type))
            {
                Report("CNJ_NAME004", $"The instance method '{name}' cannot be called without an instance.", nameSyntax.Span);
                return Bad(syntax);
            }

            if (!IsInPrologueOf(type))
                return CreateCall(syntax, new BoundThisExpression(nameSyntax, GetThisType(type)), selected, arguments);

            ReportEarlyUse(name, nameSyntax.Span);
            return Bad(syntax);
        }

        IEnumerable<NamedTypeSymbol> importedTypes = File.StaticImports.Where(i => i.Name == name).Select(static i => i.Type);
        ImmutableArray<MethodSymbol> imported = FindStaticMethods(importedTypes, name);
        if (imported.IsEmpty)
            imported = FindStaticMethods(File.OnDemandStaticImports, name);
        if (imported.IsEmpty)
        {
            Report("CNJ_NAME007", $"Cannot find method '{name}'.", nameSyntax.Span);
            return Bad(syntax);
        }

        OverloadResult selectedImport = SelectMethod(syntax, imported, arguments, receiverType: null, isSuper: false, nameSyntax.Span);
        return selectedImport.Method is null ? Bad(syntax) : CreateCall(syntax, receiver: null, selectedImport, arguments);
    }

    private ImmutableArray<MethodSymbol> FindStaticMethods(IEnumerable<NamedTypeSymbol> types, string name)
        => [.. types.SelectMany(t => MemberLookup.FindMethods(KnownTypes.Unmap(t), name)).Where(m => !KnownTypes.IsInstanceMethod(m)).Distinct()];

    private BoundExpression BindMemberCall(InvocationExpressionSyntax syntax, MemberAccessExpressionSyntax memberAccess)
    {
        string name = memberAccess.Name.Identifier.ValueText ?? "";
        TextSpan position = memberAccess.Name.Span;
        BoundExpression receiver = BindExpression(memberAccess.Expression);
        ImmutableArray<TypeSymbol> typeArguments = memberAccess.TypeArgumentList is null ? [] : BindTypeArguments(memberAccess.TypeArgumentList);
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.ArgumentList);
        if (receiver is BoundNamespaceExpression package)
        {
            Report("CNJ_NAME003", $"Cannot find variable '{TypeFacts.GetFullName(package.Namespace)}'.", memberAccess.Expression.Span);
            return Bad(syntax);
        }

        if (receiver.HasErrors || name.Length == 0 || typeArguments.Any(TypeFacts.IsError))
            return Bad(syntax);
        if (TypeFacts.IsVoid(receiver.Type) || TypeFacts.IsPrimitive(receiver.Type) || TypeFacts.IsNull(receiver.Type))
        {
            Report("CNJ_NAME007", $"'{TypeFacts.Display(receiver.Type)}' has no methods.", memberAccess.Expression.Span);
            return Bad(syntax);
        }

        bool isType = receiver is BoundTypeExpression;
        bool isSuper = receiver is BoundSuperExpression;
        if (receiver.Type is ArrayTypeSymbol && !isType && name == "clone" && arguments.IsEmpty)
            return BindArrayClone(syntax, receiver);

        TypeSymbol receiverType = Relations.Capture(receiver.Type);
        ImmutableArray<MethodSymbol> methods = MemberLookup.FindMethods(receiverType, name);
        if (methods.IsEmpty)
        {
            Report("CNJ_NAME007", $"Cannot find method '{name}' in '{TypeFacts.Display(receiver.Type)}'.", position);
            return Bad(syntax);
        }

        if (memberAccess.TypeArgumentList is not null)
            methods = ApplyTypeArguments(methods, typeArguments, memberAccess.TypeArgumentList.Span);
        if (methods.IsEmpty)
            return Bad(syntax);

        OverloadResult selected = SelectMethod(syntax, methods, arguments, isType ? null : receiverType, isSuper, position);
        if (selected.Method is not MethodSymbol method)
            return Bad(syntax);
        if (method is ConstructedMethodSymbol && !CheckTypeArguments(method, method.TypeParameters, typeArguments, memberAccess.TypeArgumentList!.Span))
            return Bad(syntax);
        if (!KnownTypes.IsInstanceMethod(method))
            return CreateCall(syntax, KeepSideEffects(receiver), selected, arguments);
        if (isType)
        {
            Report("CNJ_NAME004", $"The instance method '{name}' cannot be called without an instance.", position);
            return Bad(syntax);
        }

        if (isSuper && method.IsAbstract)
        {
            Report("CNJ_CALL003", $"The abstract method '{OverloadResolution.Describe(method, KnownTypes)}' cannot be called through 'super'.", position);
            return Bad(syntax);
        }

        return CreateCall(syntax, receiver, selected, arguments);
    }

    ///<summary>Leaves out the methods that take another number of type arguments, except for the ones without any, JLS 15.12.2.1</summary>
    private ImmutableArray<MethodSymbol> ApplyTypeArguments(ImmutableArray<MethodSymbol> methods, ImmutableArray<TypeSymbol> typeArguments, TextSpan position)
    {
        if (typeArguments.Any(static a => a is WildcardTypeSymbol))
        {
            Report("CNJ_GENERIC006", "A wildcard cannot be the type argument of a call.", position);
            return [];
        }

        ImmutableArray<MethodSymbol> applied = [.. methods.Where(m => m.TypeParameters.IsEmpty || m.TypeParameters.Length == typeArguments.Length).Select(m => m.TypeParameters.IsEmpty ? m : Instantiate(m, typeArguments))];
        if (applied.IsEmpty)
            Report("CNJ_GENERIC012", $"'{methods[0].Name}' does not take {typeArguments.Length} type arguments.", position);

        return applied;
    }

    private MethodSymbol Instantiate(MethodSymbol method, ImmutableArray<TypeSymbol> typeArguments)
    {
        if (!method.IsConstructor)
            return new ConstructedMethodSymbol(method, typeArguments, Compilation.TypeManager);

        // The type arguments of a diamond come before the ones of the constructor
        TypeSymbol created = Relations.Substitute(method.ReturnType, method.TypeParameters, typeArguments);
        return new DerivedMethodSymbol(
            method, created as SubstitutedNamedTypeSymbol ?? (NamedTypeSymbol)method.ContainingSymbol!, [], KnownTypes.Void,
            method.Parameters.Select(p => Relations.Substitute(p.Type, method.TypeParameters, typeArguments)));
    }

    private bool CheckTypeArguments(MethodSymbol method, ImmutableArray<TypeParameterSymbol> parameters, ImmutableArray<TypeSymbol> typeArguments, TextSpan position)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            ImmutableArray<TypeSymbol> bounds = Relations.GetUpperBounds(parameters[i], method);
            if (Relations.IsWithinBounds(parameters[i], bounds, typeArguments[i], parameters, typeArguments))
                continue;

            Report("CNJ_GENERIC008", $"'{TypeFacts.Display(typeArguments[i])}' is not within the bounds of '{parameters[i].Name} extends {string.Join(" & ", bounds.Select(TypeFacts.Display))}'.", position);
            return false;
        }

        return CheckReifiedArguments(((NamedTypeSymbol)method.ContainingSymbol!).OriginalDefinition, parameters, typeArguments, position);
    }

    // The system method returns Object, the copy always has the type of the original
    private BoundExpression BindArrayClone(InvocationExpressionSyntax syntax, BoundExpression array)
    {
        MethodSymbol? clone = array.Type.BaseType is NamedTypeSymbol systemArray
            ? MemberLookup.GetMembers(systemArray, "Clone").OfType<MethodSymbol>().FirstOrDefault(static m => !m.IsStatic && m.Parameters.IsEmpty)
            : null;
        if (clone is null)
            return BadUnsupported(syntax, "Copies of arrays");

        return new BoundConversionExpression(
            syntax, new BoundCallExpression(syntax, array, clone, [], isVirtual: true), ConversionKind.NarrowingReference, array.Type, isExplicit: false, constantValue: default);
    }

    ///<param name="receiverType">Absent for a call through the name of a type</param>
    ///<returns>No method after an error was reported</returns>
    private OverloadResult SelectMethod(
        SyntaxNode syntax, ImmutableArray<MethodSymbol> methods, ImmutableArray<BoundExpression> arguments, TypeSymbol? receiverType, bool isSuper, TextSpan position)
    {
        // The errors of the arguments are already reported, and the wrong method would only add more
        if (arguments.Any(static a => a.HasErrors))
        {
            RecordCandidates(syntax, [.. methods], CandidateReason.OverloadResolutionFailure);
            return default;
        }

        List<MethodSymbol> accessible = [.. methods.Where(m => IsAccessible(m, isSuper || m.IsStatic ? null : receiverType))];
        OverloadResult result = _overloadResolution.Resolve(accessible, arguments);
        if (result.Method is not null)
        {
            if (MemberLookup.IsExpressible(result.Method))
                return result;

            ReportInexpressible(result.Method, position);
            return default;
        }

        string found = TypeFacts.Display(arguments.Select(static a => a.Type));
        if (!result.Ambiguous.IsEmpty)
        {
            Report("CNJ_CALL002", $"The call is ambiguous, '{string.Join("' and '", result.Ambiguous.Select(m => OverloadResolution.Describe(m, KnownTypes)))}' match.", position);
            RecordCandidates(syntax, [.. result.Ambiguous], CandidateReason.Ambiguous);
            return default;
        }

        RecordCandidates(syntax, [.. methods], accessible.Count == 0 ? CandidateReason.Inaccessible : CandidateReason.OverloadResolutionFailure);
        if (_overloadResolution.Resolve(methods, arguments).Method is MethodSymbol inaccessible || accessible.Count == 0)
        {
            Report("CNJ_ACCESS001", $"'{OverloadResolution.Describe(methods[0], KnownTypes)}' cannot be accessed from here.", position);
            return default;
        }

        MethodSymbol? inexpressible = accessible.Find(m => KnownTypes.GetParameters(m).Length == arguments.Length && !MemberLookup.IsExpressible(m));
        if (inexpressible is not null)
            ReportInexpressible(inexpressible, position);
        else if (accessible.Count == 1)
            Report("CNJ_CALL001", $"'{OverloadResolution.Describe(accessible[0], KnownTypes)}' cannot be called with the arguments ({found}).", position);
        else
            Report("CNJ_CALL001", $"No '{(methods[0].IsConstructor ? "constructor" : methods[0].Name)}' accepts the arguments ({found}).", position);

        return default;
    }

    private void ReportInexpressible(MethodSymbol method, TextSpan position)
        => Report("CNJ_INTEROP003", $"The signature of '{method.Name}' in '{TypeFacts.Display(KnownTypes.GetDeclaringType(method))}' has types that cannot be expressed in Java.", position);

    ///<returns>A pending call when the type arguments also depend on the context</returns>
    ///<param name="outerInstance">The instance in front of 'new'</param>
    private BoundExpression CreateCall(
        SyntaxNode syntax, BoundExpression? receiver, OverloadResult selected, ImmutableArray<BoundExpression> arguments, BoundExpression? outerInstance = null)
    {
        MethodSymbol method = selected.Method!;
        if (selected.Inference is null)
            return CreateCall(syntax, receiver, method, arguments, selected.IsExpanded);

        TypeSymbol type = Relations.Substitute(method.ReturnType, method.TypeParameters, selected.Variables);
        var call = new BoundPendingCall(syntax, receiver, method, selected.Variables, selected.Inference, arguments, selected.IsExpanded, type) { OuterInstanceOpt = outerInstance };
        return !selected.Inference.IsUnchecked && selected.Inference.Mentions(type) ? call : CompleteCall(call, target: null);
    }

    ///<summary>Infers the type arguments, together with those of the calls in the arguments</summary>
    ///<param name="target">The type that the context converts the result to, absent when it does not matter</param>
    private BoundExpression CompleteCall(BoundPendingCall call, TypeSymbol? target)
    {
        ImmutableDictionary<TypeParameterSymbol, TypeSymbol>? solution = null;
        if (target is not null)
        {
            TypeInference withTarget = call.Inference.Clone();
            if (withTarget.ReduceConversion(call.Type, target, allowBoxing: true))
                solution = withTarget.ResolveWithFunctions();
        }

        // Without a solution for the target the conversion of the result reports the error, and the one of a lambda expression its own
        return FinishCall(call, solution ?? call.Inference.ResolveWithFunctions() ?? call.Inference.Resolve()!);
    }

    private BoundExpression FinishCall(BoundPendingCall call, ImmutableDictionary<TypeParameterSymbol, TypeSymbol> solution)
    {
        SyntaxNode syntax = call.Syntax;
        ImmutableArray<TypeSymbol> typeArguments = [.. call.Variables.Select(v => solution[v])];
        ImmutableArray<BoundExpression> arguments = [.. call.Arguments.Select(a => a is BoundPendingCall nested ? FinishCall(nested, solution) : a)];
        if (arguments.Any(static a => a.HasErrors))
            return Bad(syntax);

        TextSpan position = syntax is InvocationExpressionSyntax invocation ? invocation.Expression.Span : syntax.Span;
        MethodSymbol method = Instantiate(call.Method, typeArguments);
        var container = (NamedTypeSymbol)method.ContainingSymbol!;
        if (!CheckReifiedArguments(container.OriginalDefinition, call.Method.TypeParameters, typeArguments, position))
            return Bad(syntax);
        if (!MemberLookup.IsExpressible(method))
        {
            ReportInexpressible(method, position);
            return Bad(syntax);
        }

        if (!method.IsConstructor || call.ReceiverOpt is not null)
            return Record(syntax, CreateCall(syntax, call.ReceiverOpt, method, arguments, call.IsExpanded));

        TypeSymbol created = HasUncheckedArgument(method, arguments, call.IsExpanded) && TypeRelations.IsParameterized(container) ? Relations.Erase(container) : container;
        return Record(syntax, CreateObject(syntax, (NamedTypeSymbol)created, method, ConvertArguments(syntax, method, arguments, call.IsExpanded), call.OuterInstanceOpt));
    }

    // Both types are references, so only the missing type arguments of a raw type keep the argument from being a subtype
    private bool HasUncheckedArgument(MethodSymbol method, ImmutableArray<BoundExpression> arguments, bool isExpanded)
    {
        ImmutableArray<ParameterSymbol> parameters = KnownTypes.GetParameters(method);
        return arguments.Where((a, i) => OverloadResolution.GetParameterType(parameters, i, isExpanded) is TypeSymbol type &&
            a is not BoundUnboundFunction && TypeFacts.IsReference(a.Type) && TypeFacts.IsReference(type) && !Conversions.IsSubtype(a.Type, type)).Any();
    }

    private BoundExpression CreateCall(
        SyntaxNode syntax, BoundExpression? receiver, MethodSymbol method, ImmutableArray<BoundExpression> arguments, bool isExpanded)
    {
        if (TypeFacts.IsError(method.ReturnType))
            return Bad(syntax);

        // A pending argument can get its type from the parameter now
        ImmutableArray<ParameterSymbol> parameters = KnownTypes.GetParameters(method);
        arguments = [.. arguments.Select((a, i) => a is BoundPendingCall pending ? CompleteCall(pending, OverloadResolution.GetParameterType(parameters, i, isExpanded)) : a)];
        TypeSymbol type = HasUncheckedArgument(method, arguments, isExpanded) ? Relations.Erase(method.ReturnType) : method.ReturnType;
        ImmutableArray<BoundExpression> converted = ConvertArguments(syntax, method, arguments, isExpanded);
        bool isSuper = receiver is BoundSuperExpression;
        if (receiver is not null && KnownTypes.IsCompanionInstanceMethod(method))
        {
            // The companion would find the override again, so a call through 'super' goes to the system method itself
            if (isSuper && KnownTypes.GetVirtualSystemMethod(method) is MethodSymbol systemMethod)
                return new BoundCallExpression(syntax, receiver, MemberLookup.FindMostDerivedOverride(receiver.Type, systemMethod), converted, isVirtual: false);

            TypeSymbol declaringType = KnownTypes.GetDeclaringType(method);
            receiver = ApplyConversion(receiver, Conversions.Classify(receiver.Type, declaringType, allowBoxing: true), declaringType, isExplicit: false);
            return new BoundCallExpression(syntax, receiver, method, converted, isVirtual: false, type);
        }

        bool isVirtual = !method.IsStatic && !method.IsConstructor && !isSuper && method.DeclaredAccessibility != Accessibility.Private;
        return new BoundCallExpression(syntax, receiver, method, converted, isVirtual, type);
    }

    private ImmutableArray<BoundExpression> ConvertArguments(SyntaxNode syntax, MethodSymbol method, ImmutableArray<BoundExpression> arguments, bool isExpanded)
    {
        ImmutableArray<ParameterSymbol> parameters = KnownTypes.GetParameters(method);
        ImmutableArray<BoundExpression>.Builder converted = ImmutableArray.CreateBuilder<BoundExpression>(parameters.Length);
        int fixedCount = isExpanded ? parameters.Length - 1 : arguments.Length;
        for (int i = 0; i < fixedCount; i++)
            converted.Add(ConvertArgument(arguments[i], parameters[i].Type));

        if (isExpanded)
        {
            var arrayType = (ArrayTypeSymbol)parameters[^1].Type;
            converted.Add(new BoundArrayCreationExpression(
                syntax, arrayType, sizes: [], [.. arguments.Skip(fixedCount).Select(a => ConvertArgument(a, arrayType.ElementType))]));
        }

        return converted.MoveToImmutable();
    }

    private BoundExpression ConvertArgument(BoundExpression argument, TypeSymbol type)
        => Convert(argument is BoundPendingCall pending ? CompleteCall(pending, type) : argument, type, ConversionContext.LooseInvocation);

    // Constructors

    private BoundExpression BindConstructorCall(InvocationExpressionSyntax syntax)
    {
        bool isValid = ReferenceEquals(syntax, _constructorCall);
        if (!isValid)
            Report("CNJ_CTOR004", "A constructor call must be a statement of its own in the body of a constructor, and there can only be one.", syntax.Span);

        BoundExpression? outerInstance = syntax.Expression is SuperExpressionSyntax superSyntax && superSyntax.Qualifier is not null ? BindValue(superSyntax.Qualifier) : null;
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.ArgumentList);
        if (Type.IsEnum && syntax.Expression is SuperExpressionSyntax)
        {
            Report("CNJ_CTOR007", "The constructor of an enum cannot call 'super(...)'.", syntax.Span);
            return Bad(syntax);
        }

        if (!isValid)
            return Bad(syntax);

        BoundExpression receiver = syntax.Expression is ThisExpressionSyntax
            ? new BoundThisExpression(syntax.Expression, ThisType)
            : new BoundSuperExpression(syntax.Expression, Type.BaseType!);
        return CreateConstructorCall(syntax, receiver, arguments, outerInstance, syntax.Expression.Span) ?? Bad(syntax);
    }

    private BoundExpressionStatement? BindImplicitConstructorCall(SyntaxNode syntax, TextSpan position)
    {
        var receiver = new BoundSuperExpression(syntax, Type.BaseType!);
        // Lowering adds the name and the position of the constant to all constructors of an enum
        BoundExpression? call = Type.IsEnum
            ? new BoundCallExpression(syntax, receiver, MemberLookup.GetMethods((NamedTypeSymbol)receiver.Type).First(static m => m.IsConstructor), [], isVirtual: false)
            : CreateConstructorCall(syntax, receiver, [], outerInstance: null, position);
        return call is null ? null : new BoundExpressionStatement(syntax, call);
    }

    private BoundExpression? CreateConstructorCall(
        SyntaxNode syntax, BoundExpression receiver, ImmutableArray<BoundExpression> arguments, BoundExpression? outerInstance, TextSpan position)
    {
        OverloadResult selected = SelectConstructor(syntax, (NamedTypeSymbol)receiver.Type, arguments, isDiamond: false, typeArguments: [], isSuper: true, position);
        if (selected.Method is null)
            return null;

        _calledConstructor = selected.Method.OriginalDefinition;
        // Another constructor of the same class passes its own outer instance on
        if (receiver is BoundSuperExpression &&
            !TryGetOuterInstance(syntax, (NamedTypeSymbol)receiver.Type, outerInstance, Type.ContainingSymbol as SourceTypeSymbol, position, out outerInstance))
        {
            return null;
        }

        BoundExpression call = CreateCall(syntax, receiver, selected, arguments);
        return call is BoundCallExpression bound ? bound.WithOuterInstance(outerInstance) : call;
    }

    ///<param name="isDiamond">The type arguments of the class are inferred together with those of the constructor</param>
    ///<param name="outer">The type of the instance in front of 'new'</param>
    private OverloadResult SelectConstructor(
        SyntaxNode syntax, NamedTypeSymbol type, ImmutableArray<BoundExpression> arguments, bool isDiamond, ImmutableArray<TypeSymbol> typeArguments, bool isSuper, TextSpan position,
        TypeSymbol? outer = null)
    {
        // The superclass of an anonymous class that implements an interface
        bool isInterface = TypeFacts.IsInterface(type);
        NamedTypeSymbol constructed = type;
        ImmutableArray<TypeParameterSymbol> inferred = type.TypeParameters;
        if (isDiamond && type is SourceTypeSymbol inner && !inner.OuterTypeParameters.IsEmpty)
        {
            // An inner class keeps the type arguments around it
            ImmutableArray<TypeSymbol> outerArguments = GetOuterTypeArguments(inner, outer);
            int outerCount = inner.OuterTypeParameters.Length;
            inferred = inferred.RemoveRange(0, outerCount);
            constructed = Relations.Construct(
                type, (outerArguments.IsDefault ? Enumerable.Repeat<TypeSymbol>(KnownTypes.Object, outerCount) : outerArguments).Concat(inferred));
        }

        IEnumerable<MethodSymbol> members = isInterface ? MemberLookup.GetMethods(KnownTypes.Object)
            : isDiamond && constructed == type ? type.GetMembers().OfType<MethodSymbol>() : MemberLookup.GetMethods(constructed);
        ImmutableArray<MethodSymbol> constructors = [.. members.Where(static m => m.IsConstructor && !m.IsStatic).Select(CreateCandidate)];
        if (constructors.IsEmpty)
        {
            Report("CNJ_CALL001", $"'{TypeFacts.Display(type)}' has no constructors.", position);
            return default;
        }

        if (!typeArguments.IsEmpty)
            constructors = ApplyTypeArguments(constructors, typeArguments, position);
        if (constructors.IsEmpty)
            return default;

        OverloadResult selected = SelectMethod(syntax, constructors, arguments, isInterface ? null : type, isSuper, position);
        ImmutableArray<TypeParameterSymbol> declared = selected.Method?.OriginalDefinition.TypeParameters ?? [];
        return typeArguments.IsEmpty || declared.IsEmpty || CheckTypeArguments(selected.Method!, declared, typeArguments, position) ? selected : default;

        // A diamond makes every constructor a generic method that returns the new object
        MethodSymbol CreateCandidate(MethodSymbol constructor)
        {
            ImmutableArray<TypeParameterSymbol> parameters = isDiamond ? inferred.AddRange(constructor.TypeParameters) : constructor.TypeParameters;
            if (parameters.IsEmpty)
                return constructor;

            TypeSymbol created = !isDiamond ? KnownTypes.Void : constructed == type ? Relations.GetThisType(type) : constructed;
            return new DerivedMethodSymbol(constructor, constructed, parameters, created, constructor.Parameters.Select(static p => p.Type));
        }
    }

    private static bool IsDiamond(TypeSyntax syntax) => syntax switch
    {
        AnnotatedTypeSyntax annotated => IsDiamond(annotated.Type),
        QualifiedNameSyntax qualified => IsDiamond(qualified.Right),
        GenericNameSyntax generic => generic.TypeArgumentList.Arguments.Count == 0,
        _ => false,
    };

    private BoundExpression BindObjectCreation(ObjectCreationExpressionSyntax syntax)
    {
        BoundExpression? outerInstance = syntax.Qualifier is null ? null : BindValue(syntax.Qualifier);
        TypeSymbol type = outerInstance is null ? BindType(syntax.Type, allowsDiamond: true)
            : outerInstance.HasErrors ? BoundBadExpression.ErrorType
            : BindMemberType(syntax.Type, outerInstance.Type, allowsDiamond: true);
        ImmutableArray<TypeSymbol> typeArguments = syntax.TypeArgumentList is null ? [] : BindTypeArguments(syntax.TypeArgumentList);
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.ArgumentList);
        if (TypeFacts.IsError(type) || typeArguments.Any(TypeFacts.IsError))
            return Bad(syntax);
        if (type is TypeParameterSymbol || TypeRelations.HasWildcard(type))
        {
            Report("CNJ_CALL006", $"'{TypeFacts.Display(type)}' cannot be created, because its type is unknown.", syntax.Type.Span);
            return Bad(syntax);
        }

        bool isDiamond = IsDiamond(syntax.Type);
        if (isDiamond && !typeArguments.IsEmpty)
        {
            Report("CNJ_GENERIC004", "A constructor cannot have type arguments when those of the class are left out.", syntax.TypeArgumentList!.Span);
            return Bad(syntax);
        }

        if (type is SourceTypeSymbol source && source.IsEnum)
        {
            Report("CNJ_CALL005", $"'{TypeFacts.Display(type)}' is an enum, only its constants exist.", syntax.Type.Span);
            return Bad(syntax);
        }

        if (syntax.Body is not null && !CheckAnonymousSupertype(type, syntax.Type.Span))
            return Bad(syntax);
        if (type is not NamedTypeSymbol named || syntax.Body is null && (TypeFacts.IsPrimitive(type) || named.IsAbstract || TypeFacts.IsInterface(type)))
        {
            Report("CNJ_CALL004", $"'{TypeFacts.Display(type)}' is abstract and cannot be created.", syntax.Type.Span);
            return Bad(syntax);
        }

        return SelectAndCreateObject(syntax, named, arguments, isDiamond, typeArguments, outerInstance, syntax.Type.Span);
    }

    private BoundExpression SelectAndCreateObject(
        ExpressionSyntax syntax, NamedTypeSymbol type, ImmutableArray<BoundExpression> arguments, bool isDiamond, ImmutableArray<TypeSymbol> typeArguments,
        BoundExpression? outerInstance, TextSpan position)
    {
        // A protected constructor is only for the constructors of subclasses
        bool isSuper = syntax is ObjectCreationExpressionSyntax creation && creation.Body is not null;
        OverloadResult selected = SelectConstructor(syntax, type, arguments, isDiamond, typeArguments, isSuper, position, outerInstance?.Type);
        if (selected.Method is null)
            return Bad(syntax);
        if (selected.Inference is null)
            return CreateObject(syntax, type, selected.Method, ConvertArguments(syntax, selected.Method, arguments, selected.IsExpanded), outerInstance);

        return CreateCall(syntax, receiver: null, selected, arguments, outerInstance);
    }

    ///<param name="arguments">Converted to the parameter types</param>
    private BoundExpression CreateObject(
        SyntaxNode syntax, NamedTypeSymbol type, MethodSymbol constructor, ImmutableArray<BoundExpression> arguments, BoundExpression? outerInstance)
    {
        TextSpan position = (syntax as ObjectCreationExpressionSyntax)?.Type.Span ?? syntax.Span;
        if (arguments.Any(static a => a.HasErrors) || !TryGetOuterInstance(syntax, type, outerInstance, Type, position, out outerInstance))
            return Bad(syntax);

        return syntax is ObjectCreationExpressionSyntax creation && creation.Body is not null
            ? CreateAnonymousObject(creation, type, constructor, arguments, outerInstance)
            : new BoundObjectCreationExpression(syntax, constructor, arguments, type) { OuterInstanceOpt = outerInstance };
    }

    private bool CheckAnonymousSupertype(TypeSymbol type, TextSpan position)
    {
        TypeSymbol? definition = TypeRelations.GetDefinition(type);
        if (definition == KnownTypes.Record || definition == KnownTypes.Enum)
            Report("CNJ_TYPE025", $"'{TypeFacts.Display(type)}' cannot be extended directly.", position);
        else if (!TypeFacts.IsInterface(type) && (type is not NamedTypeSymbol named || named.TypeKind != TypeKind.Class || named.IsSealed || TypeFacts.IsPrimitive(type)))
            Report("CNJ_TYPE021", $"'{TypeFacts.Display(type)}' is final and cannot be extended.", position);
        else
            return true;

        return false;
    }

    private BoundExpression BindEnumConstant(SourceFieldSymbol constant)
    {
        _initializedField = constant;
        _initializerPosition = constant.Syntax.Span.Start;
        var syntax = (EnumConstantDeclarationSyntax)constant.Syntax;
        ImmutableArray<BoundExpression> arguments = syntax.ArgumentList is null ? [] : BindArguments(syntax.ArgumentList);
        OverloadResult selected = SelectConstructor(syntax, Type, arguments, isDiamond: false, typeArguments: [], isSuper: false, syntax.Identifier.Span);
        if (selected.Method is null)
            return Bad(syntax);

        TypeSymbol type = syntax.Body is null ? Type : (TypeSymbol)Compilation.Declarations.DeclaredSymbols[syntax.Body];
        if (selected.Inference is null)
            return new BoundObjectCreationExpression(syntax, selected.Method, ConvertArguments(syntax, selected.Method, arguments, selected.IsExpanded), type);

        return CreateCall(syntax, receiver: null, selected, arguments) is BoundObjectCreationExpression creation
            ? new BoundObjectCreationExpression(syntax, creation.Constructor, creation.Arguments, type)
            : Bad(syntax);
    }
}
