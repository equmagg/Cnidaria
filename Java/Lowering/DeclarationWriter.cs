using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Writes what other modules need to know about a type as Java source without any code</summary>
///<remarks>Every type has its full name, so the text means the same wherever it is bound</remarks>
internal sealed class DeclarationWriter
{
    private readonly KnownTypes _types;
    private readonly StringBuilder _text = new();

    private DeclarationWriter(KnownTypes types) => _types = types;

    ///<param name="type">A type outside of other types</param>
    public static string Write(SourceTypeSymbol type, KnownTypes types)
    {
        var writer = new DeclarationWriter(types);
        string package = TypeFacts.GetFullName((NamespaceSymbol)type.ContainingSymbol!);
        if (package.Length != 0)
            writer._text.Append($"package {package};");

        writer.WriteType(type);
        return writer._text.ToString();
    }

    private void WriteType(SourceTypeSymbol type)
    {
        var syntax = (TypeDeclarationSyntax)type.Syntax;
        bool isInterface = TypeFacts.IsInterface(type);
        WriteModifiers(type, syntax.Modifiers);
        _text.Append(syntax switch
        {
            InterfaceDeclarationSyntax => "interface ",
            EnumDeclarationSyntax => "enum ",
            RecordDeclarationSyntax => "record ",
            _ => "class ",
        });
        _text.Append(type.Name);
        WriteTypeParameters(type.TypeParameters.RemoveRange(0, type.OuterTypeParameters.Length));
        if (type.IsRecord)
            WriteParameters(type.CanonicalConstructor!.Parameters);
        if (syntax is ClassDeclarationSyntax && type.BaseType is TypeSymbol baseType && baseType != _types.Object)
            _text.Append($" extends {GetName(baseType)}");
        WriteList(isInterface ? " extends " : " implements ", type.Interfaces);
        if (!type.IsEnum)
            WriteList(" permits ", type.PermittedSubtypes.CastArray<TypeSymbol>());

        _text.Append('{');
        if (type.IsEnum)
            _text.Append(string.Join(',', type.EnumConstants.Select(static c => c.Name))).Append(';');

        foreach (Symbol member in type.GetMembers())
        {
            switch (member)
            {
                case SourceTypeSymbol nested when !nested.IsEnumConstantBody:
                    WriteType(nested);
                    break;
                case SourceFieldSymbol field when field.Syntax is VariableDeclaratorSyntax && field.DeclaredAccessibility != Accessibility.Private:
                    WriteField(field);
                    break;
                // Without its private constructors a class would get an implicit one, and a private method of an interface counts for its initialization
                case SourceMethodSymbol method when method.Syntax is not null && (method.DeclaredAccessibility != Accessibility.Private || method.IsConstructor || isInterface):
                    WriteMethod(method);
                    break;
            }
        }

        _text.Append('}');
    }

    private void WriteField(SourceFieldSymbol field)
    {
        var syntax = (FieldDeclarationSyntax)field.DeclaringType.MemberDeclarations.First(m => m is FieldDeclarationSyntax declaration && declaration.Declaration.Variables.Contains(field.Syntax));
        WriteModifiers(field.DeclaringType, syntax.Modifiers);
        _text.Append(GetName(field.Type)).Append(' ').Append(field.Name);
        if (field.ConstantValueOpt.HasValue)
            _text.Append('=').Append(GetLiteral(field.ConstantValueOpt.Value));

        _text.Append(';');
    }

    private void WriteMethod(SourceMethodSymbol method)
    {
        WriteModifiers(method.DeclaringType, method.Syntax!.Modifiers);
        WriteTypeParameters(method.TypeParameters);
        _text.Append(method.IsConstructor ? method.DeclaringType.Name : $"{GetName(method.ReturnType)} {method.Name}");
        WriteParameters(method.Parameters);
        WriteList(" throws ", method.ThrownTypes);
        _text.Append(method.IsConstructor ? "{}" : ";");
    }

