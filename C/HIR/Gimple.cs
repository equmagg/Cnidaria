using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.C;

public sealed class GimplePipelineOptions
{
    public static GimplePipelineOptions Default { get; } = new GimplePipelineOptions();

    public SsaOptions Ssa { get; }
    public SsaOptimizationOptions Optimization { get; }
    public ValueNumberingOptions ValueNumbering { get; }
    public ScalarReplacementOptions ScalarReplacement { get; }
    /// <summary>Gets how much of the GIMPLE invariant set the pipeline checks</summary>
    public GimpleVerificationLevel Verification { get; }

    public GimplePipelineOptions(
        SsaOptions? ssa = null,
        SsaOptimizationOptions? optimization = null,
        ValueNumberingOptions? valueNumbering = null,
        GimpleVerificationLevel verification = GimpleVerificationLevel.None,
        ScalarReplacementOptions? scalarReplacement = null)
    {
        Ssa = ssa ?? SsaOptions.Default;
        Optimization = optimization ?? SsaOptimizationOptions.Default;
        ValueNumbering = valueNumbering ?? ValueNumberingOptions.Default;
        Verification = verification;
        ScalarReplacement = scalarReplacement ?? ScalarReplacementOptions.Default;
    }
}

public static class GimplePipeline
{
    public static GimplePipelineResult Run(SemanticModel semanticModel, GimplePipelineOptions? options = null)
    {
        if (semanticModel is null)
            throw new ArgumentNullException(nameof(semanticModel));

        return Run(semanticModel.GetGimpleTree(), options);
    }

    public static GimplePipelineResult Run(GimpleTree gimpleTree, GimplePipelineOptions? options = null)
    {
        if (gimpleTree is null)
            throw new ArgumentNullException(nameof(gimpleTree));

        options ??= gimpleTree.SemanticModel.Compilation.Options.Gimple;
        return RunCore(Prepare(gimpleTree, options), options);
    }

    private static ControlFlowGraph Prepare(GimpleTree gimpleTree, GimplePipelineOptions options)
    {
        var compilationOptions = gimpleTree.SemanticModel.Compilation.Options;
        compilationOptions.CancellationToken.ThrowIfCancellationRequested();
        var inlinedTree = Inliner.Inline(gimpleTree, compilationOptions.Inlining);
        var replacedTree = options.Ssa.PromoteTemporaries
            ? ScalarReplacement.Replace(inlinedTree, options.ScalarReplacement) : inlinedTree;
        return ControlFlowGraph.Build(replacedTree);
    }

    public static GimplePipelineResult Run(ControlFlowGraph controlFlowGraph, GimplePipelineOptions? options = null)
    {
        if (controlFlowGraph is null)
            throw new ArgumentNullException(nameof(controlFlowGraph));

        options ??= controlFlowGraph.SemanticModel.Compilation.Options.Gimple;
        var replacedTree = options.Ssa.PromoteTemporaries
            ? ScalarReplacement.Replace(controlFlowGraph.GimpleTree, options.ScalarReplacement) : controlFlowGraph.GimpleTree;
        if (!ReferenceEquals(replacedTree, controlFlowGraph.GimpleTree))
            controlFlowGraph = ControlFlowGraph.Build(replacedTree);
        return RunCore(controlFlowGraph, options);
    }

    private static GimplePipelineResult RunCore(ControlFlowGraph controlFlowGraph, GimplePipelineOptions options)
    {
        controlFlowGraph = LoopInvariantCodeMotion.CreatePreheaders(controlFlowGraph, options.Optimization);
        return GimplePipelineResult.Build(controlFlowGraph, options.Ssa, options.ValueNumbering)
            .Optimize(options.Optimization, options.ValueNumbering)
            .Trim(controlFlowGraph.SemanticModel.Compilation.Options.Trimming)
            .Verify(options.Verification);
    }
}

/// <summary>Identifies the concrete shape of a lowered node</summary>
public enum GimpleNodeKind : ushort
{
    Tree,
    FunctionDefinition,
    GlobalDeclaration,
    StaticAssertDeclaration,
    SkippedDeclaration,
    BasicBlock,
    Label,

    DeclarationStatement,
    AssignStatement,
    CallStatement,
    CondStatement,
    GotoStatement,
    IndirectGotoStatement,
    SwitchStatement,
    ReturnStatement,
    AsmStatement,
    LandingPadStatement,
    ResumeStatement,
    NopStatement,

    SymbolValue,
    TemporaryValue,
    ConstantValue,
    UnaryExpression,
    BinaryExpression,
    ConversionExpression,
    CastExpression,
    AddressOfExpression,
    IndirectExpression,
    ElementAccessExpression,
    MemberAccessExpression,
    ErrorValue,

    PhiStatement,
    GimpleName,
    VectorStatement,
}

/// <summary>Identifies the semantic conversion preserved by a lowered expression</summary>
public enum GimpleConversionKind : byte
{
    Identity,
    LValueToRValue,
    ArrayToPointer,
    FunctionToPointer,
    Implicit,
    Explicit,
    Error,
}

/// <summary>Contains lowered top-level members for one semantic model</summary>
/// <remarks>The tree is immutable and preserves top-level source order</remarks>
public sealed class GimpleTree
{
    public SemanticModel SemanticModel { get; }
    public ImmutableArray<GimpleNode> Members { get; }
    public ImmutableArray<SemanticDiagnostic> Diagnostics { get; }
    /// <summary>Gets whether the configured inlining pass has already run</summary>
    internal bool HasInliningApplied { get; }

    public GimpleTree(
        SemanticModel semanticModel,
        ImmutableArray<GimpleNode> members,
        ImmutableArray<SemanticDiagnostic> diagnostics,
        bool hasInliningApplied = false)
    {
        SemanticModel = semanticModel ?? throw new ArgumentNullException(nameof(semanticModel));
        Members = NormalizeMembers(members);
        Diagnostics = diagnostics.IsDefault ? ImmutableArray<SemanticDiagnostic>.Empty : diagnostics;
        HasInliningApplied = hasInliningApplied;
    }

    internal GimpleTree WithInliningApplied()
        => HasInliningApplied
            ? this
            : new GimpleTree(SemanticModel, Members, Diagnostics, hasInliningApplied: true);

    private static ImmutableArray<GimpleNode> NormalizeMembers(ImmutableArray<GimpleNode> members)
    {
        var normalized = members.IsDefault ? ImmutableArray<GimpleNode>.Empty : members;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE tree cannot contain a null top-level member.", nameof(members));
        }

        return normalized;
    }

    /// <summary>Lowers a semantic model into explicit statements and basic blocks</summary>
    public static GimpleTree Lower(SemanticModel semanticModel)
    {
        if (semanticModel is null)
            throw new ArgumentNullException(nameof(semanticModel));

        return Gimplifier.Lower(semanticModel);
    }
}

/// <summary>Base class for all lowered nodes</summary>
public abstract class GimpleNode
{
    /// <summary>Gets the source syntax associated with this node when available</summary>
    public SyntaxNode? Syntax { get; }
    public abstract GimpleNodeKind Kind { get; }

    protected GimpleNode(SyntaxNode? syntax)
    {
        Syntax = syntax;
    }
}

