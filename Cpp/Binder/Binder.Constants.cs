using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Cnidaria.Cpp;

internal sealed partial class Binder
{
    private ConstantEvaluator? _evaluator;

    /// <summary>Replaces a scalar by its value if that is known at compile time</summary>
    private BoundExpression EvaluateConstant(BoundExpression expression)
    {
        if (_isPattern || expression.HasErrors || expression.IsGLValue || expression.ConstantValue is not null || !expression.Type.Type.IsScalar)
            return expression;
        if (Evaluator.TryEvaluate(expression) is not Cell cell || cell.Value is not Value value)
            return expression;
        if (expression.Type.Type is MemberPointerTypeSymbol && value.Target is TypedSymbol)
            return Evaluator.MakeInitializer(cell, expression.Type) ?? expression;
        return value.Target is null ? new BoundLiteral(expression.Syntax, expression.Type, value.Number) : expression;
    }

    /// <summary>Evaluates a call that has to happen at compile time</summary>
    private BoundExpression EvaluateImmediate(SyntaxNode? syntax, BoundExpression call)
    {
        if (_isPattern || _isUnevaluated || _function?.IsImmediate == true)
            return call;

        BoundExpression? result = call.IsGLValue || call.Type.Type.IsVoid ? null : Evaluator.TryEvaluate(call) is Cell cell ? Evaluator.MakeInitializer(cell, call.Type) : null;
        return result ?? Error(syntax, "The call of a consteval function is not a constant expression.");
    }

    private ConstantEvaluator Evaluator => _evaluator ??= new ConstantEvaluator(this);

    private sealed class EvaluationException : Exception;

    /// <summary>Holds a number or, with a target, a pointer. A pointer to an element refers to the array, so that it can move</summary>
    private readonly record struct Value(ConstantValue Number, object? Target = null, long Index = 0, bool IsElement = false);

    /// <summary>Represents an object that exists while a constant expression is evaluated</summary>
    private sealed class Cell(QualifiedType type, Cell? parent = null, int index = 0)
    {
        public QualifiedType Type { get; } = type;
        public Cell? Parent { get; } = parent;

        /// <summary>Gets the position among the parts of the parent, where the bases of a class come before its members</summary>
        public int Index { get; } = index;
        public Cell[] Parts { get; init; } = [];
        public int? BitWidth { get; init; }

        /// <summary>Gets or sets the value of a scalar or reference, null before it has one</summary>
        public Value? Value { get; set; }

        /// <summary>Gets or sets which member of a union has a value</summary>
        public int ActivePart { get; set; } = -1;

        /// <summary>Tells that the object outlives the evaluation, which then cannot change it</summary>
        public bool IsFrozen { get; set; }

        /// <summary>Gets what refers to the object at run time, or null when nothing can</summary>
        public BoundExpression? Origin { get; init; }
        public bool IsUnion => Type.Type is ClassSymbol @class && @class.IsUnion;
    }

    /// <summary>Runs the bound tree of constant expressions</summary>
    private sealed class ConstantEvaluator(Binder binder)
    {
        private const int MaxSteps = 1 << 23;
        private const int MaxCells = 1 << 20;
        private const int MaxDepth = 512;

        private enum Flow : byte
        {
            Next,
            Break,
            Continue,
            Return,
        }

        private sealed class Frame(FunctionSymbol? function, Cell? @this, Frame? caller)
        {
            public FunctionSymbol? Function { get; } = function;
            public int Depth { get; } = caller is null ? 0 : caller.Depth + 1;
            public Cell? This { get; set; } = @this;

            /// <summary>Gets the object of every variable, and what the references among them refer to</summary>
            public Dictionary<Symbol, object> Locals { get; } = [];
            public List<Cell> Temporaries { get; } = [];
            public List<Cell> Objects { get; set; } = [];

            /// <summary>Gets or sets the object a return statement initializes, or null when the function returns something else</summary>
            public Cell? ResultCell { get; set; }
            public Value Result { get; set; }

            /// <summary>Gets or sets the label a switch jumps to, until it is reached</summary>
            public BoundStatement? Target { get; set; }
        }

        private readonly Dictionary<VariableSymbol, Cell> _globals = [];
        private readonly Dictionary<BoundStringLiteral, Cell> _literals = [];
        private Frame _frame = new(null, null, null);
        private int _steps, _cells;

        private TypeFacts Facts => binder._facts;

        /// <summary>Evaluates an expression into a new object, or gives null when its value is not a constant</summary>
        public Cell? TryEvaluate(BoundExpression expression)
        {
            (Frame frame, int steps, int cells) = (_frame, _steps, _cells);
            (_frame, _steps, _cells) = (new Frame(null, null, null), 0, 0);
            try
            {
                Cell result = CreateCell(expression.Type.Unqualified);
                if (expression.IsGLValue)
                    result.Value = AddressOf(EvaluatePlace(expression));
                else
                    Initialize(result, expression);
                DestroyObjects(_frame.Temporaries, 0);
                return result;
            }
            catch (EvaluationException)
            {
                return null;
            }
            finally
            {
                (_frame, _steps, _cells) = (frame, steps, cells);
            }
        }

        // Objects

        private Cell CreateCell(QualifiedType type, Cell? parent = null, int index = 0, BoundExpression? origin = null, int? bitWidth = null)
        {
            if (++_cells > MaxCells)
                throw new EvaluationException();

            int count = type.Type switch
            {
                ArrayTypeSymbol array when array.Length is long length && length <= MaxCells => (int)length,
                ClassSymbol @class when @class.IsComplete && @class.VirtualBases.IsEmpty => @class.Bases.Length + @class.Fields.Length,
                ArrayTypeSymbol or ClassSymbol => throw new EvaluationException(),
                _ => 0,
            };
            var cell = new Cell(type, parent, index) { Parts = count == 0 ? [] : new Cell[count], Origin = origin, BitWidth = bitWidth };
            switch (type.Type)
            {
                case ArrayTypeSymbol array:
                    for (int i = 0; i < count; i++)
                        cell.Parts[i] = CreateCell(array.ElementType, cell, i);
                    break;

                case ClassSymbol @class:
                    int next = 0;
                    foreach (BaseClass @base in @class.Bases)
                        cell.Parts[next] = CreateCell(new QualifiedType(@base.Type), cell, next++);
                    foreach (FieldSymbol field in @class.Fields)
                        cell.Parts[next] = CreateCell(field.Type, cell, next++, bitWidth: field.BitWidth);
                    break;
            }

            return cell;
        }

        private object GetVariable(TypedSymbol symbol)
        {
            if (_frame.Locals.TryGetValue(symbol, out object? local))
                return local;
            if (symbol is not VariableSymbol variable)
                throw new EvaluationException();
            if (variable.ConstantObject is Cell constant)
                return variable.Type.Type.IsReference ? Dereference(constant.Value!.Value, null) : constant;
            if (_globals.TryGetValue(variable, out Cell? cell))
                return cell;
            if (variable.Type.Type.IsReference || (variable.IsAutomatic && variable.ConstantValue is null))
                throw new EvaluationException();

