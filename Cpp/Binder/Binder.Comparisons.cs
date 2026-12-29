using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    // From the weakest to the strongest
    private static readonly ImmutableArray<string> OrderingNames = ["partial_ordering", "weak_ordering", "strong_ordering"];

    private static bool IsComparison(SyntaxKind kind) => kind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken or SyntaxKind.LessThanEqualsGreaterThanToken
        or SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken;

    /// <summary>Gets the class whose objects a comparison operator takes, or null when it takes anything else</summary>
    private static ClassSymbol? GetComparedClass(FunctionSymbol function)
    {
        ImmutableArray<ClassSymbol?> operands = [.. function.Parameters.Select(static parameter => ((parameter.Type.Type as ReferenceTypeSymbol)?.ReferredType.Type ?? parameter.Type.Type) as ClassSymbol)];
        return (function.ContainingClass, operands) switch
        {
            (ClassSymbol @class, [ClassSymbol operand]) when function.HasThis && ReferenceEquals(@class, operand) => @class,
            (ClassSymbol @class, [ClassSymbol first, ClassSymbol second]) when function.HasExplicitObject && ReferenceEquals(@class, first) && ReferenceEquals(first, second) => @class,
            (null, [ClassSymbol first, ClassSymbol second]) when ReferenceEquals(first, second) => first,
            _ => null,
        };
    }

    private void DefaultComparison(SyntaxNode syntax, FunctionSymbol function)
    {
        bool isThreeWay = function.OperatorKind == SyntaxKind.LessThanEqualsGreaterThanToken;
        ClassSymbol? @class = GetComparedClass(function);
        if (@class is null || (!isThreeWay && !function.FunctionType.ReturnType.Type.IsBool))
        {
            Report(syntax, $"'{function.ToDisplayString()}' cannot be defaulted.");
            return;
        }

        function.IsDefined = true;
        function.PendingBody = () => DefineComparison(function);
        if (_class is not null)
        {
            function.IsDefaulted = true;
            function.IsConstexpr = true;
            if (isThreeWay)
                _class.ThreeWayComparisons.Add(function);
            return;
        }

        DefinePending(function);
        if (function.IsDeleted)
            Report(syntax, $"'{function.ToDisplayString()}' cannot be defaulted. {function.DeletionReason}");
    }

    /// <summary>Declares the equality operator that comes with every defaulted three-way comparison of a class without one</summary>
    private void DeclareEquality(ClassContext context)
    {
        ClassSymbol @class = context.Symbol;
        string name = GetOperatorName(SyntaxKind.EqualsEqualsToken);
        if (!@class.Scope.LookupLocal(name).IsEmpty || @class.Friends.Any(friend => friend is FunctionSymbol && friend.Name == name))
            return;

        foreach (FunctionSymbol comparison in context.ThreeWayComparisons)
        {
            FunctionTypeSymbol type = comparison.FunctionType;
            var function = new FunctionSymbol(
                name,
                _types.Function(TypeCatalog.Bool, type.ParameterTypes, false, type.Qualifiers, type.ReferenceQualifier),
                [.. comparison.Parameters.Select(static parameter => new ParameterSymbol(parameter.Name, parameter.Type, parameter.Ordinal))],
                FunctionKind.Operator)
            {
                DeclaringSyntax = comparison.DeclaringSyntax,
                ContainingSymbol = comparison.ContainingSymbol,
                Accessibility = comparison.Accessibility,
                OperatorKind = SyntaxKind.EqualsEqualsToken,
                IsVirtual = comparison.IsVirtual,
                IsHiddenFriend = comparison.IsHiddenFriend,
                IsImplicit = true,
                IsDefaulted = true,
                IsConstexpr = true,
                IsDefined = true,
            };
            function.PendingBody = () => DefineComparison(function);
            GetMemberScope(comparison.ContainingSymbol)!.Declare(function);
            if (function.IsMember)
                context.Functions.Add(function);
            else
                @class.Friends.Add(function);
        }
    }

    /// <summary>Writes the body of a defaulted comparison, or deletes the function when some part of the class has no such operator</summary>
    private void DefineComparison(FunctionSymbol function)
    {
        bool canThrow = _canThrow;
        List<C.SemanticDiagnostic> diagnostics = _diagnostics;
        _canThrow = false;
        _diagnostics = [];
        DefineImplicit(function, static (_, _) => [], (syntax, @class) => CompareObjects(syntax, function, @class));
        string? problem = _diagnostics.Find(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Message;
        _diagnostics = diagnostics;
        if (problem is not null)
        {
            function.IsDeleted = true;
            function.DeletionReason = problem;
            _functions.Remove(_bodies[function]);
            _bodies.Remove(function);
        }
        else if (!_canThrow)
        {
            function.Type = new QualifiedType(_types.WithNoexcept(function.FunctionType, true));
        }

        _canThrow = canThrow;
    }

    private ImmutableArray<BoundStatement> CompareObjects(SyntaxNode syntax, FunctionSymbol function, ClassSymbol @class)
    {
        BoundExpression left = function.HasThis ? MakeThisObject(syntax)! : MakeVariableExpression(syntax, function.Parameters[0]);
        BoundExpression right = MakeVariableExpression(syntax, function.Parameters[^1]);
        SyntaxKind kind = function.OperatorKind;
        if (kind == SyntaxKind.BangEqualsToken)
            return [MakeReturn(Negate(BindBinary(syntax, SyntaxKind.EqualsEqualsToken, left, right)))];

        bool isThreeWay = kind == SyntaxKind.LessThanEqualsGreaterThanToken;
        if (!isThreeWay && kind != SyntaxKind.EqualsEqualsToken)
        {
            BoundExpression order = BindBinary(syntax, SyntaxKind.LessThanEqualsGreaterThanToken, left, right);
            return [MakeReturn(ConvertToBool(BindBinary(syntax, kind, order, MakeInteger(syntax, TypeCatalog.Int, 0)), syntax))];
        }

        if (@class.IsUnion || @class.Fields.Any(static field => field.IsAnonymous || field.Type.Type.IsReference))
            Report(syntax, $"'{@class}' has a union or reference that cannot be compared.");

        ImmutableArray<(BoundExpression Left, BoundExpression Right)> parts = [
            .. @class.Bases.Select(@base => (GetBasePart(syntax, left, @base.Type, @base.IsVirtual), GetBasePart(syntax, right, @base.Type, @base.IsVirtual))),
            .. @class.Fields.Where(static field => !field.IsUnnamedBitField).Select(field => (MakeFieldAccess(syntax, left, field), MakeFieldAccess(syntax, right, field)))];

        QualifiedType result = function.FunctionType.ReturnType;
        bool isDeduced = ContainsPlaceholder(result);
        if (isDeduced)
        {
            result = GetCommonOrdering(syntax, parts);
            function.Type = new QualifiedType(_types.WithReturnType(function.FunctionType, result));
        }

        if (result.Type.IsError)
            return [];

        var statements = ImmutableArray.CreateBuilder<BoundStatement>();
        foreach ((BoundExpression first, BoundExpression second) in parts)
            statements.Add(Compare(first, second, 0));
        statements.Add(MakeReturn(isThreeWay ? Initialize(result, GetOrdering("equivalent"), syntax) : MakeInteger(null, TypeCatalog.Bool, 1)));
        return statements.ToImmutable();

        // Leaves the function as soon as the parts differ
        BoundStatement Compare(BoundExpression first, BoundExpression second, int depth)
        {
            if (first.Type.Type is ArrayTypeSymbol array)
            {
                var index = new VariableSymbol(string.Create(CultureInfo.InvariantCulture, $"__i{depth}"), _facts.SizeType) { ContainingSymbol = function, IsDefined = true };
                BoundExpression counter = MakeVariableExpression(null, index);
                BoundExpression isInside = BindBuiltinBinary(syntax, BinaryOperatorKind.Less, counter, MakeInteger(null, _facts.SizeType, array.Length ?? 0));
                return new BoundForStatement(
                    null,
                    new BoundDeclarationStatement(null, [new BoundVariableDeclaration(null, index, MakeInteger(null, _facts.SizeType, 0))]),
                    new BoundCondition(null, null, isInside),
                    new BoundIncrementExpression(null, counter, isDecrement: false, isPostfix: false),
                    Compare(GetElement(syntax, first, counter), GetElement(syntax, second, counter), depth + 1));
            }

            if (!isThreeWay)
                return ReturnIf(Negate(BindBinary(syntax, SyntaxKind.EqualsEqualsToken, first, second)), MakeInteger(null, TypeCatalog.Bool, 0));

            var difference = new VariableSymbol("__order", result) { ContainingSymbol = function, IsDefined = true };
            BoundExpression value = CompareThreeWay(first, second);
            UseDestructor(syntax, result);
            BoundExpression order = MakeVariableExpression(null, difference);
            BoundExpression isDifferent = ConvertToBool(BindBinary(syntax, SyntaxKind.BangEqualsToken, order, MakeInteger(syntax, TypeCatalog.Int, 0)), syntax);
            return new BoundCompoundStatement(null, [
                new BoundDeclarationStatement(null, [new BoundVariableDeclaration(null, difference, value)]),
                ReturnIf(isDifferent, Initialize(result, order, syntax))]);
        }

        BoundExpression CompareThreeWay(BoundExpression first, BoundExpression second)
        {
            if (isDeduced)
                return Initialize(result, BindBinary(syntax, kind, first, second), syntax);

            BoundExpression value = Try(() => ConvertImplicitly(BindBinary(syntax, kind, first, second), result, syntax, allowExplicit: true), out bool hasErrors);
            if (!hasErrors)
                return value;

            // Types from before C++20 have only the other operators
            BoundExpression otherwise = GetOrdering("greater");
            if (result.Type.Name == OrderingNames[0])
                otherwise = Choose(BindBinary(syntax, SyntaxKind.LessThanToken, second, first), "greater", GetOrdering("unordered"));
            otherwise = Choose(BindBinary(syntax, SyntaxKind.LessThanToken, first, second), "less", otherwise);
            return Initialize(result, Choose(BindBinary(syntax, SyntaxKind.EqualsEqualsToken, first, second), "equivalent", otherwise), syntax);
        }

        BoundExpression Choose(BoundExpression condition, string name, BoundExpression otherwise)
        {
            BoundExpression chosen = GetOrdering(name);
            condition = ConvertToBool(condition, syntax);
            return condition.HasErrors || chosen.HasErrors || otherwise.HasErrors
                ? new BoundErrorExpression(syntax)
                : new BoundConditionalExpression(syntax, condition, chosen, otherwise, chosen.Type, chosen.Category);
        }

        BoundExpression GetOrdering(string name)
            => result.Type is ClassSymbol ordering && NameLookup.LookupMember(ordering, name) is [VariableSymbol value]
                ? MakeVariableExpression(syntax, value)
                : Error(syntax, $"'{result}' is not a comparison category.");

        BoundExpression Negate(BoundExpression value)
        {
            value = ConvertToBool(value, syntax);
            return value.HasErrors ? value : new BoundUnaryExpression(syntax, UnaryOperatorKind.Not, value, TypeCatalog.Bool);
        }
    }

    private static BoundReturnStatement MakeReturn(BoundExpression value) => new(null, value);

    private static BoundIfStatement ReturnIf(BoundExpression condition, BoundExpression value)
        => new(null, null, new BoundCondition(null, null, condition), MakeReturn(value), null);

    private BoundExpression GetElement(SyntaxNode syntax, BoundExpression array, BoundExpression index)
    {
        BoundExpression address = BindBuiltinBinary(syntax, BinaryOperatorKind.Add, array, index);
        return address.Type.Type is PointerTypeSymbol pointer
            ? new BoundUnaryExpression(syntax, UnaryOperatorKind.Dereference, address, pointer.PointeeType, ValueCategory.LValue)
            : address;
    }

    /// <summary>Gets the strongest category that the results for all parts of a class convert to</summary>
    private QualifiedType GetCommonOrdering(SyntaxNode syntax, ImmutableArray<(BoundExpression Left, BoundExpression Right)> parts)
    {
        ImmutableArray<ClassSymbol?> categories = [.. OrderingNames.Select(name => FindStdMembers(name).FirstOrDefault() as ClassSymbol)];
        int weakest = categories.Length - 1;
        foreach ((BoundExpression left, BoundExpression right) in parts)
        {
            (BoundExpression first, BoundExpression second) = (left, right);
            while (first.Type.Type is ArrayTypeSymbol)
                (first, second) = (GetElement(syntax, first, MakeInteger(null, TypeCatalog.Int, 0)), GetElement(syntax, second, MakeInteger(null, TypeCatalog.Int, 0)));

            BoundExpression order = BindBinary(syntax, SyntaxKind.LessThanEqualsGreaterThanToken, first, second);
            if (order.HasErrors)
                return TypeCatalog.Error;

            int category = categories.IndexOf(order.Type.Type as ClassSymbol);
            if (category < 0 || categories[category] is null)
            {
                Report(syntax, $"'{order.Type}' is not a comparison category.");
                return TypeCatalog.Error;
            }

            weakest = Math.Min(weakest, category);
        }

        if (categories[weakest] is ClassSymbol common)
            return new QualifiedType(common);

        Report(syntax, "The header <compare> is missing.");
        return TypeCatalog.Error;
    }
}
