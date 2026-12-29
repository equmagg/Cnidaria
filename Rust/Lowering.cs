using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;

namespace Cnidaria.Rust;

internal sealed class LoweringException(SyntaxNode syntax, string message) : Exception(message)
{
    internal SyntaxNode Syntax { get; } = syntax;
}

internal sealed class Lowerer
{
    private readonly record struct Step(VariantSymbol? Variant, int Index);
    // A place that moves can leave partly or wholly empty; a flag on a path says whether the place still owns it
    private sealed class MovePath(TypeSymbol type)
    {
        internal TypeSymbol Type { get; } = type;
        internal LocalSymbol? Flag;
        internal bool Moved;
        internal readonly List<(Step Step, MovePath Path)> Children = new();
        internal MovePath? Find(Step step) => Children.FirstOrDefault(c => c.Step == step).Path;
        internal IEnumerable<LocalSymbol> Flags() => Children.SelectMany(c => c.Path.Flags()).Prepend(Flag).OfType<LocalSymbol>();
        internal DropPath Drop() => new(Flag, Moved, Children.Select(c => new DropChild(c.Step.Variant, c.Step.Index, c.Path.Drop())).ToImmutableArray());
    }
    private sealed class PendingDrop(Action<List<BoundStatement>> emit)
    {
        private CleanupNode? _cleanup;
        internal void Emit(List<BoundStatement> statements) => emit(statements);
        internal CleanupNode Cleanup(CleanupNode? outer)
        {
            if (_cleanup is null || !ReferenceEquals(_cleanup.Outer, outer))
            {
                var statements = new List<BoundStatement>();
                emit(statements);
                _cleanup = new CleanupNode(statements.ToImmutableArray(), outer);
            }
            return _cleanup;
        }
    }
    private sealed class DropScope(DropScope? outer)
    {
        internal readonly List<PendingDrop> Drops = new();
        internal PendingDrop Add(Action<List<BoundStatement>> emit)
        {
            var drop = new PendingDrop(emit);
            Drops.Add(drop);
            return drop;
        }
        // What a panic runs while the first drops of this scope are pending
        internal CleanupNode? Cleanup(int count)
        {
            CleanupNode? cleanup = outer?.Cleanup(outer.Drops.Count);
            for (int i = 0; i < count; i++) cleanup = Drops[i].Cleanup(cleanup);
            return cleanup;
        }
    }

    private readonly Compilation _compilation;
    private readonly TypeSystem _types;
    private readonly Binder _binder;
    private readonly Dictionary<LabelSymbol, (LabelSymbol Break, LabelSymbol Continue, LocalSymbol? Result, int Depth, int ContinueDepth)> _targets = new();
    private readonly Dictionary<BoundPattern, LocalSymbol> _alternatives = new();
    private FunctionSymbol _function = null!;
    private ParamEnv _environment = ParamEnv.Empty;
    private int _ordinal;
    private readonly Dictionary<VariableSymbol, MovePath> _roots = new();
    private readonly HashSet<BoundExpression> _moved = new();
    private readonly List<DropScope> _scopes = new();
    private Dictionary<BoundExpression, bool> _extended = new();
    private DropScope? _extendScope;
    private List<BoundStatement> _extendFlags = new();

    private Lowerer(Compilation compilation) { _compilation = compilation; _binder = compilation.Binding; _types = _binder.Types; }

    internal static BoundCompilationUnit Lower(Compilation compilation)
    {
        var lowerer = new Lowerer(compilation);
        BoundCompilationUnit[] units = compilation.SyntaxTrees.Select(t => compilation.GetSemanticModel(t).GetBoundTree()).ToArray();
        // Generic functions are lowered only when code generation instantiates them
        return new BoundCompilationUnit(compilation.RootSyntaxTree.Root, compilation.Crate,
            units.SelectMany(u => u.Functions).Where(f => f.Symbol.AllTypeParameters.IsEmpty).Select(lowerer.Function).ToImmutableArray(),
            units.SelectMany(u => u.Globals).ToImmutableArray(), false);
    }
    internal static BoundFunction Lower(Compilation compilation, BoundFunction function) => new Lowerer(compilation).Function(function);

    private BoundFunction Function(BoundFunction function)
    {
        _compilation.Options.CancellationToken.ThrowIfCancellationRequested();
        _function = function.Symbol;
        _environment = _binder.EnvironmentOf(function.Symbol);
        _ordinal = 0;
        _targets.Clear();
        if (function.Body is null) return function;
        _roots.Clear(); _moved.Clear(); _scopes.Clear();
        for (int i = 0; i < function.Parameters.Length; i++) ScanPattern(function.Parameters[i], Read(function.Symbol.Parameters[i]));
        Scan(function.Body, true);
        var statements = new List<BoundStatement>();
        DropScope scope = Push();
        foreach (ParameterSymbol parameter in function.Symbol.Parameters) Own(parameter, true, scope, statements);
        for (int i = 0; i < function.Parameters.Length; i++)
        {
            BoundPattern pattern = function.Parameters[i];
            if (pattern.Variable == function.Symbol.Parameters[i] && pattern.Subpatterns.IsEmpty) continue;
            Destructure(pattern, Read(function.Symbol.Parameters[i]), _roots.GetValueOrDefault(function.Symbol.Parameters[i]), null, scope, statements);
        }
        BoundBlockExpression body = Block(function.Body);
        statements.AddRange(body.Statements);
        BoundExpression? tail = Close(scope, body.Tail, statements);
        return new BoundFunction(function.Symbol.Declaration, function.Symbol, [],
            new BoundBlockExpression(body.Syntax, body.Type, statements.ToImmutableArray(), tail, body.Locals));
    }

    private LocalSymbol Temp(SyntaxNode syntax, TypeSymbol type) => new("$temp" + _ordinal++, _function, syntax, _function.SyntaxTree!, type, true);
    private LabelSymbol Label(SyntaxNode syntax) => new("$label" + _ordinal++, _function, syntax, _function.SyntaxTree!, false);
    private BoundVariableExpression Read(VariableSymbol variable) => new(variable.Declaration!, variable);
    private BoundExpression Unit(SyntaxNode syntax) => new BoundTupleExpression(syntax, _types.Unit, []);
    private BoundLiteralExpression Literal(SyntaxNode syntax, TypeSymbol type, object value) => new(syntax, type, value);
    private BoundExpressionStatement Statement(BoundExpression expression) => new(expression.Syntax, expression);
    private BoundLetStatement Declare(LocalSymbol variable, BoundExpression? value) => new(variable.Declaration!,
        new BoundPattern(variable.Declaration!, variable.Type, BoundPatternKind.Binding, variable: variable, irrefutable: true), value, null);
    private BoundExpression Assign(VariableSymbol variable, BoundExpression value) => new BoundAssignmentExpression(value.Syntax, _types.Unit, SyntaxKind.EqualsToken, Read(variable), value);
    private LocalSymbol? Result(SyntaxNode syntax, TypeSymbol type, List<BoundStatement> statements)
    {
        if (type.Kind is TypeKind.Unit or TypeKind.Never) return null;
        LocalSymbol result = Temp(syntax, type);
        statements.Add(Declare(result, null));
        return result;
    }
    private BoundBlockExpression Sequence(SyntaxNode syntax, TypeSymbol type, List<BoundStatement> statements, BoundExpression? tail = null)
        => new(syntax, type, statements.ToImmutableArray(), tail ?? Unit(syntax), []);
    private BoundExpression Capture(BoundExpression expression, List<BoundStatement> statements, bool preservePlace = false)
    {
        if (preservePlace && expression.ValueCategory != ValueCategory.Value)
        {
            var reference = new IndirectTypeSymbol(TypeKind.Reference, expression.Type, expression.ValueCategory == ValueCategory.MutablePlace);
            LocalSymbol address = Temp(expression.Syntax, reference);
            statements.Add(Declare(address, new BoundUnaryExpression(expression.Syntax, reference, SyntaxKind.AmpersandToken, Rewrite(expression))));
            return new BoundUnaryExpression(expression.Syntax, expression.Type, SyntaxKind.StarToken, Read(address), expression.ValueCategory);
        }
        LocalSymbol local = Temp(expression.Syntax, expression.Type);
        statements.Add(Declare(local, Rewrite(expression)));
        return Read(local);
    }
    private void StoreResult(BoundExpression value, LocalSymbol? result, List<BoundStatement> statements)
        => statements.Add(Statement(result is null ? Rewrite(value) : Assign(result, Rewrite(value))));