            binder.EnsureComplete(variable.Type.Type);
            cell = CreateCell(variable.Type, origin: GetOrigin(variable));
            if (variable.ConstantValue is ConstantValue value)
                cell.Value = new Value(value);
            cell.IsFrozen = true;
            _globals.Add(variable, cell);
            return cell;
        }

        private static BoundSymbolExpression? GetOrigin(VariableSymbol variable)
            => variable.IsAutomatic || variable.IsThreadLocal ? null : new BoundSymbolExpression(null, variable, variable.Type, ValueCategory.LValue);

        /// <summary>Evaluates the initializer of a variable that constant expressions can use later</summary>
        public Cell? TryEvaluate(VariableSymbol variable, BoundExpression initializer)
        {
            if (TryEvaluate(initializer) is not Cell value)
                return null;
            if (variable.Type.Type.IsReference)
                return value;

            (int steps, int cells) = (_steps, _cells);
            _cells = 0;
            try
            {
                Cell cell = CreateCell(variable.Type, origin: GetOrigin(variable));
                CopyParts(cell, value, value, cell);
                cell.IsFrozen = true;
                return cell;
            }
            catch (EvaluationException)
            {
                return null;
            }
            finally
            {
                (_steps, _cells) = (steps, cells);
            }
        }

        private static Cell GetCell(object place) => place as Cell ?? throw new EvaluationException();

        private static Value AddressOf(object place) => place is Cell cell && cell.Parent is Cell parent && parent.Type.Type is ArrayTypeSymbol
            ? new Value(default, parent, cell.Index, IsElement: true)
            : new Value(default, place);

        /// <summary>Finds what a pointer points to, which has to be of the expected type if one is given</summary>
        private static object Dereference(in Value pointer, TypeSymbol? type)
        {
            object? place = pointer.Target;
            if (place is Cell cell)
            {
                if (pointer.IsElement)
                    place = pointer.Index >= 0 && pointer.Index < cell.Parts.Length ? cell.Parts[pointer.Index] : null;
                else if (pointer.Index != 0)
                    place = null;
                if (type is not null && place is Cell target && !ReferenceEquals(target.Type.Type, type))
                    place = null;
            }

            return place ?? throw new EvaluationException();
        }

        private static Value Read(Cell cell)
        {
            for (Cell current = cell; current.Parent is Cell parent; current = parent)
            {
                if (parent.IsUnion && parent.ActivePart != current.Index)
                    throw new EvaluationException();
            }

            return cell.Value ?? throw new EvaluationException();
        }

        private void Write(Cell cell, in Value value)
        {
            Activate(cell);
            cell.Value = cell.BitWidth is int width && value.Target is null ? new Value(TruncateBits(value.Number, cell.Type.Type, width)) : value;
        }

        // Storing into a member of a union makes it the one that has a value
        private static void Activate(Cell cell)
        {
            for (Cell current = cell; ; current = current.Parent)
            {
                if (current.IsFrozen)
                    throw new EvaluationException();
                if (current.Parent is null)
                    return;
                if (current.Parent.IsUnion)
                    current.Parent.ActivePart = current.Index;
            }
        }

        private ConstantValue TruncateBits(ConstantValue value, TypeSymbol type, int width)
        {
            if (value.IsFloating || width >= Facts.GetBitWidth(type))
                return value;

            Int128 bits = value.Integer & (((Int128)1 << width) - 1);
            bool isNegative = Facts.IsSigned(type) && (bits >> (width - 1)) != 0;
            return ConstantValue.FromInteger(isNegative ? bits - ((Int128)1 << width) : bits);
        }

        // Pointers into the copied object follow it only for an object that takes the place of the original
        private static void CopyParts(Cell target, Cell source, Cell? oldRoot = null, Cell? newRoot = null)
        {
            target.ActivePart = source.ActivePart;
            target.Value = source.Value is Value value && value.Target is Cell pointed && oldRoot is not null && Move(pointed) is Cell moved ? value with { Target = moved } : source.Value;
            for (int i = 0; i < source.Parts.Length; i++)
                CopyParts(target.Parts[i], source.Parts[i], oldRoot, newRoot);

            Cell? Move(Cell cell) => ReferenceEquals(cell, oldRoot) ? newRoot : cell.Parent is null ? null : Move(cell.Parent)?.Parts[cell.Index];
        }

        private static void Zero(Cell cell)
        {
            cell.ActivePart = -1;
            switch (cell.Type.Type)
            {
                case ClassSymbol @class when @class.IsUnion:
                    if (cell.Parts.Length != 0)
                    {
                        cell.ActivePart = 0;
                        Zero(cell.Parts[0]);
                    }

                    break;

                case ClassSymbol or ArrayTypeSymbol:
                    foreach (Cell part in cell.Parts)
                        Zero(part);
                    break;

                case ReferenceTypeSymbol:
                    cell.Value = null;
                    break;

                default:
                    cell.Value = GetZero(cell.Type.Type);
                    break;
            }
        }

        private static Value GetZero(TypeSymbol type) => new(type.IsFloating ? ConstantValue.FromFloating(0) : ConstantValue.FromInteger(0));

        private static Cell GetBase(Cell cell, TypeSymbol target)
        {
            while (!ReferenceEquals(cell.Type.Type, target))
            {
                var @class = cell.Type.Type as ClassSymbol;
                cell = @class?.FindNextBase((ClassSymbol)target) is BaseClass @base ? cell.Parts[@class.Bases.IndexOf(@base)] : throw new EvaluationException();
            }

            return cell;
        }

        private static Cell GetDerived(Cell cell, TypeSymbol target)
        {
            while (!ReferenceEquals(cell.Type.Type, target))
                cell = IsBase(cell) ? cell.Parent! : throw new EvaluationException();
            return cell;
        }

        /// <summary>Finds the subobject of the class a member belongs to around or inside of an object</summary>
        private static Cell GetMemberObject(Cell cell, TypedSymbol member)
        {
            ClassSymbol target = GetMemberClass(member);
            return target.IsDerivedFrom((ClassSymbol)cell.Type.Type) ? GetDerived(cell, target) : GetBase(cell, target);
        }

        private static bool IsBase(Cell cell) => cell.Parent?.Type.Type is ClassSymbol owner && cell.Index < owner.Bases.Length;

