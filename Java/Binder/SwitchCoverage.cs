using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.Cs;

namespace Cnidaria.Java;

///<summary>Decides whether the labels of a switch cover all values of its selector</summary>
///<remarks>
///Works on a table with one row per label and one column per value to match.
///The first column is split by the possible types and constants of its value, a record is replaced by columns for its components
///</remarks>
internal sealed class SwitchCoverage(TypeRelations relations, Conversions conversions)
{
    ///<summary>A pattern, an enum constant, or null for a value that is not tested</summary>
    private readonly record struct Test(BoundPattern? Pattern, SourceFieldSymbol? Constant);

    public bool IsCovered(TypeSymbol selectorType, ImmutableArray<BoundSwitchSection> sections)
    {
        List<ImmutableArray<Test>> rows = [];
        foreach (BoundSwitchCase switchCase in sections.SelectMany(static s => s.Cases))
        {
            if (switchCase is BoundEnumConstantCase constant)
                rows.Add([new Test(null, constant.Constant)]);
            else if (switchCase is BoundPatternCase patternCase && patternCase.GuardOpt is null)
                rows.AddRange(patternCase.Patterns.Select(static p => ImmutableArray.Create(new Test(p, null))));
        }

        return IsCovered([selectorType], rows);
    }

    private bool IsCovered(ImmutableArray<TypeSymbol> types, List<ImmutableArray<Test>> rows)
    {
        if (rows.Count == 0)
            return false;
        if (types.IsEmpty)
            return true;

        TypeSymbol type = types[0];
        ImmutableArray<TypeSymbol> remaining = types.RemoveAt(0);
        List<ImmutableArray<Test>> open = [.. rows.Where(r => MatchesAll(r[0], type)).Select(static r => r.RemoveAt(0))];
        if (IsCovered(remaining, open))
            return true;
        if (open.Count == rows.Count)
            return false;
        if (TypeRelations.HasUpperBounds(type))
            return relations.GetUpperBounds(type).Any(b => IsCovered(types.SetItem(0, b), rows));
        if (type is not NamedTypeSymbol named || named.OriginalDefinition is not SourceTypeSymbol source)
            return false;

        if (source.IsRecord)
        {
            ImmutableArray<TypeSymbol> componentTypes = [.. source.RecordComponents.Select(c => relations.GetComponentType(c, named))];
            List<ImmutableArray<Test>> expanded = [];
            foreach (ImmutableArray<Test> row in rows)
            {
                if (MatchesAll(row[0], type))
                    expanded.Add(row.RemoveAt(0).InsertRange(0, Enumerable.Repeat(default(Test), componentTypes.Length)));
                else if (row[0].Pattern is BoundRecordPattern record && record.Record == source)
                    expanded.Add(row.RemoveAt(0).InsertRange(0, record.Components.Select(static c => new Test(c, null))));
            }

            return IsCovered(remaining.InsertRange(0, componentTypes), expanded);
        }

        if (source.IsEnum)
        {
            return !source.EnumConstants.IsEmpty && source.EnumConstants.All(c => IsCovered(
                remaining, [.. rows.Where(r => r[0].Constant == c || MatchesAll(r[0], type)).Select(static r => r.RemoveAt(0))]));
        }

        // A sealed class that is not abstract has instances of its own
        return source.IsAbstract && !source.PermittedSubtypes.IsEmpty && source.PermittedSubtypes.All(IsSubtypeCovered);

        // The type arguments can rule a subtype out
        bool IsSubtypeCovered(SourceTypeSymbol subtype)
            => relations.InferSubtype(subtype, named) is not TypeSymbol inferred || !conversions.IsCastable(named, inferred) || IsCovered(types.SetItem(0, inferred), rows);
    }

    private bool MatchesAll(Test test, TypeSymbol type)
        => test.Constant is null && (test.Pattern is null || test.Pattern is BoundTypePattern pattern && conversions.IsSubtype(type, pattern.Type));
}
