using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

internal sealed partial class DeclarationsBinder
{
    // The methods of Object without parameters
    private static readonly string[] s_forbiddenComponentNames = ["clone", "finalize", "getClass", "hashCode", "notify", "notifyAll", "toString", "wait"];

    // Sealed types

    private void BindPermittedSubtypes(SourceTypeSymbol type)
    {
        FileScope file = _fileByType[type];
        TypeClauseSyntax? clause = type.Syntax switch
        {
            ClassDeclarationSyntax syntax => syntax.PermitsClause,
            InterfaceDeclarationSyntax syntax => syntax.PermitsClause,
            _ => null,
        };
        if ((type.Modifiers & DeclarationModifiers.Sealed) == 0)
        {
            if (clause is not null)
                Report(file, "CNJ_TYPE026", "Only a sealed type can have a permits clause.", clause.Span);

            return;
        }

        if (clause is null)
        {
            type.PermittedSubtypes = [.. _types.Where(t => t.SyntaxTree == type.SyntaxTree && IsDirectSubtype(t, type))];
            if (type.PermittedSubtypes.IsEmpty && !_types.Exists(static t => t.IsUnsupported || t.HasUnknownSupertype))
                Report(file, "CNJ_TYPE027", $"The sealed type '{type.Name}' has no subtypes in its file.", type.NameSpan);

            return;
        }

        Binder binder = CreateHeaderBinder(type);
        List<SourceTypeSymbol> permitted = [];
        foreach (TypeSyntax syntax in clause.Types)
        {
            TypeSymbol subtype = binder.BindType(syntax);
            if (TypeFacts.IsError(subtype))
                continue;
            if (subtype is not SourceTypeSymbol source || !IsDirectSubtype(source, type) || MemberLookup.GetSourcePackage(source) != file.Package)
                Report(file, "CNJ_TYPE028", $"'{TypeFacts.Display(subtype)}' is not a direct subtype of '{type.Name}' in the same package.", syntax.Span);
            else if (permitted.Contains(source))
                Report(file, "CNJ_TYPE028", $"'{source.Name}' is repeated.", syntax.Span);
            else
                permitted.Add(source);
        }

        type.PermittedSubtypes = [.. permitted];
    }

    private static bool IsDirectSubtype(SourceTypeSymbol type, SourceTypeSymbol supertype) => type.Interfaces.Prepend(type.BaseType).Any(s => s is NamedTypeSymbol named && named.OriginalDefinition == supertype);

    private void CheckSealedSupertypes(SourceTypeSymbol type)
    {
        FileScope file = _fileByType[type];
        bool hasSealedSupertype = false;
        foreach (SourceTypeSymbol supertype in type.Interfaces.Prepend(type.BaseType).OfType<NamedTypeSymbol>().Select(static t => t.OriginalDefinition).OfType<SourceTypeSymbol>())
        {
            if ((supertype.Modifiers & DeclarationModifiers.Sealed) == 0)
                continue;

            hasSealedSupertype = true;
            if (!supertype.PermittedSubtypes.Contains(type))
                Report(file, "CNJ_TYPE029", $"The sealed type '{supertype.Name}' does not permit '{type.Name}' as a subtype.", type.NameSpan);
        }

        const DeclarationModifiers Choices = DeclarationModifiers.Final | DeclarationModifiers.Sealed | DeclarationModifiers.NonSealed;
        if (hasSealedSupertype && (type.Modifiers & Choices) == 0)
            Report(file, "CNJ_TYPE030", $"'{type.Name}' extends a sealed type, so it must be {(TypeFacts.IsInterface(type) ? "" : "final, ")}sealed or non-sealed.", type.NameSpan);
        else if (!hasSealedSupertype && (type.Modifiers & DeclarationModifiers.NonSealed) != 0 && !type.HasUnknownSupertype)
            Report(file, "CNJ_TYPE031", $"'{type.Name}' cannot be non-sealed without a sealed supertype.", type.NameSpan);
    }

    // Enums

