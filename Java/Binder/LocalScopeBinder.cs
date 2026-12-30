using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Binds the statements and expressions of one method, constructor, field or initializer block</summary>
internal sealed partial class LocalScopeBinder : Binder
{
    // The method or the lambda expression, or the type for a field and an initializer block
    private Symbol _owner;
    private readonly bool _isStatic;
    private readonly OverloadResolution _overloadResolution;
    private readonly HashSet<ParameterSymbol> _finalParameters = new(ReferenceEqualityComparer.Instance);
    private readonly List<SourceTypeSymbol> _localTypes = [];
    private List<Symbol> _variables = [];
    // The bodies of the local and anonymous classes
    private List<BoundTypeBody> _bodies;

    private SourceFieldSymbol? _initializedField;
    // The start of the initializer that cannot read the fields declared behind it, absent in methods
    private int _initializerPosition = -1;
    // The arguments of a constructor call and everything before it cannot use the new object
    private bool _isInPrologue;
    // The statement that can hold the constructor call
    private ExpressionSyntax? _constructorCall;
    private MethodSymbol? _calledConstructor;
    private LocalVariableSymbol? _localWithoutType;
    private ExpressionSyntax? _assignmentTarget;
    // The number of variables declared outside of the innermost guard
    private int _guardStart;

    private LocalScopeBinder(Binder scope, Symbol owner, bool isStatic, List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder, List<BoundTypeBody> bodies)
        : base(scope, owner is MethodSymbol method ? method.TypeParameters : [], isStatic, diagnostics, recorder)
    {
        _owner = owner;
        _isStatic = isStatic;
        _bodies = bodies;
        _overloadResolution = new OverloadResolution(KnownTypes, Conversions);
    }

    private SourceTypeSymbol Type => ContainingType!;
    ///<summary>The type of 'this', which has the type parameters as its type arguments</summary>
    private NamedTypeSymbol ThisType => Relations.GetThisType(Type);

    // Entry points

    ///<summary>Binds the bodies of a type and checks their control flow</summary>
    ///<param name="bodies">Receives the result, and before it those of the local and anonymous classes</param>
    public static void BindType(Binder scope, List<SemanticDiagnostic> diagnostics, BindingRecorder? recorder, List<BoundTypeBody> bodies)
    {
        SourceTypeSymbol type = scope.ContainingType!;
        int errorCount = diagnostics.Count;
        ImmutableArray<BoundInitializer>.Builder staticInitializers = ImmutableArray.CreateBuilder<BoundInitializer>();
        ImmutableArray<BoundInitializer>.Builder instanceInitializers = ImmutableArray.CreateBuilder<BoundInitializer>();
        Dictionary<SyntaxNode, SourceFieldSymbol> fields = type.GetMembers().OfType<SourceFieldSymbol>().ToDictionary(static f => f.Syntax);

        foreach (SourceFieldSymbol constant in type.EnumConstants)
        {
            var binder = new LocalScopeBinder(scope, type, isStatic: true, diagnostics, recorder, bodies);
            staticInitializers.Add(new BoundInitializer(constant.Syntax, constant, binder.BindEnumConstant(constant), block: null));
        }

        foreach (MemberDeclarationSyntax member in type.MemberDeclarations)
        {
            if (member is FieldDeclarationSyntax fieldDeclaration)
            {
                foreach (VariableDeclaratorSyntax variable in fieldDeclaration.Declaration.Variables)
                {
                    if (variable.Initializer is null || !fields.TryGetValue(variable, out SourceFieldSymbol? field))
                        continue;

                    var binder = new LocalScopeBinder(scope, type, field.IsStatic, diagnostics, recorder, bodies);
                    BoundExpression value = binder.BindFieldInitializer(field);
                    (field.IsStatic ? staticInitializers : instanceInitializers).Add(new BoundInitializer(variable, field, value, block: null));
                }
            }
            else if (member is InitializerDeclarationSyntax initializer && !TypeFacts.IsInterface(type))
            {
                bool isStatic = initializer.Modifiers.Any(static m => m.Kind == SyntaxKind.StaticKeyword);
                var binder = new LocalScopeBinder(scope, type, isStatic, diagnostics, recorder, bodies) { _initializerPosition = initializer.Span.Start };
                BoundBlockStatement block = binder.BindBlock(initializer.Body);
                (isStatic ? staticInitializers : instanceInitializers).Add(new BoundInitializer(initializer, field: null, value: null, block));
            }
        }

        ImmutableArray<BoundMethodBody>.Builder methods = ImmutableArray.CreateBuilder<BoundMethodBody>();
        Dictionary<SourceMethodSymbol, SourceMethodSymbol> calledConstructors = new(ReferenceEqualityComparer.Instance);
        foreach (Symbol member in type.GetMembers())
        {
            if (member is not SourceMethodSymbol method || method.Body is null && !(method.IsConstructor && method.Syntax is null))
                continue;

            var binder = new LocalScopeBinder(scope, method, method.IsStatic, diagnostics, recorder, bodies);
            methods.Add(binder.BindMethodBody(method));
            if (binder._calledConstructor is SourceMethodSymbol called && called.DeclaringType == type)
                calledConstructors.Add(method, called);
        }

        ReportConstructorCycles(scope, calledConstructors, diagnostics);
        var typeBody = new BoundTypeBody(type, staticInitializers.ToImmutable(), instanceInitializers.ToImmutable(), methods.ToImmutable());
        // The analysis relies on complete bound trees, and the errors of the parser and the declarations leave gaps as well
        if (diagnostics.Count == errorCount && type.SyntaxTree.Diagnostics.Length == 0 && !scope.File.Compilation.HasDeclarationErrors)
            FlowAnalysis.Analyze(typeBody, diagnostics);

        bodies.Add(typeBody);
    }