        /// <summary>Finds what 'dynamic_cast' gives for an object, or null when the whole object has no single public one</summary>
        private static Cell? CastDynamically(Cell source, TypeSymbol target)
        {
            bool isPublic = true;
            Cell complete = source;
            while (IsBase(complete))
            {
                isPublic &= IsPublicBase(complete);
                complete = complete.Parent!;
                if (isPublic && ReferenceEquals(complete.Type.Type, target))
                    return complete;
            }

            if (target.IsVoid)
                return complete;
            if (!isPublic)
                return null;

            var found = new List<(Cell Cell, bool IsPublic)>();
            Collect(complete, isPublic: true);
            return found is [(Cell single, true)] ? single : null;

            void Collect(Cell cell, bool isPublic)
            {
                if (ReferenceEquals(cell.Type.Type, target))
                {
                    found.Add((cell, isPublic));
                    return;
                }

                foreach (Cell part in cell.Parts.Where(IsBase))
                    Collect(part, isPublic && IsPublicBase(part));
            }

            static bool IsPublicBase(Cell cell) => ((ClassSymbol)cell.Parent!.Type.Type).Bases[cell.Index].Accessibility == Accessibility.Public;
        }

        // A member of an anonymous union belongs to an object inside of the one it is named with
        private static Cell GetField(Cell cell, FieldSymbol field)
        {
            var @class = (ClassSymbol)cell.Type.Type;
            if (!ReferenceEquals(field.ContainingClass, @class) && field.ContainingClass?.AnonymousField is FieldSymbol holder)
            {
                cell = GetField(cell, holder);
                @class = (ClassSymbol)cell.Type.Type;
            }

            int index = @class.Fields.IndexOf(field);
            return index >= 0 ? cell.Parts[@class.Bases.Length + index] : throw new EvaluationException();
        }

        // Destruction

        private static bool NeedsDestruction(TypeSymbol type)
            => GetElementType(type) is ClassSymbol @class && @class.Destructor is FunctionSymbol destructor && !destructor.IsTrivial;

        private void DestroyObjects(List<Cell> objects, int start)
        {
            for (int i = objects.Count - 1; i >= start; i--)
                Destroy(objects[i]);
            objects.RemoveRange(start, objects.Count - start);
        }

        private void Destroy(Cell cell)
        {
            if (!NeedsDestruction(cell.Type.Type))
                return;

            if (cell.Type.Type is ClassSymbol @class)
            {
                FunctionSymbol destructor = @class.Destructor!;
                if (destructor.SpecialMember == SpecialMember.None || !(destructor.IsImplicit || destructor.IsDefaulted))
                    Run(destructor, new Frame(destructor, cell, _frame));
                if (@class.IsUnion)
                    return;
            }

            for (int i = cell.Parts.Length - 1; i >= 0; i--)
                Destroy(cell.Parts[i]);
        }

        // Initialization

        private void Initialize(Cell target, BoundExpression expression)
        {
            Step();
            if (target.Type.Type.IsReference)
            {
                target.Value = AddressOf(EvaluatePlace(expression));
                return;
            }

            if (target.Type.Type is not (ClassSymbol or ArrayTypeSymbol))
            {
                Write(target, Evaluate(expression));
                return;
            }

            switch (expression)
            {
                case BoundZeroInitialization:
                    Zero(target);
                    break;

                case BoundAggregate aggregate:
                    InitializeAggregate(target, aggregate);
                    break;

                case BoundConstruction construction:
                    Construct(target, construction);
                    break;

                case BoundStringLiteral text:
                    Fill(target, text);
                    break;

                case BoundArrayCopy copy:
                    CopyArray(target, GetCell(EvaluatePlace(copy.Source)), copy.ElementFunction);
                    break;

                case BoundCall call:
                    Call(call, target);
                    break;

                case BoundConditionalExpression conditional:
                    Initialize(target, Evaluate(conditional.Condition).Number.IsZero ? conditional.WhenFalse : conditional.WhenTrue);
                    break;

                case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                    EvaluateEffect(comma.Left);
                    Initialize(target, comma.Right);
                    break;

                case BoundDefaultArgument argument when argument.Value is not null:
                    Initialize(target, argument.Value);
                    break;

                case BoundDefaultMemberInitializer initializer when initializer.Value is not null:
                    Initialize(target, initializer.Value);
                    break;

                default:
                    throw new EvaluationException();
            }
        }

        private void InitializeAggregate(Cell target, BoundAggregate aggregate)
        {
            if (aggregate.Type.Type is ArrayTypeSymbol)
            {
                var given = new HashSet<long>();
                foreach (BoundAggregateElement element in aggregate.Elements)
                {
                    given.Add(element.Index);
                    Initialize(target.Parts[element.Index], element.Value);
                }

                for (int i = 0; i < target.Parts.Length; i++)
                {
                    if (given.Contains(i))
                        continue;
                    if (aggregate.Filler is null)
                        Zero(target.Parts[i]);
                    else
                        Initialize(target.Parts[i], aggregate.Filler);
                }

                return;
            }

            if (!target.IsUnion)
                Zero(target);
            foreach (BoundAggregateElement element in aggregate.Elements)
            {
                Cell part = GetMember(target, element.Member!);
                if (target.IsUnion)
                    target.ActivePart = part.Index;

                // The initializer of a member sees the object it belongs to
                Cell? previous = _frame.This;
                if (element.Value is BoundDefaultMemberInitializer)
                    _frame.This = target;
                Initialize(part, element.Value);
                _frame.This = previous;
            }
        }

        private static Cell GetMember(Cell cell, Symbol member) => member is FieldSymbol field ? GetField(cell, field) : GetBase(cell, (ClassSymbol)member);

        private void Fill(Cell target, BoundStringLiteral text)
        {
            TypeSymbol element = ((ArrayTypeSymbol)target.Type.Type).ElementType.Type;
            ImmutableArray<int> units = Gimplifier.GetStringUnits(text.Value, Facts.SizeOf(element));
            for (int i = 0; i < target.Parts.Length; i++)
                target.Parts[i].Value = new Value(ConstantValue.FromInteger(i < units.Length ? Facts.Truncate(units[i], element) : 0));
        }

        private void CopyArray(Cell target, Cell source, FunctionSymbol? function)
        {
            if (source.Parts.Length != target.Parts.Length)
                throw new EvaluationException();
            for (int i = 0; i < target.Parts.Length; i++)
            {
                if (target.Parts[i].Type.Type is ArrayTypeSymbol)
                    CopyArray(target.Parts[i], source.Parts[i], function);
                else if (function is null)
                    CopyObject(target.Parts[i], source.Parts[i]);
                else
                    Run(function, Enter(function, target.Parts[i], [source.Parts[i]]));
            }
        }

        private static void CopyObject(Cell target, Cell source)
        {
            Activate(target);
            CopyParts(target, source);
        }

        private void Construct(Cell target, BoundConstruction construction)
        {
            FunctionSymbol constructor = construction.Constructor;
            if (construction.IsZeroedFirst)
                Zero(target);
            if (!constructor.IsTrivial)
                Run(constructor, Enter(constructor, target, BindArguments(constructor, construction.Arguments)));
            else if (constructor.SpecialMember != SpecialMember.DefaultConstructor)
                CopyObject(target, GetCell(EvaluatePlace(construction.Arguments[0])));
        }

        // Calls