    private void DeclareConstantBodies(FileScope file, SourceTypeSymbol type, EnumDeclarationSyntax syntax)
    {
        int count = 0;
        foreach (EnumConstantDeclarationSyntax constant in syntax.Constants)
        {
            if (constant.Body is null)
                continue;

            // No name in source can be a number
            count++;
            var body = new SourceTypeSymbol(
                count.ToString(CultureInfo.InvariantCulture), type, TypeKind.Class, DeclarationModifiers.Final | DeclarationModifiers.Static, file.SyntaxTree, constant.Body);
            AddType(file, body);
            type.TryAddNestedType(body);
            DeclareTypes(file, body, constant.Body.Members);
        }
    }

    private void BindEnumConstants(SourceTypeSymbol type, Binder binder, EnumDeclarationSyntax syntax)
    {
        ImmutableArray<SourceFieldSymbol>.Builder constants = ImmutableArray.CreateBuilder<SourceFieldSymbol>(syntax.Constants.Count);
        foreach (EnumConstantDeclarationSyntax constant in syntax.Constants)
        {
            binder.BindAnnotations(constant.Annotations);
            var field = new SourceFieldSymbol(
                type, DeclarationModifiers.Public | DeclarationModifiers.Static | DeclarationModifiers.Final, type, constant, constant.Identifier, compilation);
            AddField(type, binder, field);
            if (field.Name.Length != 0)
                constants.Add(field);
        }

        type.EnumConstants = constants.ToImmutable();
        const DeclarationModifiers Modifiers = DeclarationModifiers.Public | DeclarationModifiers.Static;
        AddMethod(type, binder, CreateMethod(type, "values", Modifiers, binder.CreateArrayType(type, 1), []));
        AddMethod(type, binder, CreateMethod(type, "valueOf", Modifiers, type, [("name", compilation.KnownTypes.String, false)]));
    }

    private bool IsFinalInEnum(SourceTypeSymbol type, MethodSymbol target)
        => compilation.Conversions.IsSubtype(type, compilation.KnownTypes.Enum) && target.ContainingSymbol == compilation.KnownTypes.Object && target.Name is "Equals" or "GetHashCode";

    // Records

    private ImmutableArray<SourceFieldSymbol> BindRecordFields(SourceTypeSymbol type, Binder binder, RecordDeclarationSyntax syntax)
    {
        ImmutableArray<SourceFieldSymbol>.Builder fields = ImmutableArray.CreateBuilder<SourceFieldSymbol>(syntax.ParameterList.Parameters.Count);
        foreach (ParameterSyntax component in syntax.ParameterList.Parameters)
        {
            BindModifiers(binder.File, component.Modifiers, DeclarationModifiers.None);
            binder.BindAnnotations(component.Annotations);
            TypeSymbol fieldType = component.Type is null
                ? BoundBadExpression.ErrorType
                : binder.CreateArrayType(binder.BindType(component.Type), component.RankSpecifiers.Count + (IsVarargs(component) ? 1 : 0));
            var field = new SourceFieldSymbol(
                type, DeclarationModifiers.Private | DeclarationModifiers.Final, fieldType, component, component.Identifier, compilation);
            if (s_forbiddenComponentNames.Contains(field.Name))
                binder.Report("CNJ_MEMBER012", $"A record component cannot be named '{field.Name}'.", component.Identifier.Span);

            AddField(type, binder, field);
            fields.Add(field);
        }

        return fields.ToImmutable();
    }

    private static bool IsVarargs(ParameterSyntax parameter) => parameter.EllipsisToken.Kind != SyntaxKind.None;

    private static ImmutableArray<(string Name, TypeSymbol Type, bool IsVarargs)> GetCanonicalParameters(ImmutableArray<SourceFieldSymbol> fields)
        => [.. fields.Select(static f => (f.Name, f.Type, IsVarargs((ParameterSyntax)f.Syntax)))];