    private static void ReportConstructorCycles(
        Binder scope, Dictionary<SourceMethodSymbol, SourceMethodSymbol> calledConstructors, List<SemanticDiagnostic> diagnostics)
    {
        foreach (SourceMethodSymbol constructor in calledConstructors.Keys)
        {
            SourceMethodSymbol? current = constructor;
            for (int i = 0; i < calledConstructors.Count && current is not null; i++)
            {
                current = calledConstructors.GetValueOrDefault(current);
                if (current == constructor)
                {
                    diagnostics.Add(new SemanticDiagnostic("CNJ_CTOR001", "The constructor calls itself.", scope.File.SyntaxTree, constructor.NameSpan));
                    return;
                }
            }
        }
    }

    ///<summary>Evaluates the initializer of a final field, its errors are reported when the body of the type is bound</summary>
    public static Optional<object> EvaluateConstant(Binder scope, SourceFieldSymbol field)
        => new LocalScopeBinder(scope, field.DeclaringType, field.IsStatic, diagnostics: [], recorder: null, bodies: []).BindFieldInitializer(field).ConstantValueOpt;

    private BoundExpression BindFieldInitializer(SourceFieldSymbol field)
    {
        _initializedField = field;
        _initializerPosition = field.Syntax.Span.Start;
        _isInPrologue = Type.IsInitializedEarly && !field.IsStatic;
        return BindInitializerValue(field.Initializer!, field.Type);
    }

    private BoundMethodBody BindMethodBody(SourceMethodSymbol method)
    {
        SyntaxNode syntax = method.Syntax ?? method.DeclaringType.Syntax;
        ParameterListSyntax? parameterList = (method.Syntax as MethodDeclarationSyntax)?.ParameterList ?? (method.Syntax as ConstructorDeclarationSyntax)?.ParameterList;
        for (int i = 0; i < method.Parameters.Length; i++)
        {
            _variables.Add(method.Parameters[i]);
            if (parameterList is not null && parameterList.Parameters[i].Modifiers.Any(static m => m.Kind == SyntaxKind.FinalKeyword))
                _finalParameters.Add(method.Parameters[i]);
        }

        if (!method.IsConstructor)
            return new BoundMethodBody(syntax, method, BindBlock(method.Body!));
        if (Type.IsAnonymous)
            return new BoundMethodBody(syntax, method, new BoundBlockStatement(syntax, [CreateAnonymousConstructorCall(syntax, method)]));

        _constructorCall = method.Body?.Statements.Select(GetConstructorCall).FirstOrDefault(static c => c is not null);
        if (Type.IsRecord)
            CheckRecordConstructor(method);

        BoundStatement? implicitCall = _constructorCall is null ? BindImplicitConstructorCall(syntax, method.NameSpan) : null;
        _isInPrologue = _constructorCall is not null || Type.IsInitializedEarly;
        BoundBlockStatement body = method.Body is null ? new BoundBlockStatement(syntax, []) : BindBlock(method.Body);
        if (implicitCall is not null)
            body = new BoundBlockStatement(body.Syntax, body.Statements.Insert(Type.IsInitializedEarly ? body.Statements.Length : 0, implicitCall));

        return new BoundMethodBody(syntax, method, body);
    }

    // All other constructors of a record lead to the canonical one
    private void CheckRecordConstructor(SourceMethodSymbol constructor)
    {
        bool isCanonical = Type.CanonicalConstructor == constructor;
        if (isCanonical && _constructorCall is not null && (constructor.AssignsComponents || GetCalledExpression() is not SuperExpressionSyntax))
            Report("CNJ_CTOR005", "The constructor for all components of a record cannot call another constructor.", _constructorCall.Span);
        else if (!isCanonical && GetCalledExpression() is not ThisExpressionSyntax)
            Report("CNJ_CTOR006", "Every other constructor of a record must call one of its constructors with 'this(...)'.", constructor.NameSpan);

        ExpressionSyntax? GetCalledExpression() => (_constructorCall as InvocationExpressionSyntax)?.Expression;
    }