/// <summary>Represents a function as temporaries and labeled basic blocks</summary>
/// <remarks>The first block owns EntryLabel and every non-final block has an explicit terminator</remarks>
public sealed class GimpleFunctionDefinition : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.FunctionDefinition;

    public FunctionSymbol? Symbol { get; }
    /// <summary>Gets function-local temporaries in allocation order</summary>
    public ImmutableArray<GimpleTemporaryValue> Temporaries { get; }
    /// <summary>Gets basic blocks in emitted order</summary>
    public ImmutableArray<GimpleBasicBlock> Blocks { get; }
    public GimpleLabel EntryLabel { get; }
    internal bool HasScalarReplacementApplied { get; }

    public GimpleFunctionDefinition(
        SyntaxNode? syntax,
        FunctionSymbol? symbol,
        ImmutableArray<GimpleTemporaryValue> temporaries,
        ImmutableArray<GimpleBasicBlock> blocks,
        GimpleLabel entryLabel,
        bool hasScalarReplacementApplied = false)
        : base(syntax)
    {
        Symbol = symbol;
        Temporaries = NormalizeTemporaries(temporaries);
        EntryLabel = entryLabel ?? throw new ArgumentNullException(nameof(entryLabel));
        Blocks = NormalizeBlocks(blocks, EntryLabel);
        HasScalarReplacementApplied = hasScalarReplacementApplied;
    }

    private static ImmutableArray<GimpleTemporaryValue> NormalizeTemporaries(ImmutableArray<GimpleTemporaryValue> temporaries)
    {
        var normalized = temporaries.IsDefault ? ImmutableArray<GimpleTemporaryValue>.Empty : temporaries;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE function cannot contain a null temporary.", nameof(temporaries));
        }

        return normalized;
    }

    private static ImmutableArray<GimpleBasicBlock> NormalizeBlocks(
        ImmutableArray<GimpleBasicBlock> blocks,
        GimpleLabel entryLabel)
    {
        var normalized = blocks.IsDefault ? ImmutableArray<GimpleBasicBlock>.Empty : blocks;
        if (normalized.Length == 0)
            throw new ArgumentException("A GIMPLE function must contain at least one basic block.", nameof(blocks));

        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE function cannot contain a null basic block.", nameof(blocks));

            if (i < normalized.Length - 1 && !normalized[i].HasTerminator)
                throw new ArgumentException("Every non-final GIMPLE basic block must end with an explicit terminator.", nameof(blocks));
        }

        if (!ReferenceEquals(normalized[0].Label, entryLabel))
            throw new ArgumentException("The entry label must be the label of the first basic block.", nameof(entryLabel));

        return normalized;
    }
}

/// <summary>Describes one lowered variable declarator and its optional initializer</summary>
public sealed class GimpleVariableDeclaration
{
    public SyntaxNode? Syntax { get; }
    public Symbol? Symbol { get; }
    public QualifiedType Type { get; }
    public StorageClass StorageClass { get; }
    public GimpleInitializer? Initializer { get; }

    public GimpleVariableDeclaration(
        Symbol? symbol,
        QualifiedType type,
        StorageClass storageClass,
        GimpleInitializer? initializer = null,
        SyntaxNode? syntax = null)
    {
        Syntax = syntax ?? (symbol as TypedSymbol)?.DeclaringSyntax;
        Symbol = symbol;
        Type = GimpleTypeHelpers.Normalize(type);
        StorageClass = storageClass;
        Initializer = initializer;
    }
}

/// <summary>Base class for lowered static and aggregate initializers</summary>
public abstract class GimpleInitializer
{
    public SyntaxNode? Syntax { get; }
    public QualifiedType TargetType { get; }

    /// <summary>Tells that the object is all zero bytes, which excludes a negative zero</summary>
    internal abstract bool IsZero { get; }

    protected GimpleInitializer(SyntaxNode? syntax, QualifiedType targetType)
    {
        Syntax = syntax;
        TargetType = GimpleTypeHelpers.Normalize(targetType);
    }
}

/// <summary>Initializes an object from one lowered value</summary>
public sealed class GimpleExpressionInitializer : GimpleInitializer
{
    public GimpleValue Expression { get; }

    internal override bool IsZero => Expression is GimpleConstantValue constant && constant.Value is object value && value switch
    {
        double number => BitConverter.DoubleToInt64Bits(number) == 0,
        float number => BitConverter.SingleToInt32Bits(number) == 0,
        string or GimpleLabelAddress => false,
        _ => IntegerConstantEvaluator.Bits128(value) == UInt128.Zero
    };

    public GimpleExpressionInitializer(SyntaxNode? syntax, QualifiedType targetType, GimpleValue expression)
        : base(syntax, targetType)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
    }
}

/// <summary>Initializes an aggregate or scalar from ordered initializer items</summary>
public sealed class GimpleInitializerList : GimpleInitializer
{
    public ImmutableArray<GimpleInitializerListItem> Items { get; }

    /// <summary>True when Items are the object's bytes rather than one item per member</summary>
    public bool IsByteImage { get; }

    internal override bool IsZero => Items.All(static item => item.Initializer.IsZero);

    public GimpleInitializerList(
        SyntaxNode? syntax,
        QualifiedType targetType,
        ImmutableArray<GimpleInitializerListItem> items,
        bool isByteImage = false)
        : base(syntax, targetType)
    {
        Items = NormalizeItems(items);
        IsByteImage = isByteImage;
    }

    private static ImmutableArray<GimpleInitializerListItem> NormalizeItems(ImmutableArray<GimpleInitializerListItem> items)
    {
        var normalized = items.IsDefault ? ImmutableArray<GimpleInitializerListItem>.Empty : items;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i].Initializer is null)
                throw new ArgumentException("A GIMPLE initializer list cannot contain an empty item.", nameof(items));
        }

        return normalized;
    }
}

/// <summary>Pairs an initializer with the designator path selecting its target</summary>
/// <summary>Resolves the constant address a static initializer stores into a pointer</summary>
public static class GimpleStaticAddress
{
    /// <summary>Reports the symbol and byte offset an initializer names, through decay and member access</summary>
    public static bool TryResolve(GimpleValue? expression, TargetInfo target, out Symbol symbol, out long offset)
    {
        symbol = null!;
        offset = 0;
        if (expression is null || target is null)
            return false;

        // Decay and pointer casts preserve the address and its relocation
        while (true)
        {
            if (expression is GimpleConversionExpression conversion)
                expression = conversion.Operand;
            else if (expression is GimpleCastExpression cast &&
                cast.Type.Type is PointerType && cast.Operand.Type.Type is PointerType or FunctionType)
                expression = cast.Operand;
            else
                break;
        }

        if (expression is GimpleAddressOfExpression addressOf)
            return TryResolvePlace(addressOf.Target, target, ref offset, out symbol);

        if (expression is GimpleSymbolValue value)
        {
            symbol = value.Symbol;
            return symbol is not null;
        }

        if (expression is GimplePlace place && place is not GimpleTemporaryValue)
            return TryResolvePlace(place, target, ref offset, out symbol);

        return false;
    }

