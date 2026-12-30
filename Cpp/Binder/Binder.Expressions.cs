using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private BoundExpression BindExpression(ExpressionSyntax syntax)
    {
        BoundExpression expression = BindExpressionCore(syntax);
        _data.Expressions[syntax] = expression;
        return expression;
    }

    private BoundExpression BindExpressionCore(ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            case LiteralExpressionSyntax expression: return BindLiteral(expression);
            case StringLiteralExpressionSyntax expression: return BindStringLiteral(expression);
            case NameSyntax name: return BindName(name);
            case ParenthesizedExpressionSyntax expression: return BindExpression(expression.Expression);
            case UnaryExpressionSyntax expression: return BindUnaryExpression(expression);
            case PostfixUnaryExpressionSyntax expression: return BindIncrement(syntax, BindExpression(expression.Expression), expression.OperatorToken.Kind == SyntaxKind.MinusMinusToken, isPostfix: true);
            case BinaryExpressionSyntax expression: return BindBinaryExpression(expression);
            case AssignmentExpressionSyntax expression: return BindAssignmentExpression(expression);
            case ConditionalExpressionSyntax expression: return BindConditionalExpression(expression);
            case CastExpressionSyntax expression: return BindCast(syntax, CastKind.CStyle, BindTypeId(expression.Type), BindExpression(expression.Expression));
            case NamedCastExpressionSyntax expression: return BindNamedCast(expression);
            case CompoundLiteralExpressionSyntax expression: return BindListConstruction(syntax, BindTypeId(expression.Type), expression.List);
            case ConstructionExpressionSyntax expression: return BindConstructionExpression(expression);
            case CallExpressionSyntax expression: return BindCallExpression(expression);
            case ElementAccessExpressionSyntax expression: return BindElementAccess(expression);
            case MemberAccessExpressionSyntax expression: return BindMemberAccess(expression);
            case TypeQueryExpressionSyntax expression: return BindTypeQuery(expression);
            case OffsetofExpressionSyntax expression: return BindOffsetof(expression);
            case NewExpressionSyntax expression: return BindNew(expression);
            case DeleteExpressionSyntax expression: return BindDelete(expression);
            case ThrowExpressionSyntax expression: return BindThrow(expression);
            case InvalidExpressionSyntax: return new BoundErrorExpression(syntax);

            case ThisExpressionSyntax:
                BoundExpression? current = MakeThisObject(syntax);
                if (current is null)
                    return Error(syntax, "'this' is only known in non-static member functions.");
                return current.HasErrors ? current : AddressOfThis(syntax, current);

            case LambdaExpressionSyntax expression: return BindLambda(expression);

            case FoldExpressionSyntax expression: return BindFold(expression);
            case SizeofPackExpressionSyntax expression: return BindPackSize(expression);
            case RequiresExpressionSyntax expression: return BindRequires(expression);

            case PackExpansionSyntax:
                return Error(syntax, "A parameter pack cannot be expanded here.");

            case InitializerListSyntax:
                return Error(syntax, "A braced list is not allowed here.");

            case TypeIdSyntax:
                return Error(syntax, "Expected an expression instead of a type.");
        }

        ReportUnsupported(syntax, syntax switch
        {
            YieldExpressionSyntax => "Coroutines are",
            StatementExpressionSyntax => "Statement expressions are",
            LabelAddressExpressionSyntax => "Label addresses are",
            _ => "Expressions of this form are",
        });
        return new BoundErrorExpression(syntax);
    }

    private ImmutableArray<BoundExpression> BindArguments(ImmutableArray<ExpressionSyntax> syntax)
    {
        var arguments = ImmutableArray.CreateBuilder<BoundExpression>(syntax.Length);
        foreach (ExpressionSyntax argument in syntax)
        {
            if (argument is PackExpansionSyntax pack)
                arguments.AddRange(ExpandPack(pack, () => BindInitializerValue(pack.Pattern), out _));
            else
                arguments.Add(BindInitializerValue(argument));
        }

        return arguments.ToImmutable();
    }

    // Packs

    private BoundExpression BindPackSize(SizeofPackExpressionSyntax syntax)
    {
        if (_isPattern)
            return new BoundErrorExpression(syntax);

        string name = syntax.IdentifierToken.Text;
        return NameLookup.Lookup(_scope, name) is [ParameterPackSymbol pack]
            ? MakeInteger(syntax, _facts.SizeType, pack.Elements.Length)
            : Error(syntax, $"'{name}' is not a parameter pack.");
    }

    private BoundExpression BindFold(FoldExpressionSyntax syntax)
    {
        // The pack is on the side that has the dots next to it, and a second operand starts the chain from the other side
        SyntaxKind kind = (syntax.OperatorToken ?? syntax.SecondOperatorToken)!.Value.Kind;
        if (syntax.Left is ExpressionSyntax first && syntax.Right is ExpressionSyntax second)
        {
            bool isPackFirst = ContainsPack(first);
            return Fold(isPackFirst ? first : second, BindExpression(isPackFirst ? second : first), isLeft: !isPackFirst);
        }

        return Fold((syntax.Left ?? syntax.Right)!, null, isLeft: syntax.Left is null);

        BoundExpression Fold(ExpressionSyntax pattern, BoundExpression? start, bool isLeft)
        {
            ImmutableArray<BoundExpression> elements = ExpandPack(pattern, () => BindExpression(pattern), out bool isPattern);
            if (isPattern)
                return new BoundErrorExpression(syntax);
            if (elements.IsEmpty && start is null)
            {
                return kind switch
                {
                    SyntaxKind.AmpersandAmpersandToken => MakeInteger(syntax, TypeCatalog.Bool, 1),
                    SyntaxKind.PipePipeToken => MakeInteger(syntax, TypeCatalog.Bool, 0),
                    SyntaxKind.CommaToken => new BoundConversion(syntax, ConversionKind.ToVoid, MakeInteger(syntax, TypeCatalog.Int, 0), TypeCatalog.Void),
                    _ => Error(syntax, $"'{GetPunctuator(kind)}' has no value for an empty pack."),
                };
            }

            BoundExpression? result = start;
            foreach (BoundExpression element in isLeft ? elements : elements.Reverse())
                result = result is null ? element : isLeft ? Combine(result, element) : Combine(element, result);
            return result!;
        }

        BoundExpression Combine(BoundExpression left, BoundExpression right)
            => IsAssignment(kind) ? BindAssignmentOperator(syntax, kind, ResolveGroup(left), right) : BindBinary(syntax, kind, left, right);

        bool ContainsPack(ExpressionSyntax operand)
        {
            var expansion = new PackExpansion();
            PackExpansion? outer = _expansion;
            _expansion = expansion;
            Try(() => BindExpression(operand), out _);
            _expansion = outer;
            return expansion.Count is not null;
        }
    }

    private static bool IsAssignment(SyntaxKind kind) => kind is SyntaxKind.EqualsToken or SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken
        or SyntaxKind.StarEqualsToken or SyntaxKind.SlashEqualsToken or SyntaxKind.PercentEqualsToken or SyntaxKind.AmpersandEqualsToken
        or SyntaxKind.PipeEqualsToken or SyntaxKind.HatEqualsToken or SyntaxKind.LessThanLessThanEqualsToken or SyntaxKind.GreaterThanGreaterThanEqualsToken;

    // Literals

    private BoundExpression BindLiteral(LiteralExpressionSyntax syntax)
    {
        SyntaxToken token = syntax.LiteralToken;
        if (token.IsUserDefinedLiteral)
            return BindUserLiteral(syntax, token);

        return token.Kind switch
        {
            SyntaxKind.TrueKeyword => MakeInteger(syntax, TypeCatalog.Bool, 1),
            SyntaxKind.FalseKeyword => MakeInteger(syntax, TypeCatalog.Bool, 0),
            SyntaxKind.NullptrKeyword => MakeInteger(syntax, TypeCatalog.Builtin(BuiltinTypeKind.NullPointer), 0),
            SyntaxKind.NullKeyword => MakeInteger(syntax, _facts.DifferenceType, 0),
            SyntaxKind.IntegerLiteralToken => BindIntegerLiteral(syntax, token),
            SyntaxKind.FloatingLiteralToken => BindFloatingLiteral(syntax, token),
            SyntaxKind.CharacterLiteralToken => MakeCharacter(BuiltinTypeKind.Char),
            SyntaxKind.MulticharacterLiteralToken => MakeCharacter(BuiltinTypeKind.Int),
            SyntaxKind.WideCharacterLiteralToken => MakeCharacter(BuiltinTypeKind.WideChar),
            SyntaxKind.Utf8CharacterLiteralToken => MakeCharacter(BuiltinTypeKind.Char8),
            SyntaxKind.Utf16CharacterLiteralToken => MakeCharacter(BuiltinTypeKind.Char16),
            SyntaxKind.Utf32CharacterLiteralToken => MakeCharacter(BuiltinTypeKind.Char32),
            _ => new BoundErrorExpression(syntax),
        };

        BoundExpression MakeCharacter(BuiltinTypeKind kind)
        {
            QualifiedType type = TypeCatalog.Builtin(kind);
            return token.Value is int value ? MakeInteger(syntax, type, _facts.Truncate(value, type.Type)) : new BoundErrorExpression(syntax);
        }
    }

    /// <summary>Calls the function that gives a literal with a suffix of its own its value</summary>
    private BoundExpression BindUserLiteral(LiteralExpressionSyntax syntax, SyntaxToken token)
    {
        string name = GetLiteralOperatorName(token.Suffix.ToString());
        ImmutableArray<FunctionSymbol> functions = [.. NameLookup.Lookup(_scope, name).OfType<FunctionSymbol>()];
        BoundExpression value = token.Kind switch
        {
            SyntaxKind.IntegerLiteralToken => token.Value is ulong number ? MakeInteger(syntax, TypeCatalog.Builtin(BuiltinTypeKind.UnsignedLongLong), number) : new BoundErrorExpression(syntax),
            SyntaxKind.FloatingLiteralToken => token.Value is string digits && C.SyntaxFacts.TryParseFloatingLiteral(digits, isFloat: false) is double number
                ? new BoundLiteral(syntax, TypeCatalog.Builtin(BuiltinTypeKind.LongDouble), ConstantValue.FromFloating(number))
                : new BoundErrorExpression(syntax),
            _ => MakeInteger(syntax, TypeCatalog.Builtin(token.Kind switch
            {
                SyntaxKind.WideCharacterLiteralToken => BuiltinTypeKind.WideChar,
                SyntaxKind.Utf8CharacterLiteralToken => BuiltinTypeKind.Char8,
                SyntaxKind.Utf16CharacterLiteralToken => BuiltinTypeKind.Char16,
                SyntaxKind.Utf32CharacterLiteralToken => BuiltinTypeKind.Char32,
                _ => BuiltinTypeKind.Char,
            }), token.Value is int character ? character : 0),
        };
        return BindOverloadedCall(syntax, name, functions, null, [value]);
    }

    private static BoundLiteral MakeInteger(SyntaxNode? syntax, QualifiedType type, Int128 value) => new(syntax, type, ConstantValue.FromInteger(value));

    private BoundExpression BindIntegerLiteral(SyntaxNode syntax, SyntaxToken token)
    {
        if (token.Value is not ulong value)
            return new BoundErrorExpression(syntax);

        int longCount = 0;
        bool isUnsigned = false, isSize = false;
        foreach (char ch in token.Suffix)
        {
            switch (ch)
            {
                case 'u' or 'U': isUnsigned = true; break;
                case 'l' or 'L': longCount++; break;
                case 'z' or 'Z': isSize = true; break;
                default:
                    ReportUnsupported(syntax, $"The suffix '{token.Suffix}' is");
                    return new BoundErrorExpression(syntax);
            }
        }

        BuiltinTypeKind first = isSize ? _facts.SizeTypeKind - 1 : longCount switch
        {
            0 => BuiltinTypeKind.Int,
            1 => BuiltinTypeKind.Long,
            _ => BuiltinTypeKind.LongLong,
        };

        // Only literals that are not decimal turn unsigned by themselves
        bool canBeUnsigned = isUnsigned || token.Text[0] == '0';
        for (BuiltinTypeKind kind = first; kind <= BuiltinTypeKind.UnsignedInt128; kind++)
        {
            QualifiedType type = TypeCatalog.Builtin(kind);
            bool isUnsignedKind = !_facts.IsSigned(type.Type);
            if ((isUnsignedKind ? canBeUnsigned : !isUnsigned) && _facts.CanRepresent(type.Type, value))
                return MakeInteger(syntax, type, value);
        }

        return Error(syntax, "The number is too large.");
    }

    private BoundExpression BindFloatingLiteral(SyntaxNode syntax, SyntaxToken token)
    {
        if (token.Value is not string digits || C.SyntaxFacts.TryParseFloatingLiteral(digits, isFloat: token.Suffix is "f" or "F") is not double value)
            return new BoundErrorExpression(syntax);

        BuiltinTypeKind kind;
        switch (token.Suffix)
        {
            case "": kind = BuiltinTypeKind.Double; break;
            case "f" or "F": kind = BuiltinTypeKind.Float; break;
            case "l" or "L": kind = BuiltinTypeKind.LongDouble; break;
            default:
                ReportUnsupported(syntax, $"The suffix '{token.Suffix}' is");
                return new BoundErrorExpression(syntax);
        }

        QualifiedType type = TypeCatalog.Builtin(kind);
        return new BoundLiteral(syntax, type, ConstantValue.FromFloating(Round(value, type.Type)));
    }

    private static string GetStringValue(ImmutableArray<SyntaxToken> tokens) => string.Concat(tokens.Select(static token => token.Value as string));

    private BoundExpression BindStringLiteral(StringLiteralExpressionSyntax syntax)
    {
        SyntaxKind kind = SyntaxKind.StringLiteralToken;
        SyntaxToken? userLiteral = null;
        foreach (SyntaxToken token in syntax.LiteralTokens)
        {
            if (token.IsUserDefinedLiteral)
                userLiteral = token;
            if (token.Kind == kind || token.Kind == SyntaxKind.StringLiteralToken)
                continue;
            if (kind != SyntaxKind.StringLiteralToken)
                return Error(syntax, "Adjacent string literals have different encodings.");
            kind = token.Kind;
        }

        BuiltinTypeKind element = kind switch
        {
            SyntaxKind.WideStringLiteralToken => BuiltinTypeKind.WideChar,
            SyntaxKind.Utf8StringLiteralToken => BuiltinTypeKind.Char8,
            SyntaxKind.Utf16StringLiteralToken => BuiltinTypeKind.Char16,
            SyntaxKind.Utf32StringLiteralToken => BuiltinTypeKind.Char32,
            _ => BuiltinTypeKind.Char,
        };

        var text = new StringBuilder();
        bool isNarrow = element is BuiltinTypeKind.Char or BuiltinTypeKind.Char8;
        foreach (SyntaxToken token in syntax.LiteralTokens)
        {
            string part = token.Value as string ?? string.Empty;
            text.Append(!isNarrow && token.Kind == SyntaxKind.StringLiteralToken ? C.NarrowStringEncoding.ToWide(part) : part);
        }

        BoundStringLiteral literal = MakeString(syntax, element, text.ToString());
        if (userLiteral is null)
            return literal;

        string name = GetLiteralOperatorName(userLiteral.Value.Suffix.ToString());
        long length = ((ArrayTypeSymbol)literal.Type.Type).Length!.Value - 1;
        return BindOverloadedCall(syntax, name, [.. NameLookup.Lookup(_scope, name).OfType<FunctionSymbol>()], null, [literal, MakeInteger(syntax, _facts.SizeType, length)]);
    }

    private BoundStringLiteral MakeString(SyntaxNode? syntax, BuiltinTypeKind element, string text)
    {
        QualifiedType type = TypeCatalog.Builtin(element, TypeQualifiers.Const);
        long length = _facts.SizeOf(type.Type) switch
        {
            1 => C.NarrowStringEncoding.GetByteCount(text),
            2 => text.Length,
            _ => text.Length - Enumerable.Range(0, Math.Max(text.Length - 1, 0)).Count(i => char.IsSurrogatePair(text[i], text[i + 1])),
        };
        return new BoundStringLiteral(syntax, _types.ArrayOf(type, length + 1), text);
    }

    // Names

    private BoundExpression BindName(NameSyntax syntax) => BindName(syntax, LookupName(syntax));

    private BoundExpression BindName(NameSyntax syntax, in NameResult result)
    {
        if (result.HasErrors)
            return new BoundErrorExpression(syntax);

        if (result.Symbols.IsEmpty)
        {
            if (_function is not null && !result.IsQualified && result.Name is "__func__" or "__FUNCTION__" or "__PRETTY_FUNCTION__")
                return MakeString(syntax, BuiltinTypeKind.Char, result.Name == "__PRETTY_FUNCTION__" ? _function!.Function.ToDisplayString() : _function!.Function.Name);

            ReportUnknownName(syntax, result);
            return new BoundErrorExpression(syntax);
        }

        return BindSymbols(syntax, result.Name, result.Symbols, null, result.NamingClass, result.IsQualified, result.Arguments);
    }

    /// <summary>Binds what lookup found, for a member of the given object or, without one, of the object 'this' points to</summary>
    private BoundExpression BindSymbols(
        SyntaxNode syntax,
        string name,
        ImmutableArray<Symbol> symbols,
        BoundExpression? receiver,
        ClassSymbol? namingClass,
        bool isQualified,
        ImmutableArray<TemplateArgument> arguments = default)
    {
        if (symbols.Any(static symbol => symbol is ErrorSymbol))
            return new BoundErrorExpression(syntax);

        if (symbols.All(static symbol => symbol is FunctionSymbol))
        {
            ImmutableArray<FunctionSymbol> functions = [.. symbols.Cast<FunctionSymbol>()];
            if (receiver is null && functions.FirstOrDefault(static function => function.HasThis || function.HasExplicitObject) is FunctionSymbol member
                && _thisType?.Type is ClassSymbol current && current.GetDistanceTo(member.ContainingClass!) >= 0)
            {
                receiver = MakeThisObject(syntax);
            }

            return new BoundOverloadGroup(syntax, name, functions, receiver, isQualified) { NamingClass = namingClass, TemplateArguments = arguments };
        }

        if (symbols.Length > 1)
            return Error(syntax, $"'{name}' is ambiguous.");

        Symbol symbol = symbols[0];
        _data.References[syntax] = symbol;
        CheckAccess(syntax, symbol, namingClass, receiver?.Type.Type as ClassSymbol);
        switch (symbol)
        {
            case FieldSymbol field:
                receiver ??= MakeThisObject(syntax);
                if (receiver?.HasErrors == true)
                    return new BoundErrorExpression(syntax);
                ClassSymbol owner = GetNamedOwner(field);
                if (receiver?.Type.Type is ClassSymbol source && source.GetDistanceTo(owner) >= 0)
                    return MakeFieldAccess(syntax, isQualified ? NarrowToNamed(syntax, receiver, namingClass) : receiver, field);

                // An operand that is not evaluated can name a member without an object
                return _isUnevaluated
                    ? new BoundSymbolExpression(syntax, field, GetResult(field.Type).Type, ValueCategory.LValue)
                    : Error(syntax, $"'{field}' needs an object to be a member of.");

            case VariableSymbol or EnumConstantSymbol:
                BoundExpression value = MakeVariableExpression(syntax, (TypedSymbol)symbol);
                return receiver is null ? value : MakeSequence(syntax, receiver, value);

            case ParameterSymbol parameter:
                return MakeVariableExpression(syntax, parameter);

            case StructuredBindingSymbol binding:
                return MakeBindingExpression(syntax, binding);

            case TemplateValueSymbol argument:
                return MakeTemplateValue(syntax, argument);

            // The pattern of a template cannot tell what this is
            case TypeSymbol type when type.IsDependent:
                return new BoundErrorExpression(syntax);

            default:
                string kind = symbol switch
                {
                    NamespaceSymbol or NamespaceAliasSymbol => "a namespace",
                    TemplateSymbol => "a template",
                    _ => "a type",
                };
                return Error(syntax, $"'{name}' is {kind}, not a value.");
        }
    }

    private BoundExpression MakeTemplateValue(SyntaxNode syntax, TemplateValueSymbol symbol)
    {
        if (symbol.Value is ConstantValue value)
            return new BoundLiteral(syntax, symbol.Type.Unqualified, value);
        if (symbol.Target is null)
            return new BoundErrorExpression(syntax);
        if (TemplateArgument.IsNonstaticMember(symbol.Target))
        {
            if (symbol.Target is FunctionSymbol method)
                MarkUsed(method);
            return new BoundMemberPointer(syntax, symbol.Target, symbol.Type.Unqualified);
        }

        BoundExpression target = symbol.Target is FunctionSymbol function ? MakeFunctionExpression(syntax, function) : MakeVariableExpression(syntax, symbol.Target);
        return target.HasErrors || symbol.Type.Type is not PointerTypeSymbol
            ? target
            : new BoundUnaryExpression(syntax, UnaryOperatorKind.AddressOf, target, symbol.Type.Unqualified);
    }

    // The members of an anonymous union belong to the class around it
    private static ClassSymbol GetNamedOwner(FieldSymbol field)
    {
        while (field.ContainingClass?.AnonymousField is FieldSymbol holder)
            field = holder;
        return field.ContainingClass!;
    }

    private BoundExpression MakeVariableExpression(SyntaxNode? syntax, TypedSymbol symbol)
    {
        if (symbol is EnumConstantSymbol constant)
            return new BoundSymbolExpression(syntax, constant, constant.Type, ValueCategory.PRValue, ConstantValue.FromInteger(constant.Value));

        if (ContainsPlaceholder(symbol.Type))
            return Error(syntax, $"'{symbol.Name}' is used before its type is known.");

        var variable = symbol as VariableSymbol;
        if (!_isUnevaluated && IsOuterLocal(symbol))
            return MakeCapture(syntax, symbol);

        // A constant needs no capture, only a place that every function can reach
        if (!_isUnevaluated && variable is not null && variable.IsAutomatic && !ReferenceEquals(variable.ContainingFunction, _function?.Function))
            variable.StorageClass = StorageClass.Static;

        return new BoundSymbolExpression(syntax, symbol, GetResult(symbol.Type).Type, ValueCategory.LValue, variable?.ConstantValue);
    }

    /// <summary>Gets the object 'this' points to, or null outside of member functions</summary>
    private BoundExpression? MakeThisObject(SyntaxNode? syntax)
    {
        if (_thisType is not QualifiedType type)
            return null;

        // A class in the body of a lambda has a 'this' of its own
        if (!_isUnevaluated && _function?.Lambda is LambdaContext lambda && lambda.State.ThisType == type)
            return MakeCapturedThis(syntax, lambda);
        return new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, new BoundThis(syntax, _types.PointerTo(type)), type, ValueCategory.LValue);
    }

    private BoundExpression AddressOfThis(SyntaxNode? syntax, BoundExpression target)
        => target is BoundUnaryExpression unary && unary.Operator == UnaryOperatorKind.Dereference
            ? unary.Operand
            : new BoundUnaryExpression(syntax, UnaryOperatorKind.AddressOf, target, _types.PointerTo(target.Type));

    private BoundExpression MakeFieldAccess(SyntaxNode? syntax, BoundExpression receiver, FieldSymbol field)
    {
        ClassSymbol owner = field.ContainingClass!;
        receiver = owner.AnonymousField is FieldSymbol holder
            ? MakeFieldAccess(syntax, receiver, holder)
            : ConvertToBase(syntax, receiver, owner, isAccessChecked: false);
        if (receiver.HasErrors || field.Type.Type.IsError)
            return new BoundErrorExpression(syntax);

        if (field.Type.Type is ReferenceTypeSymbol reference)
            return new BoundFieldAccess(syntax, receiver, field, reference.ReferredType, ValueCategory.LValue);

        TypeQualifiers qualifiers = field.IsMutable ? receiver.Type.Qualifiers & ~TypeQualifiers.Const : receiver.Type.Qualifiers;
        return new BoundFieldAccess(syntax, receiver, field, _types.Qualify(field.Type, qualifiers), receiver.Category);
    }

    /// <summary>Evaluates an expression for its side effects in front of another one</summary>
    private static BoundExpression MakeSequence(SyntaxNode? syntax, BoundExpression first, BoundExpression second)
        => HasSideEffects(first) && !second.HasErrors
            ? new BoundBinaryExpression(syntax, BinaryOperatorKind.Comma, first, second, second.Type, second.Category)
            : second;

    private static bool HasSideEffects(BoundExpression expression) => expression switch
    {
        BoundSymbolExpression or BoundThis or BoundLiteral or BoundStringLiteral => false,
        BoundFieldAccess access => HasSideEffects(access.Receiver),
        BoundUnaryExpression unary => HasSideEffects(unary.Operand),
        BoundConversion conversion => HasSideEffects(conversion.Operand),
        BoundMemberPointer => false,
        BoundMemberPointerAccess access => HasSideEffects(access.Receiver) || HasSideEffects(access.Pointer),
        BoundBinaryExpression binary => HasSideEffects(binary.Left) || HasSideEffects(binary.Right),
        _ => true,
    };

    private BoundExpression BindMemberAccess(MemberAccessExpressionSyntax syntax)
    {
        BoundExpression receiver = BindReceiver(syntax);
        if (receiver.HasErrors)
            return new BoundErrorExpression(syntax);

        EnsureComplete(receiver.Type.Type, syntax);
        NameSyntax name = syntax.Name;
        if (receiver.Type.Type is not ClassSymbol @class)
            return Error(syntax, $"A value of type '{receiver.Type}' has no members.");
        if (!@class.IsComplete && !@class.IsBeingDefined)
            return Error(syntax, $"The type '{@class}' is incomplete.");

        ClassSymbol namingClass = @class;
        bool isQualified = name is QualifiedNameSyntax;
        if (name is QualifiedNameSyntax qualified)
        {
            Symbol? qualifier = qualified.Left is null ? _global : BindQualifier(qualified.Left);
            if (qualifier is null)
                return new BoundErrorExpression(syntax);
            if (qualifier is not ClassSymbol @base || @class.GetDistanceTo(@base) < 0)
                return Error(syntax, $"'{qualifier.QualifiedName}' is neither '{@class}' nor a base of it.");

            namingClass = @base;
            name = qualified.Right;
        }

        if (name is DestructorNameSyntax destructor)
        {
            if (!ReferenceEquals(BindDestroyedType(destructor, namingClass), namingClass))
                return Error(syntax, $"The destructor does not belong to '{namingClass}'.");
            return new BoundOverloadGroup(name, "~" + namingClass.Name, [namingClass.Destructor!], receiver, isQualified) { NamingClass = namingClass };
        }

        var template = name as TemplateNameSyntax;
        if (GetSimpleName(template?.Name ?? name) is not string text)
            return new BoundErrorExpression(syntax);

        var result = new NameResult(text, NameLookup.LookupMember(namingClass, text), isQualified, namingClass, HasErrors: false);
        if (result.Symbols.IsEmpty)
            return Error(syntax, $"'{namingClass}' has no member '{text}'.");
        if (template is not null)
            result = ApplyArguments(template, result);
        return result.HasErrors ? new BoundErrorExpression(syntax) : BindSymbols(name, text, result.Symbols, receiver, namingClass, isQualified, result.Arguments);
    }

    /// <summary>Binds what stands in front of '.' or '->' to an object</summary>
    private BoundExpression BindReceiver(MemberAccessExpressionSyntax syntax)
    {
        BoundExpression receiver = ResolveGroup(BindExpression(syntax.Expression));
        if (receiver.HasErrors)
            return receiver;
        if (syntax.OperatorToken.Kind == SyntaxKind.DotToken)
            return ToGLValue(receiver);

        // Objects that overload the arrow are asked until there is a pointer
        for (int depth = 0; receiver.Type.Type is ClassSymbol @class; depth++)
        {
            EnsureComplete(@class, syntax);
            ImmutableArray<FunctionSymbol> functions = [.. NameLookup.LookupMember(@class, "operator->").OfType<FunctionSymbol>()];
            if (functions.IsEmpty || depth == 256)
                return Error(syntax, $"'->' needs a pointer, not '{receiver.Type}'.");
            receiver = BindOverloadedCall(syntax, "operator->", functions, receiver, []);
            if (receiver.HasErrors)
                return receiver;
        }

        receiver = ToRValue(receiver);
        return receiver.Type.Type is PointerTypeSymbol pointer
            ? new BoundUnaryExpression(syntax.Expression, UnaryOperatorKind.Dereference, receiver, pointer.PointeeType, ValueCategory.LValue)
            : Error(syntax, $"'->' needs a pointer, not '{receiver.Type}'.");
    }

    private TypeSymbol? BindDestroyedType(DestructorNameSyntax syntax, ClassSymbol? @class)
    {
        if (@class is not null && syntax.TypeName is IdentifierNameSyntax identifier && identifier.IdentifierToken.Text == @class.Name)
            return @class;
        return BindTypeName(syntax.TypeName).Type;
    }

    private BoundExpression BindElementAccess(ElementAccessExpressionSyntax syntax)
    {
        BoundExpression left = ResolveGroup(BindExpression(syntax.Expression));
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.Arguments);
        if (left.HasErrors || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);

        if (left.Type.Type is ClassSymbol @class)
        {
            EnsureComplete(@class, syntax);
            ImmutableArray<FunctionSymbol> functions = [.. NameLookup.LookupMember(@class, "operator[]").OfType<FunctionSymbol>()];
            if (!functions.IsEmpty)
                return BindOverloadedCall(syntax, "operator[]", functions, left, arguments);
        }

        if (arguments is not [not BoundList and BoundExpression right])
            return Error(syntax, "Expected a single index.");

        ValueCategory category = left.Type.Type is ArrayTypeSymbol && !left.IsLValue ? ValueCategory.XValue : ValueCategory.LValue;
        BoundExpression address = BindBuiltinBinary(syntax, BinaryOperatorKind.Add, left, right);
        if (address.HasErrors)
            return address;
        return address.Type.Type is PointerTypeSymbol pointer
            ? new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, address, pointer.PointeeType, category)
            : Error(syntax, $"'[]' needs a pointer or array and an integer, not '{left.Type}' and '{right.Type}'.");
    }

    // Calls and constructions

    private BoundExpression BindCallExpression(CallExpressionSyntax syntax)
    {
        ExpressionSyntax target = syntax.Expression;
        while (target is ParenthesizedExpressionSyntax parenthesized)
            target = parenthesized.Expression;

        if (target is NameSyntax name)
        {
            if (TryBindTypeName(name) is QualifiedType type)
                return BindConstruction(syntax, type, BindArguments(syntax.Arguments));

            if (name is IdentifierNameSyntax or OperatorNameSyntax or TemplateNameSyntax)
            {
                NameResult result = LookupName(name);
                if (result.HasErrors)
                    return new BoundErrorExpression(syntax);
                if (result.Symbols.IsEmpty)
                    return BindUndeclaredCall(name, result);
            }
        }

        if (target is MemberAccessExpressionSyntax access && access.Name is DestructorNameSyntax destructor)
        {
            BoundExpression destroyed = BindReceiver(access);
            if (destroyed.HasErrors)
                return destroyed;

            if (destroyed.Type.Type is not ClassSymbol)
            {
                // Destroying something that is not an object of a class does nothing
                return ReferenceEquals(BindDestroyedType(destructor, null), destroyed.Type.Type)
                    ? new BoundConversion(syntax, ConversionKind.ToVoid, destroyed, TypeCatalog.Void)
                    : Error(destructor, $"The object has the type '{destroyed.Type}'.");
            }
        }

        BoundExpression callee = BindExpression(syntax.Expression);
        ImmutableArray<BoundExpression> arguments = BindArguments(syntax.Arguments);
        if (callee.HasErrors || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);
        if (callee is BoundOverloadGroup group)
            return Record(BindGroupCall(syntax, group, arguments));

        if (callee.Type.Type is ClassSymbol @class)
        {
            EnsureComplete(@class, syntax);
            ImmutableArray<FunctionSymbol> functions = [.. NameLookup.LookupMember(@class, "operator()").OfType<FunctionSymbol>()];
            return functions.IsEmpty
                ? Error(syntax, $"An object of type '{@class}' cannot be called.")
                : BindOverloadedCall(syntax, "operator()", functions, callee, arguments);
        }

        return BindPointerCall(syntax, callee, arguments);

        // Only the arguments can lead to a function whose name is not visible here
        BoundExpression BindUndeclaredCall(NameSyntax name, NameResult result)
        {
            if (BindBuiltinCall(syntax, result.Name) is BoundExpression builtin)
                return builtin;

            ImmutableArray<BoundExpression> operands = BindArguments(syntax.Arguments);
            if (operands.Any(static operand => operand.HasErrors))
                return new BoundErrorExpression(syntax);

            ImmutableArray<FunctionSymbol> functions = FindArgumentDependent(result.Name, operands);
            if (!functions.IsEmpty)
                return Record(BindOverloadedCall(syntax, result.Name, functions, null, operands, given: result.Arguments));

            ReportUnknownName(name, result);
            return new BoundErrorExpression(syntax);
        }

        BoundExpression Record(BoundExpression call)
        {
            if ((call as BoundCall)?.Function is FunctionSymbol function)
                _data.References[target is MemberAccessExpressionSyntax member ? member.Name : target] = function;
            return call;
        }
    }

    private BoundExpression BindConstructionExpression(ConstructionExpressionSyntax syntax)
    {
        QualifiedType type = BindSpecifiers([syntax.Type]).Type;
        return syntax.Initializer switch
        {
            ParenthesizedInitializerSyntax initializer => BindConstruction(syntax, type, BindArguments(initializer.Arguments)),
            BracedInitializerSyntax initializer => BindListConstruction(syntax, type, initializer.List),
            _ => new BoundErrorExpression(syntax),
        };
    }

    private BoundExpression BindConstruction(SyntaxNode syntax, QualifiedType type, ImmutableArray<BoundExpression> arguments)
    {
        if (type.Type.IsError || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);
        if (type.Type is DeducedClassTypeSymbol deduced)
        {
            return DeduceClass(syntax, deduced.Template, arguments, null) is QualifiedType @class
                ? DirectInitialize(@class, arguments, syntax)
                : new BoundErrorExpression(syntax);
        }

        if (arguments is [not BoundList and BoundExpression argument])
            return BindCast(syntax, CastKind.CStyle, type, argument);
        if (arguments.IsEmpty && type.Type.IsVoid)
            return new BoundConversion(syntax, ConversionKind.ToVoid, MakeInteger(syntax, TypeCatalog.Int, 0), TypeCatalog.Void);
        if (!type.Type.IsReference && !RequireComplete(syntax, type))
            return new BoundErrorExpression(syntax);
        return arguments.IsEmpty ? ValueInitialize(type, syntax) : DirectInitialize(type, arguments, syntax);
    }

    private BoundExpression BindListConstruction(SyntaxNode syntax, QualifiedType type, InitializerListSyntax list)
    {
        BoundExpression items = BindList(list);
        if (items is not BoundList values || type.Type.IsError)
            return new BoundErrorExpression(syntax);
        if (type.Type is DeducedClassTypeSymbol deduced)
        {
            if (DeduceClass(syntax, deduced.Template, values.Items, values) is not QualifiedType @class)
                return new BoundErrorExpression(syntax);
            type = @class;
        }

        if (type.Type is not ReferenceTypeSymbol && !type.Type.IsUnboundedArray && !RequireComplete(syntax, type))
            return new BoundErrorExpression(syntax);
        return ListInitialize(type, values, isCopy: false, syntax);
    }

    // Unary operators

    private BoundExpression BindUnaryExpression(UnaryExpressionSyntax syntax)
    {
        SyntaxKind kind = syntax.OperatorToken.Kind;
        switch (kind)
        {
            case SyntaxKind.CoAwaitKeyword:
                ReportUnsupported(syntax, "Coroutines are");
                return new BoundErrorExpression(syntax);

            case SyntaxKind.RealKeyword or SyntaxKind.ImagKeyword:
                ReportUnsupported(syntax, "Complex numbers are");
                return new BoundErrorExpression(syntax);

            case SyntaxKind.ExtensionKeyword:
                return BindExpression(syntax.Operand);

            case SyntaxKind.AmpersandToken:
                return BindAddressOf(syntax);
        }

        BoundExpression operand = BindExpression(syntax.Operand);
        if (kind is SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken)
            return BindIncrement(syntax, operand, kind == SyntaxKind.MinusMinusToken, isPostfix: false);
        if (kind == SyntaxKind.StarToken)
            return BindDereference(syntax, operand);

        operand = ResolveGroup(operand);
        if (operand.HasErrors)
            return new BoundErrorExpression(syntax);
        if (BindOperatorCall(syntax, kind, operand) is BoundExpression call)
            return call;

        if (kind == SyntaxKind.BangToken)
        {
            operand = ConvertToBool(operand, syntax);
            return operand.HasErrors ? operand : new BoundUnaryExpression(syntax, UnaryOperatorKind.Not, operand, TypeCatalog.Bool, constantValue: FoldUnary(UnaryOperatorKind.Not, operand));
        }

        BoundExpression value = ToRValue(ConvertClassOperand(operand, kind switch
        {
            SyntaxKind.PlusToken => static type => type.IsArithmeticOrUnscopedEnum || type is PointerTypeSymbol,
            SyntaxKind.MinusToken => static type => type.IsArithmeticOrUnscopedEnum,
            _ => static type => type.IsIntegerOrUnscopedEnum,
        }));
        TypeSymbol type = value.Type.Type;
        UnaryOperatorKind @operator = kind switch
        {
            SyntaxKind.PlusToken => UnaryOperatorKind.Plus,
            SyntaxKind.MinusToken => UnaryOperatorKind.Negate,
            _ => UnaryOperatorKind.Complement,
        };
        if (@operator == UnaryOperatorKind.Plus && type is PointerTypeSymbol)
            return value;
        if (value.HasErrors || (@operator == UnaryOperatorKind.Complement ? !type.IsIntegerOrUnscopedEnum : !type.IsArithmeticOrUnscopedEnum))
            return value.HasErrors ? value : Error(syntax, $"'{syntax.OperatorToken.Text}' does not take '{operand.Type}'.");

        value = Promote(value);
        return new BoundUnaryExpression(syntax, @operator, value, value.Type, constantValue: FoldUnary(@operator, value));
    }

    private BoundExpression BindAddressOf(UnaryExpressionSyntax syntax)
    {
        BoundExpression operand = syntax.Operand is QualifiedNameSyntax name ? BindQualifiedOperand(name) : BindExpression(syntax.Operand);
        if (operand is BoundOverloadGroup group)
        {
            if (!group.IsMemberAddress && group.Functions.Any(static function => function.HasThis || function.HasExplicitObject))
                return Error(syntax, $"The address of a member function has the form '&{group.Functions[0].ContainingClass}::{group.Name}'.");
            if (GetOnlyFunction(group) is null)
                return group;
        }

        operand = ResolveGroup(operand);
        if (operand.HasErrors || operand is BoundMemberPointer)
            return operand;
        if (BindOperatorCall(syntax, SyntaxKind.AmpersandToken, operand) is BoundExpression call)
            return call;
        if (!operand.IsLValue)
            return Error(syntax, "Only something that stays in memory has an address.");
        if (operand.IsBitField)
            return Error(syntax, "A bit-field has no address.");
        return new BoundUnaryExpression(syntax, UnaryOperatorKind.AddressOf, operand, _types.PointerTo(operand.Type));
    }

    private BoundExpression BindDereference(SyntaxNode syntax, BoundExpression operand)
    {
        operand = ResolveGroup(operand);
        if (operand.HasErrors)
            return operand;
        if (BindOperatorCall(syntax, SyntaxKind.StarToken, operand) is BoundExpression call)
            return call;

        BoundExpression pointer = ToRValue(ConvertClassOperand(operand, static type => type is PointerTypeSymbol));
        if (pointer.HasErrors)
            return pointer;
        return pointer.Type.Type is PointerTypeSymbol type && !type.PointeeType.Type.IsVoid
            ? new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, pointer, type.PointeeType, ValueCategory.LValue)
            : Error(syntax, $"'{operand.Type}' cannot be dereferenced.");
    }

    private BoundExpression BindIncrement(SyntaxNode syntax, BoundExpression operand, bool isDecrement, bool isPostfix)
    {
        operand = ResolveGroup(operand);
        if (operand.HasErrors)
            return operand;

        SyntaxKind kind = isDecrement ? SyntaxKind.MinusMinusToken : SyntaxKind.PlusPlusToken;

        // The postfix form is told apart by an argument without a meaning
        BoundExpression? call = isPostfix
            ? BindOperatorCall(syntax, kind, operand, MakeInteger(null, TypeCatalog.Int, 0))
            : BindOperatorCall(syntax, kind, operand);
        if (call is not null)
            return call;

        operand = ConvertClassOperand(operand, static type => type.IsArithmetic || type is PointerTypeSymbol);
        TypeSymbol type = operand.Type.Type;
        if (operand.HasErrors || !CheckModifiable(syntax, operand))
            return new BoundErrorExpression(syntax);

        bool isValid = type is PointerTypeSymbol pointer ? RequireDefined(syntax, pointer.PointeeType) : type.IsArithmetic && !type.IsBool;
        if (isValid)
            return new BoundIncrementExpression(syntax, operand, isDecrement, isPostfix);
        return type is PointerTypeSymbol ? new BoundErrorExpression(syntax) : Error(syntax, $"'{GetPunctuator(kind)}' does not take '{operand.Type}'.");
    }

    private static string GetPunctuator(SyntaxKind kind) => SyntaxFacts.GetPunctuatorText(kind);

    // Binary operators

    private static BinaryOperatorKind? GetBinaryOperator(SyntaxKind kind) => kind switch
    {
        SyntaxKind.StarToken or SyntaxKind.StarEqualsToken => BinaryOperatorKind.Multiply,
        SyntaxKind.SlashToken or SyntaxKind.SlashEqualsToken => BinaryOperatorKind.Divide,
        SyntaxKind.PercentToken or SyntaxKind.PercentEqualsToken => BinaryOperatorKind.Remainder,
        SyntaxKind.PlusToken or SyntaxKind.PlusEqualsToken => BinaryOperatorKind.Add,
        SyntaxKind.MinusToken or SyntaxKind.MinusEqualsToken => BinaryOperatorKind.Subtract,
        SyntaxKind.LessThanLessThanToken or SyntaxKind.LessThanLessThanEqualsToken => BinaryOperatorKind.ShiftLeft,
        SyntaxKind.GreaterThanGreaterThanToken or SyntaxKind.GreaterThanGreaterThanEqualsToken => BinaryOperatorKind.ShiftRight,
        SyntaxKind.AmpersandToken or SyntaxKind.AmpersandEqualsToken => BinaryOperatorKind.And,
        SyntaxKind.HatToken or SyntaxKind.HatEqualsToken => BinaryOperatorKind.Xor,
        SyntaxKind.PipeToken or SyntaxKind.PipeEqualsToken => BinaryOperatorKind.Or,
        SyntaxKind.EqualsEqualsToken => BinaryOperatorKind.Equal,
        SyntaxKind.BangEqualsToken => BinaryOperatorKind.NotEqual,
        SyntaxKind.LessThanToken => BinaryOperatorKind.Less,
        SyntaxKind.LessThanEqualsToken => BinaryOperatorKind.LessOrEqual,
        SyntaxKind.GreaterThanToken => BinaryOperatorKind.Greater,
        SyntaxKind.GreaterThanEqualsToken => BinaryOperatorKind.GreaterOrEqual,
        SyntaxKind.AmpersandAmpersandToken => BinaryOperatorKind.LogicalAnd,
        SyntaxKind.PipePipeToken => BinaryOperatorKind.LogicalOr,
        SyntaxKind.CommaToken => BinaryOperatorKind.Comma,
        _ => null,
    };

    private BoundExpression BindBinaryExpression(BinaryExpressionSyntax syntax)
    {
        // Long chains lean to the left, so they are taken apart without recursion
        var chain = new Stack<BinaryExpressionSyntax>();
        ExpressionSyntax first = syntax;
        while (first is BinaryExpressionSyntax binary)
        {
            chain.Push(binary);
            first = binary.Left;
        }

        BoundExpression left = BindExpression(first);
        while (chain.TryPop(out BinaryExpressionSyntax? next))
        {
            left = BindBinary(next, next.OperatorToken.Kind, left, BindExpression(next.Right));
            _data.Expressions[next] = left;
        }

        return left;
    }

    private BoundExpression BindBinary(SyntaxNode syntax, SyntaxKind kind, BoundExpression left, BoundExpression right)
    {
        if (kind == SyntaxKind.DotStarToken)
        {
            left = ResolveGroup(left);
            right = ResolveGroup(right);
            return left.HasErrors || right.HasErrors ? new BoundErrorExpression(syntax) : BindMemberPointerAccess(syntax, kind, left, right);
        }

        // The parameters of an operator can choose from a set of functions
        BoundExpression? call = left.HasErrors || right.HasErrors ? null : BindOperatorCall(syntax, kind, left, right);
        if (call is not null)
            return call;

        left = ResolveGroup(left);
        right = ResolveGroup(right);
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        if (kind == SyntaxKind.LessThanEqualsGreaterThanToken)
            return BindThreeWayComparison(syntax, left, right);
        return GetBinaryOperator(kind) is BinaryOperatorKind @operator
            ? BindBuiltinBinary(syntax, @operator, left, right)
            : BindMemberPointerAccess(syntax, kind, left, right);
    }

    /// <summary>Compares two scalars with a function of the header that also defines the result</summary>
    private BoundExpression BindThreeWayComparison(SyntaxNode syntax, BoundExpression left, BoundExpression right)
    {
        QualifiedType leftType = left.Type, rightType = right.Type;
        left = ToRValue(ConvertClassOperand(left, static type => type.IsScalar));
        right = ToRValue(ConvertClassOperand(right, static type => type.IsScalar));
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        TypeSymbol first = left.Type.Type, second = right.Type.Type;
        QualifiedType? common = null;
        if (first is EnumSymbol enumeration && ReferenceEquals(first, second))
            common = new QualifiedType(enumeration.UnderlyingType);
        else if (first.IsBool == second.IsBool && first.IsArithmeticOrUnscopedEnum && second.IsArithmeticOrUnscopedEnum)
            common = new QualifiedType(_facts.GetCommonArithmeticType(first, second));
        else if (first is PointerTypeSymbol && second is PointerTypeSymbol)
            common = GetCompositePointer(left, right);
        if (common is not QualifiedType type)
            return Error(syntax, $"'<=>' does not take '{leftType}' and '{rightType}'.");

        if (!first.IsFloating && !second.IsFloating && type.Type is not PointerTypeSymbol)
        {
            CheckNarrowing(left, type, syntax);
            CheckNarrowing(right, type, syntax);
        }

        string name = type.Type.IsFloating ? "__compare_partial" : "__compare_strong";
        ImmutableArray<FunctionSymbol> functions = [.. FindStdMembers(name).OfType<FunctionSymbol>()];
        return functions.IsEmpty
            ? Error(syntax, "The header <compare> is missing.")
            : BindOverloadedCall(syntax, name, functions, null, [ConvertScalar(left, type), ConvertScalar(right, type)]);
    }

    private BoundExpression BindBuiltinBinary(SyntaxNode syntax, BinaryOperatorKind @operator, BoundExpression left, BoundExpression right)
    {
        switch (@operator)
        {
            case BinaryOperatorKind.Comma:
                return new BoundBinaryExpression(syntax, @operator, Discard(left), right, right.Type, right.Category);

            case BinaryOperatorKind.LogicalAnd or BinaryOperatorKind.LogicalOr:
                left = ConvertToBool(left, syntax);
                right = ConvertToBool(right, syntax);
                if (left.HasErrors || right.HasErrors)
                    return new BoundErrorExpression(syntax);

                bool isAnd = @operator == BinaryOperatorKind.LogicalAnd;
                ConstantValue? constant = left.ConstantValue is ConstantValue known && known.IsZero == isAnd ? known : left.ConstantValue is null ? null : right.ConstantValue;
                return new BoundBinaryExpression(syntax, @operator, left, right, TypeCatalog.Bool, constantValue: constant);
        }

        QualifiedType leftType = left.Type, rightType = right.Type;
        Func<TypeSymbol, bool> accepts = GetAcceptedOperands(@operator);
        left = ToRValue(ConvertClassOperand(left, accepts));
        right = ToRValue(ConvertClassOperand(right, accepts));
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        TypeSymbol first = left.Type.Type, second = right.Type.Type;
        bool isComparison = @operator is >= BinaryOperatorKind.Equal and <= BinaryOperatorKind.GreaterOrEqual;
        if (first.IsArithmeticOrUnscopedEnum && second.IsArithmeticOrUnscopedEnum)
        {
            bool isIntegral = first.IsIntegerOrUnscopedEnum && second.IsIntegerOrUnscopedEnum;
            if (@operator is BinaryOperatorKind.ShiftLeft or BinaryOperatorKind.ShiftRight && isIntegral)
                return MakeBinary(syntax, @operator, Promote(left), Promote(right));

            if (isIntegral || @operator is not (BinaryOperatorKind.Remainder or BinaryOperatorKind.And or BinaryOperatorKind.Xor or BinaryOperatorKind.Or or BinaryOperatorKind.ShiftLeft or BinaryOperatorKind.ShiftRight))
            {
                var common = new QualifiedType(_facts.GetCommonArithmeticType(first, second));
                return MakeBinary(syntax, @operator, ConvertScalar(left, common), ConvertScalar(right, common), isComparison);
            }
        }
        else if (isComparison && first is EnumSymbol enumeration && enumeration.IsScoped && ReferenceEquals(first, second))
        {
            var underlying = new QualifiedType(enumeration.UnderlyingType);
            return MakeBinary(syntax, @operator, ConvertScalar(left, underlying), ConvertScalar(right, underlying), isComparison);
        }
        else if (isComparison)
        {
            bool isEquality = @operator is BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual;
            if ((isEquality || (first is PointerTypeSymbol && second is PointerTypeSymbol)) && GetCompositePointer(left, right) is QualifiedType composite)
                return MakeBinary(syntax, @operator, ConvertScalar(left, composite), ConvertScalar(right, composite), isComparison);
        }
        else if (@operator is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract)
        {
            BoundExpression? moved = BindPointerArithmetic(syntax, @operator, left, right);
            if (moved is not null)
                return moved;
        }

        return Error(syntax, $"'{GetOperatorText(@operator)}' does not take '{leftType}' and '{rightType}'.");
    }

    /// <summary>Gets the types an object can be converted to for being an operand</summary>
    private static Func<TypeSymbol, bool> GetAcceptedOperands(BinaryOperatorKind @operator) => @operator switch
    {
        BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide => static type => type.IsArithmeticOrUnscopedEnum,
        BinaryOperatorKind.Add or BinaryOperatorKind.Subtract => static type => type.IsArithmeticOrUnscopedEnum || type is PointerTypeSymbol,
        BinaryOperatorKind.Remainder or BinaryOperatorKind.ShiftLeft or BinaryOperatorKind.ShiftRight
            or BinaryOperatorKind.And or BinaryOperatorKind.Xor or BinaryOperatorKind.Or => static type => type.IsIntegerOrUnscopedEnum,
        _ => static type => type.IsScalar,
    };

    private static string GetOperatorText(BinaryOperatorKind @operator)
    {
        for (SyntaxKind kind = SyntaxKind.CommaToken; kind <= SyntaxKind.GreaterThanGreaterThanEqualsToken; kind++)
        {
            if (GetBinaryOperator(kind) == @operator)
                return GetPunctuator(kind);
        }

        return @operator.ToString();
    }

    private BoundBinaryExpression MakeBinary(SyntaxNode syntax, BinaryOperatorKind @operator, BoundExpression left, BoundExpression right, bool isComparison = false)
        => new(syntax, @operator, left, right, isComparison ? TypeCatalog.Bool : left.Type, constantValue: FoldBinary(@operator, left, right));

    private BoundExpression? BindPointerArithmetic(SyntaxNode syntax, BinaryOperatorKind @operator, BoundExpression left, BoundExpression right)
    {
        bool isAdd = @operator == BinaryOperatorKind.Add;
        if (isAdd && right.Type.Type is PointerTypeSymbol)
            (left, right) = (right, left);
        if (left.Type.Type is not PointerTypeSymbol pointer)
            return null;

        if (right.Type.Type.IsIntegerOrUnscopedEnum)
        {
            return RequireDefined(syntax, pointer.PointeeType)
                ? new BoundBinaryExpression(syntax, isAdd ? BinaryOperatorKind.PointerAdd : BinaryOperatorKind.PointerSubtract, left, ConvertScalar(right, _facts.DifferenceType), left.Type)
                : new BoundErrorExpression(syntax);
        }

        if (isAdd || right.Type.Type is not PointerTypeSymbol other || !ReferenceEquals(_types.Unqualify(pointer.PointeeType).Type, _types.Unqualify(other.PointeeType).Type))
            return null;
        return RequireDefined(syntax, pointer.PointeeType)
            ? new BoundBinaryExpression(syntax, BinaryOperatorKind.PointerDifference, left, right, _facts.DifferenceType)
            : new BoundErrorExpression(syntax);
    }

    /// <summary>Gets the pointer type two operands have in common, or null when there is none</summary>
    private QualifiedType? GetCompositePointer(BoundExpression left, BoundExpression right)
    {
        TypeSymbol first = left.Type.Type, second = right.Type.Type;
        if (IsNullConstant(left) && IsNullConstant(right))
            return first.IsNullPointer || second.IsNullPointer ? TypeCatalog.Builtin(BuiltinTypeKind.NullPointer) : null;
        if (IsNullConstant(left))
            return second is PointerTypeSymbol or MemberPointerTypeSymbol ? right.Type.Unqualified : null;
        if (IsNullConstant(right))
            return first is PointerTypeSymbol or MemberPointerTypeSymbol ? left.Type.Unqualified : null;
        if (first is MemberPointerTypeSymbol firstMember && second is MemberPointerTypeSymbol secondMember)
            return MergeMemberPointers(firstMember, secondMember, Merge);
        if (first is not PointerTypeSymbol firstPointer || second is not PointerTypeSymbol secondPointer)
            return null;

        QualifiedType x = firstPointer.PointeeType, y = secondPointer.PointeeType;
        if (Merge(x, y) is QualifiedType merged)
            return _types.PointerTo(merged);

        TypeQualifiers qualifiers = x.ObjectQualifiers | y.ObjectQualifiers;
        if ((x.Type.IsVoid && !y.Type.IsFunction) || (y.Type.IsVoid && !x.Type.IsFunction))
            return _types.PointerTo(TypeCatalog.Builtin(BuiltinTypeKind.Void, qualifiers));
        if (x.Type is ClassSymbol firstClass && y.Type is ClassSymbol secondClass)
        {
            if (firstClass.IsDerivedFrom(secondClass))
                return _types.PointerTo(new QualifiedType(secondClass, qualifiers));
            if (secondClass.IsDerivedFrom(firstClass))
                return _types.PointerTo(new QualifiedType(firstClass, qualifiers));
        }

        return null;

        QualifiedType? Merge(QualifiedType a, QualifiedType b)
        {
            if (ReferenceEquals(_types.Unqualify(a).Type, _types.Unqualify(b).Type))
                return _types.Qualify(a, b.ObjectQualifiers);
            if (IsQualificationConversion(a, b))
                return b;
            if (IsQualificationConversion(b, a))
                return a;

            // Qualifiers that differ further down need every pointer above them to be const
            return a.Type is PointerTypeSymbol p && b.Type is PointerTypeSymbol q && Merge(p.PointeeType, q.PointeeType) is QualifiedType inner
                ? _types.Qualify(_types.PointerTo(inner), a.Qualifiers | b.Qualifiers | TypeQualifiers.Const)
                : null;
        }
    }

    // Assignment

    private BoundExpression BindAssignmentExpression(AssignmentExpressionSyntax syntax)
    {
        BoundExpression left = ResolveGroup(BindExpression(syntax.Left));
        return BindAssignmentOperator(syntax, syntax.OperatorToken.Kind, left, BindInitializerValue(syntax.Right));
    }

    private BoundExpression BindAssignmentOperator(SyntaxNode syntax, SyntaxKind kind, BoundExpression left, BoundExpression right)
    {
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        if (kind == SyntaxKind.EqualsToken)
            return BindAssignment(syntax, left, right);

        if (right is not BoundList)
            right = ResolveGroup(right);
        if (right.HasErrors)
            return right;
        if (BindOperatorCall(syntax, kind, left, right) is BoundExpression call)
            return call;
        if (right is BoundList)
            return Error(syntax, "A braced list is not allowed here.");

        QualifiedType leftType = left.Type;
        BinaryOperatorKind @operator = GetBinaryOperator(kind)!.Value;
        left = ConvertClassOperand(left, GetAcceptedOperands(@operator));
        if (left.HasErrors || !CheckModifiable(syntax, left))
            return new BoundErrorExpression(syntax);

        BoundExpression result = BindBuiltinBinary(syntax, @operator, left, right);
        if (result is not BoundBinaryExpression binary)
            return new BoundErrorExpression(syntax);
        bool isPointer = left.Type.Type is PointerTypeSymbol;
        if (left.Type.Type is EnumSymbol || (isPointer ? binary.Operator is not (BinaryOperatorKind.PointerAdd or BinaryOperatorKind.PointerSubtract) : binary.Type.Type is PointerTypeSymbol))
            return Error(syntax, $"'{GetPunctuator(kind)}' does not take '{leftType}' and '{right.Type}'.");
        return new BoundAssignmentExpression(syntax, left, binary.Right, binary.Operator, binary.Left.Type);
    }

    private BoundExpression BindAssignment(SyntaxNode? syntax, BoundExpression left, BoundExpression right)
    {
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        if (left.Type.Type is ClassSymbol @class)
        {
            if (!RequireDefined(syntax, left.Type))
                return new BoundErrorExpression(syntax);

            ImmutableArray<FunctionSymbol> functions = [.. NameLookup.LookupMember(@class, "operator=").OfType<FunctionSymbol>()];
            return BindOverloadedCall(syntax ?? @class.DeclaringSyntax!, "operator=", functions, left, [right]);
        }

        if (!CheckModifiable(syntax, left))
            return new BoundErrorExpression(syntax);

        right = Initialize(left.Type.Unqualified, right, right.Syntax ?? syntax);
        return right.HasErrors ? right : new BoundAssignmentExpression(syntax, left, right);
    }

    private bool CheckModifiable(SyntaxNode? syntax, BoundExpression target)
    {
        string? message = target.Type.Type switch
        {
            _ when !target.IsLValue => "Only an lvalue can be changed.",
            ArrayTypeSymbol or FunctionTypeSymbol => $"A value of type '{target.Type}' cannot be changed as a whole.",
            _ when target.Type.IsConst => $"A value of type '{target.Type}' cannot be changed.",
            _ => null,
        };
        if (message is not null)
            Report(syntax, message);
        return message is null;
    }

    // Conditional operator

    private BoundExpression BindConditionalExpression(ConditionalExpressionSyntax syntax)
    {
        if (syntax.WhenTrue is null)
        {
            ReportUnsupported(syntax, "Conditional expressions without a middle operand are");
            return new BoundErrorExpression(syntax);
        }

        BoundExpression condition = ConvertToBool(BindExpression(syntax.Condition), syntax.Condition);
        BoundExpression left = ResolveGroup(BindExpression(syntax.WhenTrue));
        BoundExpression right = ResolveGroup(BindExpression(syntax.WhenFalse));
        if (condition.HasErrors || left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        QualifiedType leftType = left.Type, rightType = right.Type;
        if (leftType.Type.IsVoid && rightType.Type.IsVoid)
            return Make(left, right, TypeCatalog.Void, ValueCategory.PRValue);
        if (left is BoundThrowExpression)
            return Make(left, right, rightType, right.Category);
        if (right is BoundThrowExpression)
            return Make(left, right, leftType, left.Category);

        if (leftType != rightType || left.Category != right.Category)
        {
            // One operand can become what the other is, though not both
            BoundExpression? convertedLeft = TryMatchOperand(left, right);
            BoundExpression? convertedRight = TryMatchOperand(right, left);
            if (convertedLeft is not null && convertedRight is not null)
                return Error(syntax, $"'{leftType}' and '{rightType}' can each be converted to the other.");
            left = convertedLeft ?? left;
            right = convertedRight ?? right;
            if (left.HasErrors || right.HasErrors)
                return new BoundErrorExpression(syntax);
        }

        if (left.IsGLValue && left.Category == right.Category && left.Type == right.Type)
            return Make(left, right, left.Type, left.Category);

        if (left.Type.Type is ClassSymbol && ReferenceEquals(left.Type.Type, right.Type.Type))
        {
            QualifiedType type = left.Type with { Qualifiers = left.Type.Qualifiers | right.Type.Qualifiers };
            left = Initialize(type, left, syntax.WhenTrue);
            right = Initialize(type, right, syntax.WhenFalse);
            return left.HasErrors || right.HasErrors ? new BoundErrorExpression(syntax) : Make(left, right, type, ValueCategory.PRValue);
        }

        left = ToRValue(ConvertClassOperand(left, static type => type.IsScalar));
        right = ToRValue(ConvertClassOperand(right, static type => type.IsScalar));
        if (left.HasErrors || right.HasErrors)
            return new BoundErrorExpression(syntax);

        QualifiedType? common = (left.Type.Type, right.Type.Type) switch
        {
            (TypeSymbol first, TypeSymbol second) when ReferenceEquals(first, second) && first.IsScalar => left.Type,
            (TypeSymbol first, TypeSymbol second) when first.IsArithmeticOrUnscopedEnum && second.IsArithmeticOrUnscopedEnum => new QualifiedType(_facts.GetCommonArithmeticType(first, second)),
            _ => GetCompositePointer(left, right),
        };
        return common is QualifiedType target
            ? Make(ConvertScalar(left, target), ConvertScalar(right, target), target.Unqualified, ValueCategory.PRValue)
            : Error(syntax, $"'{leftType}' and '{rightType}' have no common type.");

        BoundConditionalExpression Make(BoundExpression whenTrue, BoundExpression whenFalse, QualifiedType type, ValueCategory category)
            => new(syntax, condition, whenTrue, whenFalse, type, category, condition.ConstantValue is ConstantValue value ? (value.IsZero ? whenFalse : whenTrue).ConstantValue : null);
    }

    // Finds out whether one operand of a conditional expression can turn into an object of the kind the other one is
    private BoundExpression? TryMatchOperand(BoundExpression from, BoundExpression to)
    {
        bool hasClass = from.Type.Type is ClassSymbol || to.Type.Type is ClassSymbol;
        bool isSimilar = ReferenceEquals(_types.Unqualify(from.Type).Type, _types.Unqualify(to.Type).Type);
        if (!hasClass && !isSimilar)
            return null;

        if (to.IsGLValue && from.Category == to.Category)
        {
            QualifiedType reference = _types.ReferenceTo(to.Type, isRValue: !to.IsLValue);
            ImplicitConversion binding = Classify(from, reference);
            if (binding.Exists && !binding.NeedsTemporary)
            {
                BoundExpression bound = Apply(from, reference, binding, from.Syntax);
                return bound.Type == to.Type || bound.HasErrors ? bound : new BoundConversion(from.Syntax, ConversionKind.Reinterpret, bound, to.Type, bound.Category);
            }
        }

        if (!hasClass || isSimilar)
            return null;

        QualifiedType target = _types.Unqualify(_types.Decay(to.Type));
        if (from.Type.Type is ClassSymbol source && target.Type is ClassSymbol other && other.IsDerivedFrom(source))
            return null;
        ImplicitConversion conversion = Classify(from, target);
        return conversion.Exists && !conversion.IsAmbiguous ? Apply(from, target, conversion, from.Syntax) : null;
    }

    // Casts

    private enum CastKind : byte
    {
        Static,
        Const,
        Reinterpret,
        CStyle,
    }

    private BoundExpression BindNamedCast(NamedCastExpressionSyntax syntax)
    {
        QualifiedType type = BindTypeId(syntax.Type);
        BoundExpression value = BindExpression(syntax.Expression);
        switch (syntax.Keyword.Kind)
        {
            case SyntaxKind.StaticCastKeyword: return BindCast(syntax, CastKind.Static, type, value);
            case SyntaxKind.ConstCastKeyword: return BindCast(syntax, CastKind.Const, type, value);
            case SyntaxKind.ReinterpretCastKeyword: return BindCast(syntax, CastKind.Reinterpret, type, value);
            default: return BindDynamicCast(syntax, type, value);
        }
    }

    private BoundExpression BindDynamicCast(SyntaxNode syntax, QualifiedType to, BoundExpression value)
    {
        value = ResolveGroup(value);
        var reference = to.Type as ReferenceTypeSymbol;
        BoundExpression source = reference is null ? ToRValue(value) : value;
        if (source.HasErrors || to.Type.IsError)
            return new BoundErrorExpression(syntax);

        QualifiedType? target = reference?.ReferredType ?? (to.Type as PointerTypeSymbol)?.PointeeType;
        QualifiedType? from = reference is null ? (source.Type.Type as PointerTypeSymbol)?.PointeeType : source.Type;
        if (target is not QualifiedType wanted || (wanted.Type is not ClassSymbol && (reference is not null || !wanted.Type.IsVoid)))
            return Error(syntax, $"'dynamic_cast' gives a pointer or reference to a class or a pointer to 'void', not '{to}'.");
        if (from is not QualifiedType given || given.Type is not ClassSymbol @class || (reference is not null && !source.IsGLValue))
            return Error(syntax, $"A value of type '{value.Type}' does not lead to an object of a class.");
        if (!RequireDefined(syntax, given) || (wanted.Type is ClassSymbol && !RequireDefined(syntax, wanted)))
            return new BoundErrorExpression(syntax);
        if ((given.ObjectQualifiers & ~wanted.ObjectQualifiers) != 0 || (reference is not null && !reference.IsRValue && !source.IsLValue))
            return Error(syntax, $"'{value.Type}' cannot be cast to '{to}'.");

        // Going to a base class needs no type information at run time
        if (wanted.Type is ClassSymbol @base && @class.GetDistanceTo(@base) >= 0)
            return reference is null ? ConvertImplicitly(source, to, syntax) : CastToReference(syntax, CastKind.Static, reference, source)!;
        if (!@class.IsPolymorphic)
            return Error(syntax, $"'{@class}' has no virtual functions, so its objects do not tell their type.");

        if (reference is null)
            return new BoundDynamicCast(syntax, source, to.Unqualified, ValueCategory.PRValue);
        _canThrow = true;
        return new BoundDynamicCast(syntax, source, wanted, reference.IsRValue ? ValueCategory.XValue : ValueCategory.LValue);
    }

    private BoundExpression BindTypeInfo(TypeQueryExpressionSyntax syntax)
    {
        if (FindStdMembers("type_info") is not [ClassSymbol information])
            return Error(syntax, "'typeid' needs the header <typeinfo>.");

        BoundExpression? operand = null;
        if (TryBindTypeOperand(syntax.Operand) is not QualifiedType type)
        {
            // Only an object that knows its type is evaluated
            (bool canThrow, bool wasUnevaluated) = (_canThrow, _isUnevaluated);
            _isUnevaluated = true;
            BoundExpression value = ResolveGroup(BindExpression(syntax.Operand));
            (_canThrow, _isUnevaluated) = (canThrow, wasUnevaluated);
            if (value.HasErrors)
                return new BoundErrorExpression(syntax);

            type = value.Type;
            if (value.IsGLValue && type.Type is ClassSymbol @class && RequireDefined(syntax, type) && @class.IsPolymorphic)
            {
                operand = wasUnevaluated ? value : ResolveGroup(BindExpression(syntax.Operand));
                _canThrow |= operand is BoundUnaryExpression;
            }
        }

        if (type.Type is ReferenceTypeSymbol reference)
            type = reference.ReferredType;
        type = _types.Unqualify(type);
        if (type.Type.IsError || (type.Type is ClassSymbol && !RequireDefined(syntax, type)))
            return new BoundErrorExpression(syntax);
        return new BoundTypeInfo(syntax, type.Type, operand, new QualifiedType(information, TypeQualifiers.Const));
    }

    private static ClassSymbol? GetTargetClass(QualifiedType type) => type.Type switch
    {
        PointerTypeSymbol pointer => pointer.PointeeType.Type as ClassSymbol,
        ReferenceTypeSymbol reference => reference.ReferredType.Type as ClassSymbol,
        _ => null,
    };

    private BoundExpression BindCast(SyntaxNode syntax, CastKind kind, QualifiedType to, BoundExpression value)
    {
        if (value.HasErrors || to.Type.IsError)
            return new BoundErrorExpression(syntax);
        if (value is BoundList)
            return Error(syntax, "A braced list is not allowed here.");

        bool isStatic = kind is CastKind.Static or CastKind.CStyle;
        if (to.Type.IsVoid && isStatic)
            return new BoundConversion(syntax, ConversionKind.ToVoid, Discard(value), TypeCatalog.Void);

        if (to.Type is ClassSymbol && isStatic)
            return RequireComplete(syntax, to) ? DirectInitialize(to.Unqualified, [value], syntax) : new BoundErrorExpression(syntax);

        // What can be converted without a cast keeps that meaning
        if (isStatic)
        {
            if (GetTargetClass(to) is ClassSymbol target)
                EnsureComplete(target, syntax);
            ImplicitConversion conversion = Classify(value, to, allowExplicit: true);
            if (conversion.IsAmbiguous)
                return Error(syntax, $"The conversion from '{value.Type}' to '{to}' is ambiguous.");
            if (conversion.Exists && !(kind == CastKind.CStyle && conversion.NeedsTemporary))
                return Apply(value, to, conversion, syntax);
        }

        value = ResolveGroup(value);
        if (value.HasErrors)
            return value;

        BoundExpression? result = to.Type is ReferenceTypeSymbol reference
            ? CastToReference(syntax, kind, reference, value)
            : CastToScalar(syntax, kind, to.Unqualified, ToRValue(value));
        if (result is null && isStatic && to.Type.IsReference)
            return ConvertImplicitly(value, to, syntax, allowExplicit: true);
        return result ?? Error(syntax, $"'{value.Type}' cannot be cast to '{to}'.");
    }

    private BoundExpression? CastToReference(SyntaxNode syntax, CastKind kind, ReferenceTypeSymbol to, BoundExpression value)
    {
        QualifiedType referred = to.ReferredType;
        ValueCategory category = to.IsRValue && !referred.Type.IsFunction ? ValueCategory.XValue : ValueCategory.LValue;
        if (!value.IsGLValue || (!to.IsRValue && !value.IsLValue) || value.IsBitField)
            return null;

        bool dropsQualifiers = (value.Type.ObjectQualifiers & ~referred.ObjectQualifiers) != 0;
        bool isSame = ReferenceEquals(_types.Unqualify(referred).Type, _types.Unqualify(value.Type).Type);
        if (kind == CastKind.Const)
            return isSame ? new BoundConversion(syntax, ConversionKind.Reinterpret, value, referred, category) : null;
        if (dropsQualifiers && kind != CastKind.CStyle)
            return null;
        if (kind == CastKind.Reinterpret || isSame)
            return new BoundConversion(syntax, ConversionKind.Reinterpret, value, referred, category);

        if (value.Type.Type is ClassSymbol source && referred.Type is ClassSymbol target)
        {
            if (source.IsDerivedFrom(target))
                return new BoundConversion(syntax, ConversionKind.Reinterpret, ConvertToBase(syntax, value, target), referred, category);
            if (target.IsDerivedFrom(source))
            {
                CheckDowncast(syntax, target, source);
                return new BoundConversion(syntax, ConversionKind.BaseToDerived, value, referred, category);
            }
        }

        return kind == CastKind.CStyle ? new BoundConversion(syntax, ConversionKind.Reinterpret, value, referred, category) : null;
    }

    private BoundExpression? CastToScalar(SyntaxNode syntax, CastKind kind, QualifiedType to, BoundExpression value)
    {
        TypeSymbol source = value.Type.Type, target = to.Type;
        bool isStatic = kind is CastKind.Static or CastKind.CStyle;
        bool isReinterpret = kind is CastKind.Reinterpret or CastKind.CStyle;
        if (value.HasErrors)
            return value;

        if (target is MemberPointerTypeSymbol member)
            return CastMemberPointer(syntax, kind, member, value);

        if (source is PointerTypeSymbol from && target is PointerTypeSymbol pointer)
        {
            QualifiedType x = from.PointeeType, y = pointer.PointeeType;
            bool isSimilar = IsSimilar(x, y);
            if (kind == CastKind.Const)
                return isSimilar && !x.Type.IsFunction ? ConvertScalar(value, to, syntax) : null;
            if ((x.ObjectQualifiers & ~y.ObjectQualifiers) != 0 && kind != CastKind.CStyle)
                return null;

            if (isStatic && x.Type is ClassSymbol @base && y.Type is ClassSymbol derived && derived.IsDerivedFrom(@base))
            {
                CheckDowncast(syntax, derived, @base);
                return new BoundConversion(syntax, ConversionKind.BaseToDerived, value, to);
            }

            if (isStatic && x.Type is ClassSymbol first && y.Type is ClassSymbol second && first.IsDerivedFrom(second))
                return ConvertScalar(value, to, syntax);
            return isReinterpret || isSimilar || (x.Type.IsVoid && !y.Type.IsFunction)
                ? new BoundConversion(syntax, ConversionKind.Reinterpret, value, to, constantValue: value.ConstantValue)
                : null;
        }

        if (isStatic && (source.IsArithmetic || source is EnumSymbol) && (target.IsArithmetic || target is EnumSymbol))
            return ConvertScalar(value, to, syntax);
        if (!isReinterpret)
            return null;

        if (target is PointerTypeSymbol && (source.IsInteger || source is EnumSymbol))
        {
            BoundExpression number = ConvertScalar(value, _facts.IsSigned(source) ? _facts.DifferenceType : _facts.SizeType, syntax);
            return new BoundConversion(syntax, ConversionKind.IntegerToPointer, number, to);
        }

        if ((source is PointerTypeSymbol || source.IsNullPointer) && target.IsInteger)
        {
            return _facts.SizeOf(target) >= _facts.Target.PointerSize
                ? ConvertScalar(value, to, syntax)
                : Error(syntax, $"'{to}' is too small for a pointer.");
        }

        return ReferenceEquals(source, target) ? value : null;
    }

    private void CheckDowncast(SyntaxNode syntax, ClassSymbol derived, ClassSymbol @base)
    {
        if (IsBehindVirtual(derived, @base))
            Report(syntax, $"'{@base}' is a virtual base of '{derived}', which only 'dynamic_cast' can get back to.");
        else
            CheckBase(syntax, derived, @base);
    }

    /// <summary>Tests for a base class whose place depends on the whole object</summary>
    private static bool IsBehindVirtual(ClassSymbol derived, ClassSymbol @base)
        => !ReferenceEquals(derived, @base) && derived.VirtualBases.Any(item => ReferenceEquals(item, @base) || item.IsDerivedFrom(@base));

    private static bool IsSimilar(QualifiedType first, QualifiedType second) => (first.Type, second.Type) switch
    {
        (PointerTypeSymbol x, PointerTypeSymbol y) => IsSimilar(x.PointeeType, y.PointeeType),
        (MemberPointerTypeSymbol x, MemberPointerTypeSymbol y) => ReferenceEquals(x.ClassType, y.ClassType) && IsSimilar(x.MemberType, y.MemberType),
        (ArrayTypeSymbol x, ArrayTypeSymbol y) => x.Length == y.Length && IsSimilar(x.ElementType, y.ElementType),
        _ => ReferenceEquals(first.Type, second.Type),
    };

    // Questions about types

    private BoundExpression BindTypeQuery(TypeQueryExpressionSyntax syntax)
    {
        switch (syntax.Keyword.Kind)
        {
            case SyntaxKind.TypeidKeyword:
                return BindTypeInfo(syntax);

            case SyntaxKind.NoexceptKeyword:
                (bool canThrow, bool wasEvaluated) = (_canThrow, !_isUnevaluated);
                (_canThrow, _isUnevaluated) = (false, true);
                BoundExpression tested = ResolveGroup(BindExpression(syntax.Operand));
                bool isNoexcept = !_canThrow;
                (_canThrow, _isUnevaluated) = (canThrow, !wasEvaluated);
                return tested.HasErrors ? new BoundErrorExpression(syntax) : MakeInteger(syntax, TypeCatalog.Bool, isNoexcept ? 1 : 0);
        }

        bool isSizeof = syntax.Keyword.Kind == SyntaxKind.SizeofKeyword;
        int alignment = 0;
        if (TryBindTypeOperand(syntax.Operand) is not QualifiedType type)
        {
            bool wasUnevaluated = _isUnevaluated;
            _isUnevaluated = true;
            BoundExpression operand = ResolveGroup(BindExpression(syntax.Operand));
            _isUnevaluated = wasUnevaluated;
            if (operand.IsBitField)
                return Error(syntax, "A bit-field has no size in bytes.");

            type = operand.Type;
            alignment = operand switch
            {
                BoundSymbolExpression symbol when symbol.Symbol is VariableSymbol variable => variable.Alignment,
                BoundFieldAccess access => access.Field.Alignment,
                _ => 0,
            };
        }

        if (type.Type is ReferenceTypeSymbol reference)
            type = reference.ReferredType;
        if (type.Type.IsError)
            return new BoundErrorExpression(syntax);
        if (type.Type.IsFunction)
            return Error(syntax, "A function has no size.");

        TypeSymbol measured = isSizeof ? type.Type : GetElementType(type.Type);
        if (!RequireDefined(syntax, new QualifiedType(measured)))
            return new BoundErrorExpression(syntax);
        return MakeInteger(syntax, _facts.SizeType, isSizeof ? _facts.SizeOf(measured) : Math.Max(alignment, _facts.AlignOf(measured)));
    }

    private BoundExpression BindOffsetof(OffsetofExpressionSyntax syntax)
    {
        QualifiedType type = BindTypeId(syntax.Type);
        if (type.Type.IsError)
            return new BoundErrorExpression(syntax);
        if (type.Type is not ClassSymbol @class)
            return Error(syntax, $"'{type}' has no members.");
        if (!RequireDefined(syntax, type) || FindOffset(syntax.Member, @class) is not (_, long offset))
            return new BoundErrorExpression(syntax);
        return MakeInteger(syntax, _facts.SizeType, offset);
    }

    private (TypeSymbol Type, long Offset)? FindOffset(ExpressionSyntax syntax, ClassSymbol @class)
    {
        switch (syntax)
        {
            case IdentifierNameSyntax name:
                if (NameLookup.LookupMember(@class, name.IdentifierToken.Text) is not [FieldSymbol field] || field.IsBitField)
                {
                    Report(syntax, $"'{@class}' has no member '{name.IdentifierToken.Text}' with an address.");
                    return null;
                }

                _data.References[name] = field;
                if (IsBehindVirtual(@class, GetNamedOwner(field)))
                {
                    Report(syntax, $"'{field.Name}' belongs to a virtual base of '{@class}', so it has no fixed offset.");
                    return null;
                }

                return (field.Type.Type, GetFieldOffset(@class, field));

            case MemberAccessExpressionSyntax access when access.OperatorToken.Kind == SyntaxKind.DotToken:
                if (FindOffset(access.Expression, @class) is not (TypeSymbol inner, long start))
                    return null;
                if (inner is ClassSymbol nested)
                    return FindOffset(access.Name, nested) is (TypeSymbol type, long offset) ? (type, start + offset) : null;
                break;

            case ElementAccessExpressionSyntax access when access.Arguments is [ExpressionSyntax argument]:
                if (FindOffset(access.Expression, @class) is not (TypeSymbol outer, long first) || BindIntegerConstant(argument) is not Int128 index)
                    return null;
                if (outer is ArrayTypeSymbol array)
                    return (array.ElementType.Type, first + (long)index * _facts.SizeOf(array.ElementType.Type));
                break;
        }

        Report(syntax, "Expected the name of a member.");
        return null;
    }

    internal static long GetFieldOffset(ClassSymbol @class, FieldSymbol field)
    {
        ClassSymbol owner = field.ContainingClass!;
        long offset = owner.Layout!.GetPlacement(field).ByteOffset;
        return offset + (owner.AnonymousField is FieldSymbol holder ? GetFieldOffset(@class, holder) : GetBaseOffset(@class, owner));
    }

    private static long GetBaseOffset(ClassSymbol @class, ClassSymbol target)
    {
        if (ReferenceEquals(@class, target))
            return 0;

        ClassSymbol next = @class.Bases.First(@base => @base.Type.GetDistanceTo(target) >= 0).Type;
        return @class.Layout!.GetBaseOffset(next) + GetBaseOffset(next, target);
    }

    // Allocation

    private BoundExpression BindNew(NewExpressionSyntax syntax)
    {
        // The first bound of an allocated array need not be constant, so it does not become part of the type
        ArrayDeclaratorSyntax? previous = _allocatedArray;
        ArrayDeclaratorSyntax? declarator = FindAllocatedArray(syntax.Type.Declarator);
        _allocatedArray = declarator;
        QualifiedType type = BindTypeId(syntax.Type);
        _allocatedArray = previous;

        ImmutableArray<BoundExpression> placement = syntax.Placement is null ? [] : BindArguments(syntax.Placement.Arguments);
        BoundExpression? count = null;
        if (declarator is not null)
        {
            if (declarator.Size is not null)
                count = BindArraySize(declarator.Size);
            else if (syntax.Initializer is null)
                return Error(syntax, "The array has no size.");
        }
        else if (type.Type is ArrayTypeSymbol allocated && allocated.Length is long length)
        {
            count = MakeInteger(null, _facts.SizeType, length);
            type = allocated.ElementType;
        }

        if (type.Type.IsError || count?.HasErrors == true || placement.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);

        bool isArray = declarator is not null || count is not null;
        BoundExpression? initializer = null;
        bool isDeduced = ContainsPlaceholder(type);
        if (isDeduced)
        {
            if (isArray)
                return Error(syntax, "The type of an array cannot be deduced here.");

            bool isClass = type.Type is DeducedClassTypeSymbol;
            ImmutableArray<BoundExpression> values = BindInitializerValues(syntax.Initializer);
            if (DeduceVariableType(syntax, syntax.Initializer, type, ref values) is not QualifiedType deduced)
                return new BoundErrorExpression(syntax);
            type = deduced;
            initializer = isClass ? ApplyInitializer(syntax.Initializer, values, type, syntax) : Initialize(type, values[0], syntax);
        }

        if (type.Type.IsReference || type.Type.IsFunction)
            return Error(syntax, $"An object of type '{type}' cannot be allocated.");
        if (!RequireComplete(syntax, type))
            return new BoundErrorExpression(syntax);

        if (!isDeduced)
            initializer = BindInitializer(syntax.Initializer, isArray ? _types.ArrayOf(type, (long?)count?.ConstantValue?.Integer) : type, syntax);
        if (initializer is not null && initializer.HasErrors)
            return initializer;

        if (isArray && count is null && initializer?.Type.Type is ArrayTypeSymbol array && array.Length is long elements)
            count = MakeInteger(null, _facts.SizeType, elements);

        string suffix = isArray ? "[]" : string.Empty;
        ImmutableArray<FunctionSymbol> allocators = FindAllocationFunctions(_global, $"operator new{suffix}", type.Type, syntax.ColonColonToken is not null);
        BoundExpression size = MakeInteger(null, _facts.SizeType, _facts.SizeOf(type.Type));
        ImmutableArray<BoundExpression> arguments = [size, .. placement];
        OverloadResult result = default;
        bool isOverAligned = _facts.IsOverAligned(type.Type);
        if (isOverAligned && FindStdMembers("align_val_t") is [EnumSymbol alignment])
        {
            arguments = [size, MakeInteger(null, new QualifiedType(alignment), _facts.AlignOf(type.Type)), .. placement];
            result = ResolveOverload(allocators, null, arguments);
        }

        if (result.Best is null && !result.IsAmbiguous)
        {
            arguments = [size, .. placement];
            result = ResolveOverload(allocators, null, arguments);
        }

        if (result.Best is not Candidate best)
            return ReportOverloads(syntax, $"operator new{suffix}", allocators, null, arguments, result);
        if (!UseFunction(syntax, best.Function))
            return new BoundErrorExpression(syntax);

        ImmutableArray<BoundExpression> converted = ConvertArguments(syntax, best.Function, arguments, best.Conversions!);
        if (converted.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);

        bool isGlobal = syntax.ColonColonToken is not null;
        FunctionSymbol? deallocator = placement.IsEmpty
            ? FindDeallocator(_global, type.Type, isArray, isGlobal, isOverAligned)
            : FindAllocationFunctions(_global, $"operator delete{suffix}", type.Type, isGlobal).FirstOrDefault(function => TakesSamePlacement(function, best.Function));
        if (deallocator is not null && !UseFunction(syntax, deallocator))
            return new BoundErrorExpression(syntax);
        return new BoundNewExpression(syntax, _types.PointerTo(type), type, best.Function, converted[1..], count, initializer, deallocator, !placement.IsEmpty);
    }

    private static bool TakesSamePlacement(FunctionSymbol deallocator, FunctionSymbol allocator)
        => deallocator.FunctionType.ParameterTypes.Skip(1).SequenceEqual(allocator.FunctionType.ParameterTypes.Skip(1));

    private static ArrayDeclaratorSyntax? FindAllocatedArray(DeclaratorSyntax? declarator)
    {
        while (true)
        {
            switch (declarator)
            {
                case ArrayDeclaratorSyntax array when array.Declarator is null: return array;
                case ArrayDeclaratorSyntax array: declarator = array.Declarator; break;
                case ParenthesizedDeclaratorSyntax parenthesized: declarator = parenthesized.Declarator; break;
                default: return null;
            }
        }
    }

    private BoundExpression BindArraySize(ExpressionSyntax syntax)
    {
        BoundExpression size = ToRValue(ConvertClassOperand(BindExpression(syntax), static type => type.IsIntegerOrUnscopedEnum));
        if (size.HasErrors)
            return size;
        if (!size.Type.Type.IsIntegerOrUnscopedEnum)
            return Error(syntax, "The size of an array has to be an integer.");
        return size.ConstantValue is ConstantValue value && value.Integer < 0 && _facts.IsSigned(size.Type.Type)
            ? Error(syntax, "The size of an array is negative.")
            : ConvertScalar(size, _facts.SizeType, syntax);
    }

    private static ImmutableArray<FunctionSymbol> FindAllocationFunctions(NamespaceSymbol global, string name, TypeSymbol type, bool isGlobal)
    {
        if (!isGlobal && GetElementType(type) is ClassSymbol @class)
        {
            ImmutableArray<FunctionSymbol> members = [.. NameLookup.LookupMember(@class, name).OfType<FunctionSymbol>()];
            if (!members.IsEmpty)
                return members;
        }

        return [.. global.Scope.LookupLocal(name).OfType<FunctionSymbol>()];
    }

    // The form without a size is preferred, as it is the only one a program has to replace
    internal static FunctionSymbol? FindDeallocator(NamespaceSymbol global, TypeSymbol type, bool isArray, bool isGlobal, bool isOverAligned)
    {
        ImmutableArray<FunctionSymbol> functions = FindAllocationFunctions(global, isArray ? "operator delete[]" : "operator delete", type, isGlobal);
        FunctionSymbol? aligned = isOverAligned
            ? functions.FirstOrDefault(static function => function.Parameters is [_, ParameterSymbol alignment] && alignment.Type.Type is EnumSymbol)
            : null;
        return aligned ?? functions
            .Where(static function => function.Parameters.Length == 1 || function.TakesSize)
            .MinBy(static function => function.Parameters.Length);
    }

    private BoundExpression BindDelete(DeleteExpressionSyntax syntax)
    {
        BoundExpression operand = ToRValue(ConvertClassOperand(BindExpression(syntax.Expression), static type => type is PointerTypeSymbol));
        if (operand.HasErrors)
            return operand;
        if (operand.Type.Type is not PointerTypeSymbol pointer || pointer.PointeeType.Type.IsVoid || pointer.PointeeType.Type.IsFunction)
            return Error(syntax, $"'delete' needs a pointer to an object, not '{operand.Type}'.");

        QualifiedType pointee = pointer.PointeeType;
        if (!RequireDefined(syntax, pointee))
            return new BoundErrorExpression(syntax);

        bool isArray = syntax.OpenBracketToken is not null;
        FunctionSymbol? destructor = (GetElementType(pointee.Type) as ClassSymbol)?.Destructor;
        if (destructor is not null)
        {
            if (!UseFunction(syntax, destructor))
                return new BoundErrorExpression(syntax);
            if (destructor.IsTrivial)
                destructor = null;
        }

        if (FindDeallocator(_global, pointee.Type, isArray, syntax.ColonColonToken is not null, _facts.IsOverAligned(pointee.Type)) is not FunctionSymbol deallocator)
            return Error(syntax, $"'{pointee}' has no function that frees its memory.");
        return UseFunction(syntax, deallocator)
            ? new BoundDeleteExpression(syntax, operand, isArray, destructor, deallocator)
            : new BoundErrorExpression(syntax);
    }
}