        private object[] BindArguments(FunctionSymbol function, ImmutableArray<BoundExpression> arguments)
        {
            CheckCallable(function);
            if (arguments.Length != function.Parameters.Length)
                throw new EvaluationException();

            object[] values = new object[arguments.Length];
            for (int i = 0; i < values.Length; i++)
            {
                QualifiedType type = function.Parameters[i].Type;
                if (type.Type.IsReference)
                {
                    values[i] = EvaluatePlace(arguments[i]);
                    continue;
                }

                Cell cell = CreateCell(type);
                Initialize(cell, arguments[i]);
                values[i] = cell;
            }

            return values;
        }

        private static void CheckCallable(FunctionSymbol function)
        {
            if (!function.IsConstexpr && !function.IsConsteval && !function.IsImplicit && !function.IsDefaulted)
                throw new EvaluationException();
        }

        private Frame Enter(FunctionSymbol function, Cell? @this, object[] arguments)
        {
            // A definition can come with parameters of its own
            binder.FindBody(function);
            var frame = new Frame(function, @this, _frame);
            for (int i = 0; i < arguments.Length; i++)
            {
                frame.Locals.Add(function.Parameters[i], arguments[i]);
                if (!function.Parameters[i].Type.Type.IsReference && NeedsDestruction(function.Parameters[i].Type.Type))
                    frame.Objects.Add((Cell)arguments[i]);
            }

            return frame;
        }

        private void Run(FunctionSymbol function, Frame frame)
        {
            CheckCallable(function);
            if (frame.Depth > MaxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack() || binder.FindBody(function) is not BoundFunctionDefinition definition)
                throw new EvaluationException();

            Frame caller = _frame;
            _frame = frame;
            foreach (BoundMemberInitializer initializer in definition.Initializers)
            {
                Cell part = GetMember(frame.This!, initializer.Member);
                if (part.Parent is Cell owner && owner.IsUnion)
                    owner.ActivePart = part.Index;
                Initialize(part, initializer.Value);
                DestroyObjects(frame.Temporaries, 0);
            }

            Flow flow = Execute(definition.Body);
            if (flow != Flow.Return && !function.IsConstructor && !function.IsDestructor && !function.FunctionType.ReturnType.Type.IsVoid)
                throw new EvaluationException();
            DestroyObjects(frame.Objects, 0);
            _frame = caller;
        }

        /// <summary>Calls a function that returns an object into its place, or gives any other result</summary>
        private Value Call(BoundCall call, Cell? target)
        {
            Cell? receiver = call.Receiver is null ? null : GetCell(EvaluatePlace(call.Receiver));
            FunctionSymbol function = call.Function ?? Evaluate(call.Callee!).Target as FunctionSymbol ?? throw new EvaluationException();
            if (function.IsConstantEvaluatedTest)
                return new Value(ConstantValue.FromBool(true));
            CheckCallable(function);

            if (call.Callee?.Type.Type is MemberPointerTypeSymbol)
                receiver = GetMemberObject(receiver!, function);
            if (function.IsTrivial && function.SpecialMember is SpecialMember.CopyAssignment or SpecialMember.MoveAssignment)
            {
                CopyObject(receiver!, GetCell(EvaluatePlace(call.Arguments[0])));
                return AddressOf(receiver!);
            }

            object[] arguments = BindArguments(function, call.Arguments);
            if (call.IsVirtual || (call.Callee?.Type.Type is MemberPointerTypeSymbol && function.IsVirtual))
                (function, receiver) = FindOverrider(function, receiver!);
            if (function.IsDestructor)
            {
                Destroy(receiver!);
                return default;
            }

            Frame frame = Enter(function, function.HasThis ? receiver : null, arguments);
            frame.ResultCell = target;
            Run(function, frame);
            return frame.Result;
        }

        private static (FunctionSymbol Function, Cell Receiver) FindOverrider(FunctionSymbol function, Cell receiver)
        {
            Cell complete = receiver;
            while (IsBase(complete))
                complete = complete.Parent!;

            // The overrider is the one in the class closest to the complete object
            for (Cell current = receiver; ; current = current.Parent!)
            {
                foreach (FunctionSymbol candidate in ((ClassSymbol)current.Type.Type).VirtualFunctions)
                {
                    if (candidate.Overrides(function))
                        (function, receiver) = (candidate, current);
                }

                if (ReferenceEquals(current, complete))
                    return function.IsPureVirtual ? throw new EvaluationException() : (function, receiver);
            }
        }

        // Statements

        private Flow Execute(BoundStatement statement)
        {
            Step();
            if (_frame.Target is BoundStatement target && !ReferenceEquals(target, statement) && statement is not (BoundCompoundStatement or BoundCaseStatement or BoundDefaultStatement or BoundLabelStatement))
                return Flow.Next;

            switch (statement)
            {
                case BoundCompoundStatement compound:
                    return ExecuteScope(() =>
                    {
                        foreach (BoundStatement item in compound.Statements)
                        {
                            Flow flow = Execute(item);
                            if (flow != Flow.Next)
                                return flow;
                        }

                        return Flow.Next;
                    });

                case BoundCaseStatement @case:
                    ReachLabel(@case);
                    return Execute(@case.Statement);

                case BoundDefaultStatement @default:
                    ReachLabel(@default);
                    return Execute(@default.Statement);

                case BoundLabelStatement label:
                    return Execute(label.Statement);

                case BoundEmptyStatement:
                    return Flow.Next;

                case BoundDeclarationStatement declarations:
                    foreach (BoundVariableDeclaration declaration in declarations.Declarations)
                        Declare(declaration);
                    return Flow.Next;

                case BoundExpressionStatement expression:
                    int start = _frame.Temporaries.Count;
                    EvaluateEffect(expression.Expression);
                    DestroyObjects(_frame.Temporaries, start);
                    return Flow.Next;

                case BoundIfStatement @if:
                    return ExecuteScope(() =>
                    {
                        if (@if.Initializer is not null)
                            Execute(@if.Initializer);
                        if (EvaluateCondition(@if.Condition))
                            return ExecuteScope(() => Execute(@if.ThenStatement));
                        return @if.ElseStatement is null ? Flow.Next : ExecuteScope(() => Execute(@if.ElseStatement));
                    });

                case BoundSwitchStatement @switch:
                    return ExecuteScope(() => ExecuteSwitch(@switch));

                case BoundWhileStatement @while:
                    return ExecuteLoop(@while.Condition, null, [], @while.Body);

                case BoundForStatement @for:
                    return ExecuteScope(() =>
                    {
                        if (@for.Initializer is not null)
                            Execute(@for.Initializer);
                        return ExecuteLoop(@for.Condition, @for.Increment, [], @for.Body);
                    });

                case BoundRangeForStatement range:
                    return ExecuteScope(() =>
                    {
                        if (range.Initializer is not null)
                            Execute(range.Initializer);
                        Declare(range.Range);
                        Declare(range.Begin);
                        Declare(range.End);
                        return ExecuteLoop(new BoundCondition(range.Syntax, null, range.Condition), range.Increment, range.Variables, range.Body);
                    });

                case BoundDoStatement @do:
                    do
                    {
                        Flow flow = ExecuteScope(() => Execute(@do.Body));
                        if (flow == Flow.Break)
                            break;
                        if (flow == Flow.Return)
                            return flow;
                    }
                    while (EvaluateFull(@do.Condition));
                    return Flow.Next;

                case BoundTryStatement @try:
                    return Execute(@try.Block);

                case BoundBreakStatement:
                    return Flow.Break;

                case BoundContinueStatement:
                    return Flow.Continue;

                case BoundReturnStatement @return:
                    Return(@return.Expression);
                    return Flow.Return;

                default:
                    throw new EvaluationException();
            }
        }

