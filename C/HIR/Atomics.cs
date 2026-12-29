using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;

namespace Cnidaria.C;

/// <summary>The orders of C, numbered as in <c>memory_order</c></summary>
public enum MemoryOrder : byte
{
    Relaxed,
    Consume,
    Acquire,
    Release,
    AcquireRelease,
    SequentiallyConsistent,
}

public enum AtomicOperation : byte
{
    Load,
    Store,
    Exchange,
    CompareExchange,
    Add,
    Subtract,
    And,
    Or,
    Xor,
    TestAndSet,
    Clear,
    ThreadFence,
    SignalFence,
    IsLockFree,
}

/// <summary>What the optimizer has to know about the calls that <see cref="AtomicEmitter"/> makes to intrinsics</summary>
internal static class AtomicIntrinsics
{
    public static AtomicOperation GetOperation(RuntimeIntrinsicKind kind)
        => kind switch
        {
            RuntimeIntrinsicKind.AtomicLoad => AtomicOperation.Load,
            RuntimeIntrinsicKind.AtomicStore => AtomicOperation.Store,
            RuntimeIntrinsicKind.AtomicExchange => AtomicOperation.Exchange,
            RuntimeIntrinsicKind.AtomicCompareExchange => AtomicOperation.CompareExchange,
            RuntimeIntrinsicKind.AtomicAdd => AtomicOperation.Add,
            RuntimeIntrinsicKind.AtomicAnd => AtomicOperation.And,
            RuntimeIntrinsicKind.AtomicOr => AtomicOperation.Or,
            RuntimeIntrinsicKind.AtomicXor => AtomicOperation.Xor,
            RuntimeIntrinsicKind.AtomicThreadFence => AtomicOperation.ThreadFence,
            RuntimeIntrinsicKind.AtomicSignalFence => AtomicOperation.SignalFence,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    public static bool TryGetKind(GimpleStatement statement, out RuntimeIntrinsicKind kind)
    {
        kind = statement is GimpleCallStatement call && call.Function is GimpleSymbolValue callee && callee.Symbol is FunctionSymbol function
            ? function.IntrinsicKind
            : RuntimeIntrinsicKind.None;
        return kind >= RuntimeIntrinsicKind.AtomicLoad;
    }

    public static MemoryOrder GetOrder(GimpleCallStatement call)
        => call.Arguments[^1] is GimpleConstantValue constant && constant.Value is int order ? (MemoryOrder)order : MemoryOrder.SequentiallyConsistent;

    /// <summary>Tells whether the call lets every other access pass, so that it only reads its object</summary>
    public static bool IsRelaxedLoad(GimpleStatement statement)
        => TryGetKind(statement, out RuntimeIntrinsicKind kind) && kind == RuntimeIntrinsicKind.AtomicLoad && GetOrder((GimpleCallStatement)statement) == MemoryOrder.Relaxed;

    /// <summary>Tells whether later reads may still use what was read before, except for the object that the call changes</summary>
    // Whatever only releases keeps earlier accesses in front of it, and nothing in the optimizer moves an access down
    public static bool OnlyWritesItsObject(GimpleStatement statement)
        => TryGetKind(statement, out RuntimeIntrinsicKind kind) && kind switch
        {
            RuntimeIntrinsicKind.AtomicStore => true,
            RuntimeIntrinsicKind.AtomicLoad or RuntimeIntrinsicKind.AtomicThreadFence or RuntimeIntrinsicKind.AtomicSignalFence => false,
            _ => GetOrder((GimpleCallStatement)statement) is MemoryOrder.Relaxed or MemoryOrder.Release,
        };
}

/// <summary>Emits accesses that other threads see as one step</summary>
/// <remarks>
/// Values have the integer type of their size. What the target does in a few instructions is an intrinsic, anything else goes to
/// the functions of libatomic, and a target that runs one thread at a time only needs plain accesses
/// </remarks>
internal sealed class AtomicEmitter(TargetInfo target, Func<QualifiedType, GimpleTemporaryValue> createTemporary, Action<GimpleStatement> emit)
{
    private static readonly TypeCatalog Types = TypeCatalog.Instance;
    private static readonly QualifiedType IntType = Types.Builtin(BuiltinTypeKind.Int);
    private static readonly QualifiedType VoidType = Types.Builtin(BuiltinTypeKind.Void);

    private readonly Dictionary<string, FunctionSymbol> _functions = new(StringComparer.Ordinal);
    private readonly bool _isSingleThreaded = !target.IsX86 && !target.IsArm && !HasAtomicInstructions(target);

