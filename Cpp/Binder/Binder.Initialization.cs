using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    // Walks over the items of a braced list, which the parts of an aggregate can share when inner braces are left out
    private sealed class ListCursor(BoundList list)
    {
        public BoundList List { get; } = list;
        public int Index { get; set; }
        public bool IsAtEnd => Index == List.Items.Length;
        public BoundExpression Current => List.Items[Index];
    }

    /// <summary>Binds what an initializer or argument holds, which can be a braced list</summary>
    private BoundExpression BindInitializerValue(ExpressionSyntax syntax)
        => syntax is InitializerListSyntax list ? BindList(list) : BindExpression(syntax);

    private BoundExpression BindList(InitializerListSyntax syntax)
    {
        var builder = ImmutableArray.CreateBuilder<BoundExpression>(syntax.Items.Length);
        foreach (InitializerListItemSyntax item in syntax.Items)
        {
            if (item.Value is PackExpansionSyntax pack)
                builder.AddRange(ExpandPack(item, () => BindInitializerValue(pack.Pattern), out _));
            else
                builder.Add(BindInitializerValue(item.Value));
        }

        ImmutableArray<BoundExpression> items = builder.ToImmutable();
        return items.Any(static item => item.HasErrors)
            ? new BoundErrorExpression(syntax)
            : new BoundList(syntax, items) { HasDesignators = syntax.Items.Any(static item => !item.Designators.IsEmpty) };
    }

    /// <summary>Binds the initializer of an object of a known type. Null leaves the object uninitialized</summary>
    private BoundExpression? BindInitializer(InitializerSyntax? syntax, QualifiedType type, SyntaxNode node)
        => ApplyInitializer(syntax, BindInitializerValues(syntax), type, node);

    /// <summary>Binds what an initializer holds before the type of the object matters. A braced list is a single value</summary>
    private ImmutableArray<BoundExpression> BindInitializerValues(InitializerSyntax? syntax) => syntax switch
    {
        EqualsInitializerSyntax initializer => [BindInitializerValue(initializer.Value)],
        BracedInitializerSyntax initializer => [BindList(initializer.List)],
        ParenthesizedInitializerSyntax initializer => BindArguments(initializer.Arguments),
        _ => [],
    };

    private BoundExpression? ApplyInitializer(InitializerSyntax? syntax, ImmutableArray<BoundExpression> values, QualifiedType type, SyntaxNode node)
    {
        switch (syntax)
        {
            case null:
                return type.Type.IsReference ? Error(node, "A reference needs an initializer.") : DefaultInitialize(type, node);

            case EqualsInitializerSyntax initializer:
                return Initialize(type, values[0], initializer.Value);

            case BracedInitializerSyntax initializer:
                return values[0] is BoundList list ? ListInitialize(type, list, isCopy: false, initializer.List) : values[0];

            case ParenthesizedInitializerSyntax:
                return values.IsEmpty ? ValueInitialize(type, node) : DirectInitialize(type, values, node);

            default:
                return new BoundErrorExpression(node);
        }
    }

    /// <summary>Initializes an object or reference as '=' does</summary>
    private BoundExpression Initialize(QualifiedType type, BoundExpression value, SyntaxNode? syntax)
    {
        if (value.HasErrors)
            return new BoundErrorExpression(syntax);
        if (value is BoundList list)
            return ListInitialize(type, list, isCopy: true, syntax);

        if (type.Type is ArrayTypeSymbol array)
        {
            return IsStringFor(array, value)
                ? InitializeString(array, (BoundStringLiteral)value)
                : Error(syntax, $"An array of type '{type}' needs a braced list.");
        }

        return ConvertImplicitly(value, type, syntax);
    }

    private BoundExpression? DefaultInitialize(QualifiedType type, SyntaxNode? syntax)
    {
        switch (type.Type)
        {
            case ArrayTypeSymbol array:
                BoundExpression? filler = DefaultInitialize(array.ElementType, syntax);
                return filler is null || filler.HasErrors ? filler : new BoundAggregate(syntax, type, [], filler);

            case ClassSymbol @class:
                if (!RequireDefined(syntax, type))
                    return new BoundErrorExpression(syntax);

                BoundExpression result = Construct(type, @class, [], syntax);
                return result is BoundConstruction construction && construction.Constructor.IsTrivial ? null : result;

            default:
                return null;
        }
    }

    /// <summary>Initializes an object as empty parentheses or braces do</summary>
    private BoundExpression ValueInitialize(QualifiedType type, SyntaxNode? syntax)
    {
        switch (type.Type)
        {
            case ErrorTypeSymbol:
                return new BoundErrorExpression(syntax);

            case ReferenceTypeSymbol:
                return Error(syntax, "A reference needs an initializer.");

            case ArrayTypeSymbol array:
                BoundExpression filler = ValueInitialize(array.ElementType, syntax);
                return filler switch
                {
                    _ when filler.HasErrors => filler,
                    BoundConstruction or BoundAggregate => new BoundAggregate(syntax, type, [], filler),
                    _ => new BoundZeroInitialization(syntax, type),
                };

            case ClassSymbol @class:
                if (!RequireDefined(syntax, type))
                    return new BoundErrorExpression(syntax);

                return Construct(type, @class, [], syntax) switch
                {
                    BoundConstruction construction when construction.Constructor.IsTrivial => new BoundZeroInitialization(syntax, type),
                    BoundConstruction construction when !construction.Constructor.IsUserProvided => new BoundConstruction(syntax, type, construction.Constructor, construction.Arguments, isZeroedFirst: true),
                    BoundExpression construction => construction,
                };

            case PointerTypeSymbol or MemberPointerTypeSymbol:
                return ConvertScalar(new BoundLiteral(syntax, TypeCatalog.Builtin(BuiltinTypeKind.NullPointer), ConstantValue.FromInteger(0)), type);

            case VectorTypeSymbol:
                return Error(syntax, $"'{type.Unqualified}' has no zero value. An intrinsic makes one.");

            default:
                return type.Type.IsVoid || !RequireDefined(syntax, type)
                    ? new BoundErrorExpression(syntax)
                    : new BoundLiteral(syntax, type.Unqualified, type.Type.IsFloating ? ConstantValue.FromFloating(0) : ConstantValue.FromInteger(0));
        }
    }

    /// <summary>Initializes an object or reference as parentheses do</summary>
    private BoundExpression DirectInitialize(QualifiedType type, ImmutableArray<BoundExpression> arguments, SyntaxNode? syntax)
    {
        if (type.Type.IsError || arguments.Any(static argument => argument.HasErrors))
            return new BoundErrorExpression(syntax);

        switch (type.Type)
        {
            case ClassSymbol @class:
                if (!RequireDefined(syntax, type))
                    return new BoundErrorExpression(syntax);

                // A value of the class already is the new object
                if (arguments is [BoundExpression value] && !value.IsGLValue && ReferenceEquals(value.Type.Type, @class))
                    return value;

                if (@class.IsAggregate && !ResolveOverload(@class.Constructors, null, arguments).IsAmbiguous && ResolveOverload(@class.Constructors, null, arguments).Best is null)
                    return InitializeParts(type, GetAggregateParts(@class), arguments, syntax);
                return Construct(type, @class, arguments, syntax);

            case ArrayTypeSymbol array:
                if (arguments is [BoundExpression text] && IsStringFor(array, text))
                    return InitializeString(array, (BoundStringLiteral)text);

                ImmutableArray<QualifiedType> parts = [.. Enumerable.Repeat(array.ElementType, (int)Math.Min(array.Length ?? arguments.Length, arguments.Length))];
                return InitializeParts(array.Length is null ? _types.ArrayOf(array.ElementType, arguments.Length) : type, parts, arguments, syntax);

            default:
                return arguments is [BoundExpression argument]
                    ? ConvertImplicitly(argument, type, syntax, allowExplicit: true)
                    : Error(syntax, $"'{type}' takes a single initializer.");
        }
    }

    // Since C++20 parentheses can initialize an aggregate, without leaving out inner braces
    private BoundExpression InitializeParts(QualifiedType type, ImmutableArray<QualifiedType> parts, ImmutableArray<BoundExpression> arguments, SyntaxNode? syntax)
    {
        if (arguments.Length > parts.Length)
            return Error(syntax, $"There are more initializers than '{type}' has parts.");

        var elements = ImmutableArray.CreateBuilder<BoundAggregateElement>(parts.Length);
        var @class = type.Type as ClassSymbol;
        ImmutableArray<Symbol> members = @class is null ? [] : [.. @class.Bases.Select(static @base => (Symbol)@base.Type), .. @class.Fields.Where(static field => !field.IsUnnamedBitField)];
        for (int i = 0; i < parts.Length; i++)
        {
            BoundExpression value = i < arguments.Length
                ? Initialize(parts[i], arguments[i], arguments[i].Syntax ?? syntax)
                : members[i] is FieldSymbol field && field.HasInitializer ? UseMemberInitializer(field) : ValueInitialize(parts[i], syntax);
            elements.Add(new BoundAggregateElement(@class is null ? null : members[i], i, value));
        }

        BoundExpression? filler = type.Type is ArrayTypeSymbol array && array.Length > parts.Length ? ValueInitialize(array.ElementType, syntax) : null;
        return MakeAggregate(syntax, type, elements.ToImmutable(), filler);
    }

    private BoundExpression MakeAggregate(SyntaxNode? syntax, QualifiedType type, ImmutableArray<BoundAggregateElement> elements, BoundExpression? filler)
    {
        if (filler?.HasErrors == true || elements.Any(static element => element.Value.HasErrors))
            return new BoundErrorExpression(syntax);

        // The parts are destroyed by the aggregate even though it has no constructor that would need this
        if (type.Type is ClassSymbol @class)
            UseSubobjectDestructors(syntax, @class);
        return new BoundAggregate(syntax, type, elements, filler);
    }

    private BoundExpression Construct(QualifiedType type, ClassSymbol @class, ImmutableArray<BoundExpression> arguments, SyntaxNode? syntax)
    {
        return FinishConstruction(type, @class, ResolveOverload(@class.Constructors, null, arguments), arguments, syntax, isBracedList: false, isCopy: false);
    }

    private BoundExpression FinishConstruction(
        QualifiedType type,
        ClassSymbol @class,
        OverloadResult result,
        ImmutableArray<BoundExpression> arguments,
        SyntaxNode? syntax,
        bool isBracedList,
        bool isCopy)
    {
        if (result.Best is not Candidate best)
        {
            return arguments.IsEmpty && !result.IsAmbiguous
                ? Error(syntax, $"'{@class}' has no default constructor.")
                : ReportOverloads(syntax, @class.Name, [.. @class.Constructors.Where(static constructor => !constructor.IsImplicit)], null, arguments, result);
        }

        if (isCopy && best.Function.IsExplicit)
            return Error(syntax, $"'{best.Function.ToDisplayString()}' is explicit.");
        return MakeConstruction(syntax, type, best.Function, arguments, best.Conversions!, isBracedList: isBracedList);
    }

    // Strings

    private static bool IsStringFor(ArrayTypeSymbol array, BoundExpression value)
    {
        if (value is not BoundStringLiteral || array.ElementType.Type is not BuiltinTypeSymbol target || GetElementType(value.Type.Type) is not BuiltinTypeSymbol source)
            return false;

        BuiltinTypeKind element = target.BuiltinKind, character = source.BuiltinKind;
        return element == character
            || (character == BuiltinTypeKind.Char && element is BuiltinTypeKind.SignedChar or BuiltinTypeKind.UnsignedChar)
            || (character == BuiltinTypeKind.Char8 && element is BuiltinTypeKind.Char or BuiltinTypeKind.UnsignedChar);
    }

    private BoundExpression InitializeString(ArrayTypeSymbol array, BoundStringLiteral text)
    {
        long length = ((ArrayTypeSymbol)text.Type.Type).Length!.Value;
        if (array.Length < length)
            return Error(text.Syntax, $"The string needs an array of {length} elements.");
        return new BoundStringLiteral(text.Syntax, _types.ArrayOf(array.ElementType, array.Length ?? length), text.Value, ValueCategory.PRValue);
    }

    // Braced lists

    private BoundExpression ListInitialize(QualifiedType type, BoundList list, bool isCopy, SyntaxNode? syntax)
    {
        syntax ??= list.Syntax;
        ImmutableArray<BoundExpression> items = list.Items;
        switch (type.Type)
        {
            case ErrorTypeSymbol:
                return new BoundErrorExpression(syntax);

            case ReferenceTypeSymbol reference:
                QualifiedType referred = reference.ReferredType;
                if (items is [not (BoundList or BoundOverloadGroup) and BoundExpression target] && IsReferenceRelated(referred, target.Type))
                    return ConvertImplicitly(target, type, syntax);
                if (!reference.IsRValue && !referred.IsConst)
                    return Error(syntax, $"The reference '{type}' cannot be bound to a temporary value.");
                return ToGLValue(ListInitialize(_types.Unqualify(referred), list, isCopy, syntax));

            case ArrayTypeSymbol array:
                return items is [BoundExpression text] && IsStringFor(array, text)
                    ? InitializeString(array, (BoundStringLiteral)text)
                    : InitializeWholeAggregate(type, list, syntax);

            case ClassSymbol @class:
                if (!RequireDefined(syntax, type))
                    return new BoundErrorExpression(syntax);

                if (items is [not (BoundList or BoundOverloadGroup) and BoundExpression single] && single.Type.Type is ClassSymbol source && !list.HasDesignators && source.GetDistanceTo(@class) >= 0)
                    return isCopy ? ConvertImplicitly(single, type, syntax) : DirectInitialize(type, [single], syntax);

                if (items.IsEmpty && FindSpecialMember(@class, SpecialMember.DefaultConstructor) is FunctionSymbol constructor && !(@class.IsAggregate && constructor.IsDeleted))
                {
                    return isCopy && constructor.IsExplicit
                        ? Error(syntax, $"'{constructor.ToDisplayString()}' is explicit.")
                        : ValueInitialize(type, syntax);
                }

                if (IsInitializerList(type))
                    return MakeInitializerList(type, @class, items, syntax);
                if (@class.IsAggregate)
                    return InitializeWholeAggregate(type, list, syntax);
                if (list.HasDesignators)
                    return Error(syntax, $"'{@class}' is not an aggregate and takes no designators.");

                OverloadResult result = ResolveListConstructor(@class, list, out bool isWhole);
                return FinishConstruction(type, @class, result, isWhole ? [list] : items, syntax, isBracedList: !isWhole, isCopy);

            default:
                return InitializeScalar(type, list, isCopy, syntax);
        }
    }

    /// <summary>Makes a std::initializer_list, which points to an array that lives as long as a temporary in its place</summary>
    private BoundExpression MakeInitializerList(QualifiedType type, ClassSymbol @class, ImmutableArray<BoundExpression> items, SyntaxNode? syntax)
    {
        QualifiedType element = @class.TemplateArguments[0].Type;
        if (@class.Constructors.FirstOrDefault(static function => function.Parameters.Length == 2) is not FunctionSymbol constructor)
            return Error(syntax, "The header <initializer_list> is missing.");

        ImmutableArray<BoundAggregateElement> elements = [.. items.Select((item, index) => new BoundAggregateElement(
            null, index, element.Type.IsScalar && item is not BoundList ? ConvertNarrowing(item, element, item.Syntax) : Initialize(element, item, item.Syntax)))];
        BoundExpression array = MakeAggregate(syntax, _types.ArrayOf(_types.Qualify(element, TypeQualifiers.Const), items.Length), elements, null);
        if (array.HasErrors)
            return array;

        MarkUsed(constructor);
        return new BoundConstruction(syntax, type, constructor, [ToRValue(MakeTemporary(array)), new BoundLiteral(syntax, _facts.SizeType, ConstantValue.FromInteger(items.Length))]);
    }

    private BoundExpression InitializeScalar(QualifiedType type, BoundList list, bool isCopy, SyntaxNode? syntax)
    {
        switch (list.Items)
        {
            case []:
                return ValueInitialize(type, syntax);

            case [not BoundList and BoundExpression value] when !list.HasDesignators:
                // An enumeration with a fixed underlying type can be made from a number, though not with '='
                BoundExpression number = ToRValue(value);
                if (!isCopy && type.Type is EnumSymbol enumeration && enumeration.HasFixedUnderlyingType && !number.HasErrors && number.Type.Type.IsArithmetic)
                {
                    CheckNarrowing(number, new QualifiedType(enumeration.UnderlyingType), syntax);
                    return ConvertScalar(number, type, syntax);
                }

                return ConvertNarrowing(value, type, value.Syntax ?? syntax);

            default:
                return Error(syntax, $"'{type}' takes a single initializer.");
        }
    }

    private BoundExpression InitializeWholeAggregate(QualifiedType type, BoundList list, SyntaxNode? syntax)
    {
        var cursor = new ListCursor(list);
        BoundExpression value = InitializeAggregate(type, cursor, isOwnList: true, syntax);
        return cursor.IsAtEnd || value.HasErrors
            ? value
            : Error(cursor.Current.Syntax ?? syntax, $"There are more initializers than '{type}' has parts.");
    }

    private BoundExpression InitializeAggregate(QualifiedType type, ListCursor cursor, bool isOwnList, SyntaxNode? syntax)
    {
        if (type.Type is ArrayTypeSymbol array)
            return InitializeArray(array, cursor, isOwnList, syntax);

        var @class = (ClassSymbol)type.Type;
        return isOwnList && cursor.List.HasDesignators
            ? InitializeDesignated(type, @class, cursor, syntax)
            : InitializeClass(type, @class, cursor, syntax);
    }

    private BoundExpression InitializeArray(ArrayTypeSymbol array, ListCursor cursor, bool isOwnList, SyntaxNode? syntax)
    {
        var elements = ImmutableArray.CreateBuilder<BoundAggregateElement>();
        long next = 0;
        while (!cursor.IsAtEnd)
        {
            if (isOwnList && cursor.List.HasDesignators && !cursor.List.List.Items[cursor.Index].Designators.IsEmpty)
            {
                ImmutableArray<DesignatorSyntax> designators = cursor.List.List.Items[cursor.Index].Designators;
                if (designators is not [ArrayDesignatorSyntax designator])
                    return Error(designators[0], "An element of an array is designated by its index alone.");
                if (BindIntegerConstant(designator.Index) is not Int128 index)
                    return new BoundErrorExpression(syntax);
                if (index < next || index >= (array.Length ?? int.MaxValue))
                    return Error(designator, "The designated element lies outside of the array or in front of the previous one.");
                next = (long)index;
            }

            if (array.Length is long length ? next >= length : !isOwnList)
                break;

            int start = cursor.Index;
            BoundExpression value = InitializeElement(array.ElementType, cursor);
            if (cursor.Index == start)
                return Error(cursor.Current.Syntax ?? syntax, $"There are more initializers than '{array}' has parts.");
            elements.Add(new BoundAggregateElement(null, next++, value));
        }

        var type = new QualifiedType(array);
        if (array.Length is null && isOwnList)
            type = _types.ArrayOf(array.ElementType, next);
        BoundExpression? filler = elements.Count < (array.Length ?? next) ? ValueInitialize(array.ElementType, syntax) : null;
        return MakeAggregate(syntax, type, elements.ToImmutable(), filler);
    }

    private BoundExpression InitializeClass(QualifiedType type, ClassSymbol @class, ListCursor cursor, SyntaxNode? syntax)
    {
        var elements = ImmutableArray.CreateBuilder<BoundAggregateElement>();
        foreach (BaseClass @base in @class.Bases)
        {
            var baseType = new QualifiedType(@base.Type);
            elements.Add(new BoundAggregateElement(@base.Type, 0, cursor.IsAtEnd ? ValueInitialize(baseType, syntax) : InitializeElement(baseType, cursor)));
        }

        foreach (FieldSymbol field in GetInitializedFields(@class, cursor.IsAtEnd))
            elements.Add(new BoundAggregateElement(field, 0, cursor.IsAtEnd ? InitializeMissing(field, syntax) : InitializeElement(field.Type, cursor)));
        return MakeAggregate(syntax, type, elements.ToImmutable(), null);
    }

    // A list gives a value to the first member of a union only, and without one a default member initializer decides
    private static IEnumerable<FieldSymbol> GetInitializedFields(ClassSymbol @class, bool isAtEnd)
    {
        IEnumerable<FieldSymbol> fields = @class.Fields.Where(static field => !field.IsUnnamedBitField);
        if (!@class.IsUnion)
            return fields;
        return isAtEnd && fields.Any(static field => field.HasInitializer) ? fields.Where(static field => field.HasInitializer).Take(1) : fields.Take(1);
    }

    private BoundExpression InitializeMissing(FieldSymbol field, SyntaxNode? syntax)
    {
        if (field.HasInitializer)
            return UseMemberInitializer(field);
        return field.Type.Type.IsReference
            ? Error(syntax, $"The reference '{field.Name}' needs an initializer.")
            : ValueInitialize(field.Type, syntax);
    }

    private BoundExpression InitializeDesignated(QualifiedType type, ClassSymbol @class, ListCursor cursor, SyntaxNode? syntax)
    {
        var values = new Dictionary<FieldSymbol, BoundExpression>();
        int previous = -1;
        foreach (InitializerListItemSyntax item in cursor.List.List.Items)
        {
            if (item.Designators is not [FieldDesignatorSyntax designator])
                return Error(item, "Every initializer needs the name of one member.");

            string name = designator.NameToken.Text;
            if (@class.Scope.LookupLocal(name).OfType<FieldSymbol>().FirstOrDefault() is not FieldSymbol field)
                return Error(designator, $"'{@class}' has no member '{name}'.");

            _data.References[designator] = field;
            int start = cursor.Index;
            BoundExpression value = InitializeElement(field.Type, cursor);
            if (cursor.Index != start + 1)
                return Error(designator, $"The initializer of '{name}' needs braces.");

            while (!ReferenceEquals(field.ContainingClass, @class) && field.ContainingClass?.AnonymousField is FieldSymbol holder)
            {
                if (!field.ContainingClass.IsUnion)
                {
                    ReportUnsupported(designator, "Designators for the members of anonymous structs are");
                    return new BoundErrorExpression(syntax);
                }

                value = MakeAggregate(item, holder.Type, [new BoundAggregateElement(field, 0, value)], null);
                field = holder;
            }

            if (field.Ordinal <= previous)
                return Error(designator, "The designators have to follow the order of the members.");
            if (@class.IsUnion && previous >= 0)
                return Error(designator, "Only one member of a union can be initialized.");
            previous = field.Ordinal;
            values.Add(field, value);
        }

        var elements = ImmutableArray.CreateBuilder<BoundAggregateElement>();
        foreach (BaseClass @base in @class.Bases)
            elements.Add(new BoundAggregateElement(@base.Type, 0, ValueInitialize(new QualifiedType(@base.Type), syntax)));
        foreach (FieldSymbol field in @class.Fields)
        {
            if (values.TryGetValue(field, out BoundExpression? value))
                elements.Add(new BoundAggregateElement(field, 0, value));
            else if (!field.IsUnnamedBitField && !@class.IsUnion)
                elements.Add(new BoundAggregateElement(field, 0, InitializeMissing(field, syntax)));
        }

        return MakeAggregate(syntax, type, elements.ToImmutable(), null);
    }

    /// <summary>Initializes one part of an aggregate from the next item, or from several when the part is an aggregate without braces</summary>
    private BoundExpression InitializeElement(QualifiedType type, ListCursor cursor)
    {
        BoundExpression item = cursor.Current;
        if (item is not BoundList)
        {
            bool isElided = type.Type switch
            {
                ArrayTypeSymbol array => !IsStringFor(array, item),
                ClassSymbol @class when @class.IsAggregate => !Classify(item, type).Exists,
                _ => false,
            };
            if (isElided)
                return InitializeAggregate(type, cursor, isOwnList: false, item.Syntax);
        }

        cursor.Index++;
        return type.Type.IsScalar && item is not BoundList ? ConvertNarrowing(item, type, item.Syntax) : Initialize(type, item, item.Syntax);
    }
}