    private bool NeedsDrop(TypeSymbol type) => _binder.NeedsDrop(type, _environment);
    private static bool IsPlace(BoundExpression expression) => expression switch
    {
        BoundVariableExpression variable => variable.Variable.Kind != SymbolKind.Constant,
        BoundFieldExpression or BoundIndexExpression => true,
        BoundUnaryExpression unary => unary.Operator == SyntaxKind.StarToken,
        _ => false
    };
    private BoundExpression? Projected(BoundExpression expression) => expression switch
    {
        BoundFieldExpression field => field.Receiver,
        BoundUnaryExpression unary when unary.Operator == SyntaxKind.StarToken && _binder.IsBox(unary.Operand.Type) => unary.Operand,
        _ => null
    };
    private static Step StepOf(BoundExpression projection)
        => projection is BoundFieldExpression field ? new(field.Field?.ContainingSymbol as VariantSymbol, field.Field?.Ordinal ?? field.TupleIndex) : new(null, 0);
    private static BoundExpression Reproject(BoundExpression projection, BoundExpression place) => projection is BoundFieldExpression field
        ? new BoundFieldExpression(field.Syntax, field.Type, place, field.Field, field.TupleIndex, field.ValueCategory)
        : new BoundUnaryExpression(projection.Syntax, projection.Type, SyntaxKind.StarToken, place, projection.ValueCategory);
    private bool PathOf(BoundExpression expression, out VariableSymbol root, out ImmutableArray<Step> steps)
    {
        var path = new List<Step>();
        while (Projected(expression) is BoundExpression receiver) { path.Add(StepOf(expression)); expression = receiver; }
        path.Reverse();
        steps = path.ToImmutableArray();
        root = (expression as BoundVariableExpression)?.Variable!;
        return root is LocalSymbol or ParameterSymbol;
    }
    private TypeSymbol StepType(TypeSymbol type, Step step) => type.Resolve() switch
    {
        TupleTypeSymbol tuple => tuple.Elements[step.Index],
        SequenceTypeSymbol sequence => sequence.ElementType,
        NamedTypeSymbol named when _binder.IsBox(named) => named.TypeArguments[0],
        NamedTypeSymbol named => _types.FieldType((step.Variant?.Fields ?? named.Definition.Fields)[step.Index], named),
        TypeSymbol other => throw new InvalidOperationException($"No move path below '{other}'.")
    };
    private MovePath Path(MovePath path, IEnumerable<Step> steps)
    {
        foreach (Step step in steps)
        {
            MovePath? child = path.Find(step);
            if (child is null) path.Children.Add((step, child = new MovePath(StepType(path.Type, step))));
            path = child;
        }
        return path;
    }
    private LocalSymbol Flag(TypeSymbol type)
        => new("$drop" + _ordinal++, _function, _function.Declaration, _function.SyntaxTree!, _types.Bool, true) { DropFlagFor = type };
    private void Track(VariableSymbol root, IEnumerable<Step> steps)
    {
        if (!_roots.TryGetValue(root, out MovePath? path)) _roots.Add(root, path = new MovePath(root.Type));
        MovePath moved = Path(path, steps);
        moved.Flag ??= Flag(moved.Type);
    }

    // Finds the moves out of locals ahead of lowering, so each moved path has its flag from the declaration of its local on
    private void Scan(BoundNode? node, bool move)
    {
        switch (node)
        {
            case null: return;
            case BoundExpression expression when move && (expression is BoundVariableExpression || Projected(expression) is not null) && Movable(expression):
                _moved.Add(expression);
                if (PathOf(expression, out VariableSymbol root, out ImmutableArray<Step> steps)) Track(root, steps);
                else Scan(Origin(expression), true);
                return;
            case BoundFieldExpression field: Scan(field.Receiver, false); return;
            case BoundIndexExpression index: Scan(index.Receiver, false); Scan(index.Index, true); return;
            case BoundUnaryExpression unary when unary.Operator is SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.StarToken:
                Scan(unary.Operand, false);
                return;
            case BoundAssignmentExpression assignment: Scan(assignment.Target, false); Scan(assignment.Value, true); return;
            case BoundMatchExpression match:
                Scan(match.Scrutinee, false);
                foreach (BoundMatchArm arm in match.Arms) { ScanPattern(arm.Pattern, match.Scrutinee); Scan(arm.Guard, true); Scan(arm.Value, true); }
                return;
            case BoundLetStatement let:
                if (let.Initializer is null)
                    foreach (VariableSymbol variable in Variables(let.Pattern).Where(v => NeedsDrop(v.Type))) Track(variable, []);
                else if (IsSimple(let)) Scan(let.Initializer, true);
                else { Scan(let.Initializer, false); ScanPattern(let.Pattern, let.Initializer); }
                Scan(let.Else, true);
                return;
            case BoundPatternTestExpression test: Scan(test.Value, false); ScanPattern(test.Pattern, test.Value); return;
            case BoundConstructionExpression construction when construction.Base is not null:
                foreach (BoundFieldInitializer field in construction.Fields) Scan(field.Value, true);
                Scan(construction.Base, false);
                if (PathOf(construction.Base, out VariableSymbol updated, out ImmutableArray<Step> prefix))
                    foreach (Step step in Updated(construction)) Track(updated, prefix.Add(step));
                return;
            case BoundClosureExpression closure:
                foreach (BoundExpression capture in closure.Captures) Scan(capture, true);
                return;
            case BoundPattern: return;
        }
        foreach (BoundNode child in node.Children) Scan(child, true);
    }
    private void ScanPattern(BoundPattern pattern, BoundExpression scrutinee)
    {
        if (!PathOf(scrutinee, out VariableSymbol root, out ImmutableArray<Step> prefix)) return;
        foreach (ImmutableArray<Step> moved in Moves(pattern, [])) Track(root, prefix.AddRange(moved));
    }
    private bool Movable(BoundExpression expression)
    {
        if (!NeedsDrop(expression.Type)) return false;
        if (expression is BoundVariableExpression variable) return variable.Variable is LocalSymbol or ParameterSymbol;
        BoundExpression origin = Origin(expression);
        return origin is BoundVariableExpression root ? root.Variable is LocalSymbol or ParameterSymbol || root.Variable.Kind == SymbolKind.Constant : !IsPlace(origin);
    }
    private BoundExpression Origin(BoundExpression expression)
    {
        while (Projected(expression) is BoundExpression receiver) expression = receiver;
        return expression;
    }
    private static bool IsSimple(BoundLetStatement let)
        => let.Else is null && let.Pattern.PatternKind == BoundPatternKind.Binding && let.Pattern.BindingMode == BindingMode.Value && let.Pattern.Subpatterns.IsEmpty;
    private static IEnumerable<BoundPattern> Patterns(BoundPattern pattern) => pattern.Descendants().OfType<BoundPattern>().Prepend(pattern);
    private static IEnumerable<VariableSymbol> Variables(BoundPattern pattern) => Patterns(pattern).Select(p => p.Variable).OfType<VariableSymbol>().Distinct();
    private IEnumerable<Step> Updated(BoundConstructionExpression construction)
    {
        var type = (NamedTypeSymbol)construction.Type;
        return (construction.Variant?.Fields ?? type.Definition.Fields)
            .Where(f => !construction.Fields.Any(i => ReferenceEquals(i.Field, f)) && NeedsDrop(_types.FieldType(f, type)))
            .Select(f => new Step(construction.Variant, f.Ordinal));
    }
    private IEnumerable<ImmutableArray<Step>> Moves(BoundPattern pattern, ImmutableArray<Step> prefix)
    {
        if (pattern.PatternKind == BoundPatternKind.Binding && pattern.BindingMode == BindingMode.Value && NeedsDrop(pattern.Variable!.Type))
            return [prefix];
        if (pattern.PatternKind == BoundPatternKind.Or) return pattern.Subpatterns.SelectMany(p => Moves(p, prefix));
        if (pattern.PatternKind == BoundPatternKind.Binding) return pattern.Subpatterns.SelectMany(p => Moves(p, prefix));
        return Steps(pattern).SelectMany(c => c.Steps.SelectMany(s => Moves(c.Pattern, prefix.Add(s))));
    }
    private IEnumerable<(BoundPattern Pattern, ImmutableArray<Step> Steps)> Steps(BoundPattern pattern)
    {
        switch (pattern.PatternKind)
        {
            case BoundPatternKind.Tuple:
                for (int i = 0; i < pattern.Subpatterns.Length; i++)
                    yield return (pattern.Subpatterns[i], [new Step(null, pattern.Subpatterns[i].InputIndex >= 0 ? pattern.Subpatterns[i].InputIndex : i)]);
                break;
            case BoundPatternKind.Aggregate:
                for (int i = 0; i < pattern.Subpatterns.Length; i++)
                    yield return (pattern.Subpatterns[i], [new Step(pattern.MatchedSymbol as VariantSymbol, pattern.Fields[i].Ordinal)]);
                break;
            case BoundPatternKind.Slice:
                if (pattern.InputType is not SequenceTypeSymbol array || array.Kind != TypeKind.Array) break;
                ImmutableArray<BoundPattern> elements = pattern.Subpatterns;
                int rest = elements.IndexOf(elements.FirstOrDefault(e => e.IsRest)!);
                if (array.Length is not ulong length)
                {
                    if (elements.Any(e => Moves(e, []).Any())) throw new LoweringException(pattern.Syntax, "Moving out of an array of generic length is not supported.");
                    break;
                }
                for (int i = 0; i < elements.Length; i++)
                {
                    int start = rest < 0 || i < rest ? i : (int)length - (elements.Length - i);
                    int count = i == rest ? (int)length - (elements.Length - 1) : 1;
                    yield return (elements[i], Enumerable.Range(start, count).Select(e => new Step(null, e)).ToImmutableArray());
                }
                break;
        }
    }