    // A compare-exchange is enough to build the others, while Zaamo alone has none
    private static bool HasAtomicInstructions(TargetInfo target)
        => target.IsRiscV && (target.ArchitectureFeatures & (TargetArchitectureFeatures.RiscVA | TargetArchitectureFeatures.RiscVZalrsc | TargetArchitectureFeatures.RiscVZacas)) != 0;

    /// <summary>Gets the type that holds the bits of an object, or null when only a lock makes accesses to that size atomic</summary>
    // The narrow ones are unsigned and the others signed, since that is how the instructions of every target extend what they load
    public static QualifiedType? GetValueType(int size)
        => size switch
        {
            1 => Types.Builtin(BuiltinTypeKind.UnsignedChar),
            2 => Types.Builtin(BuiltinTypeKind.UnsignedShort),
            4 => IntType,
            8 => Types.Builtin(BuiltinTypeKind.LongLong),
            _ => null,
        };

    /// <summary>Gets the type of the address that the operations take</summary>
    public static QualifiedType GetAddressType(QualifiedType valueType)
        => new QualifiedType(Types.PointerTo(new QualifiedType(valueType.Type, TypeQualifiers.Volatile)));

    public static GimpleTreeCode GetTreeCode(AtomicOperation operation)
        => operation switch
        {
            AtomicOperation.Subtract => GimpleTreeCode.MinusExpr,
            AtomicOperation.And => GimpleTreeCode.BitAndExpr,
            AtomicOperation.Or => GimpleTreeCode.BitIorExpr,
            AtomicOperation.Xor => GimpleTreeCode.BitXorExpr,
            _ => GimpleTreeCode.PlusExpr,
        };

    public static bool IsLockFree(TargetInfo target, long size)
        => size is > 0 and <= 8 && BitOperations.IsPow2(size) && (size <= target.PointerSize || !target.IsRiscV);

    public GimpleValue Load(GimpleValue address, QualifiedType type, MemoryOrder order)
    {
        if (!_isSingleThreaded)
            return Call(RuntimeIntrinsicKind.AtomicLoad, "__atomic_load", type, type, address, CreateOrder(order))!;

        GimpleTemporaryValue result = createTemporary(type);
        emit(GimpleAssignStatement.Single(result, Access(address, type)));
        return result;
    }

    public void Store(GimpleValue address, GimpleValue value, MemoryOrder order)
    {
        if (_isSingleThreaded)
            emit(GimpleAssignStatement.Single(Access(address, value.Type), value));
        else
            Call(RuntimeIntrinsicKind.AtomicStore, "__atomic_store", value.Type, VoidType, address, value, CreateOrder(order));
    }

    /// <summary>Changes an object and gets the value from before</summary>
    /// <param name="operation">An exchange, an addition or a bitwise operation</param>
    public GimpleValue Modify(AtomicOperation operation, GimpleValue address, GimpleValue value, MemoryOrder order)
    {
        if (_isSingleThreaded)
            return ModifyPlainly(operation, address, value);

        (RuntimeIntrinsicKind kind, string name) = operation switch
        {
            AtomicOperation.Exchange => (RuntimeIntrinsicKind.AtomicExchange, "__atomic_exchange"),
            AtomicOperation.And => (RuntimeIntrinsicKind.AtomicAnd, "__atomic_fetch_and"),
            AtomicOperation.Or => (RuntimeIntrinsicKind.AtomicOr, "__atomic_fetch_or"),
            AtomicOperation.Xor => (RuntimeIntrinsicKind.AtomicXor, "__atomic_fetch_xor"),
            _ => (RuntimeIntrinsicKind.AtomicAdd, "__atomic_fetch_add"),
        };
        return Call(kind, name, value.Type, value.Type, address, value, CreateOrder(order))!;
    }