    private void ReportEarlyUse(string name, TextSpan position)
        => Report("CNJ_CTOR003", _isInPrologue && _constructorCall is null
            ? $"'{name}' cannot be used until all fields have their values and 'super()' has run."
            : $"'{name}' cannot be used before the constructor call.", position);

    private static InvocationExpressionSyntax? GetConstructorCall(StatementSyntax statement)
        => statement is ExpressionStatementSyntax expression && expression.Expression is InvocationExpressionSyntax invocation &&
            invocation.Expression is ThisExpressionSyntax or SuperExpressionSyntax ? invocation : null;

    // Variables

    private Symbol? LookupVariable(string name)
    {
        for (int i = _variables.Count - 1; i >= 0; i--)
        {
            if (_variables[i].Name == name)
                return _variables[i];
        }

        return null;
    }

    private void DeclareVariable(LocalVariableSymbol variable, SyntaxToken identifier)
    {
        if (Recorder is not null)
            Recorder.DeclaredSymbols[variable.Syntax] = variable;
        // '_' declares a variable without a name
        if (identifier.Kind == SyntaxKind.UnderscoreKeyword || variable.Name.Length == 0)
            return;
        if (LookupVariable(variable.Name) is not null)
            Report("CNJ_LOCAL001", $"The variable '{variable.Name}' is already declared in this method.", identifier.Span);

        _variables.Add(variable);
    }

    // Conversions

    ///<summary>Binds an expression and converts it to the type that its context needs</summary>
    private BoundExpression BindConverted(ExpressionSyntax syntax, TypeSymbol target)
        => Convert(BindValue(syntax, TypeFacts.IsError(target) ? null : target), target);

    private BoundExpression BindInitializerValue(ExpressionSyntax syntax, TypeSymbol target)
        => syntax is ArrayInitializerExpressionSyntax initializer ? BindArrayInitializer(initializer, target) : BindConverted(syntax, target);

    private BoundExpression BindCondition(ExpressionSyntax syntax) => BindConverted(syntax, KnownTypes.Boolean);

    private BoundExpression Convert(BoundExpression expression, TypeSymbol target, ConversionContext context = ConversionContext.Assignment)
    {
        if (expression.HasErrors || TypeFacts.IsError(target))
            return expression is BoundUnboundFunction ? Bad(expression.Syntax) : expression;
        if (expression is BoundUnboundFunction function)
        {
            expression = BindFunction(function, target);
            if (expression.HasErrors)
                return expression;
        }

        Conversion conversion = Conversions.Classify(expression, target, context);
        if (!conversion.Exists)
        {
            ReportNoConversion(expression.Type, target, expression.Syntax.Span);
            return new BoundBadExpression(expression.Syntax);
        }

        BoundExpression converted = ApplyConversion(expression, conversion, target, isExplicit: false);
        if (Recorder is not null)
            Recorder.ConvertedExpressions[expression.Syntax] = converted;

        return converted;
    }

    private void ReportNoConversion(TypeSymbol source, TypeSymbol target, TextSpan position)
    {
        if (TypeFacts.IsNumeric(source) && TypeFacts.IsNumeric(target))
            Report("CNJ_CONV002", $"The conversion from '{TypeFacts.Display(source)}' to '{TypeFacts.Display(target)}' can lose information, a cast is needed.", position);
        else
            Report("CNJ_CONV001", $"'{TypeFacts.Display(source)}' cannot be converted to '{TypeFacts.Display(target)}'.", position);
    }

    private static BoundExpression ApplyConversion(BoundExpression expression, Conversion conversion, TypeSymbol target, bool isExplicit)
    {
        if (conversion.FirstKind != ConversionKind.None)
            expression = ApplyStep(expression, conversion.FirstKind, conversion.IntermediateType!, isExplicit);

        return ApplyStep(expression, conversion.Kind, target, isExplicit);
    }

    private static BoundExpression ApplyStep(BoundExpression expression, ConversionKind kind, TypeSymbol target, bool isExplicit)
    {
        if (kind == ConversionKind.Identity)
            return expression;

        Optional<object> constant = kind is ConversionKind.WideningPrimitive or ConversionKind.NarrowingPrimitive or ConversionKind.ConstantNarrowing
            ? ConstantFolder.Convert(expression.ConstantValueOpt, target)
            : default;
        return new BoundConversionExpression(expression.Syntax, expression, kind, target, isExplicit, constant);
    }

    private BoundBadExpression Bad(SyntaxNode syntax) => new(syntax);

    private BoundBadExpression BadUnsupported(SyntaxNode syntax, string feature)
    {
        ReportUnsupported(feature, syntax.Span);
        return new BoundBadExpression(syntax);
    }

    private T Record<T>(SyntaxNode syntax, T node) where T : BoundNode
    {
        if (Recorder is not null)
            Recorder.BoundNodes[syntax] = node;

        return node;
    }
}