    private static bool TryResolvePlace(GimplePlace place, TargetInfo target, ref long offset, out Symbol symbol)
    {
        symbol = null!;
        switch (place)
        {
            case GimpleSymbolValue value:
                symbol = value.Symbol;
                return symbol is not null;

            case GimpleElementAccessExpression element:
            {
                if (!TryUnwrapPlace(element.Expression, out var elementBase))
                    return false;
                var index = 0L;
                if (element.Index is not null && !TryGetConstantIndex(element.Index, out index))
                    return false;
                offset = checked(offset + index * Math.Max(1, target.SizeOf(element.Type)));
                return TryResolvePlace(elementBase, target, ref offset, out symbol);
            }

            case GimpleMemberAccessExpression member:
            {
                if (member.Field is null || !TryUnwrapPlace(member.Expression, out var memberBase))
                    return false;
                offset = checked(offset + FieldOffset(member.Field, target));
                return TryResolvePlace(memberBase, target, ref offset, out symbol);
            }

            default:
                return false;
        }
    }

    // An array name reaches the element access as a decay conversion, which carries no offset of its own
    private static bool TryUnwrapPlace(GimpleValue value, out GimplePlace place)
    {
        while (value is GimpleConversionExpression conversion)
            value = conversion.Operand;
        place = (value as GimplePlace)!;
        return place is not null and not GimpleTemporaryValue;
    }

    private static long FieldOffset(FieldSymbol field, TargetInfo target)
        => target.GetFieldPlacement(field).ByteOffset;

    private static bool TryGetConstantIndex(GimpleValue index, out long value)
    {
        value = 0;
        while (index is GimpleConversionExpression conversion)
            index = conversion.Operand;
        if (index is not GimpleConstantValue constant || constant.Value is string)
            return false;
        try
        {
            value = Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }
}

public readonly struct GimpleInitializerListItem
{
    public SyntaxNode? Syntax { get; }
    public ImmutableArray<DesignatorSyntax> Designators { get; }
    public GimpleInitializer Initializer { get; }
    /// <summary>The array element or union member this item initializes, or -1 for an item placed by position</summary>
    public long ElementIndex { get; }

    public GimpleInitializerListItem(
        SyntaxNode? syntax,
        ImmutableArray<DesignatorSyntax> designators,
        GimpleInitializer initializer,
        long elementIndex = -1)
    {
        Syntax = syntax;
        Designators = designators.IsDefault ? ImmutableArray<DesignatorSyntax>.Empty : designators;
        Initializer = initializer ?? throw new ArgumentNullException(nameof(initializer));
        ElementIndex = elementIndex;
    }
}

/// <summary>Represents a top-level declaration containing one or more variables</summary>
public sealed class GimpleGlobalDeclaration : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.GlobalDeclaration;

    public StorageClass StorageClass { get; }
    public ImmutableArray<GimpleVariableDeclaration> Declarators { get; }

    public GimpleGlobalDeclaration(
        SyntaxNode? syntax,
        StorageClass storageClass,
        ImmutableArray<GimpleVariableDeclaration> declarators)
        : base(syntax)
    {
        StorageClass = storageClass;
        Declarators = NormalizeDeclarators(declarators);
    }

    private static ImmutableArray<GimpleVariableDeclaration> NormalizeDeclarators(
        ImmutableArray<GimpleVariableDeclaration> declarators)
    {
        var normalized = declarators.IsDefault ? ImmutableArray<GimpleVariableDeclaration>.Empty : declarators;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE global declaration cannot contain a null declarator.", nameof(declarators));
        }

        return normalized;
    }
}

/// <summary>Preserves a translated static assertion and its optional message</summary>
public sealed class GimpleStaticAssertDeclaration : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.StaticAssertDeclaration;

    public GimpleValue Condition { get; }
    public GimpleValue? Message { get; }

    public GimpleStaticAssertDeclaration(
        SyntaxNode? syntax,
        GimpleValue condition,
        GimpleValue? message = null)
        : base(syntax)
    {
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Message = message;
    }
}

/// <summary>Preserves source association for a top-level member with no lowered form</summary>
public sealed class GimpleSkippedDeclaration : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.SkippedDeclaration;

    public GimpleSkippedDeclaration(SyntaxNode? syntax)
        : base(syntax)
    {
    }
}

/// <summary>Contains a label followed by an ordered statement sequence</summary>
/// <remarks>A terminator may appear only as the final statement</remarks>
public sealed class GimpleBasicBlock : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.BasicBlock;

    public GimpleLabel Label { get; }
    public ImmutableArray<GimpleStatement> Statements { get; }

    /// <summary>Gets whether the final statement terminates control flow</summary>
    public bool HasTerminator => Statements.Length != 0 && Statements[^1].IsTerminator;

    public GimpleBasicBlock(GimpleLabel label, ImmutableArray<GimpleStatement> statements)
        : base(label?.Syntax)
    {
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Statements = NormalizeStatements(statements);
    }

    private static ImmutableArray<GimpleStatement> NormalizeStatements(ImmutableArray<GimpleStatement> statements)
    {
        var normalized = statements.IsDefault ? ImmutableArray<GimpleStatement>.Empty : statements;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE basic block cannot contain a null statement.", nameof(statements));

            if (i < normalized.Length - 1 && normalized[i].IsTerminator)
                throw new ArgumentException("A GIMPLE basic block cannot contain statements after a terminator.", nameof(statements));
        }

        return normalized;
    }
}

/// <summary>Identifies a basic block and optionally retains its source label symbol</summary>
public sealed class GimpleLabel : GimpleNode
{
    public override GimpleNodeKind Kind => GimpleNodeKind.Label;

    public string Name { get; }
    public LabelSymbol? Symbol { get; }

    public GimpleLabel(string name, LabelSymbol? symbol = null, SyntaxNode? syntax = null)
        : base(syntax ?? symbol?.DeclaringSyntax)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "<label>" : name;
        Symbol = symbol;
    }

    public override string ToString() => Name;
}

/// <summary>Base class for lowered statements</summary>
public abstract class GimpleStatement : GimpleNode
{
    /// <summary>Gets whether the statement ends its basic block</summary>
    public virtual bool IsTerminator => false;

    protected GimpleStatement(SyntaxNode? syntax)
        : base(syntax)
    {
    }
}

/// <summary>Introduces a local variable without executing its initializer</summary>
public sealed class GimpleDeclarationStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.DeclarationStatement;

    public GimpleVariableDeclaration Declaration { get; }
    public Symbol? Symbol => Declaration.Symbol;
    public QualifiedType Type => Declaration.Type;
    public StorageClass StorageClass => Declaration.StorageClass;

    public GimpleDeclarationStatement(GimpleVariableDeclaration declaration)
        : base(declaration?.Syntax)
    {
        Declaration = declaration ?? throw new ArgumentNullException(nameof(declaration));
    }
}

