using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    // Holds what a lambda expression captures, which its body can still add to while it is bound
    private sealed class LambdaContext(ClassSymbol closure, SyntaxKind captureDefault, State state)
    {
        public ClassContext Class { get; } = new(closure);
        public ClassSymbol Closure => Class.Symbol;

        /// <summary>Gets '&amp;' or '=', or None when only what is listed is captured</summary>
        public SyntaxKind CaptureDefault { get; } = captureDefault;

        /// <summary>Gets what surrounds the expression, where the captured values come from</summary>
        public State State { get; } = state;
        public Dictionary<TypedSymbol, FieldSymbol> Fields { get; } = [];

        /// <summary>Gets the field with the captured 'this', or with a copy of its object</summary>
        public FieldSymbol? ThisField { get; set; }
        public ImmutableArray<BoundAggregateElement>.Builder Values { get; } = ImmutableArray.CreateBuilder<BoundAggregateElement>();
        public bool IsClosed { get; set; }

        /// <summary>Tells that copying something the body captures can throw</summary>
        public bool CanThrow { get; set; }

        /// <summary>Gets the conversions made so far for the functions of a generic lambda</summary>
        public Dictionary<FunctionSymbol, FunctionSymbol> Conversions { get; } = [];
        public bool IsCaptureless => CaptureDefault == SyntaxKind.None && Values.Count == 0;
    }

    private readonly Dictionary<FunctionSymbol, LambdaContext> _lambdas = [];
    private readonly Dictionary<Symbol, int> _closureCounts = [];

    private LambdaContext? FindLambda(FunctionSymbol function) => _lambdas.GetValueOrDefault(function.PrimaryTemplate ?? function);

    private BoundExpression BindLambda(LambdaExpressionSyntax syntax)
    {
        if (_isPattern)
            return new BoundErrorExpression(syntax);

        State state = SaveState();
        _class = null;
        _queue = null;

        FunctionDefinitionSyntax definition = MakeCallOperator(syntax);
        ImmutableArray<TemplateParameterSymbol> templateParameters = syntax.TemplateParameters is null ? [] : BindTemplateParameters(syntax.TemplateParameters);
        templateParameters = AddPlaceholders(templateParameters, syntax.ParameterList);

        Symbol container = _function?.Function ?? GetOwner(_scope);
        _closureCounts.TryGetValue(container, out int ordinal);
        _closureCounts[container] = ordinal + 1;
        var closure = new ClassSymbol(string.Empty, ClassKind.Class, container, _scope)
        {
            DeclaringSyntax = syntax,
            IsBeingDefined = true,
            ClosureOrdinal = ordinal,
        };

        // The body of a generic lambda is bound after the pack around it has moved on
        PackExpansion? expansion = _expansion;
        if (!templateParameters.IsEmpty && expansion is not null)
            expansion = new PackExpansion { Index = expansion.Index };
        var lambda = new LambdaContext(closure, syntax.CaptureDefaultToken?.Kind ?? SyntaxKind.None, SaveState() with { Expansion = expansion });
        var scope = new Scope(ScopeKind.Block, _scope);
        int errorCount = _diagnostics.Count;
        foreach (LambdaCaptureSyntax capture in syntax.Captures)
            BindCapture(lambda, scope, capture);
        if (_expansion is not null && !ReferenceEquals(_expansion, expansion))
        {
            // A pack that only the body names still has to be found now
            if (_expansion.Count is null && syntax.BodyNames.SelectMany(name => NameLookup.Lookup(_scope, name)).FirstOrDefault(static symbol => symbol is ParameterPackSymbol) is ParameterPackSymbol pack)
                SelectElement(null, pack);
            expansion!.Count = _expansion.Count;
            _expansion = expansion;
        }

        _scope = scope;

        Scope? parameterScope = null;
        FunctionSymbol? function = templateParameters.IsEmpty
            ? DeclareCallOperator(definition, closure, out parameterScope)
            : DeclareCallTemplate(syntax, definition, closure, templateParameters);
        if (function is null)
        {
            RestoreState(state);
            if (_diagnostics.Count == errorCount)
                Report(syntax, "The parameters of the lambda are not valid.");
            return new BoundErrorExpression(syntax);
        }

        function.Accessibility = Accessibility.Public;
        function.IsInline = true;
        function.IsConstexpr = true;
        closure.CallOperator = function;
        closure.Scope.Declare(function);
        lambda.Class.Functions.Add(function);
        _lambdas.Add(function, lambda);
        _data.Declarations[syntax] = closure;
        if (function.IsStatic && (syntax.CaptureDefaultToken is not null || !syntax.Captures.IsEmpty))
            Report(syntax, "A static lambda cannot capture anything.");

        if (function.IsTemplate)
        {
            if (lambda.CaptureDefault != SyntaxKind.None)
                CaptureNames(lambda, syntax);
        }
        else
        {
            function.IsDefined = true;
            BindFunctionBody((BlockFunctionBodySyntax)definition.Body, definition, function, parameterScope!);
            if (lambda.IsCaptureless && !function.IsConsteval && !function.HasExplicitObject)
                closure.Conversions = [MakePointerConversion(closure, function)];
        }

        lambda.IsClosed = true;
        CompleteClass(lambda.Class);
        closure.IsAggregate = false;
        if (!lambda.IsCaptureless)
        {
            foreach (FunctionSymbol special in closure.Constructors.Concat(closure.Scope.LookupLocal("operator=").OfType<FunctionSymbol>()))
                special.IsDeleted |= special.SpecialMember is SpecialMember.DefaultConstructor or SpecialMember.CopyAssignment or SpecialMember.MoveAssignment;
        }

        RestoreState(state);
        _canThrow |= lambda.CanThrow;
        return MakeAggregate(syntax, new QualifiedType(closure), lambda.Values.ToImmutable(), null);
    }

    private static Symbol GetOwner(Scope scope)
    {
        while (scope.Owner is null)
            scope = scope.Parent!;
        return scope.Owner;
    }

    // The call operator

    /// <summary>Writes the function a lambda expression stands for as if the program had declared it</summary>
    private static FunctionDefinitionSyntax MakeCallOperator(LambdaExpressionSyntax syntax)
    {
        ImmutableArray<SpecifierSyntax> specifiers = [
            new KeywordSpecifierSyntax(MakeToken(SyntaxKind.AutoKeyword, "auto")),
            .. syntax.Specifiers.Where(static token => token.Kind != SyntaxKind.MutableKeyword).Select(static token => new KeywordSpecifierSyntax(token))];
        bool isConst = !syntax.Specifiers.Any(static token => token.Kind is SyntaxKind.MutableKeyword or SyntaxKind.StaticKeyword)
            && syntax.ParameterList?.Parameters.Any(static parameter => parameter.ThisKeyword is not null) != true;
        SyntaxToken open = MakeToken(SyntaxKind.OpenParenToken, "("), close = MakeToken(SyntaxKind.CloseParenToken, ")");
        var name = new OperatorNameSyntax(MakeToken(SyntaxKind.OperatorKeyword, "operator"), [open, close]);
        var declarator = new FunctionDeclaratorSyntax(
            new NameDeclaratorSyntax(name, []),
            syntax.ParameterList ?? new ParameterListSyntax(open, [], null, close),
            isConst ? [MakeToken(SyntaxKind.ConstKeyword, "const")] : [],
            syntax.ExceptionSpecifier,
            syntax.TypeAttributes,
            syntax.ArrowToken,
            syntax.ReturnType);
        return new FunctionDefinitionSyntax(
            specifiers,
            new InitDeclaratorSyntax(declarator, syntax.RequiresClause, [], null, syntax.Attributes, null, null, null),
            new BlockFunctionBodySyntax(null, null, syntax.Body, []));

        SyntaxToken MakeToken(SyntaxKind kind, string text) => new(kind, syntax.OpenBracketToken.Span, text, null, [], []);
    }

    private FunctionSymbol? DeclareCallOperator(FunctionDefinitionSyntax syntax, ClassSymbol closure, out Scope? parameterScope)
    {
        SpecifierInfo specifiers = BindSpecifiers(syntax.Specifiers);
        DeclaratorInfo info = BindDeclarator(syntax.Declarator.Declarator, specifiers);
        parameterScope = info.ParameterScope;
        if (info.HasErrors || CreateFunction(syntax.Declarator, specifiers, info, isDefinition: true, closure.Scope) is not FunctionSymbol function)
            return null;

        CheckDefaultArguments(syntax, function);
        if (syntax.Declarator.RequiresClause is RequiresClauseSyntax clause && !BindConstraint(parameterScope!, () => IsConstraintSatisfied(clause.Constraint)))
        {
            Report(clause, "The constraint of the lambda is not satisfied.");
            return null;
        }

        return function;
    }

    private FunctionSymbol? DeclareCallTemplate(LambdaExpressionSyntax syntax, FunctionDefinitionSyntax function, ClassSymbol closure, ImmutableArray<TemplateParameterSymbol> parameters)
    {
        TemplateDeclarationSyntax? declaration = syntax.TemplateParameters is null ? null : new TemplateDeclarationSyntax(syntax.OpenBracketToken, syntax.TemplateParameters, syntax.TemplateRequiresClause, function);
        var definition = new TemplateDefinition(parameters, declaration, function, _scope);
        if (BindTemplatePattern(definition, function.Declarator) is not (SpecifierInfo specifiers, DeclaratorInfo info))
            return null;

        FunctionSymbol? template = CreateFunction(function.Declarator, specifiers, info, isDefinition: true, closure.Scope);
        if (template is not null)
            template.Template = new FunctionTemplate(definition);
        return template;
    }

    /// <summary>Makes the function that turns a lambda without captures into a pointer</summary>
    private FunctionSymbol MakePointerConversion(ClassSymbol closure, FunctionSymbol function)
    {
        FunctionTypeSymbol type = function.FunctionType;
        QualifiedType pointer = _types.PointerTo(new QualifiedType(_types.Function(type.ReturnType, type.ParameterTypes, type.IsVariadic, isNoexcept: type.IsNoexcept)));
        var conversion = new FunctionSymbol($"operator {pointer}", _types.Function(pointer, [], qualifiers: TypeQualifiers.Const, isNoexcept: true), [], FunctionKind.Conversion)
        {
            DeclaringSyntax = closure.DeclaringSyntax,
            ContainingSymbol = closure,
            Accessibility = Accessibility.Public,
            IsImplicit = true,
            IsConstexpr = true,
            IsDefined = true,
        };
        conversion.PendingBody = () => DefineImplicit(conversion, static (_, _) => [], (syntax, _) =>
        {
            BoundExpression target = MakeFunctionExpression(null, function.IsStatic ? function : MakeInvoker(closure, function));
            return [new BoundReturnStatement(null, target.HasErrors ? target : new BoundUnaryExpression(null, UnaryOperatorKind.AddressOf, target, pointer))];
        });
        return conversion;
    }

    // The body needs no object, so a static function can share it with the call operator
    private FunctionSymbol MakeInvoker(ClassSymbol closure, FunctionSymbol function)
    {
        DefinePending(function);
        FunctionTypeSymbol type = function.FunctionType;
        var invoker = new FunctionSymbol("_FUN", _types.Function(type.ReturnType, type.ParameterTypes, type.IsVariadic, isNoexcept: type.IsNoexcept), function.Parameters, FunctionKind.Ordinary)
        {
            DeclaringSyntax = closure.DeclaringSyntax,
            ContainingSymbol = closure,
            Accessibility = Accessibility.Public,
            IsStatic = true,
            IsImplicit = true,
            IsConstexpr = true,
            IsDefined = true,
        };
        if (_bodies.TryGetValue(function, out BoundFunctionDefinition? definition))
            AddFunction(new BoundFunctionDefinition(definition.Syntax, invoker, [], definition.Body));
        return invoker;
    }

    /// <summary>Finds the conversion a generic lambda without captures has to a pointer to a function</summary>
    private FunctionSymbol? FindPointerConversion(ClassSymbol closure, QualifiedType to)
    {
        if (closure.CallOperator is not FunctionSymbol template || !template.IsTemplate || !_lambdas[template].IsCaptureless || template.IsConsteval || template.HasExplicitObject)
            return null;

        TypeSymbol target = (to.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? to.Type;
        if ((target as PointerTypeSymbol)?.PointeeType.Type is not FunctionTypeSymbol type)
            return null;

        FunctionTypeSymbol wanted = _types.Function(type.ReturnType, type.ParameterTypes, type.IsVariadic, template.FunctionType.Qualifiers, isNoexcept: type.IsNoexcept);
        if (DeduceFromType(template, [], wanted) is not FunctionSymbol function)
            return null;

        Dictionary<FunctionSymbol, FunctionSymbol> conversions = _lambdas[template].Conversions;
        if (!conversions.TryGetValue(function, out FunctionSymbol? conversion))
            conversions.Add(function, conversion = MakePointerConversion(closure, function));
        return conversion;
    }

    // Captures

    private static bool IsConstant(VariableSymbol variable) => !variable.IsInitCapture && (variable.ConstantValue is not null || variable.IsConstexpr);

    /// <summary>Tests for something other functions can reach only through a capture</summary>
    private static bool IsLocal(TypedSymbol symbol) => symbol switch
    {
        StructuredBindingSymbol binding => IsLocal(binding.Variable),
        VariableSymbol variable => variable.IsInitCapture || (variable.IsAutomatic && !IsConstant(variable)),
        ParameterSymbol => true,
        _ => false,
    };

    private bool IsOuterLocal(TypedSymbol symbol) => IsLocal(symbol) && symbol switch
    {
        StructuredBindingSymbol binding => IsOuterLocal(binding.Variable),
        VariableSymbol variable => variable.IsInitCapture || !ReferenceEquals(variable.ContainingFunction, _function?.Function),
        ParameterSymbol parameter => _function?.Function.Parameters.Contains(parameter) == false,
        _ => false,
    };

    private void BindCapture(LambdaContext lambda, Scope scope, LambdaCaptureSyntax syntax)
    {
        string name = syntax.NameToken.Text;
        bool isReference = syntax.OperatorToken?.Kind == SyntaxKind.AmpersandToken;
        if (syntax.NameToken.Kind == SyntaxKind.ThisKeyword)
        {
            if (_thisType is null)
                Report(syntax, "'this' is only known in non-static member functions.");
            else if (lambda.ThisField is not null)
                Report(syntax, "'this' is captured more than once.");
            else
                AddThisCapture(lambda, syntax, isCopy: syntax.OperatorToken is not null);
            return;
        }

        if (syntax.Initializer is not null)
        {
            if (syntax.LeadingEllipsisToken is null)
            {
                scope.Declare(DeclareCapture(BindInitCapture(syntax, isReference)));
                return;
            }

            ImmutableArray<(QualifiedType, BoundExpression)?> values = ExpandPack(syntax, () => BindInitCapture(syntax, isReference), out _);
            scope.Declare(new ParameterPackSymbol(name, [.. values.Select(DeclareCapture)]));
            return;
        }

        ImmutableArray<Symbol> symbols = NameLookup.Lookup(_scope, name);
        if (symbols is [ParameterPackSymbol pack])
            symbols = syntax.EllipsisToken is null ? [SelectElement(null, pack)] : pack.Elements;
        else if (symbols.IsEmpty)
            Report(syntax, $"'{name}' is not declared.");

        foreach (Symbol symbol in symbols)
        {
            bool isLocal = symbol is TypedSymbol typed && (IsLocal(typed) || ((symbol as StructuredBindingSymbol)?.Variable ?? symbol) is VariableSymbol variable && variable.IsAutomatic);
            if (symbol is ErrorSymbol)
                continue;
            if (!isLocal)
                Report(syntax, $"'{name}' is not a local variable, so it cannot be captured.");
            else if (lambda.Fields.ContainsKey((TypedSymbol)symbol))
                Report(syntax, $"'{name}' is captured more than once.");
            else
                AddCapture(lambda, syntax, (TypedSymbol)symbol, isReference);
        }

        Symbol DeclareCapture((QualifiedType Type, BoundExpression Value)? bound)
        {
            if (bound is not (QualifiedType type, BoundExpression value))
                return new ErrorSymbol(name);

            var variable = new VariableSymbol(name, type)
            {
                DeclaringSyntax = syntax,
                ContainingSymbol = lambda.Closure.ContainingSymbol,
                IsInitCapture = true,
                IsDefined = true,
            };
            lambda.Fields.Add(variable, AddField(lambda, syntax, name, type, value));
            _data.Declarations[syntax] = variable;
            return variable;
        }
    }

    private (QualifiedType Type, BoundExpression Value)? BindInitCapture(LambdaCaptureSyntax syntax, bool isReference)
    {
        var type = new QualifiedType(PlaceholderTypeSymbol.Auto);
        if (isReference)
            type = _types.ReferenceTo(type, isRValue: false);
        ImmutableArray<BoundExpression> values = BindInitializerValues(syntax.Initializer);
        if (DeduceVariableType(syntax, syntax.Initializer, type, ref values) is not QualifiedType deduced)
            return null;
        return (deduced, Initialize(deduced, values[0], syntax));
    }

    /// <summary>Captures everything the body of a generic lambda names, as its uses are bound only when the lambda already has its final size</summary>
    private void CaptureNames(LambdaContext lambda, LambdaExpressionSyntax syntax)
    {
        foreach (string name in syntax.BodyNames)
        {
            bool isThis = name == "this";
            ImmutableArray<Symbol> symbols = isThis ? [] : NameLookup.Lookup(_scope, name);
            if (isThis || symbols.Any(static symbol => symbol is FieldSymbol || (symbol is FunctionSymbol function && (function.HasThis || function.HasExplicitObject))))
            {
                if (_thisType is not null && lambda.ThisField is null)
                    AddThisCapture(lambda, syntax, isCopy: false);
                continue;
            }

            foreach (Symbol symbol in symbols is [ParameterPackSymbol pack] ? pack.Elements : symbols)
            {
                // What cannot be captured is reported only if the body turns out to use it
                if (symbol is TypedSymbol local && IsLocal(local) && !lambda.Fields.ContainsKey(local) && !ContainsPlaceholder(local.Type))
                    Try(() => AddCapture(lambda, syntax, local, lambda.CaptureDefault == SyntaxKind.AmpersandToken), out _);
            }
        }
    }

    private FieldSymbol AddField(LambdaContext lambda, SyntaxNode? syntax, string name, QualifiedType type, BoundExpression value)
    {
        // The elements of a pack share their name, which the fields of one class must not
        int ordinal = lambda.Class.Fields.Count;
        var field = new FieldSymbol(lambda.Class.Fields.Exists(other => other.Name == name) ? $"{name}.{ordinal}" : name, type, ordinal)
        {
            DeclaringSyntax = syntax,
            ContainingSymbol = lambda.Closure,
            Accessibility = Accessibility.Public,
        };
        lambda.Class.Fields.Add(field);
        lambda.Values.Add(new BoundAggregateElement(field, 0, value));
        return field;
    }

    /// <summary>Captures a variable in the context of the lambda expression, and gives null when it cannot be copied</summary>
    private FieldSymbol? AddCapture(LambdaContext lambda, SyntaxNode? syntax, TypedSymbol symbol, bool isReference)
        => BindOutside(lambda, () =>
        {
            BoundExpression source = symbol is StructuredBindingSymbol binding ? MakeBindingExpression(syntax, binding) : MakeVariableExpression(syntax, symbol);
            QualifiedType type = (symbol.Type.Type as ReferenceTypeSymbol)?.ReferredType ?? symbol.Type;
            if (isReference || type.Type.IsFunction)
                type = _types.ReferenceTo(type, isRValue: false);
            if (source.HasErrors || !type.Type.IsReference && !RequireComplete(syntax, type))
                return null;

            BoundExpression value = type.Type is ArrayTypeSymbol array ? CopyArray(array, source, SpecialMember.CopyConstructor, type) : DirectInitialize(type, [source], syntax);
            if (value.HasErrors)
                return null;

            FieldSymbol field = AddField(lambda, syntax, symbol.Name, type, value);
            lambda.Fields.Add(symbol, field);
            return field;
        });

    private FieldSymbol? AddThisCapture(LambdaContext lambda, SyntaxNode? syntax, bool isCopy)
        => BindOutside(lambda, () =>
        {
            BoundExpression source = MakeThisObject(syntax)!;
            if (source.HasErrors)
                return null;

            BoundExpression value = isCopy ? DirectInitialize(source.Type, [source], syntax) : AddressOfThis(syntax, source);
            return value.HasErrors ? null : lambda.ThisField = AddField(lambda, syntax, "this", value.Type, value);
        });

    private T BindOutside<T>(LambdaContext lambda, Func<T> bind)
    {
        State state = SaveState();
        bool canThrow = _canThrow;
        _canThrow = false;
        RestoreState(lambda.State);
        T result = bind();
        RestoreState(state);
        lambda.CanThrow |= _canThrow;
        _canThrow = canThrow;
        return result;
    }

    /// <summary>Gets a variable of a function around the lambda whose body is bound</summary>
    private BoundExpression MakeCapture(SyntaxNode? syntax, TypedSymbol symbol)
    {
        if (_function?.Lambda is not LambdaContext lambda)
            return Error(syntax, $"'{symbol.Name}' belongs to the function around this one.");

        if (!lambda.Fields.TryGetValue(symbol, out FieldSymbol? field))
        {
            if (lambda.IsClosed || lambda.CaptureDefault == SyntaxKind.None)
                return Error(syntax, $"The lambda does not capture '{symbol.Name}'.");
            field = AddCapture(lambda, syntax, symbol, lambda.CaptureDefault == SyntaxKind.AmpersandToken);
        }

        return field is null ? new BoundErrorExpression(syntax) : MakeFieldAccess(syntax, MakeClosureObject(syntax, lambda), field);
    }

    private BoundExpression MakeCapturedThis(SyntaxNode? syntax, LambdaContext lambda)
    {
        if (lambda.ThisField is null)
        {
            if (lambda.IsClosed || lambda.CaptureDefault == SyntaxKind.None)
                return Error(syntax, "The lambda does not capture 'this'.");
            AddThisCapture(lambda, syntax, isCopy: false);
        }

        if (lambda.ThisField is not FieldSymbol field)
            return new BoundErrorExpression(syntax);

        BoundExpression access = MakeFieldAccess(syntax, MakeClosureObject(syntax, lambda), field);
        return field.Type.Type is PointerTypeSymbol pointer
            ? new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, ToRValue(access), pointer.PointeeType, ValueCategory.LValue)
            : access;
    }

    private BoundExpression MakeClosureObject(SyntaxNode? syntax, LambdaContext lambda)
    {
        FunctionSymbol function = _function!.Function;
        if (function.HasExplicitObject)
        {
            BoundExpression self = MakeVariableExpression(syntax, function.Parameters[0]);
            return self.Type.Type is ClassSymbol @class && @class.GetDistanceTo(lambda.Closure) >= 0
                ? ConvertToBase(syntax, self, lambda.Closure, isAccessChecked: false)
                : Error(syntax, $"An object of type '{self.Type}' does not have what the lambda captures.");
        }

        var type = new QualifiedType(lambda.Closure, function.FunctionType.Qualifiers);
        return new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, new BoundThis(syntax, _types.PointerTo(type)), type, ValueCategory.LValue);
    }
}