    /// <summary>Stores a value if the object has the expected one, and gets the value from before</summary>
    public GimpleValue CompareExchange(GimpleValue address, GimpleValue expected, GimpleValue desired, MemoryOrder order)
    {
        QualifiedType type = desired.Type;
        if (!_isSingleThreaded)
            return Call(RuntimeIntrinsicKind.AtomicCompareExchange, "__sync_val_compare_and_swap", type, type, address, expected, desired, CreateOrder(order))!;

        // The emitter has no way to branch, so a mask of all ones or zeros picks the value to store
        GimpleTemporaryValue previous = createTemporary(type);
        emit(GimpleAssignStatement.Single(previous, Access(address, type)));
        GimpleValue mask = Compute(IntType, GimpleTreeCode.NegateExpr, Compute(IntType, GimpleTreeCode.EqExpr, previous, expected));
        if (target.SizeOf(type) != target.SizeOf(IntType))
            mask = Compute(type, GimpleOperators.ConversionCode(IntType, type), mask);
        GimpleValue change = Compute(type, GimpleTreeCode.BitAndExpr, Compute(type, GimpleTreeCode.BitXorExpr, previous, desired), mask);
        emit(GimpleAssignStatement.Single(Access(address, type), Compute(type, GimpleTreeCode.BitXorExpr, previous, change)));
        return previous;
    }

    /// <summary>Orders the accesses around this point</summary>
    /// <param name="isSignalFence">Tells that only the compiler has to keep the order</param>
    public void Fence(MemoryOrder order, bool isSignalFence = false)
    {
        // Every RISC-V has fences, which also order accesses to devices
        if (order == MemoryOrder.Relaxed || _isSingleThreaded && !target.IsRiscV)
            return;
        Call(isSignalFence ? RuntimeIntrinsicKind.AtomicSignalFence : RuntimeIntrinsicKind.AtomicThreadFence,
            isSignalFence ? "__atomic_signal_fence" : "__atomic_thread_fence", VoidType, CreateOrder(order));
    }

    /// <summary>Calls a function of the library and gets its result, or null when it has none</summary>
    public GimpleValue? CallLibrary(string name, QualifiedType result, params ImmutableArray<GimpleValue> arguments)
        => Call(RuntimeIntrinsicKind.None, name, result, arguments);

    private GimpleValue? Call(RuntimeIntrinsicKind kind, string name, QualifiedType valueType, QualifiedType result, params ImmutableArray<GimpleValue> arguments)
    {
        int size = target.SizeOf(valueType);
        bool isAccess = kind is RuntimeIntrinsicKind.AtomicLoad or RuntimeIntrinsicKind.AtomicStore;
        bool isIntrinsic = size <= target.PointerSize && (isAccess || size >= 4 || !target.IsRiscV);
        return Call(isIntrinsic ? kind : RuntimeIntrinsicKind.None, $"{name}_{size}", result, arguments);
    }

    private GimpleValue? Call(RuntimeIntrinsicKind kind, string name, QualifiedType result, params ImmutableArray<GimpleValue> arguments)
    {
        if (!_functions.TryGetValue(name, out FunctionSymbol? function))
        {
            FunctionType type = Types.FunctionReturning(result, [.. arguments.Select(static argument => new ParameterSymbol(string.Empty, argument.Type, declaringSyntax: null))], hasPrototype: true, isVariadic: false);
            function = new FunctionSymbol(name, new QualifiedType(type), StorageClass.Extern, FunctionSpecifiers.None, isDefinition: false, declaringSyntax: null, kind);
            _functions.Add(name, function);
        }

        GimpleTemporaryValue? value = GimpleTypes.IsVoid(result) ? null : createTemporary(result);
        emit(new GimpleCallStatement(value, new GimpleSymbolValue(function, function.Type), arguments, function.FunctionType, result, unwind: GimpleUnwind.Never));
        return value;
    }

    private GimpleValue ModifyPlainly(AtomicOperation operation, GimpleValue address, GimpleValue value)
    {
        GimpleTemporaryValue previous = createTemporary(value.Type);
        emit(GimpleAssignStatement.Single(previous, Access(address, value.Type)));
        GimpleValue next = operation == AtomicOperation.Exchange ? value : Compute(value.Type, GetTreeCode(operation), previous, value);
        emit(GimpleAssignStatement.Single(Access(address, value.Type), next));
        return previous;
    }

    private GimpleTemporaryValue Compute(QualifiedType type, GimpleTreeCode code, GimpleValue left, GimpleValue? right = null)
    {
        GimpleTemporaryValue result = createTemporary(type);
        emit(right is null ? GimpleAssignStatement.Unary(result, code, left) : GimpleAssignStatement.Binary(result, code, left, right));
        return result;
    }

    private static GimpleIndirectExpression Access(GimpleValue address, QualifiedType type)
        => new GimpleIndirectExpression(address, new QualifiedType(type.Type, TypeQualifiers.Volatile));

    private static GimpleConstantValue CreateOrder(MemoryOrder order) => new GimpleConstantValue((int)order, IntType);
}