/// <summary>Computes one tree code over its operands and stores the result into a place</summary>
/// <remarks>
/// The subcode selects the operation and its right-hand side class fixes the operand count.
/// A single right-hand side carries a copy, a memory reference, an address, or an aggregate
/// constructor, while the unary, binary, and ternary classes carry computations whose operands
/// are restricted to GIMPLE values.
/// </remarks>
public sealed class GimpleAssignStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.AssignStatement;

    public GimplePlace Lhs { get; }
    public GimpleTreeCode Subcode { get; }
    public GimpleRhsClass RhsClass { get; }
    /// <summary>Gets the right-hand side operands in tree code order</summary>
    public ImmutableArray<GimpleValue> Operands { get; }

    public GimpleValue? Op1 => Operands.Length > 0 ? Operands[0] : null;
    public GimpleValue? Op2 => Operands.Length > 1 ? Operands[1] : null;
    public GimpleValue? Op3 => Operands.Length > 2 ? Operands[2] : null;

    /// <summary>Gets whether the statement only moves an operand without computing</summary>
    public bool IsCopy => RhsClass == GimpleRhsClass.Single;

    /// <summary>Gets whether the statement fills its target with a zero constructor</summary>
    public bool IsConstructor => Subcode == GimpleTreeCode.Constructor;

    public GimpleAssignStatement(
        GimplePlace lhs,
        GimpleTreeCode subcode,
        ImmutableArray<GimpleValue> operands,
        SyntaxNode? syntax = null)
        : base(syntax ?? lhs?.Syntax)
    {
        Lhs = lhs ?? throw new ArgumentNullException(nameof(lhs));
        Subcode = subcode;
        RhsClass = GimpleOperators.RhsClassOf(subcode);
        Operands = NormalizeOperands(subcode, RhsClass, operands);
    }

    /// <summary>Creates a copy, load, address, or reference assignment whose subcode follows its operand</summary>
    public static GimpleAssignStatement Single(GimplePlace lhs, GimpleValue value, SyntaxNode? syntax = null)
    {
        if (value is null)
            throw new ArgumentNullException(nameof(value));

        return new GimpleAssignStatement(lhs, GimpleOperators.CodeOf(value), ImmutableArray.Create(value), syntax);
    }

    public static GimpleAssignStatement Unary(GimplePlace lhs, GimpleTreeCode subcode, GimpleValue operand, SyntaxNode? syntax = null)
    {
        if (operand is null)
            throw new ArgumentNullException(nameof(operand));

        return new GimpleAssignStatement(lhs, subcode, ImmutableArray.Create(operand), syntax);
    }

    public static GimpleAssignStatement Binary(
        GimplePlace lhs,
        GimpleTreeCode subcode,
        GimpleValue left,
        GimpleValue right,
        SyntaxNode? syntax = null)
    {
        if (left is null)
            throw new ArgumentNullException(nameof(left));
        if (right is null)
            throw new ArgumentNullException(nameof(right));

        return new GimpleAssignStatement(lhs, subcode, ImmutableArray.Create(left, right), syntax);
    }

    public static GimpleAssignStatement Ternary(
        GimplePlace lhs,
        GimpleTreeCode subcode,
        GimpleValue first,
        GimpleValue second,
        GimpleValue third,
        SyntaxNode? syntax = null)
        => new GimpleAssignStatement(lhs, subcode, ImmutableArray.Create(first, second, third), syntax);

    /// <summary>Creates the empty constructor assignment that zero-initializes a place</summary>
    public static GimpleAssignStatement Constructor(GimplePlace lhs, SyntaxNode? syntax = null)
        => new GimpleAssignStatement(lhs, GimpleTreeCode.Constructor, ImmutableArray<GimpleValue>.Empty, syntax);

    /// <summary>Creates a statement with the same subcode and a replaced operand list</summary>
    public GimpleAssignStatement WithOperands(GimplePlace lhs, ImmutableArray<GimpleValue> operands)
    {
        var subcode = RhsClass == GimpleRhsClass.Single && operands.Length == 1
            ? GimpleOperators.CodeOf(operands[0])
            : Subcode;

        return new GimpleAssignStatement(lhs, subcode, operands, Syntax);
    }

    private static ImmutableArray<GimpleValue> NormalizeOperands(
        GimpleTreeCode subcode,
        GimpleRhsClass rhsClass,
        ImmutableArray<GimpleValue> operands)
    {
        var normalized = operands.IsDefault ? ImmutableArray<GimpleValue>.Empty : operands;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE assignment cannot contain a null operand.", nameof(operands));
        }

        if (rhsClass == GimpleRhsClass.Invalid)
            throw new ArgumentException($"Tree code '{GimpleOperators.Name(subcode)}' cannot form a GIMPLE assignment.", nameof(subcode));

        if (subcode == GimpleTreeCode.Constructor)
            return ImmutableArray<GimpleValue>.Empty;

        var expected = GimpleOperators.Arity(subcode);
        if (normalized.Length != expected)
        {
            throw new ArgumentException(
                $"Tree code '{GimpleOperators.Name(subcode)}' expects {expected.ToString(CultureInfo.InvariantCulture)} operands.",
                nameof(operands));
        }

        return normalized;
    }

    public override string ToString()
        => RhsClass == GimpleRhsClass.Single
            ? $"{Lhs} = {Op1?.ToString() ?? GimpleOperators.Name(Subcode)}"
            : $"{Lhs} = {GimpleOperators.Name(Subcode)}(...)";
}

/// <summary>Marks a call through a vtable slot: the vtable type of the static class and the slot index</summary>
/// <remarks>The object is the call's first argument; the callee is the value loaded from the slot</remarks>
public sealed record GimpleVirtualTarget(QualifiedType Class, int Token);

/// <summary>Says where an exception goes that leaves a call</summary>
/// <remarks>Only a landing pad is part of the graph, so a call protected by nothing or by a terminate region stays inside its block</remarks>
public sealed class GimpleUnwind
{
    /// <summary>The exception continues into the caller of this function</summary>
    public static GimpleUnwind Caller { get; } = new GimpleUnwind(null, null);
    /// <summary>The callee is known not to throw</summary>
    public static GimpleUnwind Never { get; } = new GimpleUnwind(null, null);
    /// <summary>The exception may not leave and ends the program</summary>
    public static GimpleUnwind Terminate { get; } = new GimpleUnwind(null, null);

    /// <summary>Gets the block that receives the exception, or null when no block of this function does</summary>
    public GimpleLabel? LandingPad { get; }
    /// <summary>Gets the block a call with a landing pad returns to, or null when it never returns</summary>
    public GimpleLabel? Normal { get; }

    private GimpleUnwind(GimpleLabel? landingPad, GimpleLabel? normal)
    {
        LandingPad = landingPad;
        Normal = normal;
    }

    public static GimpleUnwind To(GimpleLabel landingPad, GimpleLabel? normal)
        => new GimpleUnwind(landingPad ?? throw new ArgumentNullException(nameof(landingPad)), normal);

    public override string ToString()
        => LandingPad is not null ? $"unwind {LandingPad}"
            : ReferenceEquals(this, Never) ? "nothrow"
            : ReferenceEquals(this, Terminate) ? "unwind terminate"
            : "unwind caller";
}