    private DropScope Push()
    {
        var scope = new DropScope(_scopes.LastOrDefault());
        _scopes.Add(scope);
        return scope;
    }
    private void Exit(DropScope scope, List<BoundStatement> statements)
    {
        Drop(scope, scope.Drops.Count, statements);
        _scopes.RemoveAt(_scopes.Count - 1);
    }
    // The statements after the jump that has to follow are on another path and need a Mark of their own
    private void Unwind(int depth, List<BoundStatement> statements)
    {
        for (int s = _scopes.Count - 1; s >= depth; s--) Drop(_scopes[s], _scopes[s].Drops.Count, statements);
    }
    private void Drop(DropScope scope, int count, List<BoundStatement> statements)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            Mark(scope.Cleanup(i), statements);
            scope.Drops[i].Emit(statements);
        }
    }
    private CleanupNode? Cleanup() => _scopes.LastOrDefault() is DropScope scope ? scope.Cleanup(scope.Drops.Count) : null;
    private void Mark(List<BoundStatement> statements) => Mark(Cleanup(), statements);
    private void Mark(CleanupNode? cleanup, List<BoundStatement> statements) => statements.Add(new BoundCleanupStatement(_function.Declaration, cleanup));
    private bool Unwinds(int depth) => _scopes.Skip(depth).Any(s => s.Drops.Count != 0);
    private void Own(VariableSymbol variable, bool initialized, DropScope scope, List<BoundStatement> statements)
    {
        if (!NeedsDrop(variable.Type)) return;
        MovePath? path = _roots.GetValueOrDefault(variable);
        if (path is not null) DeclareFlags(path, initialized, statements);
        AddDrop(variable, scope);
        Mark(statements);
    }
    private PendingDrop AddDrop(VariableSymbol variable, DropScope scope)
        => scope.Add(s => s.Add(new BoundDropStatement(variable.Declaration!, Read(variable), _roots.GetValueOrDefault(variable)?.Drop() ?? DropPath.Owned)));
    private void DeclareFlags(MovePath path, bool owned, List<BoundStatement> statements)
    {
        foreach (LocalSymbol flag in path.Flags()) statements.Add(Declare(flag, Literal(flag.Declaration!, _types.Bool, owned)));
    }
    private void SetFlags(MovePath path, bool owned, List<BoundStatement> statements)
    {
        foreach (LocalSymbol flag in path.Flags()) statements.Add(Statement(Assign(flag, Literal(flag.Declaration!, _types.Bool, owned))));
    }
    private BoundExpression? Settle(BoundExpression? value, List<BoundStatement> statements)
    {
        if (value is null) return null;
        if (value.Type.Kind is TypeKind.Unit or TypeKind.Never)
        {
            statements.Add(Statement(value));
            return null;
        }
        LocalSymbol result = Temp(value.Syntax, value.Type);
        statements.Add(Declare(result, value));
        return Read(result);
    }
    private BoundExpression? Close(DropScope scope, BoundExpression? value, List<BoundStatement> statements)
    {
        if (scope.Drops.Count != 0) value = Settle(value, statements);
        Exit(scope, statements);
        return value;
    }

    private BoundExpression Rewrite(BoundExpression expression)
    {
        if (_moved.Contains(expression)) return Move(expression);
        return expression switch
        {
            BoundLiteralExpression or BoundVariableExpression or BoundFunctionReference or BoundConstantReference or BoundGenericConstantExpression or BoundPanicExpression => expression,
            // Folded expressions become literals, so constant expressions keep their shape for promotion after lowering
            _ when expression.ConstantValue.HasValue => new BoundLiteralExpression(expression.Syntax, expression.Type, expression.ConstantValue.Value),
            BoundBlockExpression block => Block(block),
            BoundIfExpression conditional => Conditional(conditional),
            BoundLoopExpression loop => Loop(loop),
            BoundForExpression loop => For(loop),
            BoundMatchExpression match => Match(match),
            BoundPatternTestExpression test => PatternTest(test),
            BoundControlFlowExpression control => Control(control),
            BoundClosureExpression closure => Closure(closure),
            BoundAsmExpression asm => new BoundAsmExpression(asm.Syntax, asm.Type, asm.Template,
                asm.Operands.Select(o => o with { Input = o.Input is null ? null : Rewrite(o.Input), Output = o.Output is null ? null : Rewrite(o.Output) }).ToImmutableArray(), asm.Options, asm.ClobberAbis),
            BoundBinaryExpression binary when binary.Operator is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken => ShortCircuit(binary),
            BoundBinaryExpression binary => new BoundBinaryExpression(binary.Syntax, binary.Type, binary.Operator, Rewrite(binary.Left), Rewrite(binary.Right)),
            BoundUnaryExpression unary when unary.Operator is SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.StarToken
                => new BoundUnaryExpression(unary.Syntax, unary.Type, unary.Operator, PlaceOperand(unary.Operand), unary.ValueCategory, unary.IsRawBorrow),
            BoundUnaryExpression unary => new BoundUnaryExpression(unary.Syntax, unary.Type, unary.Operator, Rewrite(unary.Operand), unary.ValueCategory, unary.IsRawBorrow),
            BoundConversionExpression conversion => new BoundConversionExpression(conversion.Syntax, conversion.Type, conversion.Conversion, Rewrite(conversion.Operand)),
            BoundAssignmentExpression assignment => Assignment(assignment),
            BoundCallExpression call => new BoundCallExpression(call.Syntax, call.Type, Rewrite(call.Target), Operands(call.Arguments, Rewrite)),
            BoundFieldExpression field => new BoundFieldExpression(field.Syntax, field.Type, PlaceOperand(field.Receiver), field.Field, field.TupleIndex, field.ValueCategory),
            BoundIndexExpression index => new BoundIndexExpression(index.Syntax, index.Type, PlaceOperand(index.Receiver), Rewrite(index.Index), index.ValueCategory),
            BoundTupleExpression tuple => new BoundTupleExpression(tuple.Syntax, tuple.Type, Operands(tuple.Elements, Rewrite)),
            BoundArrayExpression array => new BoundArrayExpression(array.Syntax, array.Type, Operands(array.Elements, Rewrite), array.RepeatCount),
            BoundConstructionExpression construction => Construction(construction),
            _ => throw new LoweringException(expression.Syntax, $"Lowering is not implemented for '{expression.Kind}'.")
        };
    }
    // A value whose expression can still be left while the operands after it are evaluated waits in a temporary that is dropped then
    private ImmutableArray<BoundExpression> Operands(ImmutableArray<BoundExpression> operands, Func<BoundExpression, BoundExpression> rewrite)
    {
        int last = operands.Length - 1;
        while (last >= 0 && IsInert(operands[last])) last--;
        DropScope scope = _scopes[^1];
        var held = new List<PendingDrop>();
        var values = ImmutableArray.CreateBuilder<BoundExpression>(operands.Length);
        for (int i = 0; i < operands.Length; i++)
        {
            BoundExpression value = rewrite(operands[i]);
            if (i < last && NeedsDrop(value.Type))
            {
                LocalSymbol temporary = Temp(value.Syntax, value.Type);
                held.Add(AddDrop(temporary, scope));
                value = new BoundTemporaryExpression(value.Syntax, temporary, value, Cleanup());
            }
            if (i == last && held.Count != 0)
            {
                scope.Drops.RemoveAll(held.Contains);
                value = new BoundCleanupExpression(value, Cleanup());
            }
            values.Add(value);
        }
        return values.MoveToImmutable();
    }
    // Evaluation neither panics nor jumps
    private static bool IsInert(BoundExpression expression) => expression.ConstantValue.HasValue || expression switch
    {
        BoundLiteralExpression or BoundVariableExpression or BoundFunctionReference or BoundConstantReference or BoundGenericConstantExpression => true,
        BoundUnaryExpression unary => unary.Operator is SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.StarToken && IsInert(unary.Operand),
        BoundFieldExpression field => IsInert(field.Receiver),
        BoundConversionExpression conversion => IsInert(conversion.Operand),
        BoundTupleExpression tuple => tuple.Elements.All(IsInert),
        BoundArrayExpression array => array.Elements.All(IsInert),
        BoundClosureExpression closure => closure.Captures.All(IsInert),
        BoundConstructionExpression construction => construction.Fields.All(f => IsInert(f.Value)) && (construction.Base is null || IsInert(construction.Base)),
        _ => false
    };
    private BoundExpression Move(BoundExpression expression)
    {
        if (PathOf(expression, out VariableSymbol root, out ImmutableArray<Step> steps))
        {
            var statements = new List<BoundStatement>();
            SetFlags(Path(_roots[root], steps), false, statements);
            return Sequence(expression.Syntax, expression.Type, statements, expression);
        }
        var projections = new Stack<BoundExpression>();
        while (Projected(expression) is BoundExpression receiver) { projections.Push(expression); expression = receiver; }
        LocalSymbol temporary = Temp(expression.Syntax, expression.Type);
        var path = new MovePath(expression.Type);
        Path(path, projections.Select(StepOf)).Moved = true;
        _roots[temporary] = path;
        BoundExpression value = Rewrite(expression);
        AddDrop(temporary, _scopes[^1]);
        BoundExpression place = new BoundTemporaryExpression(expression.Syntax, temporary, value, Cleanup());
        foreach (BoundExpression projection in projections) place = Reproject(projection, place);
        return place;
    }
    private BoundExpression PlaceOperand(BoundExpression expression)
    {
        if (IsPlace(expression) || !NeedsDrop(expression.Type)) return Rewrite(expression);
        LocalSymbol temporary = Temp(expression.Syntax, expression.Type);
        LocalSymbol? flag = null;
        DropScope scope = _scopes[^1];
        if (_extended.TryGetValue(expression, out bool conditional))
        {
            scope = _extendScope!;
            if (conditional)
            {
                flag = Flag(expression.Type);
                _roots[temporary] = new MovePath(expression.Type) { Flag = flag };
                _extendFlags.Add(Declare(flag, Literal(expression.Syntax, _types.Bool, false)));
            }
        }
        BoundExpression value = Rewrite(expression);
        AddDrop(temporary, scope);
        return new BoundTemporaryExpression(expression.Syntax, temporary, value, Cleanup(), flag);
    }
    // The operands of extending borrows in a let initializer live as long as its block; those under an if or a match only when evaluated
    private Dictionary<BoundExpression, bool> Extending(BoundExpression initializer)
    {
        var extended = new Dictionary<BoundExpression, bool>();
        void Extend(BoundExpression? expression, bool conditional)
        {
            switch (expression)
            {
                case BoundUnaryExpression borrow when borrow.Operator is SyntaxKind.AmpersandToken or SyntaxKind.AmpersandAmpersandToken && !borrow.IsRawBorrow:
                    BoundExpression operand = Origin(borrow.Operand);
                    if (!IsPlace(operand)) extended[operand] = conditional;
                    Extend(operand, conditional);
                    break;
                case BoundTupleExpression tuple: foreach (BoundExpression element in tuple.Elements) Extend(element, conditional); break;
                case BoundArrayExpression array: foreach (BoundExpression element in array.Elements) Extend(element, conditional); break;
                case BoundConstructionExpression construction: foreach (BoundFieldInitializer field in construction.Fields) Extend(field.Value, conditional); break;
                case BoundConversionExpression conversion: Extend(conversion.Operand, conditional); break;
                case BoundBlockExpression block: Extend(block.Tail, conditional); break;
                case BoundIfExpression branch: Extend(branch.Then, true); Extend(branch.Else, true); break;
                case BoundMatchExpression match: foreach (BoundMatchArm arm in match.Arms) Extend(arm.Value, true); break;
            }
        }
        Extend(initializer, false);
        return extended;
    }

    private BoundBlockExpression Block(BoundBlockExpression block)
    {
        var statements = new List<BoundStatement>();
        LocalSymbol? result = block.Label is null ? null : Result(block.Syntax, block.Type, statements);
        LabelSymbol? end = block.Label is null ? null : Label(block.Syntax);
        DropScope scope = Push();
        if (block.Label is not null) _targets.Add(block.Label, (end!, end!, result, _scopes.Count - 1, _scopes.Count - 1));
        foreach (BoundStatement statement in block.Statements)
        {
            DropScope temporaries = Push();
            switch (statement)
            {
                case BoundExpressionStatement expression:
                    if (expression.Expression is not null) Discard(expression.Expression, temporaries, statements);
                    break;
                case BoundLetStatement let: Let(let, scope, temporaries, statements); break;
                default: throw new LoweringException(statement.Syntax, $"Lowering is not implemented for '{statement.Kind}'.");
            }
            Exit(temporaries, statements);
        }
        BoundExpression? tail = null;
        if (block.Tail is not null)
        {
            DropScope temporaries = Push();
            if (end is not null) StoreResult(block.Tail, result, statements);
            else tail = Rewrite(block.Tail);
            if (scope.Drops.Count != 0 || temporaries.Drops.Count != 0) tail = Settle(tail, statements);
            Exit(temporaries, statements);
        }
        Exit(scope, statements);
        if (end is null) return new BoundBlockExpression(block.Syntax, block.Type, statements.ToImmutableArray(), tail, block.Locals);
        statements.Add(new BoundLabelStatement(block.Syntax, end));
        _targets.Remove(block.Label!);
        return Sequence(block.Syntax, block.Type, statements, result is null ? null : Read(result));
    }
    private void Discard(BoundExpression expression, DropScope temporaries, List<BoundStatement> statements)
    {
        if (!NeedsDrop(expression.Type))
        {
            statements.Add(Statement(Rewrite(expression)));
            return;
        }
        LocalSymbol value = Temp(expression.Syntax, expression.Type);
        statements.Add(Declare(value, Rewrite(expression)));
        Own(value, true, temporaries, statements);
    }
    private void Let(BoundLetStatement let, DropScope scope, DropScope temporaries, List<BoundStatement> statements)
    {
        if (let.Initializer is null)
        {
            foreach (VariableSymbol variable in Variables(let.Pattern))
            {
                statements.Add(new BoundLetStatement(let.Syntax, new BoundPattern(let.Syntax, variable.Type, BoundPatternKind.Binding, variable: variable, irrefutable: true), null, null));
                Own(variable, false, scope, statements);
            }
            return;
        }
        var outer = (_extended, _extendScope, _extendFlags);
        (_extended, _extendScope, _extendFlags) = (Extending(let.Initializer), scope, new List<BoundStatement>());
        if (IsSimple(let))
        {
            BoundExpression value = Rewrite(let.Initializer);
            statements.AddRange(_extendFlags);
            statements.Add(new BoundLetStatement(let.Syntax, let.Pattern, value, null));
            Own(let.Pattern.Variable!, true, scope, statements);
            (_extended, _extendScope, _extendFlags) = outer;
            return;
        }
        var initializer = new List<BoundStatement>();
        bool borrows = Patterns(let.Pattern).Any(p => p.PatternKind == BoundPatternKind.Binding && p.BindingMode != BindingMode.Value);
        (BoundExpression scrutinee, MovePath? source) = Scrutinee(let.Initializer, [let.Pattern], borrows ? scope : temporaries, initializer);
        statements.AddRange(_extendFlags);
        statements.AddRange(initializer);
        (_extended, _extendScope, _extendFlags) = outer;
        if (let.Else is null)
        {
            Destructure(let.Pattern, scrutinee, source, null, scope, statements);
            return;
        }
        // The else block is lowered before the bindings are owned, so that leaving it drops only the scrutinee
        LabelSymbol fail = Label(let.Syntax), done = Label(let.Syntax);
        Test(let.Pattern, scrutinee, fail, statements);
        var otherwise = new List<BoundStatement> { new BoundLabelStatement(let.Syntax, fail) };
        Mark(otherwise);
        Unwind(_scopes.Count - 1, otherwise);
        otherwise.Add(Statement(Rewrite(let.Else)));
        Bind(let.Pattern, scrutinee, statements);
        Commit(let.Pattern, source, scope, statements);
        statements.Add(new BoundGotoStatement(let.Syntax, done));
        statements.AddRange(otherwise);
        statements.Add(new BoundLabelStatement(let.Syntax, done));
        Mark(statements);
    }
    private (BoundExpression Value, MovePath? Source) Scrutinee(BoundExpression expression, IEnumerable<BoundPattern> patterns, DropScope scope, List<BoundStatement> statements)
    {
        if (IsPlace(expression))
        {
            BoundExpression place = Capture(expression, statements, preservePlace: true);
            MovePath? source = PathOf(expression, out VariableSymbol root, out ImmutableArray<Step> steps) && _roots.TryGetValue(root, out MovePath? path) ? Path(path, steps) : null;
            return (place, source);
        }
        if (!NeedsDrop(expression.Type)) return (Capture(expression, statements, preservePlace: true), null);
        LocalSymbol temporary = Temp(expression.Syntax, expression.Type);
        statements.Add(Declare(temporary, Rewrite(expression)));
        return (Read(temporary), OwnedTemporary(temporary, patterns, scope, statements));
    }
    private MovePath OwnedTemporary(LocalSymbol temporary, IEnumerable<BoundPattern> patterns, DropScope scope, List<BoundStatement> statements)
    {
        var path = new MovePath(temporary.Type);
        foreach (ImmutableArray<Step> moved in patterns.SelectMany(p => Moves(p, [])))
        {
            MovePath part = Path(path, moved);
            part.Flag ??= Flag(part.Type);
        }
        _roots[temporary] = path;
        Own(temporary, true, scope, statements);
        return path;
    }
    // Tests the whole pattern before binding, so that a failed match moves nothing; the bindings own their values only once committed
    private void Destructure(BoundPattern pattern, BoundExpression value, MovePath? source, LabelSymbol? fail, DropScope scope, List<BoundStatement> statements)
    {
        Test(pattern, value, fail, statements);
        Bind(pattern, value, statements);
        Commit(pattern, source, scope, statements);
    }
    private void Commit(BoundPattern pattern, MovePath? source, DropScope scope, List<BoundStatement> statements)
    {
        if (source is not null) GiveUp(pattern, source, statements);
        foreach (VariableSymbol variable in Patterns(pattern).Where(p => p.PatternKind == BoundPatternKind.Binding && p.BindingMode == BindingMode.Value).Select(p => p.Variable!).Distinct())
            Own(variable, true, scope, statements);
    }
    private void GiveUp(BoundPattern pattern, MovePath source, List<BoundStatement> statements)
    {
        if (pattern.PatternKind == BoundPatternKind.Or)
        {
            if (!_alternatives.TryGetValue(pattern, out LocalSymbol? alternative)) return;
            Alternatives(pattern, alternative, statements, p => GiveUp(p, source, statements));
            return;
        }
        if (pattern.PatternKind == BoundPatternKind.Binding && pattern.BindingMode == BindingMode.Value && NeedsDrop(pattern.Variable!.Type))
        {
            SetFlags(source, false, statements);
            return;
        }
        foreach (BoundPattern subpattern in pattern.PatternKind == BoundPatternKind.Binding ? pattern.Subpatterns : []) GiveUp(subpattern, source, statements);
        foreach ((BoundPattern child, ImmutableArray<Step> steps) in Steps(pattern))
            foreach (Step step in steps)
                if (source.Find(step) is MovePath part) GiveUp(child, part, statements);
    }
    private void Alternatives(BoundPattern pattern, LocalSymbol alternative, List<BoundStatement> statements, Action<BoundPattern> each)
    {
        LabelSymbol done = Label(pattern.Syntax);
        for (int i = 0; i < pattern.Subpatterns.Length; i++)
        {
            LabelSymbol next = Label(pattern.Syntax);
            statements.Add(new BoundGotoStatement(pattern.Syntax, next, new BoundBinaryExpression(pattern.Syntax, _types.Bool, SyntaxKind.EqualsEqualsToken,
                Read(alternative), Literal(pattern.Syntax, _types.Usize, new BigInteger(i))), false));
            each(pattern.Subpatterns[i]);
            statements.Add(new BoundGotoStatement(pattern.Syntax, done));
            statements.Add(new BoundLabelStatement(pattern.Syntax, next));
        }
        statements.Add(new BoundLabelStatement(pattern.Syntax, done));
    }

    private BoundExpression Conditional(BoundIfExpression conditional)
    {
        var statements = new List<BoundStatement>();
        LocalSymbol? result = Result(conditional.Syntax, conditional.Type, statements);
        LabelSymbol otherwise = Label(conditional.Syntax), end = Label(conditional.Syntax);
        var stubs = new List<(LabelSymbol, int)>();
        DropScope scope = Push();
        Condition(conditional.Condition, scope, otherwise, stubs, statements);
        StoreResult(conditional.Then, result, statements);
        Exit(scope, statements);
        statements.Add(new BoundGotoStatement(conditional.Syntax, end));
        Stubs(scope, stubs, otherwise, statements);
        statements.Add(new BoundLabelStatement(conditional.Syntax, otherwise));
        if (conditional.Else is not null) StoreResult(conditional.Else, result, statements);
        statements.Add(new BoundLabelStatement(conditional.Syntax, end));
        return Sequence(conditional.Syntax, conditional.Type, statements, result is null ? null : Read(result));
    }
    private void Condition(BoundExpression condition, DropScope scope, LabelSymbol fail, List<(LabelSymbol, int)> stubs, List<BoundStatement> statements)
    {
        switch (condition)
        {
            case BoundPatternTestExpression test:
                (BoundExpression value, MovePath? source) = Scrutinee(test.Value, [test.Pattern], scope, statements);
                Destructure(test.Pattern, value, source, Fail(scope, fail, stubs, test.Syntax), scope, statements);
                return;
            case BoundBinaryExpression logical when logical.Operator == SyntaxKind.AmpersandAmpersandToken:
                Condition(logical.Left, scope, fail, stubs, statements);
                Condition(logical.Right, scope, fail, stubs, statements);
                return;
        }
        DropScope temporaries = Push();
        BoundExpression holds = Capture(condition, statements);
        Exit(temporaries, statements);
        statements.Add(new BoundGotoStatement(condition.Syntax, Fail(scope, fail, stubs, condition.Syntax), holds, false));
    }
    private LabelSymbol Fail(DropScope scope, LabelSymbol fail, List<(LabelSymbol, int)> stubs, SyntaxNode syntax)
    {
        if (scope.Drops.Count == 0) return fail;
        LabelSymbol stub = Label(syntax);
        stubs.Add((stub, scope.Drops.Count));
        return stub;
    }
    private void Stubs(DropScope scope, List<(LabelSymbol Label, int Count)> stubs, LabelSymbol target, List<BoundStatement> statements)
    {
        foreach ((LabelSymbol label, int count) in stubs)
        {
            statements.Add(new BoundLabelStatement(label.Declaration!, label));
            Drop(scope, count, statements);
            statements.Add(new BoundGotoStatement(label.Declaration!, target));
        }
    }
    private BoundExpression ShortCircuit(BoundBinaryExpression binary)
    {
        bool and = binary.Operator == SyntaxKind.AmpersandAmpersandToken;
        var then = new BoundBlockExpression(binary.Syntax, _types.Bool, [], and ? binary.Right : Literal(binary.Syntax, _types.Bool, true), []);
        // A block ends the temporaries of the right operand on the path that evaluates it
        BoundExpression otherwise = and ? Literal(binary.Syntax, _types.Bool, false) : new BoundBlockExpression(binary.Syntax, _types.Bool, [], binary.Right, []);
        return Conditional(new BoundIfExpression(binary.Syntax, _types.Bool, binary.Left, then, otherwise));
    }
    private BoundExpression Loop(BoundLoopExpression loop)
    {
        var statements = new List<BoundStatement>();
        LocalSymbol? result = Result(loop.Syntax, loop.Type, statements);
        LabelSymbol test = Label(loop.Syntax), end = Label(loop.Syntax);
        _targets.Add(loop.Label, (end, test, result, _scopes.Count, _scopes.Count));
        statements.Add(new BoundLabelStatement(loop.Syntax, test));
        var stubs = new List<(LabelSymbol, int)>();
        DropScope scope = Push();
        if (loop.Condition is not null) Condition(loop.Condition, scope, end, stubs, statements);
        statements.Add(Statement(Block(loop.Body)));
        Exit(scope, statements);
        statements.Add(new BoundGotoStatement(loop.Syntax, test));
        Stubs(scope, stubs, end, statements);
        statements.Add(new BoundLabelStatement(loop.Syntax, end));
        _targets.Remove(loop.Label);
        return Sequence(loop.Syntax, loop.Type, statements, result is null ? null : Read(result));
    }
    private BoundExpression For(BoundForExpression loop)
    {
        var statements = new List<BoundStatement>();
        LabelSymbol test = Label(loop.Syntax), next = Label(loop.Syntax), end = Label(loop.Syntax);
        int depth = _scopes.Count;
        _targets.Add(loop.Label, (end, next, null, depth, depth + 1));
        BoundExpression limit, item;
        LocalSymbol index;
        bool inclusive = false;
        DropScope rest = Push();
        if (loop.Iterator is BoundRangeExpression range && range.Start is not null && range.End is not null)
        {
            if (range.Start.Type.Kind != TypeKind.Integer) throw new LoweringException(range.Syntax, "Character range iteration is not implemented yet.");
            index = Temp(range.Syntax, range.Start.Type);
            statements.Add(Declare(index, Rewrite(range.Start)));
            limit = Capture(range.End, statements);
            inclusive = range.Inclusive;
            item = Read(index);
        }
        else
        {
            BoundExpression array = Capture(loop.Iterator, statements);
            bool reference = array.Type is IndirectTypeSymbol;
            TypeSymbol sequenceType = reference ? ((IndirectTypeSymbol)array.Type).ElementType : array.Type;
            if (sequenceType is not SequenceTypeSymbol sequence || sequence.Kind != TypeKind.Array || sequence.Count is not TypeSymbol count)
                throw new LoweringException(loop.Iterator.Syntax, "Iteration currently requires an integer range or fixed-size array.");
            if (reference) array = new BoundUnaryExpression(array.Syntax, sequence, SyntaxKind.StarToken, array, ValueCategory.MutablePlace);
            index = Temp(loop.Syntax, _types.Usize);
            statements.Add(Declare(index, Literal(loop.Syntax, _types.Usize, BigInteger.Zero)));
            limit = sequence.Length is ulong length ? Literal(loop.Syntax, _types.Usize, new BigInteger(length)) : new BoundGenericConstantExpression(loop.Syntax, _types.Usize, count);
            item = new BoundIndexExpression(loop.Syntax, sequence.ElementType, array, Read(index), ValueCategory.MutablePlace);
            if (reference) item = new BoundUnaryExpression(loop.Syntax, loop.Pattern.InputType, SyntaxKind.AmpersandToken, item);
            else if (NeedsDrop(sequence.ElementType))
            {
                rest.Add(s => s.Add(new BoundDropStatement(loop.Syntax, array, DropPath.Owned, start: new BoundBinaryExpression(loop.Syntax, _types.Usize, SyntaxKind.PlusToken,
                    Read(index), Literal(loop.Syntax, _types.Usize, BigInteger.One)))));
                Mark(statements);
            }
        }
        statements.Add(new BoundLabelStatement(loop.Syntax, test));
        statements.Add(new BoundGotoStatement(loop.Syntax, end, new BoundBinaryExpression(loop.Syntax, _types.Bool,
            inclusive ? SyntaxKind.LessThanEqualsToken : SyntaxKind.LessThanToken, Read(index), limit), false));
        DropScope iteration = Push();
        MovePath? source = null;
        if (rest.Drops.Count != 0)
        {
            LocalSymbol taken = Temp(loop.Syntax, item.Type);
            statements.Add(Declare(taken, item));
            source = OwnedTemporary(taken, [loop.Pattern], iteration, statements);
            item = Read(taken);
        }
        Destructure(loop.Pattern, item, source, null, iteration, statements);
        statements.Add(Statement(Block(loop.Body)));
        Exit(iteration, statements);
        statements.Add(new BoundLabelStatement(loop.Syntax, next));
        // Test the inclusive endpoint before incrementing to avoid wrapping the largest value
        if (inclusive) statements.Add(new BoundGotoStatement(loop.Syntax, end,
            new BoundBinaryExpression(loop.Syntax, _types.Bool, SyntaxKind.EqualsEqualsToken, Read(index), limit)));
        statements.Add(Statement(Assign(index, new BoundBinaryExpression(loop.Syntax, index.Type, SyntaxKind.PlusToken, Read(index), Literal(loop.Syntax, index.Type, BigInteger.One)))));
        statements.Add(new BoundGotoStatement(loop.Syntax, test));
        statements.Add(new BoundLabelStatement(loop.Syntax, end));
        _scopes.RemoveAt(_scopes.Count - 1);
        Mark(statements);
        _targets.Remove(loop.Label);
        return Sequence(loop.Syntax, _types.Unit, statements);
    }
    // A closure body owns its by-value captures only when called by value, so their drops are marked for that instance alone
    private BoundClosureExpression Closure(BoundClosureExpression closure)
    {
        var body = new Lowerer(_compilation) { _function = _function, _environment = _environment, _ordinal = _ordinal };
        BoundBlockExpression lowered = body.ClosureBody(closure);
        _ordinal = body._ordinal;
        var result = new BoundClosureExpression(closure.Syntax, closure.Closure, closure.Captures.Select(Rewrite).ToImmutableArray(), [], closure.ParameterVariables, lowered);
        _compilation.AddLoweredClosure(result);
        return result;
    }
    private BoundBlockExpression ClosureBody(BoundClosureExpression closure)
    {
        for (int i = 0; i < closure.Parameters.Length; i++) ScanPattern(closure.Parameters[i], Read(closure.ParameterVariables[i]));
        Scan(closure.Body, true);
        var statements = new List<BoundStatement>();
        DropScope scope = Push();
        ClosureSymbol symbol = closure.Closure;
        VariableSymbol[] owned = symbol.Captures.Where((c, i) => symbol.CaptureModes[i] == CaptureMode.Value && NeedsDrop(c.Type)).ToArray();
        foreach (VariableSymbol capture in owned)
            if (_roots.TryGetValue(capture, out MovePath? path)) DeclareFlags(path, true, statements);
        foreach (VariableSymbol capture in owned.Reverse())
            scope.Add(s => s.Add(new BoundDropStatement(closure.Syntax, Read(capture), _roots.GetValueOrDefault(capture)?.Drop() ?? DropPath.Owned, capture: true)));
        Mark(statements);
        foreach (VariableSymbol parameter in closure.ParameterVariables) Own(parameter, true, scope, statements);
        for (int i = 0; i < closure.Parameters.Length; i++)
            if (closure.Parameters[i].Variable != closure.ParameterVariables[i])
                Destructure(closure.Parameters[i], Read(closure.ParameterVariables[i]), _roots.GetValueOrDefault(closure.ParameterVariables[i]), null, scope, statements);
        BoundExpression body = Rewrite(closure.Body);
        BoundExpression? tail = Close(scope, body, statements);
        return new BoundBlockExpression(body.Syntax, body.Type, statements.ToImmutableArray(), tail, []);
    }

    private BoundExpression Control(BoundControlFlowExpression control)
    {
        var statements = new List<BoundStatement>();
        if (control.Kind == BoundNodeKind.Return)
        {
            if (!Unwinds(0))
                return new BoundControlFlowExpression(control.Kind, control.Syntax, control.Type, null, control.Value is null ? null : Rewrite(control.Value));
            BoundExpression? value = Settle(control.Value is null ? null : Rewrite(control.Value), statements);
            Unwind(0, statements);
            statements.Add(Statement(new BoundControlFlowExpression(control.Kind, control.Syntax, control.Type, null, value)));
            Mark(statements);
            return Sequence(control.Syntax, _types.Never, statements);
        }
        var target = _targets[control.Target!];
        if (control.Value is not null) StoreResult(control.Value, target.Result, statements);
        Unwind(control.Kind == BoundNodeKind.Break ? target.Depth : target.ContinueDepth, statements);
        statements.Add(new BoundGotoStatement(control.Syntax, control.Kind == BoundNodeKind.Break ? target.Break : target.Continue));
        Mark(statements);
        return Sequence(control.Syntax, _types.Never, statements);
    }
    private BoundExpression Assignment(BoundAssignmentExpression assignment)
    {
        var statements = new List<BoundStatement>();
        if (assignment.Operator == SyntaxKind.EqualsToken)
        {
            if (!NeedsDrop(assignment.Target.Type))
                return new BoundAssignmentExpression(assignment.Syntax, assignment.Type, assignment.Operator, Rewrite(assignment.Target), Rewrite(assignment.Value));
            LocalSymbol value = Temp(assignment.Value.Syntax, assignment.Value.Type);
            statements.Add(Declare(value, Rewrite(assignment.Value)));
            BoundExpression place;
            MovePath? path = null;
            if (PathOf(assignment.Target, out VariableSymbol root, out ImmutableArray<Step> steps))
            {
                place = assignment.Target;
                if (_roots.TryGetValue(root, out MovePath? tracked)) path = Path(tracked, steps);
            }
            else
            {
                DropScope scope = _scopes[^1];
                PendingDrop held = AddDrop(value, scope);
                Mark(statements);
                place = Capture(assignment.Target, statements, preservePlace: true);
                scope.Drops.Remove(held);
            }
            // The place gets its new value even when dropping the old one panics
            var replacement = new List<BoundStatement> { Statement(new BoundAssignmentExpression(assignment.Syntax, assignment.Type, SyntaxKind.EqualsToken, place, Read(value))) };
            if (path is not null) SetFlags(path, true, replacement);
            Mark(new CleanupNode(replacement.ToImmutableArray(), Cleanup()), statements);
            statements.Add(new BoundDropStatement(assignment.Syntax, place, path?.Drop() ?? DropPath.Owned));
            Mark(statements);
            statements.AddRange(replacement);
            return Sequence(assignment.Syntax, _types.Unit, statements);
        }
        BoundExpression operand = Capture(assignment.Value, statements);
        BoundExpression target = Capture(assignment.Target, statements, preservePlace: true);
        SyntaxKind op = assignment.Operator switch
        {
            SyntaxKind.PlusEqualsToken => SyntaxKind.PlusToken, SyntaxKind.MinusEqualsToken => SyntaxKind.MinusToken,
            SyntaxKind.StarEqualsToken => SyntaxKind.StarToken, SyntaxKind.SlashEqualsToken => SyntaxKind.SlashToken,
            SyntaxKind.PercentEqualsToken => SyntaxKind.PercentToken, SyntaxKind.AmpersandEqualsToken => SyntaxKind.AmpersandToken,
            SyntaxKind.PipeEqualsToken => SyntaxKind.PipeToken, SyntaxKind.CaretEqualsToken => SyntaxKind.CaretToken,
            SyntaxKind.LessThanLessThanEqualsToken => SyntaxKind.LessThanLessThanToken, SyntaxKind.GreaterThanGreaterThanEqualsToken => SyntaxKind.GreaterThanGreaterThanToken,
            _ => throw new LoweringException(assignment.Syntax, "Unsupported compound assignment.")
        };
        statements.Add(Statement(new BoundAssignmentExpression(assignment.Syntax, assignment.Type, SyntaxKind.EqualsToken, target,
            new BoundBinaryExpression(assignment.Syntax, assignment.Target.Type, op, target, operand))));
        return Sequence(assignment.Syntax, _types.Unit, statements);
    }
    private BoundExpression Construction(BoundConstructionExpression construction)
    {
        BoundExpression? updated = construction.Base;
        ImmutableArray<BoundExpression> operands = construction.Fields.Select(f => f.Value).ToImmutableArray();
        ImmutableArray<BoundExpression> values = Operands(updated is null ? operands : operands.Add(updated), o => ReferenceEquals(o, updated) ? Base(o) : Rewrite(o));
        BoundExpression result = new BoundConstructionExpression(construction.Syntax, (NamedTypeSymbol)construction.Type, construction.Variant,
            construction.Fields.Select((f, i) => new BoundFieldInitializer(f.Field, values[i])).ToImmutableArray(), updated is null ? null : values[^1]);
        if (updated is null || !PathOf(updated, out VariableSymbol root, out ImmutableArray<Step> steps) || !_roots.TryGetValue(root, out MovePath? path)) return result;
        var statements = new List<BoundStatement>();
        result = Settle(result, statements)!;
        foreach (Step step in Updated(construction)) SetFlags(Path(path, steps.Add(step)), false, statements);
        return Sequence(construction.Syntax, construction.Type, statements, result);

        BoundExpression Base(BoundExpression expression)
        {
            if (IsPlace(expression) || !NeedsDrop(expression.Type)) return Rewrite(expression);
            LocalSymbol temporary = Temp(expression.Syntax, expression.Type);
            var taken = new MovePath(expression.Type);
            foreach (Step step in Updated(construction)) Path(taken, [step]).Moved = true;
            _roots[temporary] = taken;
            BoundExpression value = Rewrite(expression);
            AddDrop(temporary, _scopes[^1]);
            return new BoundTemporaryExpression(expression.Syntax, temporary, value, Cleanup());
        }
    }
    private BoundExpression PatternTest(BoundPatternTestExpression test)
    {
        var statements = new List<BoundStatement>();
        BoundExpression value = Capture(test.Value, statements, preservePlace: true);
        LocalSymbol result = Temp(test.Syntax, _types.Bool);
        statements.Add(Declare(result, Literal(test.Syntax, _types.Bool, false)));
        LabelSymbol end = Label(test.Syntax);
        Test(test.Pattern, value, end, statements);
        statements.Add(Statement(Assign(result, Literal(test.Syntax, _types.Bool, true))));
        statements.Add(new BoundLabelStatement(test.Syntax, end));
        return Sequence(test.Syntax, _types.Bool, statements, Read(result));
    }
    private BoundExpression Match(BoundMatchExpression match)
    {
        var statements = new List<BoundStatement>();
        (BoundExpression value, MovePath? source) = Scrutinee(match.Scrutinee, match.Arms.Select(a => a.Pattern), _scopes[^1], statements);
        LocalSymbol? result = Result(match.Syntax, match.Type, statements);
        LabelSymbol end = Label(match.Syntax);
        foreach (BoundMatchArm arm in match.Arms)
        {
            LabelSymbol next = Label(arm.Syntax);
            DropScope bindings = Push();
            Test(arm.Pattern, value, next, statements);
            Bind(arm.Pattern, value, statements);
            if (arm.Guard is not null)
            {
                DropScope temporaries = Push();
                BoundExpression accepted = Capture(arm.Guard, statements);
                Exit(temporaries, statements);
                statements.Add(new BoundGotoStatement(arm.Syntax, next, accepted, false));
            }
            Commit(arm.Pattern, source, bindings, statements);
            DropScope body = Push();
            StoreResult(arm.Value, result, statements);
            Exit(body, statements);
            Exit(bindings, statements);
            statements.Add(new BoundGotoStatement(arm.Syntax, end));
            statements.Add(new BoundLabelStatement(arm.Syntax, next));
        }
        statements.Add(Statement(new BoundPanicExpression(match.Syntax, _types.Never)));
        statements.Add(new BoundLabelStatement(match.Syntax, end));
        return Sequence(match.Syntax, match.Type, statements, result is null ? null : Read(result));
    }

    private IEnumerable<(BoundPattern Pattern, BoundExpression Value)> Parts(BoundPattern pattern, BoundExpression value)
    {
        switch (pattern.PatternKind)
        {
            case BoundPatternKind.Reference:
                BoundPattern referenced = pattern.Subpatterns[0];
                do
                {
                    value = new BoundUnaryExpression(pattern.Syntax, ((IndirectTypeSymbol)value.Type).ElementType,
                        SyntaxKind.StarToken, value, ValueCategory.MutablePlace);
                } while (!TypeSystem.Same(value.Type, referenced.InputType));
                yield return (referenced, value);
                break;
            case BoundPatternKind.Tuple: case BoundPatternKind.Aggregate:
                for (int i = 0; i < pattern.Subpatterns.Length; i++)
                {
                    BoundPattern child = pattern.Subpatterns[i];
                    FieldSymbol? field = pattern.PatternKind == BoundPatternKind.Aggregate ? pattern.Fields[i] : null;
                    int index = child.InputIndex >= 0 ? child.InputIndex : i;
                    yield return (child, new BoundFieldExpression(child.Syntax, child.InputType, value, field, index, value.ValueCategory));
                }
                break;
            case BoundPatternKind.Slice:
            {
                var sequence = (SequenceTypeSymbol)value.Type;
                ImmutableArray<BoundPattern> elements = pattern.Subpatterns;
                int rest = elements.IndexOf(elements.FirstOrDefault(e => e.IsRest)!);
                BoundExpression? length = sequence.Length is null ? new BoundLengthExpression(pattern.Syntax, _types.Usize, value) : null;
                for (int i = 0; i < elements.Length; i++)
                {
                    BoundPattern element = elements[i];
                    if (i == rest)
                    {
                        yield return (element, new BoundSubsliceExpression(element.Syntax, element.InputType, value, i, elements.Length - i - 1));
                        continue;
                    }
                    BoundExpression index = rest < 0 || i < rest ? Literal(element.Syntax, _types.Usize, new BigInteger(i))
                        : length is null ? Literal(element.Syntax, _types.Usize, (BigInteger)sequence.Length!.Value - (elements.Length - i))
                        : new BoundBinaryExpression(element.Syntax, _types.Usize, SyntaxKind.MinusToken, length, Literal(element.Syntax, _types.Usize, new BigInteger(elements.Length - i)));
                    yield return (element, new BoundIndexExpression(element.Syntax, element.InputType, value, index, value.ValueCategory));
                }
                break;
            }
        }
    }
    private void Test(BoundPattern pattern, BoundExpression value, LabelSymbol? fail, List<BoundStatement> statements)
    {
        void Check(BoundExpression condition)
        {
            if (fail is null) throw new LoweringException(pattern.Syntax, "Refutable pattern requires a failure target.");
            statements.Add(new BoundGotoStatement(pattern.Syntax, fail, condition, false));
        }
        switch (pattern.PatternKind)
        {
            case BoundPatternKind.Wildcard: case BoundPatternKind.Rest: return;
            case BoundPatternKind.Binding:
                foreach (BoundPattern child in pattern.Subpatterns) Test(child, value, fail, statements);
                return;
            case BoundPatternKind.Literal:
                Check(new BoundBinaryExpression(pattern.Syntax, _types.Bool, SyntaxKind.EqualsEqualsToken, value, Rewrite(pattern.Value!)));
                return;
            case BoundPatternKind.Range:
                var range = (BoundRangeExpression)pattern.Value!;
                if (range.Start is not null) Check(new BoundBinaryExpression(pattern.Syntax, _types.Bool, SyntaxKind.GreaterThanEqualsToken, value, Rewrite(range.Start)));
                if (range.End is not null) Check(new BoundBinaryExpression(pattern.Syntax, _types.Bool, range.Inclusive ? SyntaxKind.LessThanEqualsToken : SyntaxKind.LessThanToken, value, Rewrite(range.End)));
                return;
            case BoundPatternKind.Reference: case BoundPatternKind.Tuple: case BoundPatternKind.Aggregate: case BoundPatternKind.Slice:
                if (pattern.MatchedSymbol is VariantSymbol variant && variant.Enum.Variants.Length > 1)
                {
                    TypeSymbol isize = _types.Primitives["isize"];
                    Check(new BoundBinaryExpression(pattern.Syntax, _types.Bool, SyntaxKind.EqualsEqualsToken,
                        new BoundDiscriminantExpression(pattern.Syntax, isize, value), Literal(pattern.Syntax, isize, variant.Discriminant)));
                }
                if (pattern.PatternKind == BoundPatternKind.Slice && ((SequenceTypeSymbol)value.Type).Length is null)
                {
                    bool rest = pattern.Subpatterns.Any(e => e.IsRest);
                    Check(new BoundBinaryExpression(pattern.Syntax, _types.Bool, rest ? SyntaxKind.GreaterThanEqualsToken : SyntaxKind.EqualsEqualsToken,
                        new BoundLengthExpression(pattern.Syntax, _types.Usize, value), Literal(pattern.Syntax, _types.Usize, new BigInteger(pattern.Subpatterns.Length - (rest ? 1 : 0)))));
                }
                foreach ((BoundPattern child, BoundExpression part) in Parts(pattern, value)) Test(child, part, fail, statements);
                return;
            case BoundPatternKind.Or:
                LabelSymbol done = Label(pattern.Syntax);
                LocalSymbol? alternative = null;
                if (Patterns(pattern).Any(p => p.PatternKind == BoundPatternKind.Binding))
                {
                    alternative = Temp(pattern.Syntax, _types.Usize);
                    statements.Add(Declare(alternative, null));
                    _alternatives[pattern] = alternative;
                }
                for (int i = 0; i < pattern.Subpatterns.Length; i++)
                {
                    LabelSymbol next = Label(pattern.Syntax);
                    Test(pattern.Subpatterns[i], value, next, statements);
                    if (alternative is not null) statements.Add(Statement(Assign(alternative, Literal(pattern.Syntax, _types.Usize, new BigInteger(i)))));
                    statements.Add(new BoundGotoStatement(pattern.Syntax, done));
                    statements.Add(new BoundLabelStatement(pattern.Syntax, next));
                }
                if (fail is null) statements.Add(Statement(new BoundPanicExpression(pattern.Syntax, _types.Never)));
                else statements.Add(new BoundGotoStatement(pattern.Syntax, fail));
                statements.Add(new BoundLabelStatement(pattern.Syntax, done));
                return;
            default: throw new LoweringException(pattern.Syntax, $"Lowering is not implemented for '{pattern.PatternKind}' patterns.");
        }
    }
    private void Bind(BoundPattern pattern, BoundExpression value, List<BoundStatement> statements)
    {
        switch (pattern.PatternKind)
        {
            case BoundPatternKind.Binding:
                BoundExpression bound = pattern.BindingMode == BindingMode.Value ? value
                    : new BoundUnaryExpression(pattern.Syntax, pattern.Variable!.Type, SyntaxKind.AmpersandToken, value);
                statements.Add(new BoundLetStatement(pattern.Syntax, new BoundPattern(pattern.Syntax, pattern.Variable!.Type,
                    BoundPatternKind.Binding, variable: pattern.Variable, irrefutable: true), bound, null));
                foreach (BoundPattern child in pattern.Subpatterns) Bind(child, value, statements);
                return;
            case BoundPatternKind.Or:
                if (_alternatives.TryGetValue(pattern, out LocalSymbol? alternative)) Alternatives(pattern, alternative, statements, p => Bind(p, value, statements));
                return;
            default:
                foreach ((BoundPattern child, BoundExpression part) in Parts(pattern, value)) Bind(child, part, statements);
                return;
        }
    }
}
