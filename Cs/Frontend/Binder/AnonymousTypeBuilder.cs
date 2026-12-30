using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Cnidaria.Cs;

/// <summary>Declares the generic classes behind anonymous objects, one for every ordered list of member names</summary>
internal static class AnonymousTypeBuilder
{
    private const string NamePrefix = "<>f__AnonymousType";

    // The classes are written in C# and bound like any other source
    internal static SyntaxTree? CreateTree(ImmutableArray<SyntaxTree> trees, out ImmutableDictionary<string, string> typeNames)
    {
        var names = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        typeNames = names.ToImmutable();
        var source = new StringBuilder();
        foreach (SyntaxTree tree in trees)
        {
            foreach (AnonymousObjectCreationExpressionSyntax creation in tree.Root.AnonymousObjects.OrderBy(static c => c.Span.Start))
            {
                ImmutableArray<string> members = GetMemberNames(creation);
                string key = GetKey(members);
                if (members.Contains(string.Empty) || members.Distinct().Count() != members.Length || names.ContainsKey(key))
                    continue;
                string typeName = NamePrefix + names.Count.ToString(CultureInfo.InvariantCulture);
                names.Add(key, typeName);
                AppendType(source, typeName, members);
            }
        }
        if (names.Count == 0)
            return null;

        typeNames = names.ToImmutable();
        string text = source.ToString();
        var parser = new Parser(text, new LexerOptions { AllowGeneratedNames = true });
        CompilationUnitSyntax root = parser.Parse();
        if (parser.Diagnostics.Count != 0 || parser.LexerDiagnostics.Count != 0)
            throw new InvalidOperationException("The source of the anonymous types does not parse.");
        return new SyntaxTree(root, "", text);
    }

    // An empty name stands for a member that has none
    internal static ImmutableArray<string> GetMemberNames(AnonymousObjectCreationExpressionSyntax creation)
    {
        var names = ImmutableArray.CreateBuilder<string>(creation.Initializers.Count);
        foreach (AnonymousObjectMemberDeclaratorSyntax member in creation.Initializers)
            names.Add(member.NameEquals?.Name.Identifier.ValueText ?? InferMemberName(member.Expression) ?? string.Empty);
        return names.MoveToImmutable();
    }

    internal static string? InferMemberName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => InferMemberName(access.Name),
        MemberBindingExpressionSyntax binding => InferMemberName(binding.Name),
        ConditionalAccessExpressionSyntax conditional => InferMemberName(conditional.WhenNotNull),
        _ => null
    };

    internal static string GetKey(ImmutableArray<string> memberNames) => string.Join(',', memberNames);

    internal static bool IsAnonymousType(TypeSymbol type) => type.Name.StartsWith(NamePrefix, StringComparison.Ordinal);

    private static void AppendType(StringBuilder source, string typeName, ImmutableArray<string> members)
    {
        // `@` before every name keeps members named like keywords apart from them
        string type = members.IsEmpty ? $"@{typeName}" : $"@{typeName}<{string.Join(", ", members.Select(static (_, i) => $"@<>T{i}"))}>";
        source.Append($"internal sealed class {type} {{\n");
        for (int i = 0; i < members.Length; i++)
            source.Append($"public @<>T{i} @{members[i]} {{ get; }}\n");

        source.Append($"public @{typeName}({string.Join(", ", members.Select(static (m, i) => $"@<>T{i} @{m}"))}) {{ ");
        foreach (string member in members)
            source.Append($"this.@{member} = @{member}; ");
        source.Append("}\n");

        source.Append($"public override bool Equals(object @<>value) => @<>value is {type} @<>other");
        for (int i = 0; i < members.Length; i++)
            source.Append($" && {Comparer(i)}.Equals(this.@{members[i]}, @<>other.@{members[i]})");
        source.Append(";\n");

        source.Append($"public override int GetHashCode() {{ unchecked {{ int @<>hash = {GetHashSeed(members).ToString(CultureInfo.InvariantCulture)}; ");
        for (int i = 0; i < members.Length; i++)
            source.Append($"@<>hash = @<>hash * -1521134295 + {Comparer(i)}.GetHashCode(this.@{members[i]}); ");
        source.Append("return @<>hash; } }\n");

        source.Append("public override string ToString() => \"{ ");
        for (int i = 0; i < members.Length; i++)
            source.Append($"{(i == 0 ? "" : ", ")}{members[i]} = \" + this.@{members[i]} + \"");
        source.Append(members.IsEmpty ? "}\";\n}\n" : " }\";\n}\n");

        static string Comparer(int index) => $"global::System.Collections.Generic.EqualityComparer<@<>T{index}>.Default";
    }

    // Folds the FNV-1a hashes of the field names .NET generates, so that hash codes agree with it
    private static int GetHashSeed(ImmutableArray<string> members)
    {
        int seed = 0;
        foreach (string member in members)
        {
            uint hash = 2166136261;
            foreach (char c in $"<{member}>i__Field")
                hash = unchecked((hash ^ c) * 16777619);
            seed = unchecked(seed * -1521134295 + (int)hash);
        }
        return seed;
    }
}