/// <summary>Invokes a callee with ordered arguments and optionally stores the result</summary>
/// <remarks>
/// Calls never nest inside another statement so side effects stay explicitly sequenced. A call with a landing pad ends its
/// block, and its result is a temporary or storage since the landing pad must still see the old value of a variable
/// </remarks>
public sealed class GimpleCallStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.CallStatement;
    public override bool IsTerminator => IsNoReturn || Unwind.LandingPad is not null;

    /// <summary>Gets the destination of the call result or null when the result is discarded</summary>
    public GimplePlace? Lhs { get; }
    public GimpleValue Function { get; }
    public ImmutableArray<GimpleValue> Arguments { get; }
    /// <summary>Gets the resolved call signature when available</summary>
    public FunctionType? FunctionType { get; }
    /// <summary>Gets the type produced by the call</summary>
    public QualifiedType Type { get; }
    public bool IsTailCall { get; }
    public bool IsNoReturn { get; }
    /// <summary>Gets the vtable slot an indirect call dispatches through, or null for any other call</summary>
    public GimpleVirtualTarget? Virtual { get; }
    public GimpleUnwind Unwind { get; }

    public GimpleCallStatement(
        GimplePlace? lhs,
        GimpleValue function,
        ImmutableArray<GimpleValue> arguments,
        FunctionType? functionType,
        QualifiedType type,
        SyntaxNode? syntax = null,
        bool isTailCall = false,
        bool isNoReturn = false,
        GimpleVirtualTarget? virtualTarget = null,
        GimpleUnwind? unwind = null)
        : base(syntax ?? lhs?.Syntax ?? function?.Syntax)
    {
        Lhs = lhs;
        Function = function ?? throw new ArgumentNullException(nameof(function));
        Arguments = NormalizeArguments(arguments);
        FunctionType = functionType;
        Type = GimpleTypeHelpers.Normalize(type);
        IsTailCall = isTailCall;
        IsNoReturn = isNoReturn;
        Virtual = virtualTarget;
        Unwind = unwind ?? GimpleUnwind.Caller;
        if (Unwind.LandingPad is not null && isNoReturn != Unwind.Normal is null)
            throw new ArgumentException("A call with a landing pad has a normal successor exactly when it returns.", nameof(unwind));
    }

    /// <summary>Creates a statement with the same signature and a replaced destination and operand list</summary>
    public GimpleCallStatement WithOperands(GimplePlace? lhs, GimpleValue function, ImmutableArray<GimpleValue> arguments)
        => new GimpleCallStatement(lhs, function, arguments, FunctionType, Type, Syntax, IsTailCall, IsNoReturn, Virtual, Unwind);

    public GimpleCallStatement WithUnwind(GimpleUnwind unwind)
        => new GimpleCallStatement(Lhs, Function, Arguments, FunctionType, Type, Syntax, IsTailCall, IsNoReturn, Virtual, unwind);

    /// <summary>Creates the same call with replaced successors, or returns this one when it does not end its block</summary>
    public GimpleCallStatement Redirect(Func<GimpleLabel, GimpleLabel> redirect)
        => Unwind.LandingPad is null
            ? this
            : WithUnwind(GimpleUnwind.To(redirect(Unwind.LandingPad), Unwind.Normal is null ? null : redirect(Unwind.Normal)));

    /// <summary>Creates the same call marked as never returning, which leaves only its landing pad as a successor</summary>
    public GimpleCallStatement WithNoReturn()
        => new GimpleCallStatement(Lhs, Function, Arguments, FunctionType, Type, Syntax, IsTailCall, isNoReturn: true, Virtual,
            Unwind.LandingPad is null ? Unwind : GimpleUnwind.To(Unwind.LandingPad, normal: null));

    private static ImmutableArray<GimpleValue> NormalizeArguments(ImmutableArray<GimpleValue> arguments)
    {
        var normalized = arguments.IsDefault ? ImmutableArray<GimpleValue>.Empty : arguments;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] is null)
                throw new ArgumentException("A GIMPLE call cannot contain a null argument.", nameof(arguments));
        }

        return normalized;
    }

    public override string ToString()
        => Lhs is null ? $"{Function}(...)" : $"{Lhs} = {Function}(...)";
}

/// <summary>Names a type a landing pad catches, or any with no type, and the selector the pad gets for it</summary>
/// <remarks>A selector is positive and stands for the same type in the whole translation unit, so inlining never changes one</remarks>
public readonly record struct GimpleCatchClause(Symbol? Type, int Selector);

/// <summary>Receives an exception that left a call of this function, as the pointer to its record and the selector of the clause that matched</summary>
/// <remarks>
/// Until inlining is done a landing pad block holds only this statement and a jump, so an exception resumed by an inlined body can
/// enter behind it. A pad without a match is entered only when it has cleanup to run, and then gets a selector of zero
/// </remarks>
public sealed class GimpleLandingPadStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.LandingPadStatement;

    public GimplePlace Exception { get; }
    public GimplePlace Selector { get; }
    /// <summary>Gets the clauses in the order they are tested</summary>
    public ImmutableArray<GimpleCatchClause> Clauses { get; }
    public bool HasCleanup { get; }
    public bool CatchesAll => Clauses.Length != 0 && Clauses[^1].Type is null;

    public GimpleLandingPadStatement(GimplePlace exception, GimplePlace selector, ImmutableArray<GimpleCatchClause> clauses, bool hasCleanup, SyntaxNode? syntax = null)
        : base(syntax ?? exception?.Syntax)
    {
        Exception = exception ?? throw new ArgumentNullException(nameof(exception));
        Selector = selector ?? throw new ArgumentNullException(nameof(selector));
        Clauses = clauses.IsDefault ? [] : clauses;
        HasCleanup = hasCleanup;
    }

    public GimpleLandingPadStatement WithResults(GimplePlace exception, GimplePlace selector)
        => new GimpleLandingPadStatement(exception, selector, Clauses, HasCleanup, Syntax);

    /// <summary>Creates a landing pad that also answers for the pad an unmatched exception goes to next</summary>
    public GimpleLandingPadStatement WithOuter(GimpleLandingPadStatement outer)
    {
        if (CatchesAll)
            return this;
        return new GimpleLandingPadStatement(Exception, Selector, [.. Clauses.Union(outer.Clauses)], HasCleanup || outer.HasCleanup, Syntax);
    }

    public override string ToString()
        => $"{Exception}, {Selector} = landing pad [{string.Join(", ", Clauses.Select(static clause => clause.Type?.Name ?? "..."))}]{(HasCleanup ? " cleanup" : string.Empty)}";
}

/// <summary>Continues unwinding with an exception a landing pad received</summary>
/// <remarks>Function names the runtime entry, which finds this function's frame through its return address</remarks>
public sealed class GimpleResumeStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ResumeStatement;
    public override bool IsTerminator => true;

    public GimpleSymbolValue Function { get; }
    public GimpleValue Exception { get; }
    /// <summary>Gets the selector for the landing pad the exception enters when inlining turns this statement into a jump</summary>
    public GimpleValue Selector { get; }
    /// <summary>Gets whether the exception may not leave this function, which makes the runtime end the program</summary>
    public bool Terminates { get; }

    public GimpleResumeStatement(GimpleSymbolValue function, GimpleValue exception, GimpleValue selector, bool terminates = false, SyntaxNode? syntax = null)
        : base(syntax ?? exception?.Syntax)
    {
        Function = function ?? throw new ArgumentNullException(nameof(function));
        Exception = exception ?? throw new ArgumentNullException(nameof(exception));
        Selector = selector ?? throw new ArgumentNullException(nameof(selector));
        Terminates = terminates;
    }

    public GimpleResumeStatement WithException(GimpleValue exception)
        => ReferenceEquals(exception, Exception) ? this : new GimpleResumeStatement(Function, exception, Selector, Terminates, Syntax);

    public override string ToString() => $"resume {Exception};";
}