    private void WriteModifiers(SourceTypeSymbol type, SyntaxTokenList modifiers)
    {
        foreach (SyntaxToken modifier in modifiers)
            _text.Append(modifier.GetText(type.SyntaxTree.Text)).Append(' ');
    }

    private void WriteTypeParameters(ImmutableArray<TypeParameterSymbol> parameters)
    {
        if (!parameters.IsEmpty)
            _text.Append($"<{string.Join(',', parameters.Select(p => p.ConstraintTypes.IsEmpty ? p.Name : $"{p.Name} extends {string.Join('&', p.ConstraintTypes.Select(GetName))}"))}> ");
    }

    private void WriteParameters(ImmutableArray<ParameterSymbol> parameters)
        => _text.Append($"({string.Join(',', parameters.Select(p => $"{(p.IsParams ? GetName(((ArrayTypeSymbol)p.Type).ElementType) + "..." : GetName(p.Type))} {p.Name}"))})");

    private void WriteList(string keyword, ImmutableArray<TypeSymbol> types)
    {
        if (!types.IsEmpty)
            _text.Append(keyword).AppendJoin(',', types.Select(GetName));
    }

    private string GetName(TypeSymbol type) => type switch
    {
        ArrayTypeSymbol array => GetName(array.ElementType) + "[]",
        WildcardTypeSymbol wildcard => wildcard.WildcardKind switch
        {
            WildcardKind.Extends => $"? extends {GetName(wildcard.Bound)}",
            WildcardKind.Super => $"? super {GetName(wildcard.Bound)}",
            _ => "?",
        },
        _ when TypeFacts.IsVoid(type) || TypeFacts.IsPrimitive(type) || type is TypeParameterSymbol => TypeFacts.Display(type),
        _ when _types.GetCompanion(type) is NamedTypeSymbol companion => GetName(companion, []),
        _ => GetName(((NamedTypeSymbol)type).OriginalDefinition, TypeRelations.IsRaw(type) ? [] : ((NamedTypeSymbol)type).TypeArguments),
    };

    // The first type arguments of an inner class are those of the type around it
    private string GetName(NamedTypeSymbol definition, ImmutableArray<TypeSymbol> arguments)
    {
        int outerCount = arguments.IsEmpty || definition is not SourceTypeSymbol source ? 0 : source.OuterTypeParameters.Length;
        string prefix = definition.ContainingSymbol switch
        {
            NamedTypeSymbol outer => GetName(outer, arguments[..outerCount]) + ".",
            NamespaceSymbol package when !package.IsGlobalNamespace => TypeFacts.GetFullName(package) + ".",
            _ => "",
        };
        return arguments.Length == outerCount ? prefix + definition.Name : $"{prefix}{definition.Name}<{string.Join(',', arguments.Skip(outerCount).Select(GetName))}>";
    }

    private static string GetLiteral(object value) => value switch
    {
        bool boolean => boolean ? "true" : "false",
        char character => $"'{Escape(character)}'",
        string text => $"\"{string.Concat(text.Select(Escape))}\"",
        float number when !float.IsFinite(number) => GetNonFinite(number),
        double number when !double.IsFinite(number) => GetNonFinite(number),
        float number => number.ToString("R", CultureInfo.InvariantCulture) + "f",
        double number => number.ToString("R", CultureInfo.InvariantCulture) + "d",
        long number => number.ToString(CultureInfo.InvariantCulture) + "L",
        uint number => number.ToString(CultureInfo.InvariantCulture) + "U",
        ulong number => number.ToString(CultureInfo.InvariantCulture) + "UL",
        _ => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
    };

    private static string GetNonFinite(double value) => double.IsNaN(value) ? "0f/0" : value > 0 ? "1f/0" : "-1f/0";

    private static string Escape(char character) => character switch
    {
        '\\' or '"' or '\'' => "\\" + character,
        < ' ' => "\\" + Convert.ToString(character, 8).PadLeft(3, '0'),
        > '~' => $"\\u{(int)character:X4}",
        _ => character.ToString(),
    };
}