        private void ReachLabel(BoundStatement statement)
        {
            if (ReferenceEquals(_frame.Target, statement))
                _frame.Target = null;
        }

        private void Return(BoundExpression? expression)
        {
            int start = _frame.Temporaries.Count;
            if (expression is null)
                return;
            if (_frame.ResultCell is Cell target)
                Initialize(target, expression);
            else if (expression.Type.Type.IsVoid)
                EvaluateEffect(expression);
            else if (_frame.Function!.FunctionType.ReturnType.Type.IsReference)
                _frame.Result = AddressOf(EvaluatePlace(expression));
            else if (expression.Type.Type is ClassSymbol)
                EvaluateEffect(expression);
            else
                _frame.Result = Evaluate(expression);
            DestroyObjects(_frame.Temporaries, start);
        }

        private Flow ExecuteScope(Func<Flow> execute)
        {
            List<Cell> objects = _frame.Objects;
            _frame.Objects = [];
            Flow flow = execute();
            DestroyObjects(_frame.Objects, 0);
            _frame.Objects = objects;
            return flow;
        }

        private Flow ExecuteLoop(BoundCondition? condition, BoundExpression? increment, ImmutableArray<BoundVariableDeclaration> variables, BoundStatement body)
        {
            bool isDone = false;
            while (true)
            {
                Step();
                Flow flow = ExecuteScope(() =>
                {
                    if (condition is not null && !EvaluateCondition(condition))
                    {
                        isDone = true;
                        return Flow.Next;
                    }

                    Flow flow = ExecuteScope(() =>
                    {
                        foreach (BoundVariableDeclaration variable in variables)
                            Declare(variable);
                        return Execute(body);
                    });
                    if (flow is Flow.Next or Flow.Continue && increment is not null)
                    {
                        int start = _frame.Temporaries.Count;
                        EvaluateEffect(increment);
                        DestroyObjects(_frame.Temporaries, start);
                    }

                    return flow;
                });
                if (flow == Flow.Return)
                    return flow;
                if (isDone || flow == Flow.Break)
                    return Flow.Next;
            }
        }

        private Flow ExecuteSwitch(BoundSwitchStatement statement)
        {
            if (statement.Initializer is not null)
                Execute(statement.Initializer);
            if (statement.Condition.Declaration is not null)
                Declare(statement.Condition.Declaration);

            Int128 value = Evaluate(statement.Condition.Expression).Number.Integer;
            BoundStatement? target = null, @default = null;
            Find(statement.Body);
            target ??= @default;
            if (target is null)
                return Flow.Next;

            _frame.Target = target;
            Flow flow = Execute(statement.Body);
            if (_frame.Target is not null)
                throw new EvaluationException();
            return flow == Flow.Break ? Flow.Next : flow;

            void Find(BoundStatement current)
            {
                switch (current)
                {
                    case BoundCompoundStatement compound:
                        foreach (BoundStatement item in compound.Statements)
                            Find(item);
                        break;

                    case BoundCaseStatement @case:
                        if (value >= @case.LowerBound && value <= @case.UpperBound)
                            target = @case;
                        Find(@case.Statement);
                        break;

                    case BoundDefaultStatement other:
                        @default = other;
                        Find(other.Statement);
                        break;

                    case BoundLabelStatement label:
                        Find(label.Statement);
                        break;

                    // A label inside of another statement is out of reach here
                    case BoundIfStatement or BoundWhileStatement or BoundDoStatement or BoundForStatement or BoundRangeForStatement:
                        if (Gimplifier.GetChildren(current).Any(ContainsLabel))
                            throw new EvaluationException();
                        break;
                }
            }

            static bool ContainsLabel(BoundStatement current)
                => current is BoundCaseStatement or BoundDefaultStatement || (current is not BoundSwitchStatement && Gimplifier.GetChildren(current).Any(ContainsLabel));
        }

        private void Declare(BoundVariableDeclaration declaration)
        {
            VariableSymbol variable = declaration.Variable;
            if (!variable.IsAutomatic)
            {
                if (variable.ConstantObject is null && variable.ConstantValue is null)
                    throw new EvaluationException();
                return;
            }

            int start = _frame.Temporaries.Count;
            if (variable.Type.Type.IsReference)
            {
                _frame.Locals[variable] = EvaluatePlace(declaration.Initializer!);
            }
            else
            {
                Cell cell = CreateCell(variable.Type);
                _frame.Locals[variable] = cell;
                if (declaration.Initializer is not null)
                    Initialize(cell, declaration.Initializer);
                if (NeedsDestruction(variable.Type.Type))
                    _frame.Objects.Add(cell);
            }

            DestroyObjects(_frame.Temporaries, start);
        }

        private bool EvaluateCondition(BoundCondition condition)
        {
            if (condition.Declaration is not null)
                Declare(condition.Declaration);
            return EvaluateFull(condition.Expression);
        }

        private bool EvaluateFull(BoundExpression condition)
        {
            int start = _frame.Temporaries.Count;
            bool result = !Evaluate(condition).Number.IsZero;
            DestroyObjects(_frame.Temporaries, start);
            return result;
        }

        private void Step()
        {
            binder._cancellationToken.ThrowIfCancellationRequested();
            if (++_steps > MaxSteps)
                throw new EvaluationException();
        }

        // Expressions

        private void EvaluateEffect(BoundExpression expression)
        {
            switch (expression)
            {
                case BoundConversion conversion when conversion.Conversion == ConversionKind.ToVoid:
                    EvaluateEffect(conversion.Operand);
                    break;

                case BoundCall call when !call.IsGLValue && call.Type.Type.IsVoid:
                    Call(call, null);
                    break;

                case BoundDeleteExpression delete:
                    Delete(delete);
                    break;

                case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                    EvaluateEffect(comma.Left);
                    EvaluateEffect(comma.Right);
                    break;

                case BoundConditionalExpression conditional:
                    EvaluateEffect(Evaluate(conditional.Condition).Number.IsZero ? conditional.WhenFalse : conditional.WhenTrue);
                    break;

                case BoundExpression place when place.IsGLValue:
                    EvaluatePlace(place);
                    break;

                case BoundExpression value when value.Type.Type is ClassSymbol or ArrayTypeSymbol:
                    MakeTemporary(value, null);
                    break;

                default:
                    Evaluate(expression);
                    break;
            }
        }