/// <summary>Transfers control unconditionally to a label</summary>
public sealed class GimpleGotoStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.GotoStatement;
    public override bool IsTerminator => true;

    public GimpleLabel Target { get; }

    public GimpleGotoStatement(GimpleLabel target, SyntaxNode? syntax = null)
        : base(syntax ?? target?.Syntax)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
    }
}

/// <summary>Transfers control to the label whose address Target holds</summary>
/// <remarks>Targets lists every label of the function whose address is taken, so the edges cover every place the jump may land</remarks>
public sealed class GimpleIndirectGotoStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.IndirectGotoStatement;
    public override bool IsTerminator => true;

    public GimpleValue Target { get; }
    public ImmutableArray<GimpleLabel> Targets { get; }

    public GimpleIndirectGotoStatement(GimpleValue target, ImmutableArray<GimpleLabel> targets, SyntaxNode? syntax = null)
        : base(syntax ?? target?.Syntax)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Targets = targets.IsDefault ? ImmutableArray<GimpleLabel>.Empty : targets;
    }

    public GimpleIndirectGotoStatement WithTarget(GimpleValue target)
        => ReferenceEquals(target, Target) ? this : new GimpleIndirectGotoStatement(target, Targets, Syntax);

    public override string ToString() => $"goto *{Target};";
}

/// <summary>The value of a pointer constant that is the address of a label</summary>
/// <remarks>Label opens the block an indirect goto lands in, Body the block the source label names</remarks>
public sealed class GimpleLabelAddress
{
    public GimpleLabel Label { get; }
    public GimpleLabel Body { get; }
    public FunctionSymbol? Function { get; }

    public GimpleLabelAddress(GimpleLabel label, GimpleLabel body, FunctionSymbol? function)
    {
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Function = function;
    }

    public override string ToString() => "&&" + Body.Name;

    /// <summary>Enumerates the label addresses a static initializer stores</summary>
    public static IEnumerable<GimpleLabelAddress> In(GimpleInitializer initializer)
    {
        switch (initializer)
        {
            case GimpleExpressionInitializer expression when expression.Expression is GimpleConstantValue constant && constant.Value is GimpleLabelAddress address:
                yield return address;
                break;

            case GimpleInitializerList list:
                foreach (GimpleInitializerListItem item in list.Items)
                {
                    foreach (GimpleLabelAddress address in In(item.Initializer))
                        yield return address;
                }
                break;
        }
    }
}

/// <summary>Compares two operands and transfers control to one of two labels</summary>
/// <remarks>The comparison is part of the terminator so a branch never depends on a separate truth value</remarks>
public sealed class GimpleCondStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.CondStatement;
    public override bool IsTerminator => true;

    public GimpleTreeCode Code { get; }
    public GimpleValue Lhs { get; }
    public GimpleValue Rhs { get; }
    public GimpleLabel WhenTrue { get; }
    public GimpleLabel WhenFalse { get; }

    public GimpleCondStatement(
        GimpleTreeCode code,
        GimpleValue lhs,
        GimpleValue rhs,
        GimpleLabel whenTrue,
        GimpleLabel whenFalse,
        SyntaxNode? syntax = null)
        : base(syntax ?? lhs?.Syntax)
    {
        if (!GimpleOperators.IsComparison(code))
            throw new ArgumentException($"Tree code '{GimpleOperators.Name(code)}' cannot terminate a GIMPLE block.", nameof(code));

        Code = code;
        Lhs = lhs ?? throw new ArgumentNullException(nameof(lhs));
        Rhs = rhs ?? throw new ArgumentNullException(nameof(rhs));
        WhenTrue = whenTrue ?? throw new ArgumentNullException(nameof(whenTrue));
        WhenFalse = whenFalse ?? throw new ArgumentNullException(nameof(whenFalse));
    }

    /// <summary>Creates a statement with the same targets and replaced comparison operands</summary>
    public GimpleCondStatement WithOperands(GimpleTreeCode code, GimpleValue lhs, GimpleValue rhs)
        => new GimpleCondStatement(code, lhs, rhs, WhenTrue, WhenFalse, Syntax);

    public override string ToString()
        => $"if ({Lhs} {GimpleOperators.Spelling(Code)} {Rhs}) goto {WhenTrue}; else goto {WhenFalse};";
}

/// <summary>Dispatches an integral value to case or default labels</summary>
public sealed class GimpleSwitchStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.SwitchStatement;
    public override bool IsTerminator => true;

    public GimpleValue Expression { get; }
    public ImmutableArray<GimpleSwitchCase> Cases { get; }
    public GimpleLabel DefaultLabel { get; }

    public GimpleSwitchStatement(
        GimpleValue expression,
        ImmutableArray<GimpleSwitchCase> cases,
        GimpleLabel defaultLabel,
        SyntaxNode? syntax = null)
        : base(syntax ?? expression?.Syntax)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
        Cases = NormalizeCases(cases);
        DefaultLabel = defaultLabel ?? throw new ArgumentNullException(nameof(defaultLabel));
    }

    private static ImmutableArray<GimpleSwitchCase> NormalizeCases(ImmutableArray<GimpleSwitchCase> cases)
    {
        var normalized = cases.IsDefault ? ImmutableArray<GimpleSwitchCase>.Empty : cases;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i].Value is null || normalized[i].Target is null)
                throw new ArgumentException("A GIMPLE switch cannot contain an empty case.", nameof(cases));
        }

        return normalized;
    }
}

/// <summary>Returns from the current function with an optional value</summary>
public sealed class GimpleReturnStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ReturnStatement;
    public override bool IsTerminator => true;

    public GimpleValue? Expression { get; }
    public FunctionSymbol? Function { get; }

    public GimpleReturnStatement(FunctionSymbol? function, GimpleValue? expression, SyntaxNode? syntax = null)
        : base(syntax ?? expression?.Syntax)
    {
        Function = function;
        Expression = expression;
    }
}

/// <summary>Describes one input or output operand of an inline assembly statement</summary>
public sealed class GimpleAsmOperand
{
    public string? Name { get; }
    public string Constraint { get; }
    /// <summary>Gets the destination place for an output operand</summary>
    public GimplePlace? Target { get; }
    /// <summary>Gets the input value or the initial value of a read-write output</summary>
    public GimpleValue? Value { get; }
    public bool IsOutput { get; }
    public bool IsReadWrite { get; }
    public SyntaxNode? Syntax { get; }

    public GimpleAsmOperand(
        string? name,
        string constraint,
        GimplePlace? target,
        GimpleValue? value,
        bool isOutput,
        bool isReadWrite,
        SyntaxNode? syntax)
    {
        Name = string.IsNullOrEmpty(name) ? null : name;
        Constraint = constraint ?? string.Empty;
        Target = target;
        Value = value;
        IsOutput = isOutput;
        IsReadWrite = isReadWrite;
        Syntax = syntax;
    }
}

