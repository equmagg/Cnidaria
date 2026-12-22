using System.Collections.Immutable;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private static StructuredBindingDeclaratorSyntax? FindBinding(DeclaratorSyntax? declarator)
    {
        while (declarator is PointerDeclaratorSyntax pointer)
            declarator = pointer.Declarator;
        return declarator as StructuredBindingDeclaratorSyntax;
    }

    private ImmutableArray<BoundVariableDeclaration> BindStructuredBinding(InitDeclaratorSyntax syntax, StructuredBindingDeclaratorSyntax binding, in SpecifierInfo specifiers)
    {
        ImmutableArray<BoundExpression> values = BindInitializerValues(syntax.Initializer);
        if (values is [BoundList list])
            values = list.Items;
        if (values is [not BoundList and BoundExpression value])
            return BindStructuredBinding(syntax, binding, specifiers, ResolveGroup(value));

        Report(syntax, "Structured bindings need an initializer with a single value.");
        DeclareErrors(binding);
        return [];
    }

    /// <summary>Declares names for the parts of a value, which moves into a variable of its own unless the names refer to it</summary>
    private ImmutableArray<BoundVariableDeclaration> BindStructuredBinding(InitDeclaratorSyntax syntax, StructuredBindingDeclaratorSyntax binding, in SpecifierInfo specifiers, BoundExpression value)
    {
        QualifiedType type = ApplyDeclarator(syntax.Declarator, specifiers.Type, new DeclaratorInfo(), specifiers);
        if (specifiers.IsConstexpr)
            type = _types.Qualify(type, TypeQualifiers.Const);
        if (value.HasErrors || type.Type.IsError)
        {
            DeclareErrors(binding);
            return [];
        }

        // An array is copied here instead of becoming a pointer
        var array = value.Type.Type as ArrayTypeSymbol;
        QualifiedType? deduced = array is not null && type.Type is PlaceholderTypeSymbol
            ? _types.Qualify(_types.Unqualify(value.Type), type.Qualifiers)
            : DeducePlaceholder(syntax, type, value, null);
        if (deduced is not QualifiedType whole)
        {
            DeclareErrors(binding);
            return [];
        }

        Scope scope = _scope.Declaring;
        var variable = new VariableSymbol("__" + string.Join('_', binding.Names.Select(static name => ((IdentifierNameSyntax)name.Name).IdentifierToken.Text)), whole)
        {
            ContainingSymbol = scope.Owner ?? _function?.Function,
            StorageClass = specifiers.StorageClass,
            HasInternalLinkage = scope.Kind == ScopeKind.Namespace,
            IsConstexpr = specifiers.IsConstexpr,
            IsThreadLocal = specifiers.IsThreadLocal,
            IsDefined = true,
        };
        BoundExpression initializer = array is not null && whole.Type is ArrayTypeSymbol ? CopyArray(array, value, SpecialMember.CopyConstructor, whole) : Initialize(whole, value, syntax);
        var variables = ImmutableArray.CreateBuilder<BoundVariableDeclaration>();
        variables.Add(new BoundVariableDeclaration(syntax, variable, FinishVariable(syntax, variable, initializer)));

        BoundExpression source = MakeVariableExpression(null, variable);
        EnsureComplete(source.Type.Type, syntax);
        ImmutableArray<Symbol> parts = source.Type.Type switch
        {
            ArrayTypeSymbol whichArray when whichArray.Length is long length
                => [.. Enumerable.Range(0, (int)length).Select(index => new StructuredBindingSymbol(string.Empty, _types.Qualify(whichArray.ElementType, source.Type.Qualifiers), variable) { Index = index })],
            ClassSymbol @class when GetTupleSize(syntax, @class) is int size => BindTupleElements(syntax, variable, size, variables),
            ClassSymbol @class => GetFieldBindings(syntax, @class, source, variable),
            _ => [],
        };
        if (parts.Length != binding.Names.Length)
        {
            if (parts.IsEmpty || parts[0] is not ErrorSymbol)
                Report(syntax, $"A value of type '{source.Type}' has {parts.Length} parts, not {binding.Names.Length}.");
            DeclareErrors(binding);
            return variables.ToImmutable();
        }

        for (int i = 0; i < parts.Length; i++)
        {
            parts[i].Name = ((IdentifierNameSyntax)binding.Names[i].Name).IdentifierToken.Text;
            Declare(binding.Names[i], parts[i]);
        }

        return variables.ToImmutable();
    }

    private void DeclareErrors(StructuredBindingDeclaratorSyntax binding)
    {
        foreach (NameDeclaratorSyntax name in binding.Names)
            DeclareError(name.Name);
    }

    private ImmutableArray<Symbol> GetFieldBindings(SyntaxNode syntax, ClassSymbol @class, BoundExpression source, VariableSymbol variable)
    {
        // All of the members have to come from a single class
        ClassSymbol owner = @class;
        while (owner.Fields.IsEmpty && owner.Bases.Where(static @base => @base.Type.IsEmpty).Count() is int empty && owner.Bases.Length - empty == 1)
            owner = owner.Bases.First(static @base => !@base.Type.IsEmpty).Type;

        foreach (FieldSymbol field in owner.Fields)
            CheckAccess(syntax, field, @class);
        return [.. owner.Fields.Select(field => new StructuredBindingSymbol(
            string.Empty,
            field.Type.Type.IsReference || field.IsMutable ? field.Type : _types.Qualify(field.Type, source.Type.Qualifiers),
            variable) { Field = field })];
    }

    private int? GetTupleSize(SyntaxNode syntax, ClassSymbol @class)
    {
        if (FindStdTemplate("tuple_size") is not ClassTemplateSymbol template || Specialize(syntax, template, [TemplateArgument.FromType(new QualifiedType(@class))]) is not ClassSymbol trait)
            return null;

        EnsureComplete(trait, syntax);
        return trait.IsComplete && NameLookup.LookupMember(trait, "value") is [VariableSymbol size] && size.ConstantValue is ConstantValue value ? (int)value.Integer : null;
    }

    // The names stand for references to what the functions 'get' of the class give
    private ImmutableArray<Symbol> BindTupleElements(SyntaxNode syntax, VariableSymbol variable, int size, ImmutableArray<BoundVariableDeclaration>.Builder variables)
    {
        BoundExpression source = MakeVariableExpression(null, variable);
        if (variable.Type.Type is not ReferenceTypeSymbol reference || reference.IsRValue)
            source = ToXValue(source);

        var parts = ImmutableArray.CreateBuilder<Symbol>(size);
        ImmutableArray<FunctionSymbol> members = [.. NameLookup.LookupMember((ClassSymbol)source.Type.Type, "get").OfType<FunctionSymbol>().Where(static function => function.Template is not null)];
        for (int i = 0; i < size; i++)
        {
            TemplateArgument index = TemplateArgument.FromValue(_facts.SizeType, ConstantValue.FromInteger(i));
            if (FindStdTemplate("tuple_element") is not ClassTemplateSymbol template
                || Specialize(syntax, template, [index, TemplateArgument.FromType(source.Type.Unqualified)]) is not ClassSymbol trait
                || !RequireDefined(syntax, new QualifiedType(trait))
                || NameLookup.LookupMember(trait, "type") is not [Symbol element])
            {
                return [new ErrorSymbol(string.Empty)];
            }

            BoundExpression value = members.IsEmpty
                ? BindOverloadedCall(syntax, "get", FindArgumentDependent("get", [source]), null, [source], given: [index])
                : BindOverloadedCall(syntax, "get", members, source, [], given: [index]);
            if (value.HasErrors)
                return [new ErrorSymbol(string.Empty)];

            QualifiedType type = _types.Qualify(GetNamedType(element), source.Type.Qualifiers);
            var part = new VariableSymbol($"{variable.Name}_{i}", _types.ReferenceTo(type, isRValue: !value.IsLValue))
            {
                ContainingSymbol = variable.ContainingSymbol,
                StorageClass = variable.StorageClass,
                HasInternalLinkage = variable.HasInternalLinkage,
                IsThreadLocal = variable.IsThreadLocal,
                IsDefined = true,
            };
            variables.Add(new BoundVariableDeclaration(syntax, part, FinishVariable(syntax, part, Initialize(part.Type, value, syntax))));
            parts.Add(new StructuredBindingSymbol(string.Empty, type, part));
        }

        return parts.ToImmutable();
    }

    private BoundExpression MakeBindingExpression(SyntaxNode? syntax, StructuredBindingSymbol binding)
    {
        BoundExpression source = MakeVariableExpression(syntax, binding.Variable);
        if (source.HasErrors)
            return source;
        if (binding.Field is not null)
            return MakeFieldAccess(syntax, source, binding.Field);
        if (binding.Index is not int index)
            return source;

        BoundExpression address = BindBuiltinBinary(syntax!, BinaryOperatorKind.Add, source, MakeInteger(null, _facts.DifferenceType, index));
        return new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, address, binding.Type, ValueCategory.LValue);
    }
}