        private Cell MakeTemporary(BoundExpression value, VariableSymbol? owner)
        {
            Cell cell = CreateCell(value.Type);
            Initialize(cell, value);
            if (NeedsDestruction(value.Type.Type))
                (owner is null ? _frame.Temporaries : _frame.Objects).Add(cell);
            return cell;
        }

        /// <summary>Evaluates a scalar</summary>
        private Value Evaluate(BoundExpression expression)
        {
            Step();
            if (expression.ConstantValue is ConstantValue known)
                return new Value(known);
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new EvaluationException();

            switch (expression)
            {
                case BoundThis when _frame.This is Cell current:
                    return AddressOf(current);

                case BoundZeroInitialization:
                    return GetZero(expression.Type.Type);

                case BoundMemberPointer constant:
                    return new Value(default, constant.Member);

                case BoundUnaryExpression unary when unary.Operator == UnaryOperatorKind.AddressOf:
                    return AddressOf(EvaluatePlace(unary.Operand));

                case BoundUnaryExpression unary when unary.Operator != UnaryOperatorKind.Dereference:
                    return Fold(binder.FoldUnary(unary.Operator, GetNumber(Evaluate(unary.Operand)), unary.Operand.Type.Type));

                case BoundIncrementExpression increment when increment.IsPostfix:
                    Cell counter = GetCell(EvaluatePlace(increment.Operand));
                    Value previous = Read(counter);
                    Write(counter, Advance(previous, increment));
                    return previous;

                case BoundBinaryExpression binary:
                    return EvaluateBinary(binary);

                case BoundConditionalExpression conditional:
                    return Evaluate(Evaluate(conditional.Condition).Number.IsZero ? conditional.WhenFalse : conditional.WhenTrue);

                case BoundConversion conversion:
                    return EvaluateConversion(conversion);

                case BoundDynamicCast cast:
                    Value pointer = Evaluate(cast.Operand);
                    if (pointer.Target is null)
                        return pointer;
                    return CastDynamically(GetCell(Dereference(pointer, null)), ((PointerTypeSymbol)cast.Type.Type).PointeeType.Type) is Cell found ? AddressOf(found) : GetZero(cast.Type.Type);

                case BoundCall call:
                    return Call(call, null);

                case BoundDefaultArgument argument when argument.Value is not null:
                    return Evaluate(argument.Value);

                case BoundDefaultMemberInitializer initializer when initializer.Value is not null:
                    return Evaluate(initializer.Value);

                case BoundNewExpression allocation:
                    return Allocate(allocation);

                default:
                    throw new EvaluationException();
            }
        }

        private static Value Fold(ConstantValue? value) => new(value ?? throw new EvaluationException());

        private static ConstantValue GetNumber(in Value value) => value.Target is null ? value.Number : throw new EvaluationException();

        private Value Advance(in Value value, BoundIncrementExpression increment)
        {
            TypeSymbol type = increment.Operand.Type.Type;
            if (type is PointerTypeSymbol)
                return MovePointer(value, increment.IsDecrement ? -1 : 1);

            ConstantValue number = GetNumber(value);
            TypeSymbol promoted = number.IsFloating ? type : Facts.Promote(type);
            ConstantValue one = number.IsFloating ? ConstantValue.FromFloating(1) : ConstantValue.FromInteger(1);
            Value sum = Fold(binder.FoldBinary(increment.IsDecrement ? BinaryOperatorKind.Subtract : BinaryOperatorKind.Add, number, promoted, one, promoted));
            return Fold(binder.FoldConversion(sum.Number, promoted, type));
        }

        private static Value MovePointer(in Value pointer, long distance)
        {
            if (distance == 0)
                return pointer;
            if (pointer.Target is not Cell cell)
                throw new EvaluationException();

            long index = pointer.Index + distance;
            return index >= 0 && index <= (pointer.IsElement ? cell.Parts.Length : 1) ? pointer with { Index = index } : throw new EvaluationException();
        }

        private Value EvaluateBinary(BoundBinaryExpression binary)
        {
            switch (binary.Operator)
            {
                case BinaryOperatorKind.Comma:
                    EvaluateEffect(binary.Left);
                    return Evaluate(binary.Right);

                case BinaryOperatorKind.LogicalAnd:
                    return new Value(ConstantValue.FromBool(!Evaluate(binary.Left).Number.IsZero && !Evaluate(binary.Right).Number.IsZero));

                case BinaryOperatorKind.LogicalOr:
                    return new Value(ConstantValue.FromBool(!Evaluate(binary.Left).Number.IsZero || !Evaluate(binary.Right).Number.IsZero));
            }

            return Compute(binary.Operator, Evaluate(binary.Left), binary.Left.Type.Type, Evaluate(binary.Right), binary.Right.Type.Type);
        }

        private Value Compute(BinaryOperatorKind @operator, in Value left, TypeSymbol leftType, in Value right, TypeSymbol rightType)
        {
            switch (@operator)
            {
                case BinaryOperatorKind.PointerAdd:
                    return MovePointer(left, checked((long)GetNumber(right).Integer));

                case BinaryOperatorKind.PointerSubtract:
                    return MovePointer(left, -checked((long)GetNumber(right).Integer));

                case BinaryOperatorKind.PointerDifference:
                    return IsSameObject(left, right) ? new Value(ConstantValue.FromInteger(left.Index - right.Index)) : throw new EvaluationException();
            }

            if (left.Target is null && right.Target is null)
                return Fold(binder.FoldBinary(@operator, left.Number, leftType, right.Number, rightType));

            // Members of one union have the same address, which is not decided here
            if (left.Target is FieldSymbol first && right.Target is FieldSymbol second && !ReferenceEquals(first, second) && ReferenceEquals(first.ContainingClass, second.ContainingClass) && first.ContainingClass!.IsUnion)
                throw new EvaluationException();

            bool isSame = IsSameObject(left, right);
            if (@operator is BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual)
                return new Value(ConstantValue.FromBool((isSame && left.Index == right.Index) == (@operator == BinaryOperatorKind.Equal)));
            if (!isSame)
                throw new EvaluationException();
            return new Value(ConstantValue.FromBool(@operator switch
            {
                BinaryOperatorKind.Less => left.Index < right.Index,
                BinaryOperatorKind.LessOrEqual => left.Index <= right.Index,
                BinaryOperatorKind.Greater => left.Index > right.Index,
                BinaryOperatorKind.GreaterOrEqual => left.Index >= right.Index,
                _ => throw new EvaluationException(),
            }));
        }

        private static bool IsSameObject(in Value left, in Value right) => ReferenceEquals(left.Target, right.Target) && left.IsElement == right.IsElement;