/// <summary>Represents inline assembly with normalized operands, clobbers, and targets</summary>
/// <remarks>Goto assembly terminates the block but also permits an explicit fallthrough edge</remarks>
public sealed class GimpleAsmStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.AsmStatement;
    public override bool IsTerminator => IsGoto;

    public string Text { get; }
    public bool IsVolatile { get; }
    public bool IsInline { get; }
    public bool IsGoto { get; }
    public ImmutableArray<GimpleAsmOperand> Outputs { get; }
    public ImmutableArray<GimpleAsmOperand> Inputs { get; }
    public ImmutableArray<string> Clobbers { get; }
    public ImmutableArray<GimpleLabel> GotoLabels { get; }
    public bool HasMemoryClobber => InlineAsmConstraints.HasMemoryClobber(Clobbers);

    public GimpleAsmStatement(
        string text,
        bool isVolatile,
        bool isInline,
        bool isGoto,
        ImmutableArray<GimpleAsmOperand> outputs,
        ImmutableArray<GimpleAsmOperand> inputs,
        ImmutableArray<string> clobbers,
        ImmutableArray<GimpleLabel> gotoLabels,
        SyntaxNode? syntax = null)
        : base(syntax)
    {
        Text = text ?? string.Empty;
        IsVolatile = isVolatile;
        IsInline = isInline;
        IsGoto = isGoto;
        Outputs = outputs.IsDefault ? ImmutableArray<GimpleAsmOperand>.Empty : outputs;
        Inputs = inputs.IsDefault ? ImmutableArray<GimpleAsmOperand>.Empty : inputs;
        Clobbers = clobbers.IsDefault ? ImmutableArray<string>.Empty : clobbers;
        GotoLabels = gotoLabels.IsDefault ? ImmutableArray<GimpleLabel>.Empty : gotoLabels;
    }
}

public enum VectorOperation : byte
{
    Length,
    Broadcast,
    Load,
    Store,
    Unary,
    Binary,
    Reduce,
    Extract,
    Compare,
    Select,
    MaskedLoad,
    Convert,
    MultiplyAdd,
}

/// <summary>One vector operation with an explicit active length and optional inactive-lane value</summary>
public sealed class GimpleVectorStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.VectorStatement;
    public VectorOperation Operation { get; }
    public GimpleTreeCode Code { get; }
    public VectorType VectorType { get; }
    public GimpleName? Result { get; }
    // Length has an AVL operand, all other operations end with their active length
    // A binary operation may append a passthrough value whose inactive lanes must survive
    // Integer lane arithmetic wraps at element width, including partial reductions
    // Masks select active lanes, a masked load leaves inactive lanes unspecified and never accesses their memory
    // Extract takes a vector and a lane index below the active length
    // LIR alone forms a multiply-add, whose inactive lanes keep the addend
    public ImmutableArray<GimpleValue> Operands { get; }

    internal GimpleVectorStatement(VectorOperation operation, GimpleTreeCode code, VectorType vectorType,
        GimpleName? result, ImmutableArray<GimpleValue> operands)
        : base(result?.Syntax)
    {
        Operation = operation;
        Code = code;
        VectorType = vectorType;
        Result = result;
        Operands = operands;
    }

    internal GimpleVectorStatement WithOperands(ImmutableArray<GimpleValue> operands)
        => operands.SequenceEqual(Operands) ? this : new(Operation, Code, VectorType, Result, operands);

    public override string ToString()
        => (Result is null ? string.Empty : Result + " = ") + "vector_" + Operation.ToString().ToLowerInvariant() +
            (Code == GimpleTreeCode.None ? string.Empty : "." + GimpleOperators.Name(Code)) + "(" + string.Join(", ", Operands) + ")";
}

/// <summary>Preserves a statement position without semantic work</summary>
public sealed class GimpleNopStatement : GimpleStatement
{
    public override GimpleNodeKind Kind => GimpleNodeKind.NopStatement;

    public GimpleNopStatement(SyntaxNode? syntax = null)
        : base(syntax)
    {
    }
}

/// <summary>Maps one constant switch value to a target label</summary>
public readonly struct GimpleSwitchCase
{
    public GimpleConstantValue Value { get; }
    public GimpleLabel Target { get; }

    public GimpleSwitchCase(GimpleConstantValue value, GimpleLabel target)
    {
        Value = value ?? throw new ArgumentNullException(nameof(value));
        Target = target ?? throw new ArgumentNullException(nameof(target));
    }
}

/// <summary>Normalizes missing semantic types into the error type</summary>
internal static class GimpleTypeHelpers
{
    public static QualifiedType Normalize(QualifiedType type)
        => type.Type is null ? new QualifiedType(CErrorType.Instance) : type;
}

/// <summary>Base class for typed values</summary>
public abstract class GimpleValue : GimpleNode
{
    public QualifiedType Type { get; }

    protected GimpleValue(SyntaxNode? syntax, QualifiedType type)
        : base(syntax)
    {
        Type = GimpleTypeHelpers.Normalize(type);
    }
}

/// <summary>Base class for values that identify assignable storage</summary>
public abstract class GimplePlace : GimpleValue
{
    protected GimplePlace(SyntaxNode? syntax, QualifiedType type)
        : base(syntax, type)
    {
    }
}

/// <summary>References storage or a function through a semantic symbol</summary>
public sealed class GimpleSymbolValue : GimplePlace
{
    public override GimpleNodeKind Kind => GimpleNodeKind.SymbolValue;

    public Symbol Symbol { get; }

    public GimpleSymbolValue(Symbol symbol, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? (symbol as TypedSymbol)?.DeclaringSyntax, type)
    {
        Symbol = symbol ?? throw new ArgumentNullException(nameof(symbol));
    }

    public override string ToString() => Symbol.Name;
}

/// <summary>Identifies a function-local temporary by allocation ordinal</summary>
public sealed class GimpleTemporaryValue : GimplePlace
{
    public override GimpleNodeKind Kind => GimpleNodeKind.TemporaryValue;

    public int Ordinal { get; }
    public string Name { get; }

    public GimpleTemporaryValue(int ordinal, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax, type)
    {
        if (ordinal < 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal));

        Ordinal = ordinal;
        Name = $"_t{Ordinal.ToString(CultureInfo.InvariantCulture)}";
    }

    public override string ToString() => Name;
}

/// <summary>Represents a typed compile-time value</summary>
public sealed class GimpleConstantValue : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ConstantValue;

    public object? Value { get; }

    public GimpleConstantValue(object? value, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax, type)
    {
        Value = value;
    }

    public override string ToString() => Value?.ToString() ?? "null";
}

/// <summary>Applies a unary tree code to one operand inside a constant expression</summary>
/// <remarks>Gimplified code carries unary operations as assignment subcodes instead</remarks>
public sealed class GimpleUnaryExpression : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.UnaryExpression;

    public GimpleTreeCode Code { get; }
    public GimpleValue Operand { get; }

    public GimpleUnaryExpression(GimpleTreeCode code, GimpleValue operand, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? operand?.Syntax, type)
    {
        Code = code;
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
    }

    public override string ToString()
        => $"{GimpleOperators.Spelling(Code)}{Operand}";
}

