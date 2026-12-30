using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class LocalScopeBinder
{
    ///<summary>Tells the statements in the body of a lambda expression what they return</summary>
    private sealed class LambdaFrame
    {
        ///<summary>Absent while the results decide about the type</summary>
        public TypeSymbol? ReturnType { get; init; }
        public List<BoundExpression> Results { get; } = [];
    }

    // The innermost lambda expression around the current code
    private LambdaFrame? _lambda;

    private BoundExpression BindLambda(LambdaExpressionSyntax syntax)
    {
        ImmutableArray<ParameterSyntax> parameters = syntax is SimpleLambdaExpressionSyntax simple ? [simple.Parameter] : [.. ((ParenthesizedLambdaExpressionSyntax)syntax).ParameterList.Parameters];
        ImmutableArray<TypeSymbol>.Builder types = ImmutableArray.CreateBuilder<TypeSymbol>(parameters.Length);
        foreach (ParameterSyntax parameter in parameters)
        {
            BindVariableModifiers(parameter.Annotations, parameter.Modifiers);
            if (parameter.Type is not null && BindVariableType(parameter.Type) is TypeSymbol type)
                types.Add(CreateArrayType(type, parameter.RankSpecifiers.Count + (parameter.EllipsisToken.Kind == SyntaxKind.None ? 0 : 1)));
        }

        if (types.Any(TypeFacts.IsError))
            return Bad(syntax);
        if (types.Count == parameters.Length)
            return new BoundUnboundLambda(syntax, this, [.. _variables], parameters, types.MoveToImmutable());
        if (types.Count == 0)
            return new BoundUnboundLambda(syntax, this, [.. _variables], parameters, parameterTypes: default);

        Report("CNJ_LAMBDA002", "Either all parameters of a lambda expression have a type or none of them.", syntax.ArrowToken.Span);
        return Bad(syntax);
    }

    ///<summary>Binds a lambda expression or a method reference as an implementation of an interface</summary>
    private BoundExpression BindFunction(BoundUnboundFunction function, TypeSymbol target)
    {
        ExpressionSyntax syntax = function.Syntax;
        if (TypeFacts.IsError(target))
            return Bad(syntax);
        if (MemberLookup.FindFunctionalInterface(target) is not FunctionalInterface signature)
        {
            Report("CNJ_LAMBDA001", $"'{TypeFacts.Display(target)}' is not a functional interface.", syntax.Span);
            return Bad(syntax);
        }

        if (OverloadResolution.IsGeneric(signature.Method))
            return BadUnsupported(syntax, "Implementations of generic methods by lambda expressions");

        TypeSymbol returnType = signature.Method.ReturnType;
        ImmutableArray<TypeSymbol> parameterTypes = [.. KnownTypes.GetParameters(signature.Method).Select(static p => p.Type)];
        return Record(syntax, function is BoundUnboundLambda lambda
            ? BindLambda(lambda, signature, parameterTypes, returnType)
            : BindMethodReference((BoundUnboundMethodReference)function, signature, parameterTypes, returnType));
    }

    private BoundExpression BindLambda(BoundUnboundLambda lambda, FunctionalInterface signature, ImmutableArray<TypeSymbol> parameterTypes, TypeSymbol returnType)
    {
        LambdaExpressionSyntax syntax = lambda.Lambda;
        if (lambda.Parameters.Length != parameterTypes.Length || lambda.HasParameterTypes && !lambda.ParameterTypes.SequenceEqual(parameterTypes))
        {
            Report("CNJ_LAMBDA003", $"The parameters of the lambda expression do not match '{OverloadResolution.Describe(signature.Method, KnownTypes)}' of '{TypeFacts.Display(signature.Type)}'.", syntax.ArrowToken.Span);
            return Bad(syntax);
        }

        if (TypeFacts.IsVoid(returnType) && syntax.ExpressionBody is not null && !LambdaShape.IsStatementExpression(syntax.ExpressionBody))
        {
            Report("CNJ_LAMBDA004", $"'{OverloadResolution.Describe(signature.Method, KnownTypes)}' has no result, so the body must be a call, an assignment or a block.", syntax.ExpressionBody.Span);
            return Bad(syntax);
        }

        int errorCount = Diagnostics.Count;
        var symbol = new LambdaSymbol(_owner, _isStatic, returnType);
        BoundBlockStatement body = BindLambdaBody(lambda, symbol, parameterTypes, new LambdaFrame { ReturnType = returnType });
        return Diagnostics.Count == errorCount ? new BoundLambdaExpression(syntax, symbol, body, signature.Type) : Bad(syntax);
    }

    private BoundBlockStatement BindLambdaBody(BoundUnboundLambda lambda, LambdaSymbol symbol, ImmutableArray<TypeSymbol> parameterTypes, LambdaFrame frame)
    {
        LambdaExpressionSyntax syntax = lambda.Lambda;
        (Symbol owner, List<Symbol> variables, List<JumpTarget> jumpTargets, LambdaFrame? outer, ExpressionSyntax? assignmentTarget) = (_owner, _variables, _jumpTargets, _lambda, _assignmentTarget);
        (_owner, _variables, _jumpTargets, _lambda, _assignmentTarget) = (symbol, [.. lambda.Variables], [], frame, null);
        symbol.SetParameters([.. lambda.Parameters.Select((p, i) => new ParameterSymbol(p.Identifier.ValueText ?? "", symbol, parameterTypes[i], []))]);
        for (int i = 0; i < lambda.Parameters.Length; i++)
            DeclareParameter(symbol.Parameters[i], lambda.Parameters[i]);

        BoundBlockStatement body = syntax.Block is not null ? BindBlock(syntax.Block) : new BoundBlockStatement(syntax.ExpressionBody!, [BindExpressionBody(syntax.ExpressionBody!, frame)]);
        (_owner, _variables, _jumpTargets, _lambda, _assignmentTarget) = (owner, variables, jumpTargets, outer, assignmentTarget);
        return body;
    }

    private void DeclareParameter(ParameterSymbol parameter, ParameterSyntax syntax)
    {
        if (Recorder is not null)
            Recorder.DeclaredSymbols[syntax] = parameter;
        if (syntax.Modifiers.Any(static m => m.Kind == SyntaxKind.FinalKeyword))
            _finalParameters.Add(parameter);
        if (syntax.Identifier.Kind == SyntaxKind.UnderscoreKeyword || parameter.Name.Length == 0)
            return;
        if (LookupVariable(parameter.Name) is not null)
            Report("CNJ_LOCAL001", $"The variable '{parameter.Name}' is already declared in this method.", syntax.Identifier.Span);

        _variables.Add(parameter);
    }

    private BoundStatement BindExpressionBody(ExpressionSyntax syntax, LambdaFrame frame)
    {
        if (frame.ReturnType is null)
        {
            frame.Results.Add(BindArgument(syntax));
            return new BoundReturnStatement(syntax, frame.Results[0]);
        }

        return TypeFacts.IsVoid(frame.ReturnType)
            ? new BoundExpressionStatement(syntax, BindExpressionStatement(syntax))
            : new BoundReturnStatement(syntax, BindConverted(syntax, frame.ReturnType));
    }

    ///<summary>Returns what the body returns for given parameter types, without reporting its errors</summary>
    public ImmutableArray<BoundExpression> GetResults(BoundUnboundFunction function, ImmutableArray<TypeSymbol> parameterTypes)
    {
        foreach ((ImmutableArray<TypeSymbol> types, ImmutableArray<BoundExpression> known) in function.KnownResults)
        {
            if (types.SequenceEqual(parameterTypes))
                return known;
        }

        (List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder, List<BoundTypeBody> bodies) = (Diagnostics, Recorder, _bodies);
        (Diagnostics, Recorder, _bodies) = ([], null, []);
        ImmutableArray<BoundExpression> results;
        var symbol = new LambdaSymbol(_owner, _isStatic, KnownTypes.Void);
        if (function is BoundUnboundLambda lambda)
        {
            var frame = new LambdaFrame();
            BindLambdaBody(lambda, symbol, parameterTypes, frame);
            results = [.. frame.Results];
        }
        else
            results = [BindReferencedCall((BoundUnboundMethodReference)function, symbol, parameterTypes)];

        (Diagnostics, Recorder, _bodies) = (diagnostics, recorder, bodies);
        function.KnownResults.Add((parameterTypes, results));
        return results;
    }

    private BoundExpression BindMethodReference(MethodReferenceExpressionSyntax syntax)
    {
        ImmutableArray<TypeSymbol> typeArguments = syntax.TypeArgumentList is null ? [] : BindTypeArguments(syntax.TypeArgumentList);
        BoundExpression qualifier = syntax.Expression is TypeSyntax typeSyntax && typeSyntax is not IdentifierNameSyntax
            ? new BoundTypeExpression(syntax.Expression, BindType(typeSyntax))
            : BindExpression(syntax.Expression);
        TypeSymbol type = qualifier.Type;
        if (qualifier is BoundTypeExpression && type is SourceTypeSymbol inner && inner.OwnArity == 0)
            type = AddOuterTypeArguments(inner, outer: null);
        if (qualifier is BoundTypeExpression)
            qualifier = new BoundTypeExpression(syntax.Expression, type);
        else if (qualifier is not BoundSuperExpression)
            qualifier = CheckValue(syntax.Expression, qualifier);
        if (qualifier.HasErrors || typeArguments.Any(TypeFacts.IsError))
            return Bad(syntax);

        LocalVariableSymbol? receiver = null;
        bool isCreation = syntax.NameToken.Kind == SyntaxKind.NewKeyword;
        string? problem = null;
        if (isCreation)
        {
            if (qualifier is not BoundTypeExpression)
                problem = "The name of a class is expected in front of '::new'.";
            else if (type is not ArrayTypeSymbol && (type is not NamedTypeSymbol named || named.IsAbstract || TypeFacts.IsPrimitive(type) || TypeFacts.IsInterface(type) || TypeRelations.HasWildcard(type) || type is SourceTypeSymbol source && source.IsEnum))
                problem = $"'{TypeFacts.Display(type)}' cannot be created.";
        }
        else if (!TypeFacts.IsReference(type) || TypeFacts.IsNull(type) || FindReferencedMethods(qualifier, syntax.NameToken.ValueText ?? "").IsEmpty)
            problem = $"Cannot find method '{syntax.NameToken.ValueText}' in '{TypeFacts.Display(type)}'.";
        else if (qualifier is not (BoundTypeExpression or BoundThisExpression or BoundSuperExpression))
            receiver = new LocalVariableSymbol("", _owner, Relations.Capture(type), isFinal: true, syntax);

        if (problem is null)
            return new BoundUnboundMethodReference(syntax, this, [.. _variables], qualifier, receiver, typeArguments);

        Report(isCreation ? "CNJ_CALL004" : "CNJ_NAME007", problem, isCreation ? syntax.Expression.Span : syntax.NameToken.Span);
        return Bad(syntax);
    }

    private ImmutableArray<MethodSymbol> FindReferencedMethods(BoundExpression qualifier, string name) => MemberLookup.FindMethods(Relations.Capture(qualifier.Type), name);

    ///<summary>Returns the methods or constructors that a reference can mean</summary>
    public ImmutableArray<MethodSymbol> FindReferencedMethods(BoundUnboundMethodReference reference)
        => !reference.IsCreation ? FindReferencedMethods(reference.Qualifier, reference.Name)
            : reference.Qualifier.Type is NamedTypeSymbol named ? [.. MemberLookup.GetMethods(named).Where(static m => m.IsConstructor && !m.IsStatic)]
            : [];

    private BoundExpression BindMethodReference(
        BoundUnboundMethodReference reference, FunctionalInterface signature, ImmutableArray<TypeSymbol> parameterTypes, TypeSymbol returnType)
    {
        MethodReferenceExpressionSyntax syntax = reference.Reference;
        var symbol = new LambdaSymbol(_owner, _isStatic, returnType);
        BoundExpression call = BindReferencedCall(reference, symbol, parameterTypes);
        bool isVoid = TypeFacts.IsVoid(returnType);
        if (call is BoundPendingCall pending)
            call = CompleteCall(pending, isVoid ? null : returnType);
        if (call.HasErrors)
            return Bad(syntax);

        MethodSymbol? method = (call as BoundCallExpression)?.Method ?? (call as BoundObjectCreationExpression)?.Constructor;
        if (!isVoid)
        {
            if (TypeFacts.IsVoid(call.Type))
            {
                Report("CNJ_EXPR002", "A call without a result cannot be used as a value.", syntax.Span);
                return Bad(syntax);
            }

            call = Convert(call, returnType);
            if (call.HasErrors)
                return Bad(syntax);
        }

        BoundStatement statement = isVoid ? new BoundExpressionStatement(syntax, call) : new BoundReturnStatement(syntax, call);
        return new BoundLambdaExpression(syntax, symbol, new BoundBlockStatement(syntax, [statement]), signature.Type)
        {
            ReceiverOpt = reference.ReceiverVariableOpt is null ? null : reference.Qualifier,
            ReceiverVariableOpt = reference.ReceiverVariableOpt,
            ReferencedMethodOpt = method,
        };
    }

    ///<summary>Binds the call that a method reference stands for</summary>
    ///<param name="symbol">Receives the parameters</param>
    private BoundExpression BindReferencedCall(BoundUnboundMethodReference reference, LambdaSymbol symbol, ImmutableArray<TypeSymbol> parameterTypes)
    {
        MethodReferenceExpressionSyntax syntax = reference.Reference;
        symbol.SetParameters([.. parameterTypes.Select((t, i) => new ParameterSymbol($"p{i}", symbol, t, []))]);
        ImmutableArray<BoundExpression> arguments = [.. symbol.Parameters.Select(p => CaptureArgument(new BoundParameterExpression(syntax, p)))];
        TextSpan position = syntax.NameToken.Span;
        TypeSymbol type = reference.Qualifier.Type;
        if (reference.IsCreation)
        {
            if (type is NamedTypeSymbol created)
                return SelectAndCreateObject(syntax, created, arguments, TypeRelations.IsRaw(created) && !(created is SourceTypeSymbol source && source.OwnArity == 0), reference.TypeArguments, outerInstance: null, position);

            if (arguments.Length == 1 && Conversions.Classify(arguments[0], KnownTypes.Int, ConversionContext.LooseInvocation).Exists && CheckElementType((ArrayTypeSymbol)type, position))
                return new BoundArrayCreationExpression(syntax, (ArrayTypeSymbol)type, [Convert(arguments[0], KnownTypes.Int, ConversionContext.LooseInvocation)], elements: default);

            Report("CNJ_LAMBDA005", "The size of a new array must be the only parameter.", position);
            return Bad(syntax);
        }

        bool isType = reference.Qualifier is BoundTypeExpression;
        BoundExpression? receiver = isType ? null : reference.ReceiverVariableOpt is LocalVariableSymbol variable ? new BoundLocalExpression(syntax, variable) : reference.Qualifier;
        ImmutableArray<MethodSymbol> methods = ApplyReferencedTypeArguments(reference, FindReferencedMethods(reference));
        if (isType && !arguments.IsEmpty && FindUnboundReceiver(arguments[0], type) is BoundExpression first)
        {
            // The first parameter can be the receiver of an instance method
            ImmutableArray<MethodSymbol> instanceMethods = ApplyReferencedTypeArguments(reference, MemberLookup.FindMethods(first.Type, reference.Name));
            bool isStatic = _overloadResolution.Resolve(methods, arguments).Method is MethodSymbol withAll && !KnownTypes.IsInstanceMethod(withAll);
            bool isInstance = _overloadResolution.Resolve(instanceMethods, arguments.RemoveAt(0)).Method is MethodSymbol withRest && KnownTypes.IsInstanceMethod(withRest);
            if (isStatic && isInstance)
            {
                Report("CNJ_CALL002", $"The reference to '{reference.Name}' is ambiguous, a static method and an instance method match.", position);
                return Bad(syntax);
            }

            if (isInstance)
                (receiver, methods, arguments) = (first, instanceMethods, arguments.RemoveAt(0));
        }

        if (methods.IsEmpty)
            return Bad(syntax);

        bool isSuper = receiver is BoundSuperExpression;
        OverloadResult selected = SelectMethod(syntax, methods, arguments, receiver?.Type, isSuper, position);
        if (selected.Method is not MethodSymbol method)
            return Bad(syntax);
        if (KnownTypes.IsInstanceMethod(method) == (receiver is null))
        {
            Report("CNJ_NAME004", receiver is null ? $"The instance method '{reference.Name}' cannot be called without an instance." : $"The static method '{reference.Name}' needs the name of its class in front of '::'.", position);
            return Bad(syntax);
        }

        if (!isSuper || !method.IsAbstract)
            return CreateCall(syntax, receiver, selected, arguments);

        Report("CNJ_CALL003", $"The abstract method '{OverloadResolution.Describe(method, KnownTypes)}' cannot be called through 'super'.", position);
        return Bad(syntax);
    }

    private ImmutableArray<MethodSymbol> ApplyReferencedTypeArguments(BoundUnboundMethodReference reference, ImmutableArray<MethodSymbol> methods)
        => reference.TypeArguments.IsEmpty || methods.IsEmpty ? methods : ApplyTypeArguments(methods, reference.TypeArguments, reference.Reference.NameToken.Span);

    ///<returns>Null when the parameter does not have the type in front of '::'</returns>
    private BoundExpression? FindUnboundReceiver(BoundExpression parameter, TypeSymbol type)
    {
        // The type arguments that are left out follow from the parameter
        if (TypeRelations.IsRaw(type) && Relations.AsSuper(parameter.Type, (NamedTypeSymbol)type) is TypeSymbol supertype)
            type = supertype;

        Conversion conversion = Conversions.Classify(parameter, type, ConversionContext.LooseInvocation);
        return conversion.Exists ? CaptureArgument(ApplyConversion(parameter, conversion, type, isExplicit: false)) : null;
    }
}