        private Value EvaluateConversion(BoundConversion conversion)
        {
            BoundExpression operand = conversion.Operand;
            switch (conversion.Conversion)
            {
                case ConversionKind.LValueToRValue:
                    Cell cell = GetCell(EvaluatePlace(operand));
                    return ReferenceEquals(cell.Type.Type, operand.Type.Type) ? Read(cell) : throw new EvaluationException();

                case ConversionKind.ArrayToPointer:
                    Cell array = operand.IsGLValue ? GetCell(EvaluatePlace(operand)) : MakeTemporary(operand, null);
                    return new Value(default, array, 0, IsElement: true);

                case ConversionKind.FunctionToPointer:
                    return AddressOf(EvaluatePlace(operand));

                case ConversionKind.Integer or ConversionKind.Floating or ConversionKind.IntegerToFloating or ConversionKind.FloatingToInteger:
                    return Fold(binder.FoldConversion(GetNumber(Evaluate(operand)), operand.Type.Type, conversion.Type.Type));

                case ConversionKind.ToBool:
                    Value tested = Evaluate(operand);
                    return new Value(ConstantValue.FromBool(tested.Target is not null || !tested.Number.IsZero));

                case ConversionKind.NullToPointer:
                    EvaluateEffect(operand);
                    return GetZero(conversion.Type.Type);

                case ConversionKind.Reinterpret when operand.Type.Type is MemberPointerTypeSymbol member && conversion.Type.Type is MemberPointerTypeSymbol other && !ReferenceEquals(member.ClassType, other.ClassType):
                    throw new EvaluationException();

                case ConversionKind.Reinterpret or ConversionKind.MemberToDerived or ConversionKind.MemberToBase:
                    return Evaluate(operand);

                case ConversionKind.DerivedToBase or ConversionKind.BaseToDerived:
                    Value pointer = Evaluate(operand);
                    if (pointer.Target is null)
                        return pointer;
                    Cell source = GetCell(Dereference(pointer, null));
                    TypeSymbol target = ((PointerTypeSymbol)conversion.Type.Type).PointeeType.Type;
                    return AddressOf(conversion.Conversion == ConversionKind.DerivedToBase ? GetBase(source, target) : GetDerived(source, target));

                default:
                    throw new EvaluationException();
            }
        }

        /// <summary>Finds the object or function a glvalue refers to</summary>
        private object EvaluatePlace(BoundExpression expression)
        {
            Step();
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new EvaluationException();

            switch (expression)
            {
                case BoundSymbolExpression name when name.Symbol is FunctionSymbol function:
                    return function;

                case BoundSymbolExpression name:
                    return GetVariable(name.Symbol);

                case BoundStringLiteral text:
                    if (!_literals.TryGetValue(text, out Cell? literal))
                    {
                        literal = CreateCell(text.Type, origin: text);
                        Fill(literal, text);
                        literal.IsFrozen = true;
                        _literals.Add(text, literal);
                    }

                    return literal;

                case BoundUnaryExpression unary when unary.Operator == UnaryOperatorKind.Dereference:
                    return Dereference(Evaluate(unary.Operand), unary.Type.Type);

                case BoundFieldAccess access:
                    Cell part = GetField(GetCell(EvaluatePlace(access.Receiver)), access.Field);
                    return access.Field.Type.Type.IsReference ? Dereference(Read(part), null) : part;

                case BoundMemberPointerAccess access:
                    Cell whole = GetCell(EvaluatePlace(access.Receiver));
                    return Evaluate(access.Pointer).Target is FieldSymbol member ? GetField(GetMemberObject(whole, member), member) : throw new EvaluationException();

                case BoundTemporary temporary:
                    return MakeTemporary(temporary.Value, temporary.ExtendingVariable);

                case BoundAssignmentExpression assignment:
                    return Assign(assignment);

                case BoundIncrementExpression increment when !increment.IsPostfix:
                    Cell counter = GetCell(EvaluatePlace(increment.Operand));
                    Write(counter, Advance(Read(counter), increment));
                    return counter;

                case BoundConditionalExpression conditional:
                    return EvaluatePlace(Evaluate(conditional.Condition).Number.IsZero ? conditional.WhenFalse : conditional.WhenTrue);

                case BoundBinaryExpression comma when comma.Operator == BinaryOperatorKind.Comma:
                    EvaluateEffect(comma.Left);
                    return EvaluatePlace(comma.Right);

                case BoundCall call when call.IsGLValue:
                    return Dereference(Call(call, null), null);

                case BoundDynamicCast cast:
                    return CastDynamically(GetCell(EvaluatePlace(cast.Operand)), cast.Type.Type) ?? throw new EvaluationException();

                case BoundConversion conversion when conversion.IsGLValue:
                    object place = EvaluatePlace(conversion.Operand);
                    return conversion.Conversion switch
                    {
                        ConversionKind.DerivedToBase => GetBase(GetCell(place), conversion.Type.Type),
                        ConversionKind.BaseToDerived => GetDerived(GetCell(place), conversion.Type.Type),
                        ConversionKind.Reinterpret when place is FunctionSymbol || ReferenceEquals(conversion.Operand.Type.Type, conversion.Type.Type) => place,
                        _ => throw new EvaluationException(),
                    };

                case BoundDefaultArgument argument when argument.Value is not null:
                    return EvaluatePlace(argument.Value);

                case BoundDefaultMemberInitializer initializer when initializer.Value is not null:
                    return EvaluatePlace(initializer.Value);

                case BoundExpression value when !value.IsGLValue:
                    return MakeTemporary(value, null);

                default:
                    throw new EvaluationException();
            }
        }

        private Cell Assign(BoundAssignmentExpression assignment)
        {
            if (assignment.Left.Type.Type is ClassSymbol or ArrayTypeSymbol)
            {
                Cell copied = GetCell(EvaluatePlace(assignment.Left));
                if (assignment.Right is BoundArrayCopy copy)
                    CopyArray(copied, GetCell(EvaluatePlace(copy.Source)), copy.ElementFunction);
                else
                    CopyObject(copied, assignment.Right.IsGLValue ? GetCell(EvaluatePlace(assignment.Right)) : MakeTemporary(assignment.Right, null));
                return copied;
            }

            // The right side comes first
            Value value = Evaluate(assignment.Right);
            Cell target = GetCell(EvaluatePlace(assignment.Left));
            if (assignment.Operator is BinaryOperatorKind @operator)
            {
                TypeSymbol type = assignment.Left.Type.Type, computed = assignment.ComputationType?.Type ?? type;
                Value current = Read(target);
                if (current.Target is null && type is not PointerTypeSymbol)
                    current = Fold(binder.FoldConversion(current.Number, type, computed));
                value = Compute(@operator, current, computed, value, assignment.Right.Type.Type);
                if (value.Target is null && type is not PointerTypeSymbol)
                    value = Fold(type.IsBool ? ConstantValue.FromBool(!value.Number.IsZero) : binder.FoldConversion(value.Number, computed, type));
            }

            Write(target, value);
            return target;
        }