/// <summary>Applies a binary tree code to two operands inside a constant expression</summary>
/// <remarks>Gimplified code carries binary operations as assignment subcodes instead</remarks>
public sealed class GimpleBinaryExpression : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.BinaryExpression;

    public GimpleValue Left { get; }
    public GimpleTreeCode Code { get; }
    public GimpleValue Right { get; }

    public GimpleBinaryExpression(GimpleValue left, GimpleTreeCode code, GimpleValue right, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? left?.Syntax ?? right?.Syntax, type)
    {
        Left = left ?? throw new ArgumentNullException(nameof(left));
        Code = code;
        Right = right ?? throw new ArgumentNullException(nameof(right));
    }

    public override string ToString()
        => $"{Left} {GimpleOperators.Spelling(Code)} {Right}";
}

/// <summary>Preserves a semantic conversion around a lowered operand</summary>
public sealed class GimpleConversionExpression : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ConversionExpression;

    public GimpleValue Operand { get; }
    public GimpleConversionKind ConversionKind { get; }
    /// <summary>Gets the tree code the conversion lowers to</summary>
    public GimpleTreeCode Code { get; }

    public GimpleConversionExpression(GimpleValue operand, QualifiedType type, GimpleConversionKind conversionKind, SyntaxNode? syntax = null)
        : base(syntax ?? operand?.Syntax, type)
    {
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        ConversionKind = conversionKind;
        Code = conversionKind switch
        {
            GimpleConversionKind.ArrayToPointer or GimpleConversionKind.FunctionToPointer => GimpleTreeCode.AddrExpr,
            GimpleConversionKind.Identity or GimpleConversionKind.LValueToRValue => GimpleTreeCode.NopExpr,
            GimpleConversionKind.Error => GimpleTreeCode.ErrorMark,
            _ => GimpleOperators.ConversionCode(Operand.Type, Type),
        };
    }
}

/// <summary>Represents an explicit cast to the node type</summary>
public sealed class GimpleCastExpression : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.CastExpression;

    public GimpleValue Operand { get; }

    public GimpleCastExpression(GimpleValue operand, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? operand?.Syntax, type)
    {
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
    }
}

/// <summary>Produces the address of an assignable place</summary>
public sealed class GimpleAddressOfExpression : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.AddressOfExpression;

    public GimplePlace Target { get; }

    public GimpleAddressOfExpression(GimplePlace target, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? target?.Syntax, type)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
    }
}

/// <summary>Identifies storage reached through a pointer value</summary>
public sealed class GimpleIndirectExpression : GimplePlace
{
    public override GimpleNodeKind Kind => GimpleNodeKind.IndirectExpression;

    public GimpleValue Address { get; }

    public GimpleIndirectExpression(GimpleValue address, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? address?.Syntax, type)
    {
        Address = address ?? throw new ArgumentNullException(nameof(address));
    }
}

/// <summary>Identifies an indexed element of an aggregate or pointer value</summary>
/// <remarks>Index may be null when source recovery omitted the index expression</remarks>
public sealed class GimpleElementAccessExpression : GimplePlace
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ElementAccessExpression;

    public GimpleValue Expression { get; }
    public GimpleValue? Index { get; }

    public GimpleElementAccessExpression(GimpleValue expression, GimpleValue? index, QualifiedType type, SyntaxNode? syntax = null)
        : base(syntax ?? expression?.Syntax ?? index?.Syntax, type)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
        Index = index;
    }
}

/// <summary>Identifies a named field reached through member access</summary>
public sealed class GimpleMemberAccessExpression : GimplePlace
{
    public override GimpleNodeKind Kind => GimpleNodeKind.MemberAccessExpression;

    public GimpleValue Expression { get; }
    /// <summary>Gets whether the base operand is a pointer rather than an aggregate place</summary>
    public bool ThroughPointer { get; }
    public SyntaxToken NameToken { get; }
    /// <summary>Gets the resolved field or null when binding failed</summary>
    public FieldSymbol? Field { get; }
    public string Name => Field?.Name ?? NameToken.Text ?? string.Empty;

    public GimpleMemberAccessExpression(
        GimpleValue expression,
        bool throughPointer,
        SyntaxToken nameToken,
        FieldSymbol? field,
        QualifiedType type,
        SyntaxNode? syntax = null)
        : base(syntax ?? expression?.Syntax, type)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
        ThroughPointer = throughPointer;
        NameToken = nameToken;
        Field = field;
    }

    public override string ToString()
        => ThroughPointer ? $"{Expression}->{Name}" : $"{Expression}.{Name}";
}

/// <summary>Represents an invalid value while preserving source and type shape</summary>
public sealed class GimpleErrorValue : GimpleValue
{
    public override GimpleNodeKind Kind => GimpleNodeKind.ErrorValue;

    public static GimpleErrorValue Instance { get; } = new GimpleErrorValue(null);

    public GimpleErrorValue(SyntaxNode? syntax)
        : base(syntax, new QualifiedType(CErrorType.Instance))
    {
    }
}

/// <summary>Answers the operand-shape questions the GIMPLE invariants are stated in terms of</summary>
public static class GimpleOperandRules
{
    /// <summary>Gets whether a value is a renamed register or a compile-time invariant</summary>
    /// <remarks>This is the operand shape a computation may consume once renaming has run</remarks>
    public static bool IsValue(GimpleValue value)
        => value is GimpleName or GimpleConstantValue or GimpleErrorValue ||
           (value is GimpleAddressOfExpression address && IsInvariantAddress(address));

    /// <summary>Gets whether a value is a register operand before renaming has run</summary>
    /// <remarks>Declarations still stand for registers until promotion decides otherwise</remarks>
    public static bool IsRegisterOperand(GimpleValue value)
        => IsValue(value) || value is GimpleSymbolValue or GimpleTemporaryValue;

    /// <summary>Gets whether a value denotes storage that can appear as an assignment target</summary>
    public static bool IsPlace(GimpleValue value)
        => value is GimplePlace;

    /// <summary>Gets whether a value is a memory reference tree rather than a register operand</summary>
    public static bool IsMemoryReference(GimpleValue value)
        => value is GimpleIndirectExpression or GimpleElementAccessExpression or GimpleMemberAccessExpression;

    /// <summary>Gets whether a value may stand on the single right-hand side of an assignment</summary>
    public static bool IsSingleRhs(GimpleValue value)
        => IsRegisterOperand(value) || IsMemoryReference(value) || value is GimpleAddressOfExpression;

    /// <summary>Gets whether an address operand is formed over a declaration rather than a computation</summary>
    public static bool IsInvariantAddress(GimpleAddressOfExpression address)
    {
        GimpleValue current = address.Target;
        while (true)
        {
            switch (current)
            {
                case GimpleSymbolValue:
                case GimpleTemporaryValue:
                    return true;
                case GimpleMemberAccessExpression member:
                    current = member.Expression;
                    continue;
                case GimpleElementAccessExpression element:
                    if (element.Index is not null && element.Index is not GimpleConstantValue)
                        return false;
                    current = element.Expression;
                    continue;
                default:
                    return false;
            }
        }
    }
}