    private void BindCompactConstructor(SourceTypeSymbol type, Binder binder, CompactConstructorDeclarationSyntax syntax, ImmutableArray<SourceFieldSymbol> fields)
    {
        DeclarationModifiers modifiers = BindModifiers(binder.File, syntax.Modifiers, DeclarationModifiers.AccessModifiers);
        binder.BindAnnotations(syntax.Annotations);
        if (syntax.Identifier.ValueText != type.Name)
        {
            binder.Report("CNJ_MEMBER008", "A method must have a return type.", syntax.Identifier.Span);
            return;
        }

        var constructor = new SourceMethodSymbol(".ctor", type, modifiers, compilation.KnownTypes.Void, isConstructor: true, syntax);
        constructor.SetParameters([.. GetCanonicalParameters(fields).Select(p => new ParameterSymbol(p.Name, constructor, p.Type, [], isParams: p.IsVarargs))]);
        AddMethod(type, binder, constructor);
    }

    ///<summary>Checks the members that the components imply, and adds the ones that are not written</summary>
    private void AddRecordMembers(SourceTypeSymbol type, Binder binder, ImmutableArray<SourceFieldSymbol> fields)
    {
        KnownTypes knownTypes = compilation.KnownTypes;
        SourceMethodSymbol[] methods = [.. type.GetMembers().OfType<SourceMethodSymbol>()];
        SourceMethodSymbol? constructor = methods.FirstOrDefault(m => m.IsConstructor && m.Parameters.Select(static p => p.Type).SequenceEqual(fields.Select(static f => f.Type)));
        if (constructor is null)
        {
            constructor = CreateMethod(type, ".ctor", type.Modifiers & DeclarationModifiers.AccessModifiers, knownTypes.Void, GetCanonicalParameters(fields));
            type.AddMember(constructor);
        }
        else
        {
            bool isValid = GetAccessRank(constructor.DeclaredAccessibility) >= GetAccessRank(type.DeclaredAccessibility) &&
                (constructor.Syntax as ConstructorDeclarationSyntax)?.ThrowsClause is null &&
                constructor.Parameters.Select(static p => (p.Name, p.Type, p.IsParams)).SequenceEqual(GetCanonicalParameters(fields));
            if (!isValid)
            {
                binder.Report("CNJ_MEMBER014",
                    "The constructor for all components must repeat their names and types, cannot throw checked exceptions and cannot have weaker access than the record.", constructor.NameSpan);
            }
        }

        type.CanonicalConstructor = constructor;
        ImmutableArray<RecordComponent>.Builder components = ImmutableArray.CreateBuilder<RecordComponent>(fields.Length);
        foreach (SourceFieldSymbol field in fields)
        {
            SourceMethodSymbol? accessor = methods.FirstOrDefault(m => m.Name == field.Name && m.Parameters.IsEmpty);
            if (accessor is null)
            {
                accessor = CreateMethod(type, field.Name, DeclarationModifiers.Public, field.Type, []);
                type.AddMember(accessor);
            }
            else if (accessor.IsStatic || accessor.DeclaredAccessibility != Accessibility.Public || accessor.ReturnType != field.Type || !accessor.TypeParameters.IsEmpty ||
                (accessor.Syntax as MethodDeclarationSyntax)?.ThrowsClause is not null)
            {
                binder.Report("CNJ_MEMBER013", $"The accessor '{field.Name}' must be a public instance method with the type of the component and without a throws clause.", accessor.NameSpan);
            }

            components.Add(new RecordComponent(field, accessor));
        }

        type.RecordComponents = components.MoveToImmutable();
        AddUnlessDeclared("equals", knownTypes.Boolean, [("other", knownTypes.Object, false)]);
        AddUnlessDeclared("hashCode", knownTypes.Int, []);
        AddUnlessDeclared("toString", knownTypes.String, []);

        void AddUnlessDeclared(string name, TypeSymbol returnType, ImmutableArray<(string Name, TypeSymbol Type, bool IsVarargs)> parameters)
        {
            if (!methods.Any(m => m.Name == name && m.Parameters.Select(static p => p.Type).SequenceEqual(parameters.Select(static p => p.Type))))
                type.AddMember(CreateMethod(type, name, DeclarationModifiers.Public, returnType, parameters));
        }
    }
}