        // Memory that is allocated during the evaluation cannot be used after it

        private Value Allocate(BoundNewExpression allocation)
        {
            bool isPlacement = allocation.PlacementArguments is [BoundExpression place] && place.Type.Type is PointerTypeSymbol;
            if (isPlacement ? allocation.Count is not null : !allocation.Allocator.IsImplicit || !allocation.PlacementArguments.IsEmpty)
                throw new EvaluationException();

            if (isPlacement)
            {
                Value address = Evaluate(allocation.PlacementArguments[0]);
                Cell existing = GetCell(Dereference(address, allocation.AllocatedType.Type));
                Activate(existing);
                if (allocation.Initializer is not null)
                    Initialize(existing, allocation.Initializer);
                return address;
            }

            QualifiedType type = allocation.AllocatedType;
            if (allocation.Count is not null)
            {
                Int128 count = GetNumber(Evaluate(allocation.Count)).Integer;
                if (count < 0 || count > MaxCells)
                    throw new EvaluationException();
                type = binder._types.ArrayOf(type, (long)count);
            }

            Cell cell = CreateCell(type);
            if (allocation.Initializer is BoundExpression initializer)
            {
                if (allocation.Count is null || initializer.Type.Type is ArrayTypeSymbol)
                {
                    Initialize(cell, initializer);
                }
                else
                {
                    foreach (Cell element in cell.Parts)
                        Initialize(element, initializer);
                }
            }

            return allocation.Count is null ? new Value(default, cell) : new Value(default, cell, 0, IsElement: true);
        }

        private void Delete(BoundDeleteExpression expression)
        {
            Value pointer = Evaluate(expression.Operand);
            if (pointer.Target is null)
                return;
            if (pointer.Target is not Cell cell || pointer.Index != 0 || pointer.IsElement != expression.IsArray || !expression.Deallocator.IsImplicit)
                throw new EvaluationException();
            while (expression.Destructor?.IsVirtual == true && IsBase(cell))
                cell = cell.Parent!;
            if (cell.IsFrozen || cell.Parent is not null)
                throw new EvaluationException();

            Destroy(cell);
            Clear(cell);

            static void Clear(Cell cell)
            {
                cell.Value = null;
                foreach (Cell part in cell.Parts)
                    Clear(part);
            }
        }

        // Results

        /// <summary>Makes an initializer without any calls from the value of an object, or gives null when it refers to something that is gone at run time</summary>
        public BoundExpression? MakeInitializer(Cell cell, QualifiedType type)
        {
            switch (type.Type)
            {
                case ClassSymbol or ArrayTypeSymbol:
                    var elements = ImmutableArray.CreateBuilder<BoundAggregateElement>(cell.Parts.Length);
                    var @class = type.Type as ClassSymbol;
                    foreach (Cell part in cell.Parts)
                    {
                        if (cell.IsUnion && part.Index != cell.ActivePart)
                            continue;

                        Symbol? member = @class is null ? null : part.Index < @class.Bases.Length ? @class.Bases[part.Index].Type : @class.Fields[part.Index - @class.Bases.Length];
                        if (member is FieldSymbol field && field.IsUnnamedBitField)
                            continue;
                        if (MakeInitializer(part, part.Type) is not BoundExpression value)
                            return null;
                        elements.Add(new BoundAggregateElement(member, @class is null ? part.Index : 0, value));
                    }

                    return new BoundAggregate(null, type, elements.ToImmutable());

                case ReferenceTypeSymbol:
                    return cell.Value is Value reference ? MakePlace(Dereference(reference, null)) : null;
            }

            if (cell.Value is not Value scalar)
                return null;
            if (scalar.Target is null)
                return new BoundLiteral(null, type.Unqualified, scalar.Number);
            if (type.Type is MemberPointerTypeSymbol pointer)
                return scalar.Target is TypedSymbol member && IsRelated((ClassSymbol)pointer.ClassType, GetMemberClass(member)) ? new BoundMemberPointer(null, member, type.Unqualified) : null;
            if (scalar.Target is Cell array && scalar.IsElement)
            {
                if (MakePlace(array) is not BoundExpression place)
                    return null;
                QualifiedType elementPointer = binder._types.PointerTo(((ArrayTypeSymbol)array.Type.Type).ElementType);
                return Convert(new BoundBinaryExpression(
                    null,
                    BinaryOperatorKind.PointerAdd,
                    new BoundConversion(null, ConversionKind.ArrayToPointer, place, elementPointer),
                    new BoundLiteral(null, Facts.DifferenceType, ConstantValue.FromInteger(scalar.Index)),
                    elementPointer));
            }

            return scalar.Index == 0 && MakePlace(scalar.Target) is BoundExpression target
                ? Convert(target.Type.Type.IsFunction
                    ? new BoundConversion(null, ConversionKind.FunctionToPointer, target, binder._types.PointerTo(target.Type))
                    : new BoundUnaryExpression(null, UnaryOperatorKind.AddressOf, target, binder._types.PointerTo(target.Type)))
                : null;

            BoundExpression Convert(BoundExpression pointer) => pointer.Type == type.Unqualified ? pointer : new BoundConversion(null, ConversionKind.Reinterpret, pointer, type.Unqualified);
        }

        private BoundExpression? MakePlace(object place)
        {
            if (place is FunctionSymbol function)
                return new BoundSymbolExpression(null, function, function.Type, ValueCategory.LValue);

            var cell = (Cell)place;
            if (cell.Origin is not null)
                return cell.Origin;
            if (cell.Parent is not Cell parent || MakePlace(parent) is not BoundExpression whole)
                return null;

            if (parent.Type.Type is not ClassSymbol @class)
            {
                QualifiedType pointer = binder._types.PointerTo(cell.Type);
                var address = new BoundBinaryExpression(
                    null,
                    BinaryOperatorKind.PointerAdd,
                    new BoundConversion(null, ConversionKind.ArrayToPointer, whole, pointer),
                    new BoundLiteral(null, Facts.DifferenceType, ConstantValue.FromInteger(cell.Index)),
                    pointer);
                return new BoundUnaryExpression(null, UnaryOperatorKind.Dereference, address, cell.Type, ValueCategory.LValue);
            }

            return cell.Index < @class.Bases.Length
                ? new BoundConversion(null, ConversionKind.DerivedToBase, whole, cell.Type, ValueCategory.LValue)
                : new BoundFieldAccess(null, whole, @class.Fields[cell.Index - @class.Bases.Length], cell.Type, ValueCategory.LValue);
        }
    }

    /// <summary>Gets the definition of a function, bound now if it waited for a use</summary>
    private BoundFunctionDefinition? FindBody(FunctionSymbol function)
    {
        DefinePending(function);
        if (!_bodies.ContainsKey(function) && !function.IsDeleted && function.SpecialMember != SpecialMember.None && (function.IsImplicit || function.IsDefaulted))
            DefineSpecialMember(function);
        return _bodies.GetValueOrDefault(function);
    }
}