///<summary>Tells from the syntax of a lambda expression whether it can have a result, JLS 15.27.2</summary>
internal static class LambdaShape
{
    public static bool IsStatementExpression(ExpressionSyntax syntax)
        => syntax is AssignmentExpressionSyntax or InvocationExpressionSyntax or ObjectCreationExpressionSyntax or PostfixUnaryExpressionSyntax ||
            syntax.Kind is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression;

    ///<summary>Whether the lambda expression fits a method with or without a result</summary>
    public static bool Fits(LambdaExpressionSyntax syntax, bool isVoid)
    {
        if (syntax.ExpressionBody is not null)
            return !isVoid || IsStatementExpression(syntax.ExpressionBody);

        ReturnStatementSyntax? first = syntax.Block!.Statements.SelectMany(GetReturns).FirstOrDefault();
        if (first is not null)
            return first.Expression is null == isVoid;

        // Without any return the body has a result only when it never completes
        return isVoid || syntax.Block.Statements.LastOrDefault() is ThrowStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax;
    }

    private static IEnumerable<ReturnStatementSyntax> GetReturns(StatementSyntax? syntax) => syntax switch
    {
        ReturnStatementSyntax statement => [statement],
        BlockSyntax block => block.Statements.SelectMany(GetReturns),
        LabeledStatementSyntax labeled => GetReturns(labeled.Statement),
        IfStatementSyntax ifStatement => GetReturns(ifStatement.Statement).Concat(GetReturns(ifStatement.Else?.Statement)),
        WhileStatementSyntax whileStatement => GetReturns(whileStatement.Statement),
        DoStatementSyntax doStatement => GetReturns(doStatement.Statement),
        ForStatementSyntax forStatement => GetReturns(forStatement.Statement),
        ForEachStatementSyntax forEach => GetReturns(forEach.Statement),
        SwitchStatementSyntax switchStatement => switchStatement.Sections.SelectMany(static s => s.Statements).SelectMany(GetReturns),
        TryStatementSyntax tryStatement => GetReturns(tryStatement.Block).Concat(tryStatement.Catches.SelectMany(static c => GetReturns(c.Block))).Concat(GetReturns(tryStatement.Finally?.Block)),
        SynchronizedStatementSyntax synchronized => GetReturns(synchronized.Block),
        _ => [],
    };
}
