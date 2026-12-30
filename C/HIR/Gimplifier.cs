using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace Cnidaria.C;

/// <summary>Lowers bound declarations and expressions into explicit blocks and temporaries</summary>
internal sealed class Gimplifier
{
    private readonly TypeCatalog _types = TypeCatalog.Instance;

    // Function-local lowering state is reset before each definition
    private readonly Dictionary<LabelSymbol, GimpleLabel> _labels = new();
    private readonly Dictionary<LabelSymbol, GimpleLabel> _labelAddresses = new();
    private GimpleTemporaryValue? _indirectGotoTarget;
    private GimpleLabel? _indirectGotoLabel;
    private readonly Stack<GimpleLabel> _breakTargets = new();
    private readonly Stack<GimpleLabel> _continueTargets = new();
    private readonly Stack<SwitchContext> _switches = new();
    private readonly List<BlockBuilder> _blocks = new();
    private readonly List<GimpleTemporaryValue> _temporaries = new();

    private FunctionSymbol? _currentFunction;
    private BlockBuilder? _currentBlock;
    private int _labelOrdinal;
    private int _temporaryOrdinal;

    private readonly Dictionary<Symbol, VariableSymbol> _staticLocals = new();
    private readonly List<GimpleNode> _hoistedStatics = new();
    private int _compoundLiterals;

    private readonly TargetInfo _target;
    private IReadOnlyDictionary<VariableArrayType, BoundExpression> _boundLengths = new Dictionary<VariableArrayType, BoundExpression>();

    private readonly Dictionary<VariableArrayType, GimpleValue> _lengths = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Symbol, GimpleValue> _variableArrays = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Symbol> _localVariables = new(ReferenceEqualityComparer.Instance);
    private readonly List<StackRegion> _stackRegions = new();
    private readonly Dictionary<LabelSymbol, ImmutableArray<BoundDeclaration>> _labelRegions = new();
    private readonly Dictionary<GimpleLabel, int> _jumpTargetRegionDepths = new();
    private readonly Dictionary<RuntimeIntrinsicKind, FunctionSymbol> _stackIntrinsics = new();
    private bool _declaresVariableArrays;
    private GimpleValue? _stackTop;
    private AtomicEmitter? _atomics;

    private readonly record struct StackRegion(BoundDeclaration Declaration, GimpleValue SavedStack);

    private Gimplifier(TargetInfo target)
    {
        _target = target ?? TargetInfo.Default;
    }

    /// <summary>Lowers a semantic model into a lowered tree</summary>
    internal static GimpleTree Lower(SemanticModel semanticModel)
    {
        if (semanticModel is null)
            throw new ArgumentNullException(nameof(semanticModel));

        return Lower(semanticModel.GetBoundTree());
    }

    /// <summary>Lowers all bound top-level members</summary>
    /// <remarks>Preserves source order</remarks>
    private static GimpleTree Lower(BoundTree boundTree)
    {
        if (boundTree is null)
            throw new ArgumentNullException(nameof(boundTree));

        var lowerer = new Gimplifier(boundTree.SemanticModel.Compilation.Options.Target);
        lowerer._boundLengths = boundTree.VariableLengths;
        var members = ImmutableArray.CreateBuilder<GimpleNode>();

        foreach (var member in boundTree.Root.Members)
        {
            boundTree.SemanticModel.Compilation.Options.CancellationToken.ThrowIfCancellationRequested();
            members.Add(lowerer.LowerTopLevelMember(member));
            members.AddRange(lowerer._hoistedStatics);
            lowerer._hoistedStatics.Clear();
        }

        return new GimpleTree(boundTree.SemanticModel, members.ToImmutable(), boundTree.Diagnostics);
    }

    private GimpleNode LowerTopLevelMember(BoundNode node)
    {
        switch (node)
        {
            case BoundFunctionDefinition function:
                return LowerFunction(function);

            case BoundDeclaration declaration:
                return LowerGlobalDeclaration(declaration);

            case BoundStaticAssertDeclaration staticAssert:
                return new GimpleStaticAssertDeclaration(
                    staticAssert.Syntax,
                    LowerStaticExpression(staticAssert.Condition),
                    staticAssert.Message is null ? null : LowerStaticExpression(staticAssert.Message));

            default:
                return new GimpleSkippedDeclaration(node.Syntax);
        }
    }

    private GimpleGlobalDeclaration LowerGlobalDeclaration(BoundDeclaration declaration)
    {
        var declarators = ImmutableArray.CreateBuilder<GimpleVariableDeclaration>();
        foreach (var declarator in declaration.Declarators)
            declarators.Add(LowerVariableDeclaration(declarator, declaration.StorageClass, includeInitializer: true));

        return new GimpleGlobalDeclaration(
            declaration.Syntax,
            declaration.StorageClass,
            declarators.ToImmutable());
    }

    private GimpleVariableDeclaration LowerVariableDeclaration(
        BoundDeclarator declarator,
        StorageClass storageClass,
        bool includeInitializer)
    {
        var initializer = includeInitializer && declarator.Initializer is not null
            ? LowerInitializerForDeclaration(declarator.Initializer)
            : null;

        return new GimpleVariableDeclaration(
            declarator.Symbol,
            declarator.Type,
            storageClass,
            initializer,
            declarator.Syntax);
    }

    // Global initializers are represented without emitting function statements
    private GimpleInitializer LowerInitializerForDeclaration(BoundInitializer initializer)
    {
        switch (initializer)
        {
            case BoundExpressionInitializer expressionInitializer when IntegerConstantEvaluator.TryGetCompoundLiteral(expressionInitializer.Expression, out BoundInitializer? literal):
                return LowerInitializerForDeclaration(literal);

            case BoundExpressionInitializer expressionInitializer:
                return new GimpleExpressionInitializer(
                    expressionInitializer.Syntax,
                    expressionInitializer.TargetType,
                    LowerStaticExpression(expressionInitializer.Expression));

            case BoundInitializerList initializerList:
                {
                    var items = ImmutableArray.CreateBuilder<GimpleInitializerListItem>();
                    foreach (var item in initializerList.Items)
                    {
                        items.Add(new GimpleInitializerListItem(
                            item.Syntax,
                            item.Designators,
                            LowerInitializerForDeclaration(item.Initializer),
                            item.ElementIndex));
                    }

                    var list = PlaceInitializerItems(new GimpleInitializerList(
                        initializerList.Syntax,
                        initializerList.TargetType,
                        items.ToImmutable()));

                    return TryPackBitFieldImage(list, out var packed) ? packed : list;
                }

            default:
                return new GimpleExpressionInitializer(
                    initializer.Syntax,
                    initializer.TargetType,
                    CreateZeroValue(initializer.TargetType, initializer.Syntax));
        }
    }

    /// <summary>Rewrites a tag that packs bit-fields as the bytes it occupies, which every back end already emits</summary>
    private bool TryPackBitFieldImage(GimpleInitializerList list, out GimpleInitializer packed)
    {
        packed = list;
        if (list.TargetType.Type is not TagType tag || !HasBitFields(tag.Symbol))
            return false;

        var size = _target.SizeOf(list.TargetType);
        if (size <= 0)
            return false;

        var image = new byte[size];
        if (!TryWriteInitializerImage(list, image, 0))
            return false;

        var byteType = _types.Builtin(BuiltinTypeKind.UnsignedChar);
        var items = ImmutableArray.CreateBuilder<GimpleInitializerListItem>(size);
        foreach (var value in image)
        {
            items.Add(new GimpleInitializerListItem(
                list.Syntax,
                ImmutableArray<DesignatorSyntax>.Empty,
                new GimpleExpressionInitializer(list.Syntax, byteType, new GimpleConstantValue((long)value, byteType, list.Syntax))));
        }

        packed = new GimpleInitializerList(list.Syntax, list.TargetType, items.ToImmutable(), isByteImage: true);
        return true;
    }

    private static bool HasBitFields(TagSymbol symbol)
    {
        foreach (var field in symbol.Fields)
        {
            if (field.IsBitField)
                return true;
        }

        return false;
    }

    private bool TryWriteInitializerImage(GimpleInitializer initializer, byte[] image, int offset)
    {
        switch (initializer)
        {
            case GimpleExpressionInitializer expression:
                return TryWriteConstantImage(expression.TargetType, expression.Expression, image, offset, bitOffset: 0, bitWidth: 0);

            case GimpleInitializerList list when list.TargetType.Type is ArrayType array:
                {
                    var elementSize = Math.Max(1, _target.SizeOf(array.ElementType));
                    foreach (var item in list.Items)
                    {
                        if (!item.Designators.IsEmpty || item.ElementIndex < 0)
                            return false;
                        if (!TryWriteInitializerImage(item.Initializer, image, checked(offset + (int)item.ElementIndex * elementSize)))
                            return false;
                    }

                    return true;
                }

            case GimpleInitializerList list when list.TargetType.Type is TagType tag:
                {
                    var members = tag.Symbol.Fields;
                    var index = 0;
                    foreach (var item in list.Items)
                    {
                        if (!item.Designators.IsEmpty)
                            return false;
                        // An unnamed bit-field takes no initializer
                        while (index < members.Length && members[index].IsBitField && members[index].Name.Length == 0)
                            index++;
                        if (index >= members.Length)
                            return false;

                        var member = members[index++];
                        var placement = _target.GetFieldPlacement(member);
                        var memberOffset = checked(offset + placement.ByteOffset);
                        if (member.IsBitField)
                        {
                            if (item.Initializer is not GimpleExpressionInitializer bits ||
                                !TryWriteConstantImage(member.Type, bits.Expression, image, memberOffset, placement.BitOffset, placement.BitWidth))
                            {
                                return false;
                            }

                            continue;
                        }

                        if (!TryWriteInitializerImage(item.Initializer, image, memberOffset))
                            return false;
                    }

                    return true;
                }

            default:
                return false;
        }
    }

    private bool TryWriteConstantImage(QualifiedType type, GimpleValue value, byte[] image, int offset, int bitOffset, int bitWidth)
    {
        while (value is GimpleConversionExpression conversion)
            value = conversion.Operand;
        if (value is not GimpleConstantValue constant)
            return false;

        var size = Math.Max(1, _target.SizeOf(type));
        if (offset < 0 || checked(offset + size) > image.Length)
            return false;

        if (constant.Value is string)
            return false;

        UInt128 bits;
        if (GimpleTypes.IsFloating(type))
        {
            if (bitWidth != 0)
                return false;
            var number = Convert.ToDouble(constant.Value ?? 0, CultureInfo.InvariantCulture);
            bits = size == 4
                ? BitConverter.ToUInt32(BitConverter.GetBytes((float)number), 0)
                : BitConverter.ToUInt64(BitConverter.GetBytes(number), 0);
        }
        else
        {
            bits = IntegerConstantEvaluator.Bits128(constant.Value);
        }

        if (bitWidth != 0)
        {
            bits = (bits & MaskBits(bitWidth)) << bitOffset;
            size = Math.Max(1, _target.SizeOf(type));
        }
        else if (size < 8)
        {
            bits &= MaskBits(size * 8);
        }

        for (var i = 0; i < size; i++)
        {
            var shift = _target.Endianness == TargetEndianness.Little ? i * 8 : (size - 1 - i) * 8;
            image[offset + i] |= (byte)((bits >> shift) & 0xFF);
        }

        return true;
    }

    /// <summary>Lowers one function into labeled blocks and allocated temporaries</summary>
    private GimpleFunctionDefinition LowerFunction(BoundFunctionDefinition function)
    {
        ResetFunctionState(function.Symbol);

        var entry = CreateGeneratedLabel("entry");
        StartBlock(entry);
        CollectLabelRegions(function.Body, ImmutableArray<BoundDeclaration>.Empty);
        if (_declaresVariableArrays && !CanMoveStackBack)
            InitializeStackTop(function.Syntax);
        if (function.Symbol?.FunctionType is FunctionType functionType)
        {
            foreach (var parameter in functionType.Parameters)
                EvaluateVariableLengths(parameter.Type, function.Syntax);
        }
        LowerCompoundStatement(function.Body);

        if (!IsCurrentBlockTerminated())
        {
            GimpleValue? expression = null;
            var returnType = function.Symbol?.FunctionType?.ReturnType;
            if (returnType.HasValue &&
                returnType.Value.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Int &&
                function.Symbol?.Name == "main")
            {
                expression = CreateZeroValue(returnType.Value, function.Syntax);
            }

            Emit(new GimpleReturnStatement(function.Symbol, expression, function.Syntax));
        }

        EmitIndirectGotoBlocks();

        var blocks = _blocks.Select(static block => block.ToImmutable()).ToImmutableArray();
        return new GimpleFunctionDefinition(
            function.Syntax,
            function.Symbol,
            _temporaries.ToImmutableArray(),
            blocks,
            entry);
    }

    private void ResetFunctionState(FunctionSymbol? function)
    {
        _currentFunction = function;
        _labels.Clear();
        _labelAddresses.Clear();
        _indirectGotoTarget = null;
        _indirectGotoLabel = null;
        _breakTargets.Clear();
        _continueTargets.Clear();
        _switches.Clear();
        _blocks.Clear();
        _temporaries.Clear();
        _currentBlock = null;
        _labelOrdinal = 0;
        _temporaryOrdinal = 0;
        _lengths.Clear();
        _variableArrays.Clear();
        _localVariables.Clear();
        _stackRegions.Clear();
        _labelRegions.Clear();
        _jumpTargetRegionDepths.Clear();
        _declaresVariableArrays = false;
        _stackTop = null;
    }

    private void LowerNode(BoundNode node)
    {
        switch (node)
        {
            case BoundDeclaration declaration:
                LowerLocalDeclaration(declaration);
                break;

            case BoundStaticAssertDeclaration:
            case BoundSkippedDeclaration:
                break;

            case BoundStatement statement:
                LowerStatement(statement);
                break;

            default:
                Emit(new GimpleNopStatement(node.Syntax));
                break;
        }
    }

    private void LowerStatement(BoundStatement statement)
    {
        switch (statement)
        {
            case BoundCompoundStatement compound:
                LowerCompoundStatement(compound);
                break;

            case BoundIfStatement ifStatement:
                LowerIfStatement(ifStatement);
                break;

            case BoundSwitchStatement switchStatement:
                LowerSwitchStatement(switchStatement);
                break;

            case BoundWhileStatement whileStatement:
                LowerWhileStatement(whileStatement);
                break;

            case BoundDoStatement doStatement:
                LowerDoStatement(doStatement);
                break;

            case BoundForStatement forStatement:
                LowerForStatement(forStatement);
                break;

            case BoundBreakStatement breakStatement:
                EmitJump(GetBreakTarget(), breakStatement.Syntax);
                break;

            case BoundContinueStatement continueStatement:
                EmitJump(GetContinueTarget(), continueStatement.Syntax);
                break;

            case BoundGotoStatement gotoStatement:
                if (gotoStatement.Label is not null)
                    RestoreStackForLabel(gotoStatement.Label, gotoStatement.Syntax);
                Emit(new GimpleGotoStatement(GetLabel(gotoStatement.Label), gotoStatement.Syntax));
                break;

            case BoundIndirectGotoStatement indirectGoto:
                {
                    var type = new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Void)));
                    GimpleValue target = EmitConvert(LowerExpression(indirectGoto.Expression), type, indirectGoto.Syntax);
                    _indirectGotoTarget ??= CreateTemporary(type, indirectGoto.Syntax);
                    _indirectGotoLabel ??= CreateGeneratedLabel("indirect_goto");
                    EmitStore(_indirectGotoTarget, target, indirectGoto.Syntax);
                    Emit(new GimpleGotoStatement(_indirectGotoLabel, indirectGoto.Syntax));
                    break;
                }

            case BoundLabelStatement labelStatement:
                StartBlock(GetLabel(labelStatement.Label, labelStatement.Syntax));
                LowerStatement(labelStatement.Statement);
                break;

            case BoundCaseStatement caseStatement:
                StartBlock(GetCaseLabel(caseStatement));
                LowerStatement(caseStatement.Statement);
                break;

            case BoundDefaultStatement defaultStatement:
                StartBlock(GetDefaultLabel(defaultStatement));
                LowerStatement(defaultStatement.Statement);
                break;

            case BoundReturnStatement returnStatement:
                LowerReturnStatement(returnStatement);
                break;

            case BoundExpressionStatement expressionStatement:
                LowerExpressionForSideEffects(expressionStatement.Expression);
                break;

            case BoundAsmStatement asmStatement:
                LowerAsmStatement(asmStatement);
                break;

            case BoundEmptyStatement emptyStatement:
                Emit(new GimpleNopStatement(emptyStatement.Syntax));
                break;

            case BoundErrorStatement errorStatement:
                Emit(new GimpleNopStatement(errorStatement.Syntax));
                break;

            default:
                Emit(new GimpleNopStatement(statement.Syntax));
                break;
        }
    }

    /// <summary>Lowers assembly operands and creates a fallthrough block for goto assembly</summary>
    private void LowerAsmStatement(BoundAsmStatement statement)
    {
        var outputs = ImmutableArray.CreateBuilder<GimpleAsmOperand>();
        foreach (var output in statement.Outputs)
        {
            var target = LowerPlace(output.Expression);
            outputs.Add(new GimpleAsmOperand(
                output.Name,
                output.Constraint,
                target,
                output.IsReadWrite ? target : null,
                isOutput: true,
                output.IsReadWrite,
                output.Syntax));
        }

        var inputs = ImmutableArray.CreateBuilder<GimpleAsmOperand>();
        foreach (var input in statement.Inputs)
        {
            inputs.Add(new GimpleAsmOperand(
                input.Name,
                input.Constraint,
                target: null,
                LowerExpression(input.Expression),
                isOutput: false,
                isReadWrite: false,
                input.Syntax));
        }

        var labels = statement.GotoLabels.Select(label => GetLabel(label)).ToImmutableArray();
        Emit(new GimpleAsmStatement(
            statement.Text,
            statement.IsVolatile,
            statement.IsInline,
            statement.IsGoto,
            outputs.ToImmutable(),
            inputs.ToImmutable(),
            statement.Clobbers,
            labels,
            statement.Syntax));

        if (statement.IsGoto)
            StartBlock(CreateGeneratedLabel("asm_fallthrough"));
    }

    private void LowerCompoundStatement(BoundCompoundStatement statement)
    {
        var regionDepth = _stackRegions.Count;
        foreach (var member in statement.Members)
            LowerNode(member);
        CloseStackRegions(regionDepth, statement.Syntax);
    }

    // Emit storage declarations before executable initialization
    private void LowerLocalDeclaration(BoundDeclaration declaration)
    {
        if (DeclaresVariableArray(declaration))
            _stackRegions.Add(new StackRegion(declaration, EmitStackSave(declaration.Syntax)));

        foreach (var declarator in declaration.Declarators)
        {
            if (declaration.StorageClass == StorageClass.Static && declarator.Symbol is VariableSymbol variable)
            {
                HoistStaticLocal(declaration, declarator, variable);
                continue;
            }

            if (ArrayType.IsVariablyModified(declarator.Type))
            {
                EvaluateVariableLengths(declarator.Type, declarator.Syntax);
                if (declaration.StorageClass == StorageClass.Typedef)
                    continue;
                if (declarator.Symbol is VariableSymbol array && ArrayType.HasVariableSize(declarator.Type))
                {
                    var storage = EmitStackAllocate(VariableSize(declarator.Type, declarator.Syntax), declarator.Syntax);
                    _variableArrays[array] = Materialize(EmitConvert(storage, ElementPointerType(declarator.Type), declarator.Syntax));
                    continue;
                }
            }

            if (declarator.Symbol is VariableSymbol local)
                _localVariables.Add(local);
            Emit(new GimpleDeclarationStatement(
                LowerVariableDeclaration(declarator, declaration.StorageClass, includeInitializer: false)));

            if (declarator.Symbol is not TypedSymbol typedSymbol || declarator.Initializer is null)
                continue;

            var target = new GimpleSymbolValue(typedSymbol, typedSymbol.Type, declarator.Syntax);
            LowerInitializer(target, declarator.Initializer);
        }
    }

    // A dot keeps the object's own name from meeting any C identifier in the same unit
    private void HoistStaticLocal(BoundDeclaration declaration, BoundDeclarator declarator, VariableSymbol variable)
    {
        var hoisted = new VariableSymbol(variable.Name + "." + _staticLocals.Count.ToString(CultureInfo.InvariantCulture),
            variable.Type, StorageClass.Static, variable.DeclaringSyntax) { Alignment = variable.Alignment };
        _staticLocals.Add(variable, hoisted);
        var initializer = declarator.Initializer is null ? null : LowerInitializerForDeclaration(declarator.Initializer);
        _hoistedStatics.Add(new GimpleGlobalDeclaration(declaration.Syntax, StorageClass.Static, ImmutableArray.Create(
            new GimpleVariableDeclaration(hoisted, declarator.Type, StorageClass.Static, initializer, declarator.Syntax))));
    }

    private Symbol Resolve(Symbol symbol)
        => _staticLocals.TryGetValue(symbol, out var hoisted) ? hoisted : symbol;

    /// <summary>Emits executable initialization for a local place</summary>
    private void LowerInitializer(GimplePlace target, BoundInitializer initializer, bool zeroed = false)
    {
        switch (initializer)
        {
            case BoundExpressionInitializer expressionInitializer
                when target.Type.Type is ArrayType arrayType && expressionInitializer.Expression.ConstantValue is string text:
                LowerStringArrayInitializer(target, arrayType, text, expressionInitializer.Syntax);
                break;

            case BoundExpressionInitializer expressionInitializer:
                {
                    GimpleValue value = LowerRValue(expressionInitializer.Expression);
                    if (!TryRetarget(target, value))
                        EmitStore(target, value, expressionInitializer.Syntax);
                    break;
                }

            case BoundInitializerList initializerList:
                LowerInitializerList(target, initializerList, zeroed);
                break;

            default:
                EmitZeroInitialize(target, initializer.Syntax);
                break;
        }
    }

    // Zero-fill first so truncation and the optional terminator need no special tail handling
    private void LowerStringArrayInitializer(GimplePlace target, ArrayType arrayType, string text, SyntaxNode? syntax)
    {
        EmitZeroInitialize(target, syntax);
        if (!arrayType.Length.HasValue)
            return;

        var bytes = NarrowStringEncoding.GetBytes(text);
        var count = Math.Min(arrayType.Length.Value, (long)bytes.Length + 1L);
        for (long index = 0; index < count; index++)
        {
            var value = index < bytes.Length ? bytes[index] : (byte)0;
            var element = CreateElementAccess(target, index, arrayType.ElementType, syntax);
            EmitStore(element, new GimpleConstantValue(value, arrayType.ElementType, syntax), syntax);
        }
    }

    /// <summary>Zero-fills the destination unless the items cover it, then applies them in source order</summary>
    private void LowerInitializerList(GimplePlace target, BoundInitializerList initializer, bool zeroed)
    {
        if (!zeroed && !InitializesEveryMember(target.Type, initializer))
            EmitZeroInitialize(target, initializer.Syntax);

        switch (target.Type.Type)
        {
            case ArrayType arrayType:
                LowerArrayInitializerList(target, arrayType, initializer);
                break;

            case TagType tagType when tagType.Symbol.TagKind == TagKind.Struct:
                LowerStructInitializerList(target, tagType.Symbol, initializer);
                break;

            case TagType tagType when tagType.Symbol.TagKind == TagKind.Union:
                LowerUnionInitializerList(target, tagType.Symbol, initializer);
                break;

            default:
                LowerScalarInitializerList(target, initializer);
                break;
        }
    }

    // Padding and unnamed members stay indeterminate, so a list that writes every named leaf needs no zero fill
    private static bool InitializesEveryMember(QualifiedType type, BoundInitializer initializer)
    {
        if (initializer is BoundExpressionInitializer expression)
        {
            return type.Type switch
            {
                ArrayType => expression.Expression.ConstantValue is string,
                TagType tag => expression.Expression.Type.Type is TagType source && ReferenceEquals(tag.Symbol, source.Symbol),
                _ => true,
            };
        }
        if (initializer is not BoundInitializerList list)
            return false;
        foreach (var item in list.Items)
        {
            if (item.Designators.Length != 0)
                return false;
        }

        switch (type.Type)
        {
            case ArrayType array when array.Length is long length:
                if (list.Items.Length < length)
                    return false;
                for (var i = 0; i < length; i++)
                {
                    if (!InitializesEveryMember(array.ElementType, list.Items[i].Initializer))
                        return false;
                }
                return true;

            case TagType tagType when tagType.Symbol is TagSymbol tag && tag.TagKind == TagKind.Struct && tag.IsComplete:
                if (list.Items.Length < tag.Fields.Length)
                    return false;
                for (var i = 0; i < tag.Fields.Length; i++)
                {
                    if (tag.Fields[i].Name.Length == 0 || !InitializesEveryMember(tag.Fields[i].Type, list.Items[i].Initializer))
                        return false;
                }
                return true;

            case ArrayType:
            case TagType:
                return false;

            default:
                return list.Items.Length != 0 && InitializesEveryMember(type, list.Items[0].Initializer);
        }
    }

    private void LowerScalarInitializerList(GimplePlace target, BoundInitializerList initializer)
    {
        if (initializer.Items.Length == 0)
            return;

        var first = initializer.Items[0];
        if (first.Designators.Length != 0)
        {
            if (TryApplyDesignators(target, target.Type, first.Designators, out var designatedTarget, out _))
                LowerInitializer(designatedTarget, first.Initializer, zeroed: true);

            return;
        }

        LowerInitializer(target, first.Initializer, zeroed: true);
    }

    private void LowerArrayInitializerList(GimplePlace target, ArrayType arrayType, BoundInitializerList initializer)
    {
        var nextIndex = 0L;

        foreach (var item in initializer.Items)
        {
            if (item.Designators.Length != 0)
            {
                // A single index the binder already folded needs no second look at the syntax
                if (item.Designators.Length == 1 && item.ElementIndex >= 0)
                {
                    LowerInitializer(
                        CreateElementAccess(target, item.ElementIndex, arrayType.ElementType, item.Syntax),
                        item.Initializer, zeroed: true);
                    nextIndex = item.ElementIndex + 1;
                    continue;
                }

                if (TryApplyDesignators(target, target.Type, item.Designators, out var designatedTarget, out _))
                {
                    LowerInitializer(designatedTarget, item.Initializer, zeroed: true);

                    if (TryGetFirstArrayDesignatorIndex(item.Designators, out var index))
                        nextIndex = index + 1;
                }

                continue;
            }

            if (arrayType.Length.HasValue && nextIndex >= arrayType.Length.Value)
                continue;

            var elementTarget = CreateElementAccess(target, nextIndex, arrayType.ElementType, item.Syntax);
            LowerInitializer(elementTarget, item.Initializer, zeroed: true);
            nextIndex++;
        }
    }

    private void LowerStructInitializerList(GimplePlace target, TagSymbol tag, BoundInitializerList initializer)
    {
        var fields = tag.Fields;
        var nextField = 0;

        foreach (var item in initializer.Items)
        {
            if (item.Designators.Length != 0)
            {
                if (TryApplyDesignators(target, target.Type, item.Designators, out var designatedTarget, out _))
                {
                    LowerInitializer(designatedTarget, item.Initializer, zeroed: true);

                    if (TryGetFirstFieldDesignator(tag, item.Designators, out var firstField))
                        nextField = Math.Min(firstField.Ordinal + 1, fields.Length);
                }

                continue;
            }

            while (nextField < fields.Length && fields[nextField].IsUnnamedBitField)
                nextField++;
            if (nextField >= fields.Length)
                continue;

            var field = fields[nextField++];
            var fieldTarget = CreateMemberAccess(target, field, item.Syntax);
            LowerInitializer(fieldTarget, item.Initializer, zeroed: true);
        }
    }

    private void LowerUnionInitializerList(GimplePlace target, TagSymbol tag, BoundInitializerList initializer)
    {
        if (initializer.Items.Length == 0)
            return;

        foreach (var item in initializer.Items)
        {
            if (item.Designators.Length != 0)
            {
                if (TryApplyDesignators(target, target.Type, item.Designators, out var designatedTarget, out _))
                    LowerInitializer(designatedTarget, item.Initializer, zeroed: true);

                continue;
            }

            var first = tag.Fields.FirstOrDefault(static field => !field.IsUnnamedBitField);
            if (first is null)
                continue;

            var fieldTarget = CreateMemberAccess(target, first, item.Syntax);
            LowerInitializer(fieldTarget, item.Initializer, zeroed: true);
        }
    }

    private void EmitZeroInitialize(GimplePlace target, SyntaxNode? syntax)
    {
        if (IsAggregateType(target.Type))
        {
            Emit(GimpleAssignStatement.Constructor(GimplifyReference(target), syntax));
            return;
        }

        EmitStore(target, CreateZeroValue(target.Type, syntax), syntax);
    }

    private GimpleConstantValue CreateZeroValue(QualifiedType type, SyntaxNode? syntax)
    {
        object value = 0;

        if (type.Type is BuiltinType builtin &&
            builtin.BuiltinKind is BuiltinTypeKind.Float or BuiltinTypeKind.Double or BuiltinTypeKind.LongDouble)
        {
            value = 0.0;
        }

        return new GimpleConstantValue(value, type.IsError ? _types.Builtin(BuiltinTypeKind.Int) : type, syntax);
    }

    private static bool IsAggregateType(QualifiedType type)
    {
        if (type.Type is ArrayType)
            return true;

        return type.Type is TagType tagType &&
               tagType.Symbol.TagKind is TagKind.Struct or TagKind.Union;
    }

    /// <summary>Resolves a designator chain into a nested assignable place</summary>
    private bool TryApplyDesignators(
        GimplePlace root,
        QualifiedType rootType,
        ImmutableArray<DesignatorSyntax> designators,
        out GimplePlace target,
        out QualifiedType targetType)
    {
        target = root;
        targetType = rootType;

        foreach (var designator in designators)
        {
            switch (designator)
            {
                case FieldDesignatorSyntax fieldDesignator:
                    {
                        if (!TryFindFieldPath(targetType, fieldDesignator.NameToken.Text, out var path))
                            return false;

                        foreach (var field in path)
                            target = CreateMemberAccess(target, field, fieldDesignator);

                        targetType = path[^1].Type;
                        break;
                    }

                case ArrayDesignatorSyntax arrayDesignator:
                    {
                        if (targetType.Type is not ArrayType arrayType ||
                            !TryEvaluateIntegerConstantExpression(arrayDesignator.Expression, out var index))
                        {
                            return false;
                        }

                        target = CreateElementAccess(target, index, arrayType.ElementType, arrayDesignator);
                        targetType = arrayType.ElementType;
                        break;
                    }

                default:
                    return false;
            }
        }

        return true;
    }

    /// <summary>Finds a direct or anonymous aggregate field path by name</summary>
    private static bool TryFindFieldPath(QualifiedType aggregateType, string name, out ImmutableArray<FieldSymbol> path)
    {
        path = ImmutableArray<FieldSymbol>.Empty;

        if (aggregateType.Type is not TagType tagType ||
            tagType.Symbol.TagKind is not TagKind.Struct and not TagKind.Union)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<FieldSymbol>();
        if (!TryFindFieldPath(tagType.Symbol, name, new HashSet<TagSymbol>(), builder))
            return false;

        path = builder.ToImmutable();
        return path.Length != 0;
    }

    // Track visited tags so recursive anonymous aggregates cannot cycle
    private static bool TryFindFieldPath(
        TagSymbol tag,
        string name,
        HashSet<TagSymbol> visited,
        ImmutableArray<FieldSymbol>.Builder path)
    {
        if (!visited.Add(tag))
            return false;

        foreach (var field in tag.Fields)
        {
            if (field.Name == name)
            {
                path.Add(field);
                return true;
            }
        }

        foreach (var field in tag.Fields)
        {
            if (field.Name.Length != 0 ||
                field.Type.Type is not TagType anonymousTag ||
                anonymousTag.Symbol.TagKind is not TagKind.Struct and not TagKind.Union)
            {
                continue;
            }

            var startLength = path.Count;
            path.Add(field);

            if (TryFindFieldPath(anonymousTag.Symbol, name, visited, path))
                return true;

            while (path.Count > startLength)
                path.RemoveAt(path.Count - 1);
        }

        return false;
    }

    private GimplePlace CreateMemberAccess(GimpleValue expression, FieldSymbol field, SyntaxNode? syntax)
    {
        var nameToken = syntax is FieldDesignatorSyntax namedFieldDesignator
            ? namedFieldDesignator.NameToken
            : CreateSyntheticToken(SyntaxKind.IdentifierToken, field.Name);

        return new GimpleMemberAccessExpression(
            expression,
            throughPointer: false,
            nameToken,
            field,
            field.Type,
            syntax);
    }

    private GimplePlace CreateElementAccess(GimpleValue expression, long index, QualifiedType elementType, SyntaxNode? syntax)
    {
        return new GimpleElementAccessExpression(
            expression,
            new GimpleConstantValue(index, _types.Builtin(BuiltinTypeKind.Long), syntax),
            elementType,
            syntax);
    }

    private static bool TryGetFirstFieldDesignator(
        TagSymbol tag,
        ImmutableArray<DesignatorSyntax> designators,
        out FieldSymbol field)
    {
        field = null!;

        if (designators.Length == 0 ||
            designators[0] is not FieldDesignatorSyntax fieldDesignator)
        {
            return false;
        }

        return tag.TryGetField(fieldDesignator.NameToken.Text, out field!) && field is not null;
    }

    /// <summary>A member of a static object: a whole initializer, or the members designators reached inside it</summary>
    private sealed class InitializerSlot
    {
        public GimpleInitializer? Value;
        public SortedDictionary<long, InitializerSlot>? Members;
    }

    /// <summary>Backends lay static data out by position, so designators resolve here with the last write winning</summary>
    private GimpleInitializerList PlaceInitializerItems(GimpleInitializerList list)
    {
        if (!IsAggregateType(list.TargetType) || list.Items.All(static item => item.Designators.IsEmpty))
            return list;

        var root = new InitializerSlot { Members = new SortedDictionary<long, InitializerSlot>() };
        long cursor = 0;
        foreach (var item in list.Items)
        {
            InitializerSlot? slot = root;
            var type = list.TargetType;
            if (item.Designators.IsEmpty)
            {
                if (!TryNextPositionalMember(type, item, ref cursor, out var key))
                    continue;
                slot = Descend(slot, type, key);
                type = MemberType(type, key);
            }

            for (var i = 0; i < item.Designators.Length; i++)
            {
                switch (item.Designators[i])
                {
                    case FieldDesignatorSyntax field when TryFindFieldPath(type, field.NameToken.Text, out var path):
                        // The binder resumes after a direct member only, and positional items were typed by that
                        if (i == 0 && path.Length == 1)
                            cursor = path[0].Ordinal + 1;
                        foreach (var member in path)
                        {
                            slot = Descend(slot, type, member.Ordinal);
                            type = member.Type;
                        }
                        break;

                    case ArrayDesignatorSyntax element when type.Type is ArrayType array:
                        // The binder folds the first index with the scope in reach, deeper ones fold here
                        var index = i == 0 && item.ElementIndex >= 0 ? item.ElementIndex
                            : TryEvaluateIntegerConstantExpression(element.Expression, out var folded) && folded >= 0 ? folded : -1;
                        if (index < 0 || array.Length is long length && index >= length)
                            return list;
                        if (i == 0)
                            cursor = index + 1;
                        slot = Descend(slot, type, index);
                        type = array.ElementType;
                        break;

                    default:
                        return list;
                }

                if (slot is null)
                    return list;
            }

            if (slot is null)
                return list;
            slot.Value = item.Initializer;
            slot.Members = null;
        }

        return (GimpleInitializerList)BuildPlacedInitializer(list.Syntax, list.TargetType, root);
    }

    private static bool TryNextPositionalMember(QualifiedType type, GimpleInitializerListItem item, ref long cursor, out long key)
    {
        switch (type.Type)
        {
            case ArrayType array:
                key = item.ElementIndex >= 0 ? item.ElementIndex : cursor;
                cursor = key + 1;
                return array.Length is not long length || key < length;

            case TagType union when union.Symbol.TagKind == TagKind.Union:
                key = union.Symbol.Fields.FirstOrDefault(static field => !field.IsUnnamedBitField)?.Ordinal ?? -1;
                return key >= 0;

            case TagType tag:
                var fields = tag.Symbol.Fields;
                while (cursor < fields.Length && fields[(int)cursor].IsUnnamedBitField)
                    cursor++;
                key = cursor;
                if (key >= fields.Length)
                    return false;
                cursor++;
                return true;

            default:
                key = -1;
                return false;
        }
    }

    private static QualifiedType MemberType(QualifiedType type, long key)
        => type.Type is ArrayType array ? array.ElementType : ((TagType)type.Type).Symbol.Fields[(int)key].Type;

    /// <summary>Returns the slot of one member, opening up a whole initializer already there, or null when it cannot be</summary>
    private static InitializerSlot? Descend(InitializerSlot? slot, QualifiedType type, long key)
    {
        if (slot is null)
            return null;
        if (slot.Value is not null)
        {
            if (slot.Value is not GimpleInitializerList whole || whole.IsByteImage)
                return null;
            slot.Members = new SortedDictionary<long, InitializerSlot>();
            long cursor = 0;
            foreach (var item in whole.Items)
            {
                var member = type.Type is TagType tag && tag.Symbol.TagKind == TagKind.Struct ? -1 : item.ElementIndex;
                if (member < 0 && !TryNextPositionalMember(type, item, ref cursor, out member))
                    continue;
                slot.Members[member] = new InitializerSlot { Value = item.Initializer };
            }
            slot.Value = null;
        }

        slot.Members ??= new SortedDictionary<long, InitializerSlot>();
        // A union holds the member written last
        if (type.Type is TagType tagType && tagType.Symbol.TagKind == TagKind.Union && !slot.Members.ContainsKey(key))
            slot.Members.Clear();
        if (!slot.Members.TryGetValue(key, out var result))
            slot.Members[key] = result = new InitializerSlot();
        return result;
    }

    private GimpleInitializer BuildPlacedInitializer(SyntaxNode? syntax, QualifiedType type, InitializerSlot slot)
    {
        if (slot.Value is not null)
            return slot.Value;

        var items = ImmutableArray.CreateBuilder<GimpleInitializerListItem>();
        var members = slot.Members ?? new SortedDictionary<long, InitializerSlot>();
        if (type.Type is TagType tag && tag.Symbol.TagKind == TagKind.Struct)
        {
            var last = members.Count == 0 ? -1 : members.Keys.Max();
            for (var index = 0; index <= last; index++)
            {
                var field = tag.Symbol.Fields[index];
                if (field.IsUnnamedBitField)
                    continue;
                items.Add(new GimpleInitializerListItem(syntax, ImmutableArray<DesignatorSyntax>.Empty,
                    members.TryGetValue(index, out var member)
                        ? BuildPlacedMember(syntax, field.Type, member)
                        : IsAggregateType(field.Type)
                            ? new GimpleInitializerList(syntax, field.Type, ImmutableArray<GimpleInitializerListItem>.Empty)
                            : new GimpleExpressionInitializer(syntax, field.Type, CreateZeroValue(field.Type, syntax))));
            }
        }
        else
        {
            foreach (var (key, member) in members)
                items.Add(new GimpleInitializerListItem(syntax, ImmutableArray<DesignatorSyntax>.Empty,
                    BuildPlacedMember(syntax, MemberType(type, key), member), key));
        }

        return new GimpleInitializerList(syntax, type, items.ToImmutable());
    }

    // A member list rebuilt here missed the packing its own lowering gave it
    private GimpleInitializer BuildPlacedMember(SyntaxNode? syntax, QualifiedType type, InitializerSlot slot)
    {
        var built = BuildPlacedInitializer(syntax, type, slot);
        return slot.Value is null && built is GimpleInitializerList list && TryPackBitFieldImage(list, out var packed) ? packed : built;
    }

    private static bool TryGetFirstArrayDesignatorIndex(
        ImmutableArray<DesignatorSyntax> designators,
        out long index)
    {
        index = 0;

        return designators.Length != 0 &&
               designators[0] is ArrayDesignatorSyntax arrayDesignator &&
               TryEvaluateIntegerConstantExpression(arrayDesignator.Expression, out index);
    }

    // Emit explicit branch targets and a common continuation block
    private void LowerIfStatement(BoundIfStatement statement)
    {
        var thenLabel = CreateGeneratedLabel("if_then");
        var elseLabel = statement.ElseStatement is null ? null : CreateGeneratedLabel("if_else");
        var endLabel = CreateGeneratedLabel("if_end");

        EmitConditional(statement.Condition, thenLabel, elseLabel ?? endLabel);

        StartBlock(thenLabel);
        LowerStatement(statement.ThenStatement);
        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(endLabel));

        if (statement.ElseStatement is not null && elseLabel is not null)
        {
            StartBlock(elseLabel);
            LowerStatement(statement.ElseStatement);
            if (!IsCurrentBlockTerminated())
                Emit(new GimpleGotoStatement(endLabel));
        }

        StartBlock(endLabel);
    }

    // Continue targets the test block while break targets the continuation
    private void LowerWhileStatement(BoundWhileStatement statement)
    {
        var testLabel = CreateGeneratedLabel("while_test");
        var bodyLabel = CreateGeneratedLabel("while_body");
        var endLabel = CreateGeneratedLabel("while_end");

        Emit(new GimpleGotoStatement(testLabel));
        StartBlock(testLabel);
        EmitConditional(statement.Condition, bodyLabel, endLabel);

        StartBlock(bodyLabel);
        _breakTargets.Push(AtCurrentRegionDepth(endLabel));
        _continueTargets.Push(AtCurrentRegionDepth(testLabel));
        LowerStatement(statement.Statement);
        _continueTargets.Pop();
        _breakTargets.Pop();

        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(testLabel));

        StartBlock(endLabel);
    }

    // The body precedes the test so the first iteration is unconditional
    private void LowerDoStatement(BoundDoStatement statement)
    {
        var bodyLabel = CreateGeneratedLabel("do_body");
        var testLabel = CreateGeneratedLabel("do_test");
        var endLabel = CreateGeneratedLabel("do_end");

        StartBlock(bodyLabel);
        _breakTargets.Push(AtCurrentRegionDepth(endLabel));
        _continueTargets.Push(AtCurrentRegionDepth(testLabel));
        LowerStatement(statement.Statement);
        _continueTargets.Pop();
        _breakTargets.Pop();

        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(testLabel));

        StartBlock(testLabel);
        EmitConditional(statement.Condition, bodyLabel, endLabel);
        StartBlock(endLabel);
    }

    // Continue targets the increment block
    private void LowerForStatement(BoundForStatement statement)
    {
        var testLabel = CreateGeneratedLabel("for_test");
        var bodyLabel = CreateGeneratedLabel("for_body");
        var incrementLabel = CreateGeneratedLabel("for_step");
        var endLabel = CreateGeneratedLabel("for_end");

        var regionDepth = _stackRegions.Count;
        // An expression initializer is a bare BoundExpression, which LowerNode would drop as a nop
        if (statement.Initializer is BoundExpression initializer)
            LowerExpressionForSideEffects(initializer);
        else if (statement.Initializer is not null)
            LowerNode(statement.Initializer);

        Emit(new GimpleGotoStatement(testLabel));
        StartBlock(testLabel);

        if (statement.Condition is null)
            Emit(new GimpleGotoStatement(bodyLabel));
        else
            EmitConditional(statement.Condition, bodyLabel, endLabel);

        StartBlock(bodyLabel);
        _breakTargets.Push(AtCurrentRegionDepth(endLabel));
        _continueTargets.Push(AtCurrentRegionDepth(incrementLabel));
        LowerStatement(statement.Statement);
        _continueTargets.Pop();
        _breakTargets.Pop();

        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(incrementLabel));

        StartBlock(incrementLabel);
        if (statement.Increment is not null)
            LowerExpressionForSideEffects(statement.Increment);
        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(testLabel));

        StartBlock(endLabel);
        CloseStackRegions(regionDepth, statement.Syntax);
    }

    // Collect labels before lowering the body so forward case edges are stable
    private void LowerSwitchStatement(BoundSwitchStatement statement)
    {
        var endLabel = CreateGeneratedLabel("switch_end");
        var labels = CollectSwitchLabels(statement.Statement);
        var defaultLabel = labels.DefaultLabel ?? endLabel;
        var value = GimplifyValue(LowerExpression(statement.Expression));

        Emit(new GimpleSwitchStatement(value, labels.Cases, defaultLabel, statement.Syntax));

        _breakTargets.Push(AtCurrentRegionDepth(endLabel));
        _switches.Push(new SwitchContext(endLabel, labels.CaseLabels, defaultLabel));
        LowerStatement(statement.Statement);
        _switches.Pop();
        _breakTargets.Pop();

        if (!IsCurrentBlockTerminated())
            Emit(new GimpleGotoStatement(endLabel));

        StartBlock(endLabel);
    }

    private void LowerReturnStatement(BoundReturnStatement statement)
    {
        var expression = statement.Expression is null
            ? null
            : GimplifyReturnOperand(LowerExpression(statement.Expression));

        Emit(new GimpleReturnStatement(statement.Function ?? _currentFunction, expression, statement.Syntax));
    }

    /// <summary>Lowers a static expression without emitting function statements</summary>
    private GimpleValue LowerStaticExpression(BoundExpression expression)
    {
        // A cast keeps the relocation a label address needs only while the value stays pointer sized
        BoundExpression operand = expression;
        while (operand is BoundParenthesizedExpression or BoundConversionExpression or BoundCastExpression &&
               (GimpleTypes.IsPointerLike(operand.Type) || GimpleTypes.IsIntegerLike(operand.Type)) && _target.SizeOf(operand.Type) == _target.PointerSize)
        {
            operand = operand switch
            {
                BoundParenthesizedExpression parenthesized => parenthesized.Expression,
                BoundConversionExpression conversion => conversion.Expression,
                _ => ((BoundCastExpression)operand).Expression,
            };
        }
        if (operand is BoundLabelAddressExpression labelAddress)
            return LowerLabelAddress(labelAddress, expression.Type);

        if (IntegerConstantEvaluator.TryEvaluateConstant(expression, _target, out object? integerValue))
            return new GimpleConstantValue(integerValue, expression.Type, expression.Syntax);

        if (IntegerConstantEvaluator.TryEvaluateFloating(expression, _target, out double floatingValue))
            return new GimpleConstantValue(floatingValue, expression.Type, expression.Syntax);

        if (StaticAddress.TryEvaluate(expression, _target, out StaticAddress address) && LowerStaticAddress(address, expression) is GimpleValue addressValue)
            return addressValue;

        if (expression.ConstantValue is not null)
            return new GimpleConstantValue(expression.ConstantValue, expression.Type, expression.Syntax);

        if (TryEvaluateStringConstantValue(expression, out var text))
            return new GimpleConstantValue(text, expression.Type, expression.Syntax);

        return LowerExpressionNoEmit(expression);
    }

    /// <summary>
    /// Folds a string literal that reached a pointer initializer through array-to-pointer decay, so it
    /// arrives at code generation as a constant the backend can turn into a relocation.
    /// </summary>
    private static bool TryEvaluateStringConstantValue(BoundExpression expression, out string text)
    {
        switch (expression)
        {
            case BoundConversionExpression conversion:
                return TryEvaluateStringConstantValue(conversion.Expression, out text);

            case BoundParenthesizedExpression parenthesized:
                return TryEvaluateStringConstantValue(parenthesized.Expression, out text);

            case BoundCastExpression cast:
                return TryEvaluateStringConstantValue(cast.Expression, out text);

            default:
                text = (expression.ConstantValue as string)!;
                return text is not null;
        }
    }

    private GimpleValue? LowerStaticAddress(StaticAddress address, BoundExpression expression)
    {
        switch (address.Root)
        {
            case null:
                return new GimpleConstantValue(address.Offset, expression.Type, expression.Syntax);

            case BoundLiteralExpression when address.TryGetText(_target, out string? text):
                return new GimpleConstantValue(text, expression.Type, expression.Syntax);

            case BoundNameExpression name:
                return StaticAddressOf(Resolve(name.Symbol!), name.Type, address.Offset, expression);

            case BoundCompoundLiteralExpression compound:
            {
                var symbol = new VariableSymbol("compound." + (_compoundLiterals++).ToString(CultureInfo.InvariantCulture), compound.Type, StorageClass.Static, compound.Syntax);
                GimpleInitializer? initializer = compound.Initializer is null ? null : LowerInitializerForDeclaration(compound.Initializer);
                _hoistedStatics.Add(new GimpleGlobalDeclaration(compound.Syntax, StorageClass.Static, ImmutableArray.Create(
                    new GimpleVariableDeclaration(symbol, compound.Type, StorageClass.Static, initializer, compound.Syntax))));
                return StaticAddressOf(symbol, compound.Type, address.Offset, expression);
            }

            default:
                return null;
        }
    }

    private GimpleAddressOfExpression StaticAddressOf(Symbol symbol, QualifiedType type, long offset, BoundExpression expression)
    {
        GimplePlace place = new GimpleSymbolValue(symbol, type, expression.Syntax);
        if (offset != 0)
        {
            QualifiedType bytes = _types.Builtin(BuiltinTypeKind.Char);
            place = new GimpleElementAccessExpression(new GimpleConversionExpression(place, BytePointerType(), GimpleConversionKind.ArrayToPointer, expression.Syntax),
                new GimpleConstantValue(offset, _types.Builtin(BuiltinTypeKind.LongLong), expression.Syntax), bytes, expression.Syntax);
        }

        return new GimpleAddressOfExpression(place, expression.Type, expression.Syntax);
    }

    /// <summary>Builds a side-effect-free lowered value for static contexts</summary>
    /// <remarks>Unsupported forms become error values</remarks>
    private GimpleValue LowerExpressionNoEmit(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundLiteralExpression literal:
                return new GimpleConstantValue(literal.ConstantValue, literal.Type, literal.Syntax);

            case BoundNameExpression name:
                return LowerNameExpression(name);

            case BoundParenthesizedExpression parenthesized:
                return LowerExpressionNoEmit(parenthesized.Expression);

            case BoundConversionExpression conversion:
                if (conversion.ConversionKind is BoundConversionKind.Identity or BoundConversionKind.LValueToRValue)
                    return LowerExpressionNoEmit(conversion.Expression);

                return new GimpleConversionExpression(
                    LowerExpressionNoEmit(conversion.Expression),
                    conversion.Type,
                    ToGimpleConversionKind(conversion.ConversionKind),
                    conversion.Syntax);

            case BoundCastExpression cast:
                return new GimpleCastExpression(
                    LowerExpressionNoEmit(cast.Expression),
                    cast.Type,
                    cast.Syntax);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.AmpersandToken:
                return new GimpleAddressOfExpression(
                    LowerPlaceNoEmit(unary.Operand),
                    unary.Type,
                    unary.Syntax);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.StarToken:
                return new GimpleIndirectExpression(
                    LowerExpressionNoEmit(unary.Operand),
                    unary.Type,
                    unary.Syntax);

            case BoundLabelAddressExpression labelAddress:
                return LowerLabelAddress(labelAddress, labelAddress.Type);

            case BoundUnaryExpression unary:
                return new GimpleUnaryExpression(
                    GimpleOperators.FromUnaryOperator(unary.OperatorToken.Kind),
                    LowerExpressionNoEmit(unary.Operand),
                    unary.Type,
                    unary.Syntax);

            case BoundBinaryExpression binary:
                {
                    var left = LowerExpressionNoEmit(binary.Left);
                    var right = LowerExpressionNoEmit(binary.Right);
                    return new GimpleBinaryExpression(
                        left,
                        GimpleOperators.FromBinaryOperator(binary.OperatorToken.Kind, left.Type, right.Type),
                        right,
                        binary.Type,
                        binary.Syntax);
                }

            case BoundSizeofExpression sizeofExpression:
                return new GimpleConstantValue(sizeofExpression.ConstantValue, sizeofExpression.Type, sizeofExpression.Syntax);

            case BoundOffsetofExpression offsetof:
                return new GimpleConstantValue(offsetof.ConstantValue, offsetof.Type, offsetof.Syntax);

            case BoundGenericSelectionExpression generic:
                return generic.SelectedExpression is null
                    ? new GimpleErrorValue(generic.Syntax)
                    : LowerExpressionNoEmit(generic.SelectedExpression);

            case BoundElementAccessExpression elementAccess:
                return new GimpleElementAccessExpression(
                    LowerExpressionNoEmit(elementAccess.Expression),
                    elementAccess.Index is null ? null : LowerExpressionNoEmit(elementAccess.Index),
                    elementAccess.Type,
                    elementAccess.Syntax);

            case BoundMemberAccessExpression memberAccess:
                return new GimpleMemberAccessExpression(
                    LowerExpressionNoEmit(memberAccess.Expression),
                    memberAccess.OperatorToken.Kind == SyntaxKind.ArrowToken,
                    memberAccess.NameToken,
                    memberAccess.Field,
                    memberAccess.Type,
                    memberAccess.Syntax);

            default:
                if (IntegerConstantEvaluator.TryEvaluateConstant(expression, _target, out object? integerValue))
                    return new GimpleConstantValue(integerValue, expression.Type, expression.Syntax);

                return new GimpleErrorValue(expression.Syntax);
        }
    }

    /// <summary>Builds an assignable place without emitting statements</summary>
    private GimplePlace LowerPlaceNoEmit(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundNameExpression name when name.Symbol is not null:
                return new GimpleSymbolValue(Resolve(name.Symbol), name.Type, name.Syntax);

            case BoundParenthesizedExpression parenthesized:
                return LowerPlaceNoEmit(parenthesized.Expression);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.StarToken:
                return new GimpleIndirectExpression(LowerExpressionNoEmit(unary.Operand), unary.Type, unary.Syntax);

            case BoundElementAccessExpression elementAccess:
                return new GimpleElementAccessExpression(
                    LowerExpressionNoEmit(elementAccess.Expression),
                    elementAccess.Index is null ? null : LowerExpressionNoEmit(elementAccess.Index),
                    elementAccess.Type,
                    elementAccess.Syntax);

            case BoundMemberAccessExpression memberAccess:
                return new GimpleMemberAccessExpression(
                    LowerExpressionNoEmit(memberAccess.Expression),
                    memberAccess.OperatorToken.Kind == SyntaxKind.ArrowToken,
                    memberAccess.NameToken,
                    memberAccess.Field,
                    memberAccess.Type,
                    memberAccess.Syntax);

            case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.Identity:
                return LowerPlaceNoEmit(conversion.Expression);

            default:
                return new GimpleIndirectExpression(new GimpleErrorValue(expression.Syntax), expression.Type, expression.Syntax);
        }
    }

    /// <summary>Lowers an expression when its resulting value is discarded</summary>
    private void LowerExpressionForSideEffects(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundParenthesizedExpression parenthesized:
                LowerExpressionForSideEffects(parenthesized.Expression);
                break;

            case BoundCallExpression call:
                EmitCall(call, discardResult: true);
                break;

            case BoundCastExpression cast when GimpleTypes.IsVoid(cast.Type):
                LowerExpressionForSideEffects(cast.Expression);
                break;

            default:
                var value = LowerExpression(expression);
                // A discarded read of a volatile scalar is still an access, the value of a discarded assignment is not read back
                if (expression is BoundConversionExpression conversion && conversion.ConversionKind == BoundConversionKind.LValueToRValue && value is GimplePlace place &&
                    GimpleTypes.IsVolatileOrAtomic(place.Type) && !GimpleTypes.IsAggregate(place.Type))
                    Materialize(GimplifyReference(place));
                break;
        }
    }

    private GimpleValue LowerExpression(BoundExpression expression)
    {
        if (expression is BoundUnaryExpression or BoundBinaryExpression or BoundConditionalExpression or BoundConversionExpression or BoundCastExpression &&
            GimpleTypes.IsIntegerLike(expression.Type) && IntegerConstantEvaluator.TryEvaluateConstant(expression, _target, out object? value))
        {
            return new GimpleConstantValue(value, expression.Type, expression.Syntax);
        }

        switch (expression)
        {
            case BoundLiteralExpression literal:
                return new GimpleConstantValue(literal.ConstantValue, literal.Type, literal.Syntax);

            case BoundNameExpression name:
                return LowerNameExpression(name);

            case BoundParenthesizedExpression parenthesized:
                return LowerExpression(parenthesized.Expression);

            case BoundConversionExpression conversion:
                return LowerConversionExpression(conversion);

            case BoundCastExpression cast:
                EvaluateVariableLengths(cast.Type, cast.Syntax);
                return EmitConvert(
                    LowerVariadicAggregate(cast) ?? LowerExpression(cast.Expression),
                    cast.Type,
                    cast.Syntax);

            case BoundUnaryExpression unary:
                return LowerUnaryExpression(unary);

            case BoundLabelAddressExpression labelAddress:
                return LowerLabelAddress(labelAddress, labelAddress.Type);

            case BoundPostfixUnaryExpression postfix:
                return LowerPostfixUnaryExpression(postfix);

            case BoundBinaryExpression binary:
                return LowerBinaryExpression(binary);

            case BoundAssignmentExpression assignment:
                return LowerAssignmentExpression(assignment);

            case BoundConditionalExpression conditional:
                return LowerConditionalExpressionToValue(conditional);

            case BoundSizeofExpression sizeofExpression when sizeofExpression.ConstantValue is null && sizeofExpression.OperandType is QualifiedType operandType &&
                                                                ArrayType.HasVariableSize(operandType):
                return LowerVariableSizeof(sizeofExpression, operandType);

            case BoundSizeofExpression sizeofExpression:
                return new GimpleConstantValue(sizeofExpression.ConstantValue, sizeofExpression.Type, sizeofExpression.Syntax);

            case BoundOffsetofExpression offsetof:
                return new GimpleConstantValue(offsetof.ConstantValue, offsetof.Type, offsetof.Syntax);

            case BoundCompoundLiteralExpression compoundLiteral:
                return LowerCompoundLiteralExpression(compoundLiteral);

            case BoundGenericSelectionExpression generic:
                return generic.SelectedExpression is null
                    ? new GimpleErrorValue(generic.Syntax)
                    : LowerExpression(generic.SelectedExpression);

            case BoundStatementExpression statementExpression:
                return LowerStatementExpression(statementExpression);

            case BoundCallExpression call:
                return EmitCall(call, discardResult: false);

            case BoundAtomicExpression atomic:
                return LowerAtomicExpression(atomic);

            case BoundElementAccessExpression elementAccess:
                return LowerElementAccessExpression(elementAccess);

            case BoundMemberAccessExpression memberAccess:
                return LowerMemberAccessExpression(memberAccess);

            case BoundErrorExpression error:
                return new GimpleErrorValue(error.Syntax);

            default:
                return new GimpleErrorValue(expression.Syntax);
        }
    }

    /// <summary>Lowers an expression while preserving sequencing and value semantics</summary>
    private GimpleValue LowerRValue(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundBinaryExpression binary when binary.OperatorToken.Kind == SyntaxKind.CommaToken:
                LowerExpressionForSideEffects(binary.Left);
                return LowerRValue(binary.Right);

            case BoundBinaryExpression binary when IsLogicalOperator(binary.OperatorToken.Kind):
                return LowerConditionalExpressionToValue(binary);

            case BoundConditionalExpression conditional:
                return LowerConditionalExpressionToValue(conditional);

            case BoundAssignmentExpression assignment:
                return LowerAssignmentExpression(assignment);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind is SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken:
                return LowerUnaryExpression(unary);

            case BoundPostfixUnaryExpression postfix:
                return LowerPostfixUnaryExpression(postfix);

            case BoundCallExpression call:
                return EmitCall(call, discardResult: false);

            default:
                return LowerExpression(expression);
        }
    }

    private GimpleValue LowerNameExpression(BoundNameExpression expression)
    {
        if (expression.Symbol is null)
            return new GimpleErrorValue(expression.Syntax);

        if (expression.Symbol is EnumConstantSymbol enumConstant)
            return new GimpleConstantValue(enumConstant.Value, expression.Type, expression.Syntax);

        return new GimpleSymbolValue(Resolve(expression.Symbol), expression.Type, expression.Syntax);
    }

    private GimpleValue LowerConversionExpression(BoundConversionExpression expression)
    {
        if (ReadsAtomicObject(expression))
            return LoadAtomic(AddressOfAtomic(LowerPlace(expression.Expression)), expression.Type, MemoryOrder.SequentiallyConsistent, expression.Syntax);

        if (expression.ConversionKind is BoundConversionKind.Identity or BoundConversionKind.LValueToRValue)
            return LowerExpression(expression.Expression);

        if (expression.ConversionKind == BoundConversionKind.ArrayToPointer && ArrayType.HasVariableSize(expression.Expression.Type))
            return EmitConvert(LowerVariableArrayAddress(expression.Expression), expression.Type, expression.Syntax);

        var operand = LowerExpression(expression.Expression);

        switch (expression.ConversionKind)
        {
            case BoundConversionKind.ArrayToPointer:
            case BoundConversionKind.FunctionToPointer:
                return EmitDecay(operand, expression.Type, expression.Syntax);

            default:
                return ValueRangeTable.IsBool(expression.Type) && IsTruthValue(expression.Expression)
                    ? EmitUnary(GimpleOperators.ConversionCode(operand.Type, expression.Type), operand, expression.Type, expression.Syntax)
                    : EmitConvert(operand, expression.Type, expression.Syntax);
        }
    }

    /// <summary>Gets whether an expression only ever computes zero or one</summary>
    private static bool IsTruthValue(BoundExpression expression)
        => expression switch
        {
            BoundParenthesizedExpression parenthesized => IsTruthValue(parenthesized.Expression),
            BoundUnaryExpression unary => unary.OperatorToken.Kind == SyntaxKind.BangToken,
            BoundBinaryExpression binary => IsLogicalOperator(binary.OperatorToken.Kind) ||
                GimpleOperators.IsComparison(GimpleOperators.FromBinaryOperator(binary.OperatorToken.Kind, binary.Left.Type, binary.Right.Type)),
            _ => false,
        };

    /// <summary>Emits the address that an array or function operand decays to</summary>
    private GimpleValue EmitDecay(GimpleValue operand, QualifiedType type, SyntaxNode? syntax)
    {
        if (operand is GimpleConstantValue constant)
            return new GimpleConstantValue(constant.Value, type, syntax);

        if (operand is not GimplePlace place)
            return EmitConvert(operand, type, syntax);

        return AddressOf(place, type, syntax);
    }

    /// <summary>Emits the conversion that produces a value of the destination type</summary>
    private GimpleValue EmitConvert(GimpleValue operand, QualifiedType type, SyntaxNode? syntax)
    {
        // _Bool takes whether the value compares unequal to zero, which truncating it loses
        if (ValueRangeTable.IsBool(type) && !ValueRangeTable.IsBool(operand.Type) &&
            (GimpleTypes.IsFloating(operand.Type) || GimpleTypes.IsIntegerLike(operand.Type) || GimpleTypes.IsPointerLike(operand.Type)))
            return EmitBinary(GimpleTreeCode.NeExpr, operand, CreateIntegerZero(operand.Type, syntax), type, syntax);

        var code = GimpleOperators.ConversionCode(operand.Type, type);
        return EmitUnary(code, operand, type, syntax);
    }

    private GimpleValue LowerUnaryExpression(BoundUnaryExpression expression)
    {
        switch (expression.OperatorToken.Kind)
        {
            case SyntaxKind.AmpersandToken when ArrayType.HasVariableSize(expression.Operand.Type):
                return EmitConvert(LowerVariableArrayAddress(expression.Operand), expression.Type, expression.Syntax);

            case SyntaxKind.AmpersandToken:
                return AddressOf(LowerPlace(expression.Operand), expression.Type, expression.Syntax);

            case SyntaxKind.StarToken:
                return new GimpleIndirectExpression(
                    GimplifyValue(LowerExpression(expression.Operand)),
                    expression.Type,
                    expression.Syntax);

            case SyntaxKind.PlusPlusToken:
            case SyntaxKind.MinusMinusToken:
                return LowerIncrement(
                    LowerPlace(expression.Operand),
                    expression.OperatorToken.Kind == SyntaxKind.PlusPlusToken,
                    returnUpdatedValue: true,
                    expression.Syntax);

            case SyntaxKind.PlusToken:
                return LowerExpression(expression.Operand);

            default:
                return EmitUnary(
                    GimpleOperators.FromUnaryOperator(expression.OperatorToken.Kind),
                    LowerExpression(expression.Operand),
                    expression.Type,
                    expression.Syntax);
        }
    }

    private GimpleValue LowerPostfixUnaryExpression(BoundPostfixUnaryExpression expression)
    {
        return LowerIncrement(
            LowerPlace(expression.Operand),
            expression.OperatorToken.Kind == SyntaxKind.PlusPlusToken,
            returnUpdatedValue: false,
            expression.Syntax);
    }

    /// <summary>Steps a place by one and yields the requested version of its value</summary>
    /// <remarks>A register-like place updates in place, while a memory place is loaded, stepped, and stored</remarks>
    private GimpleValue LowerIncrement(GimplePlace target, bool increment, bool returnUpdatedValue, SyntaxNode? syntax)
    {
        if (IsAtomic(target.Type))
            return UpdateAtomic(target, increment ? SyntaxKind.PlusToken : SyntaxKind.MinusToken, CreateIntegerOne(WithoutOrdering(target.Type), syntax), null, returnUpdatedValue, syntax);

        var place = GimplifyReference(target);
        if (HasVariableSizePointee(place.Type))
        {
            var previous = Materialize(place);
            var stepped = Materialize(EmitVariablePointerPlus(previous, CreateIntegerConstant(increment ? 1 : -1, PointerDifferenceType(), syntax), syntax));
            EmitStore(place, stepped, syntax);
            return returnUpdatedValue ? stepped : previous;
        }

        var one = CreateIntegerOne(place.Type, syntax);
        var code = GimpleOperators.FromBinaryOperator(
            increment ? SyntaxKind.PlusToken : SyntaxKind.MinusToken,
            place.Type,
            one.Type);

        var step = code == GimpleTreeCode.PointerPlusExpr && !increment
            ? CreateIntegerConstant(-1, one.Type, syntax)
            : one;

        if (IsRegister(place))
        {
            var previous = returnUpdatedValue ? null : Materialize(place);
            Emit(GimpleAssignStatement.Binary(place, code, place, step, syntax));
            return previous ?? (GimpleValue)place;
        }

        var oldValue = Materialize(place);
        var updated = EmitBinary(code, oldValue, step, place.Type, syntax);
        EmitStore(place, updated, syntax);
        return returnUpdatedValue ? updated : oldValue;
    }

    private GimpleValue LowerBinaryExpression(BoundBinaryExpression expression)
    {
        if (expression.OperatorToken.Kind == SyntaxKind.CommaToken)
        {
            LowerExpressionForSideEffects(expression.Left);
            return LowerExpression(expression.Right);
        }

        if (IsLogicalOperator(expression.OperatorToken.Kind))
            return LowerConditionalExpressionToValue(expression);

        var left = LowerExpression(expression.Left);
        var right = LowerExpression(expression.Right);
        return EmitArithmetic(expression.OperatorToken.Kind, left, right, expression.Type, expression.Syntax);
    }

    /// <summary>Emits one arithmetic or comparison statement for a C operator</summary>
    /// <remarks>Stepping a pointer backwards becomes a pointer addition over a negated offset</remarks>
    private GimpleValue EmitArithmetic(SyntaxKind kind, GimpleValue left, GimpleValue right, QualifiedType type, SyntaxNode? syntax)
    {
        var code = GimpleOperators.FromBinaryOperator(kind, left.Type, right.Type);
        if (GimpleOperators.NegatesPointerOffset(kind, left.Type, right.Type))
            right = NegateOffset(right, syntax);

        if (code == GimpleTreeCode.PointerPlusExpr && HasVariableSizePointee(left.Type))
            return EmitConvert(EmitVariablePointerPlus(left, right, syntax), type, syntax);
        if (code == GimpleTreeCode.PointerPlusExpr && HasVariableSizePointee(right.Type))
            return EmitConvert(EmitVariablePointerPlus(right, left, syntax), type, syntax);
        if (code == GimpleTreeCode.PointerDiffExpr && HasVariableSizePointee(left.Type))
            return EmitVariablePointerDifference(left, right, type, syntax);

        return EmitBinary(code, left, right, type, syntax);
    }

    /// <summary>Produces the negation of a pointer offset, folding it when the offset is constant</summary>
    /// <remarks>Widen before negating: an unsigned offset negated at its own width steps forward</remarks>
    private GimpleValue NegateOffset(GimpleValue offset, SyntaxNode? syntax)
    {
        var type = PointerOffsetType(offset.Type);
        if (offset is GimpleConstantValue constant && IntegerConstantEvaluator.TryConvertConstantToLong(constant.Value, out var value))
            return CreateIntegerConstant(-value, type, syntax);

        return EmitUnary(GimpleTreeCode.NegateExpr, EmitConvert(offset, type, syntax), type, syntax);
    }

    /// <summary>Signed type for pointer offsets, never narrower than a pointer</summary>
    private QualifiedType PointerOffsetType(QualifiedType offsetType)
    {
        if (_target.SizeOf(offsetType) >= _target.PointerSize)
            return offsetType;

        foreach (var candidate in new[] { BuiltinTypeKind.Int, BuiltinTypeKind.Long, BuiltinTypeKind.LongLong })
        {
            var type = _types.Builtin(candidate);
            if (_target.SizeOf(type) >= _target.PointerSize)
                return type;
        }

        return _types.Builtin(BuiltinTypeKind.LongLong);
    }

    private static bool SameRepresentation(QualifiedType left, QualifiedType right)
        => ReferenceEquals(left.Type, right.Type) || left.Type is BuiltinType a && right.Type is BuiltinType b && a.BuiltinKind == b.BuiltinKind;

    /// <summary>Emits a store and yields the stored value</summary>
    private GimpleValue LowerAssignmentExpression(BoundAssignmentExpression expression)
    {
        var target = GimplifyReference(LowerPlace(expression.Left));
        if (IsAtomic(target.Type))
        {
            if (expression.OperatorToken.Kind != SyntaxKind.EqualsToken)
            {
                return UpdateAtomic(target, GimpleOperators.CompoundAssignmentOperator(expression.OperatorToken.Kind), GimplifyValue(LowerExpression(expression.Right)),
                    expression.ComputationType, returnUpdatedValue: true, expression.Syntax);
            }

            GimpleValue stored = LowerRValue(expression.Right);
            StoreAtomic(AddressOfAtomic(target), stored, WithoutOrdering(target.Type), MemoryOrder.SequentiallyConsistent, expression.Syntax);
            return stored;
        }

        if (expression.OperatorToken.Kind == SyntaxKind.EqualsToken)
        {
            var assigned = LowerRValue(expression.Right);
            if (TryRetarget(target, assigned))
                return target;
            EmitStore(target, assigned, expression.Syntax);
            return IsRegister(assigned) ? assigned : target;
        }

        var operand = LowerExpression(expression.Right);
        if (expression.ComputationType is QualifiedType computation && !SameRepresentation(computation, target.Type))
        {
            var operation = GimpleOperators.FromBinaryOperator(
                GimpleOperators.CompoundAssignmentOperator(expression.OperatorToken.Kind), computation, operand.Type);
            var widened = EmitConvert(Materialize(target), computation, expression.Syntax);
            var computed = EmitBinary(operation, widened, GimplifyValue(operand), computation, expression.Syntax);
            var narrowed = EmitConvert(computed, target.Type, expression.Syntax);
            EmitStore(target, narrowed, expression.Syntax);
            return IsRegister(target) ? target : narrowed;
        }

        var code = GimpleOperators.FromBinaryOperator(
            GimpleOperators.CompoundAssignmentOperator(expression.OperatorToken.Kind),
            target.Type,
            operand.Type);

        if (GimpleOperators.NegatesPointerOffset(
                GimpleOperators.CompoundAssignmentOperator(expression.OperatorToken.Kind),
                target.Type,
                operand.Type))
        {
            operand = NegateOffset(operand, expression.Syntax);
        }

        if (code == GimpleTreeCode.PointerPlusExpr && HasVariableSizePointee(target.Type))
        {
            var stepped = Materialize(EmitVariablePointerPlus(Materialize(target), operand, expression.Syntax));
            EmitStore(target, stepped, expression.Syntax);
            return stepped;
        }

        if (IsRegister(target))
        {
            Emit(GimpleAssignStatement.Binary(target, code, target, GimplifyValue(operand), expression.Syntax));
            return target;
        }

        var oldValue = Materialize(target);
        var updated = EmitBinary(code, oldValue, operand, target.Type, expression.Syntax);
        EmitStore(target, updated, expression.Syntax);
        return updated;
    }

    private AtomicEmitter Atomics => _atomics ??= new AtomicEmitter(_target, type => CreateTemporary(type, null), Emit);

    private static bool IsAtomic(QualifiedType type)
        => (type.Qualifiers & TypeQualifiers.Atomic) != 0 && type.Type is not (ArrayType or FunctionType);

    private static bool ReadsAtomicObject(BoundConversionExpression expression)
        => expression.ConversionKind == BoundConversionKind.LValueToRValue && expression.Expression.ValueKind == BoundValueKind.LValue && IsAtomic(expression.Expression.Type);

    private GimpleValue AddressOfAtomic(GimplePlace place)
    {
        if (place is GimpleSymbolValue symbol && symbol.Symbol is TypedSymbol variable)
            variable.MarkAddressTaken();
        return AddressOf(place, new QualifiedType(_types.PointerTo(place.Type)), place.Syntax);
    }

    private GimpleValue LowerAtomicExpression(BoundAtomicExpression expression)
    {
        SyntaxNode? syntax = expression.Syntax;
        QualifiedType type = expression.ObjectType, byteType = _types.Builtin(BuiltinTypeKind.UnsignedChar);
        MemoryOrder order = expression.Order;
        if (expression.Operation == AtomicOperation.CompareExchange)
            return LowerCompareExchange(expression);

        int used = expression.Operation switch
        {
            AtomicOperation.ThreadFence or AtomicOperation.SignalFence => 0,
            AtomicOperation.Load or AtomicOperation.TestAndSet or AtomicOperation.Clear => 1,
            _ => 2,
        };
        GimpleValue[] values = [.. expression.Arguments.Take(used).Select(argument => GimpleTypes.IsAggregate(argument.Type) ? LowerRValue(argument) : GimplifyValue(LowerRValue(argument)))];
        foreach (BoundExpression argument in expression.Arguments.Skip(used))
            LowerExpressionForSideEffects(argument);

        switch (expression.Operation)
        {
            case AtomicOperation.Load:
                return LoadAtomic(values[0], type, order, syntax);
            case AtomicOperation.Store:
                StoreAtomic(values[0], values[1], type, order, syntax);
                return new GimpleConstantValue(null, expression.Type, syntax);
            case AtomicOperation.Exchange:
                return ExchangeAtomic(values[0], values[1], type, order, syntax);
            case AtomicOperation.TestAndSet:
                return EmitBinary(GimpleTreeCode.NeExpr, ExchangeAtomic(values[0], CreateIntegerConstant(1, byteType, syntax), byteType, order, syntax), CreateIntegerZero(byteType, syntax), expression.Type, syntax);
            case AtomicOperation.Clear:
                StoreAtomic(values[0], CreateIntegerZero(byteType, syntax), byteType, order, syntax);
                return new GimpleConstantValue(null, expression.Type, syntax);
            case AtomicOperation.ThreadFence:
            case AtomicOperation.SignalFence:
                Atomics.Fence(order, isSignalFence: expression.Operation == AtomicOperation.SignalFence);
                return new GimpleConstantValue(null, expression.Type, syntax);
            case AtomicOperation.IsLockFree:
                if (values[0] is GimpleConstantValue size && IntegerConstantEvaluator.TryConvertConstantToLong(size.Value, out long bytes))
                    return CreateIntegerConstant(AtomicEmitter.IsLockFree(_target, bytes) ? 1 : 0, expression.Type, syntax);
                return EmitConvert(Atomics.CallLibrary("__atomic_is_lock_free", _types.Builtin(BuiltinTypeKind.Int), values[0], values[1])!, expression.Type, syntax);
            default:
                return TryFetchAtomic(expression.Operation, values[0], values[1], type, order, syntax) ??
                    UpdateAtomicInLoop(values[0], type, order, returnUpdatedValue: false, old => EmitBinary(AtomicEmitter.GetTreeCode(expression.Operation), old, values[1], type, syntax), syntax);
        }
    }

    private GimpleValue LoadAtomic(GimpleValue address, QualifiedType type, MemoryOrder order, SyntaxNode? syntax)
    {
        type = WithoutOrdering(type);
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is QualifiedType bits)
            return FromAtomicBits(Atomics.Load(EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax), bits, order), type, syntax);

        GimpleTemporaryValue value = CreateObjectTemporary(type, syntax);
        CallAtomicLibrary("__atomic_load", type, order, syntax, address, AddressOfObject(value));
        return value;
    }

    private void StoreAtomic(GimpleValue address, GimpleValue value, QualifiedType type, MemoryOrder order, SyntaxNode? syntax)
    {
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is QualifiedType bits)
            Atomics.Store(EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax), ToAtomicBits(value, type, bits, syntax), order);
        else
            CallAtomicLibrary("__atomic_store", type, order, syntax, address, AddressOfValue(value, type, syntax));
    }

    private GimpleValue ExchangeAtomic(GimpleValue address, GimpleValue value, QualifiedType type, MemoryOrder order, SyntaxNode? syntax)
    {
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is QualifiedType bits)
        {
            GimpleValue stored = ToAtomicBits(value, type, bits, syntax);
            return FromAtomicBits(Atomics.Modify(AtomicOperation.Exchange, EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax), stored, order), type, syntax);
        }

        GimpleTemporaryValue previous = CreateObjectTemporary(type, syntax);
        CallAtomicLibrary("__atomic_exchange", type, order, syntax, address, AddressOfValue(value, type, syntax), AddressOfObject(previous));
        return previous;
    }

    /// <summary>Emits an exchange that writes what it found to the expected object when that was something else</summary>
    private GimpleValue LowerCompareExchange(BoundAtomicExpression expression)
    {
        SyntaxNode? syntax = expression.Syntax;
        QualifiedType type = expression.ObjectType;
        bool isAggregate = GimpleTypes.IsAggregate(type);
        GimpleValue address = GimplifyValue(LowerRValue(expression.Arguments[0]));
        // A variable whose address goes nowhere else can stay in a register
        MemoryArgument argument = DescribeMemoryArgument(expression.Arguments[1]);
        bool isDirect = argument.Place is not null && SameRepresentation(argument.Type, type);
        GimpleValue pointer = LowerMemoryArgument(argument, isDirect);
        GimplePlace expected = isDirect ? (GimplePlace)pointer : new GimpleIndirectExpression(pointer, type, syntax);
        GimpleValue desired = isAggregate ? LowerRValue(expression.Arguments[2]) : GimplifyValue(LowerRValue(expression.Arguments[2]));
        foreach (BoundExpression ignored in expression.Arguments.Skip(3))
            LowerExpressionForSideEffects(ignored);

        GimpleValue AddressOfExpected() => isDirect ? AddressOf(expected, new QualifiedType(_types.PointerTo(type)), syntax) : pointer;
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is not QualifiedType bits)
        {
            GimpleValue isExchanged = CallAtomicLibrary("__atomic_compare_exchange", type, expression.Order, syntax, address, AddressOfExpected(), AddressOfValue(desired, type, syntax))!;
            return EmitConvert(isExchanged, expression.Type, syntax);
        }

        GimpleValue stored = ToAtomicBits(desired, type, bits, syntax);
        if (isAggregate)
            expected = RawAccess(AddressOfExpected(), bits, syntax);
        GimpleValue compared = isAggregate ? Materialize(expected) : ToAtomicBits(Materialize(expected), type, bits, syntax);
        GimpleValue found = Atomics.CompareExchange(EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax), compared, stored, expression.Order);
        GimpleValue result = EmitBinary(GimpleTreeCode.EqExpr, found, compared, expression.Type, syntax);
        GimpleLabel failed = CreateGeneratedLabel("exchange_failed"), done = CreateGeneratedLabel("exchange_done");
        Emit(new GimpleCondStatement(GimpleTreeCode.EqExpr, found, compared, done, failed, syntax));
        StartBlock(failed);
        EmitStore(expected, isAggregate ? found : FromAtomicBits(found, type, syntax), syntax);
        StartBlock(done);
        return result;
    }

    /// <summary>Emits a read, a computation and a write as one step</summary>
    /// <param name="computation">The type that C converts both operands of a compound assignment to</param>
    private GimpleValue UpdateAtomic(GimplePlace target, SyntaxKind kind, GimpleValue operand, QualifiedType? computation, bool returnUpdatedValue, SyntaxNode? syntax)
    {
        QualifiedType type = WithoutOrdering(target.Type);
        GimpleValue address = AddressOfAtomic(GimplifyReference(target));
        GimpleValue Compute(GimpleValue old)
            => computation is QualifiedType wide && !SameRepresentation(wide, type)
                ? EmitConvert(EmitArithmetic(kind, EmitConvert(old, wide, syntax), operand, wide, syntax), type, syntax)
                : EmitArithmetic(kind, old, operand, type, syntax);

        AtomicOperation? operation = kind switch
        {
            SyntaxKind.PlusToken => AtomicOperation.Add,
            SyntaxKind.MinusToken => AtomicOperation.Subtract,
            SyntaxKind.AmpersandToken => AtomicOperation.And,
            SyntaxKind.PipeToken => AtomicOperation.Or,
            SyntaxKind.HatToken => AtomicOperation.Xor,
            _ => null,
        };
        if (operation is not null && !HasVariableSizePointee(type) && GimpleTypes.IsIntegerLike(operand.Type))
        {
            GimpleValue change = operand;
            if (type.Type is PointerType pointer)
            {
                QualifiedType offset = PointerDifferenceType();
                change = EmitBinary(GimpleTreeCode.MultExpr, EmitConvert(operand, offset, syntax), CreateIntegerConstant(Math.Max(1, _target.SizeOf(pointer.PointeeType)), offset, syntax), offset, syntax);
            }
            if (TryFetchAtomic(operation.Value, address, change, type, MemoryOrder.SequentiallyConsistent, syntax) is GimpleValue previous)
                return returnUpdatedValue ? Compute(previous) : previous;
        }

        return UpdateAtomicInLoop(address, type, MemoryOrder.SequentiallyConsistent, returnUpdatedValue, Compute, syntax);
    }

    /// <summary>Emits the one instruction that changes an integer or a pointer, or gets null when there is none for the type</summary>
    /// <param name="change">The second operand, which counts bytes for a pointer</param>
    private GimpleValue? TryFetchAtomic(AtomicOperation operation, GimpleValue address, GimpleValue change, QualifiedType type, MemoryOrder order, SyntaxNode? syntax)
    {
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is not QualifiedType bits || !GimpleTypes.IsIntegerLike(type) && type.Type is not PointerType ||
            type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.Bool)
        {
            return null;
        }

        GimpleValue operand = EmitConvert(change, bits, syntax);
        if (operation == AtomicOperation.Subtract)
        {
            operation = AtomicOperation.Add;
            operand = EmitUnary(GimpleTreeCode.NegateExpr, operand, bits, syntax);
        }
        return FromAtomicBits(Atomics.Modify(operation, EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax), GimplifyValue(operand), order), type, syntax);
    }

    private GimpleValue UpdateAtomicInLoop(GimpleValue address, QualifiedType type, MemoryOrder order, bool returnUpdatedValue, Func<GimpleValue, GimpleValue> compute, SyntaxNode? syntax)
    {
        GimpleLabel retry = CreateGeneratedLabel("atomic_retry"), failed = CreateGeneratedLabel("atomic_failed"), done = CreateGeneratedLabel("atomic_done");
        if (AtomicEmitter.GetValueType(_target.SizeOf(type)) is not QualifiedType bits)
        {
            GimpleTemporaryValue previous = CreateObjectTemporary(type, syntax);
            CallAtomicLibrary("__atomic_load", type, MemoryOrder.Relaxed, syntax, address, AddressOfObject(previous));
            StartBlock(retry);
            GimpleValue next = Materialize(compute(previous));
            GimpleValue isExchanged = CallAtomicLibrary("__atomic_compare_exchange", type, order, syntax, address, AddressOfObject(previous), AddressOfValue(next, type, syntax))!;
            Emit(new GimpleCondStatement(GimpleTreeCode.NeExpr, isExchanged, CreateIntegerZero(isExchanged.Type, syntax), done, retry, syntax));
            StartBlock(done);
            return returnUpdatedValue ? next : previous;
        }

        address = EmitConvert(address, AtomicEmitter.GetAddressType(bits), syntax);
        GimpleTemporaryValue expected = CreateTemporary(bits, syntax);
        Emit(GimpleAssignStatement.Single(expected, Atomics.Load(address, bits, MemoryOrder.Relaxed), syntax));
        StartBlock(retry);
        GimpleValue old = FromAtomicBits(expected, type, syntax);
        GimpleValue updated = compute(old);
        GimpleValue found = Atomics.CompareExchange(address, expected, ToAtomicBits(updated, type, bits, syntax), order);
        Emit(new GimpleCondStatement(GimpleTreeCode.EqExpr, found, expected, done, failed, syntax));
        StartBlock(failed);
        Emit(GimpleAssignStatement.Single(expected, found, syntax));
        Emit(new GimpleGotoStatement(retry));
        StartBlock(done);
        return returnUpdatedValue ? updated : old;
    }

    private GimpleValue? CallAtomicLibrary(string name, QualifiedType type, MemoryOrder order, SyntaxNode? syntax, params ReadOnlySpan<GimpleValue> addresses)
    {
        var pointer = new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Void)));
        QualifiedType intType = _types.Builtin(BuiltinTypeKind.Int);
        var arguments = ImmutableArray.CreateBuilder<GimpleValue>();
        arguments.Add(CreateIntegerConstant(_target.SizeOf(type), SizeType(), syntax));
        foreach (GimpleValue address in addresses)
            arguments.Add(GimplifyValue(EmitConvert(address, pointer, syntax)));
        arguments.Add(CreateIntegerConstant((int)order, intType, syntax));
        bool isExchange = name == "__atomic_compare_exchange";
        if (isExchange)
            arguments.Add(arguments[^1]);
        return Atomics.CallLibrary(name, isExchange ? intType : _types.Builtin(BuiltinTypeKind.Void), arguments.ToImmutable());
    }

    private GimpleValue AddressOfObject(GimpleTemporaryValue value)
        => AddressOf(value, new QualifiedType(_types.PointerTo(value.Type)), value.Syntax);

    private GimpleValue AddressOfValue(GimpleValue value, QualifiedType type, SyntaxNode? syntax)
    {
        GimpleTemporaryValue copy = CreateObjectTemporary(type, syntax);
        EmitStore(copy, value, syntax);
        return AddressOfObject(copy);
    }

    private GimpleValue ToAtomicBits(GimpleValue value, QualifiedType type, QualifiedType bits, SyntaxNode? syntax)
        => GimpleTypes.IsAggregate(type)
            ? Materialize(RawAccess(AddressOfValue(value, type, syntax), bits, syntax))
            : GimplifyValue(Reinterpret(GimplifyValue(value), bits, syntax));

    private GimpleValue FromAtomicBits(GimpleValue value, QualifiedType type, SyntaxNode? syntax)
    {
        if (!GimpleTypes.IsAggregate(type))
            return GimplifyValue(Reinterpret(value, type, syntax));
        GimpleTemporaryValue copy = CreateObjectTemporary(type, syntax);
        EmitStore(RawAccess(AddressOfObject(copy), value.Type, syntax), value, syntax);
        return copy;
    }

    /// <summary>Converts conditional evaluation into branches assigning one result temporary</summary>
    private GimpleValue LowerConditionalExpressionToValue(BoundExpression expression)
    {
        if (expression is BoundBinaryExpression binary && IsLogicalOperator(binary.OperatorToken.Kind) &&
            TryLowerLogicalWithoutBranches(binary, out GimpleValue branchless))
        {
            return branchless;
        }

        var result = CreateTemporary(expression.Type, expression.Syntax);
        var trueLabel = CreateGeneratedLabel("cond_true");
        var falseLabel = CreateGeneratedLabel("cond_false");
        var endLabel = CreateGeneratedLabel("cond_end");

        switch (expression)
        {
            case BoundConditionalExpression conditional:
                EmitConditional(conditional.Condition, trueLabel, falseLabel);

                StartBlock(trueLabel);
                EmitStore(result, LowerRValue(conditional.WhenTrue), conditional.WhenTrue.Syntax);
                Emit(new GimpleGotoStatement(endLabel));

                StartBlock(falseLabel);
                EmitStore(result, LowerRValue(conditional.WhenFalse), conditional.WhenFalse.Syntax);
                Emit(new GimpleGotoStatement(endLabel));
                break;

            case BoundBinaryExpression logical when IsLogicalOperator(logical.OperatorToken.Kind):
                {
                    var rightLabel = CreateGeneratedLabel("logical_rhs");
                    if (logical.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken)
                        EmitConditional(logical.Left, rightLabel, falseLabel);
                    else
                        EmitConditional(logical.Left, trueLabel, rightLabel);

                    StartBlock(rightLabel);
                    EmitConditional(logical.Right, trueLabel, falseLabel);

                    StartBlock(trueLabel);
                    EmitStore(result, CreateIntegerOne(result.Type, logical.Syntax), logical.Syntax);
                    Emit(new GimpleGotoStatement(endLabel));

                    StartBlock(falseLabel);
                    EmitStore(result, CreateIntegerZero(result.Type, logical.Syntax), logical.Syntax);
                    Emit(new GimpleGotoStatement(endLabel));
                    break;
                }

            default:
                EmitConditional(expression, trueLabel, falseLabel);

                StartBlock(trueLabel);
                EmitStore(result, CreateIntegerOne(result.Type, expression.Syntax), expression.Syntax);
                Emit(new GimpleGotoStatement(endLabel));

                StartBlock(falseLabel);
                EmitStore(result, CreateIntegerZero(result.Type, expression.Syntax), expression.Syntax);
                Emit(new GimpleGotoStatement(endLabel));
                break;
        }

        StartBlock(endLabel);
        return result;
    }

    // A branch on a data-dependent truth value mispredicts far more often than both operands cost to evaluate
    private bool TryLowerLogicalWithoutBranches(BoundBinaryExpression logical, out GimpleValue value)
    {
        if (TryMatchRangeTest(logical, out RangeTest test))
        {
            (GimpleValue difference, GimpleTreeCode code, GimpleValue limit) = EmitRangeTestOperands(test, logical.Syntax);
            value = EmitBinary(code, difference, limit, logical.Type, logical.Syntax);
            return true;
        }

        value = null!;
        if (!IsSpeculatableTruth(logical.Right))
            return false;

        GimpleValue left = LowerTruthValue(logical.Left, logical.Type);
        GimpleValue right = LowerTruthValue(logical.Right, logical.Type);
        GimpleTreeCode combine = logical.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken ? GimpleTreeCode.BitAndExpr : GimpleTreeCode.BitIorExpr;
        value = EmitBinary(combine, left, right, logical.Type, logical.Syntax);
        return true;
    }

    private GimpleValue LowerTruthValue(BoundExpression operand, QualifiedType type)
    {
        BoundExpression expression = StripParentheses(operand);
        if (expression is BoundBinaryExpression logical && IsLogicalOperator(logical.OperatorToken.Kind))
            return LowerConditionalExpressionToValue(logical);
        if (expression is BoundBinaryExpression comparison && IsComparisonOperator(comparison.OperatorToken.Kind) ||
            expression is BoundUnaryExpression unary && unary.OperatorToken.Kind == SyntaxKind.BangToken)
            return LowerExpression(expression);

        GimpleValue value = GimplifyValue(LowerExpression(expression));
        return EmitBinary(GimpleTreeCode.NeExpr, value, CreateIntegerZero(value.Type, expression.Syntax), type, expression.Syntax);
    }

    // What the left operand already decided must not be able to fault or change state when evaluated anyway
    private bool IsSpeculatableTruth(BoundExpression operand)
    {
        BoundExpression expression = StripParentheses(operand);
        return expression switch
        {
            BoundBinaryExpression logical when IsLogicalOperator(logical.OperatorToken.Kind)
                => IsSpeculatableTruth(logical.Left) && IsSpeculatableTruth(logical.Right),
            BoundBinaryExpression comparison when IsComparisonOperator(comparison.OperatorToken.Kind)
                => IsSpeculatableOperand(comparison.Left) && IsSpeculatableOperand(comparison.Right),
            BoundUnaryExpression negation when negation.OperatorToken.Kind == SyntaxKind.BangToken => IsSpeculatableTruth(negation.Operand),
            _ => IsSpeculatableOperand(expression),
        };
    }

    // Names and constants only, as gcc's simple operands: anything else may fault, trap or outweigh the branch
    private bool IsSpeculatableOperand(BoundExpression operand)
    {
        BoundExpression expression = StripParentheses(operand);
        if (GimpleTypes.IsVolatileOrAtomic(expression.Type) ||
            !GimpleTypes.IsIntegerLike(expression.Type) && expression.Type.Type.Kind is not (TypeKind.Pointer or TypeKind.Array))
        {
            return false;
        }

        if (IntegerConstantEvaluator.TryEvaluate(expression, _target, out _))
            return true;

        return expression switch
        {
            BoundNameExpression name => name.Symbol is VariableSymbol or ParameterSymbol,
            BoundConversionExpression conversion => conversion.ConversionKind != BoundConversionKind.Error && IsSpeculatableOperand(conversion.Expression),
            BoundCastExpression cast => IsSpeculatableOperand(cast.Expression),
            _ => false,
        };
    }

    private readonly record struct RangeTest(BoundExpression Subject, QualifiedType UnsignedType, long Low, ulong Width, bool Inside);

    private bool TryEmitRangeTestBranch(BoundBinaryExpression logical, GimpleLabel whenTrue, GimpleLabel whenFalse)
    {
        if (!TryMatchRangeTest(logical, out RangeTest test))
            return false;

        (GimpleValue difference, GimpleTreeCode code, GimpleValue limit) = EmitRangeTestOperands(test, logical.Syntax);
        Emit(new GimpleCondStatement(code, GimplifyValue(difference), limit, whenTrue, whenFalse, logical.Syntax));
        return true;
    }

    // lo <= x <= hi is (unsigned)(x - lo) <= hi - lo, x < lo || x > hi its negation, and two adjacent equalities a range of two
    private bool TryMatchRangeTest(BoundBinaryExpression logical, out RangeTest test)
    {
        test = default;
        if (!TryReadBound(logical.Left, out BoundExpression subject, out SyntaxKind firstKind, out long firstValue) ||
            !TryReadBound(logical.Right, out BoundExpression other, out SyntaxKind secondKind, out long secondValue) ||
            !IsSameSideEffectFreeValue(subject, other))
        {
            return false;
        }

        QualifiedType type = subject.Type;
        int size = _target.SizeOf(type);
        if (!GimpleTypes.IsIntegerLike(type) || size is not (4 or 8) || !TryGetUnsignedType(type, size, out QualifiedType unsignedType))
            return false;

        bool signed = GimpleTypes.IsSigned(type, _target);
        int bits = size * 8;
        Int128 minimum = signed ? -((Int128)1 << (bits - 1)) : Int128.Zero;
        Int128 maximum = signed ? ((Int128)1 << (bits - 1)) - 1 : ((Int128)1 << bits) - 1;
        Int128 first = signed || bits < 64 ? (Int128)firstValue : (Int128)(ulong)firstValue;
        Int128 second = signed || bits < 64 ? (Int128)secondValue : (Int128)(ulong)secondValue;
        bool conjunction = logical.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken;

        Int128 low;
        Int128 high;
        bool inside;
        if (firstKind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken)
        {
            bool equality = firstKind == SyntaxKind.EqualsEqualsToken;
            if (secondKind != firstKind || equality == conjunction || Int128.Abs(first - second) != 1)
                return false;
            low = Int128.Min(first, second);
            high = low + 1;
            inside = equality;
        }
        else
        {
            if (secondKind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken)
                return false;
            (bool firstIsLow, Int128 firstBound) = RangeBound(firstKind, first, conjunction);
            (bool secondIsLow, Int128 secondBound) = RangeBound(secondKind, second, conjunction);
            if (firstIsLow == secondIsLow)
                return false;
            low = firstIsLow ? firstBound : secondBound;
            high = firstIsLow ? secondBound : firstBound;
            inside = conjunction;
        }

        Int128 width = high - low;
        if (low > high || low == minimum && high == maximum || width > long.MaxValue || low > long.MaxValue || low < -long.MaxValue)
            return false;

        test = new RangeTest(subject, unsignedType, (long)low, (ulong)width, inside);
        return true;
    }

    // Under && each comparison keeps the value inside one bound, under || each sends it past one
    private static (bool IsLow, Int128 Bound) RangeBound(SyntaxKind kind, Int128 value, bool conjunction)
        => kind switch
        {
            SyntaxKind.GreaterThanToken => (conjunction, conjunction ? value + 1 : value),
            SyntaxKind.GreaterThanEqualsToken => (conjunction, conjunction ? value : value - 1),
            SyntaxKind.LessThanToken => (!conjunction, conjunction ? value - 1 : value),
            _ => (!conjunction, conjunction ? value : value + 1),
        };

    private bool TryReadBound(BoundExpression operand, out BoundExpression subject, out SyntaxKind kind, out long value)
    {
        subject = null!;
        kind = default;
        value = 0;
        if (StripParentheses(operand) is not BoundBinaryExpression comparison || !IsComparisonOperator(comparison.OperatorToken.Kind))
            return false;

        kind = comparison.OperatorToken.Kind;
        if (IntegerConstantEvaluator.TryEvaluate(comparison.Right, _target, out value))
        {
            subject = comparison.Left;
        }
        else if (IntegerConstantEvaluator.TryEvaluate(comparison.Left, _target, out value))
        {
            subject = comparison.Right;
            kind = kind switch
            {
                SyntaxKind.LessThanToken => SyntaxKind.GreaterThanToken,
                SyntaxKind.LessThanEqualsToken => SyntaxKind.GreaterThanEqualsToken,
                SyntaxKind.GreaterThanToken => SyntaxKind.LessThanToken,
                SyntaxKind.GreaterThanEqualsToken => SyntaxKind.LessThanEqualsToken,
                _ => kind,
            };
        }
        else
        {
            return false;
        }

        return !IntegerConstantEvaluator.TryEvaluate(subject, _target, out _);
    }

    private bool TryGetUnsignedType(QualifiedType type, int size, out QualifiedType unsignedType)
    {
        BuiltinTypeKind? kind = type.Type switch
        {
            BuiltinType builtinType when builtinType.BuiltinKind is BuiltinTypeKind.Int or BuiltinTypeKind.UnsignedInt => BuiltinTypeKind.UnsignedInt,
            BuiltinType builtinType when builtinType.BuiltinKind is BuiltinTypeKind.Long or BuiltinTypeKind.UnsignedLong => BuiltinTypeKind.UnsignedLong,
            BuiltinType builtinType when builtinType.BuiltinKind is BuiltinTypeKind.LongLong or BuiltinTypeKind.UnsignedLongLong => BuiltinTypeKind.UnsignedLongLong,
            _ when type.Type.Kind == TypeKind.Enum => size == 4 ? BuiltinTypeKind.UnsignedInt : BuiltinTypeKind.UnsignedLongLong,
            _ => null,
        };
        unsignedType = kind is BuiltinTypeKind builtin ? _types.Builtin(builtin) : default;
        return kind is not null && _target.SizeOf(unsignedType) == size;
    }

    private (GimpleValue Difference, GimpleTreeCode Code, GimpleValue Limit) EmitRangeTestOperands(RangeTest test, SyntaxNode? syntax)
    {
        QualifiedType type = test.UnsignedType;
        GimpleValue value = GimplifyValue(LowerExpression(test.Subject));
        if (!SameRepresentation(value.Type, type))
            value = EmitConvert(value, type, syntax);
        if (test.Low > 0)
            value = EmitBinary(GimpleTreeCode.MinusExpr, value, CreateUnsignedConstant((ulong)test.Low, type, syntax), type, syntax);
        else if (test.Low < 0)
            value = EmitBinary(GimpleTreeCode.PlusExpr, value, CreateUnsignedConstant((ulong)-test.Low, type, syntax), type, syntax);

        return (value, test.Inside ? GimpleTreeCode.LeExpr : GimpleTreeCode.GtExpr, CreateUnsignedConstant(test.Width, type, syntax));
    }

    private GimpleConstantValue CreateUnsignedConstant(ulong value, QualifiedType type, SyntaxNode? syntax)
        => new(_target.SizeOf(type) == 4 ? (object)(uint)value : value, type, syntax);

    private static bool IsSameSideEffectFreeValue(BoundExpression first, BoundExpression second)
    {
        first = StripParentheses(first);
        second = StripParentheses(second);
        if (GimpleTypes.IsVolatileOrAtomic(first.Type) || GimpleTypes.IsVolatileOrAtomic(second.Type) || !SameRepresentation(first.Type, second.Type))
            return false;

        return (first, second) switch
        {
            (BoundNameExpression a, BoundNameExpression b) => a.Symbol is VariableSymbol or ParameterSymbol or EnumConstantSymbol && ReferenceEquals(a.Symbol, b.Symbol),
            (BoundLiteralExpression a, BoundLiteralExpression b) => a.ConstantValue is not null && Equals(a.ConstantValue, b.ConstantValue),
            (BoundConversionExpression a, BoundConversionExpression b) => a.ConversionKind == b.ConversionKind && a.ConversionKind != BoundConversionKind.Error &&
                IsSameSideEffectFreeValue(a.Expression, b.Expression),
            (BoundCastExpression a, BoundCastExpression b) => IsSameSideEffectFreeValue(a.Expression, b.Expression),
            (BoundElementAccessExpression a, BoundElementAccessExpression b) => a.Index is not null && b.Index is not null &&
                IsSameSideEffectFreeValue(a.Expression, b.Expression) && IsSameSideEffectFreeValue(a.Index, b.Index),
            (BoundMemberAccessExpression a, BoundMemberAccessExpression b) => a.Field is not null && ReferenceEquals(a.Field, b.Field) &&
                a.OperatorToken.Kind == b.OperatorToken.Kind && IsSameSideEffectFreeValue(a.Expression, b.Expression),
            (BoundUnaryExpression a, BoundUnaryExpression b) => a.OperatorToken.Kind == b.OperatorToken.Kind &&
                a.OperatorToken.Kind is SyntaxKind.StarToken or SyntaxKind.MinusToken or SyntaxKind.TildeToken or SyntaxKind.PlusToken or SyntaxKind.BangToken &&
                IsSameSideEffectFreeValue(a.Operand, b.Operand),
            (BoundBinaryExpression a, BoundBinaryExpression b) => a.OperatorToken.Kind == b.OperatorToken.Kind &&
                a.OperatorToken.Kind is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken or SyntaxKind.AmpersandToken or
                    SyntaxKind.PipeToken or SyntaxKind.HatToken or SyntaxKind.LessThanLessThanToken or SyntaxKind.GreaterThanGreaterThanToken &&
                IsSameSideEffectFreeValue(a.Left, b.Left) && IsSameSideEffectFreeValue(a.Right, b.Right),
            _ => false,
        };
    }

    private static BoundExpression StripParentheses(BoundExpression expression)
    {
        while (expression is BoundParenthesizedExpression parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static bool IsComparisonOperator(SyntaxKind kind)
        => kind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken or SyntaxKind.LessThanToken or
            SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken;

    private GimpleValue LowerCompoundLiteralExpression(BoundCompoundLiteralExpression expression)
    {
        var target = CreateObjectTemporary(expression.Type, expression.Syntax);
        if (expression.Initializer is not null)
            LowerInitializer(target, expression.Initializer);
        else
            EmitZeroInitialize(target, expression.Syntax);

        return target;
    }

    // Only the final expression statement contributes the extension value
    private GimpleValue LowerStatementExpression(BoundStatementExpression expression)
    {
        var members = expression.Statement.Members;
        if (members.Length == 0)
            return new GimpleConstantValue(null, expression.Type, expression.Syntax);

        var regionDepth = _stackRegions.Count;
        for (var i = 0; i < members.Length - 1; i++)
            LowerNode(members[i]);

        GimpleValue value;
        if (members[^1] is BoundExpressionStatement expressionStatement)
        {
            value = LowerExpression(expressionStatement.Expression);
            if (_stackRegions.Count != regionDepth && !GimpleTypes.IsVoid(value.Type))
                value = Materialize(value);
        }
        else
        {
            LowerNode(members[^1]);
            value = new GimpleConstantValue(null, expression.Type, expression.Syntax);
        }
        CloseStackRegions(regionDepth, expression.Syntax);
        return value;
    }

    /// <summary>Emits a call statement and yields the temporary that receives its result</summary>
    /// <remarks>A discarded result leaves the call without a destination</remarks>
    /// <summary>Hands va_arg a temporary for an aggregate whose pieces were saved in separate registers</summary>
    private GimpleValue? LowerVariadicAggregate(BoundCastExpression cast)
    {
        if (cast.Type.Type is not PointerType pointer || cast.Expression is not BoundCallExpression call)
            return null;
        BoundExpression callee = call.Expression;
        while (callee is BoundConversionExpression conversion)
            callee = conversion.Expression;
        if (callee is not BoundNameExpression name || name.Symbol is not FunctionSymbol function ||
            function.IntrinsicKind != RuntimeIntrinsicKind.BuiltinVaArg || !CAbi.GathersVariadicAggregate(_target, pointer.PointeeType, out _))
        {
            return null;
        }
        GimpleTemporaryValue gathered = CreateTemporary(pointer.PointeeType, cast.Syntax);
        return EmitCall(call, discardResult: false, AddressOf(gathered, cast.Type, cast.Syntax));
    }

    private GimpleValue EmitCall(BoundCallExpression expression, bool discardResult, GimpleValue? extraArgument = null)
    {
        var callee = LowerCallCalleeExpression(expression.Expression);
        if (TryExpandMemoryCall(expression, callee, discardResult, out GimpleValue expanded))
            return expanded;
        var arguments = ImmutableArray.CreateBuilder<GimpleValue>(expression.Arguments.Length);
        foreach (var argument in expression.Arguments)
            arguments.Add(GimplifyArgument(LowerExpression(argument)));
        if (extraArgument is not null)
            arguments.Add(GimplifyArgument(extraArgument));

        var producesValue = !discardResult && !GimpleTypes.IsVoid(expression.Type) && !expression.Type.IsError;
        var result = producesValue ? CreateTemporary(expression.Type, expression.Syntax) : null;

        Emit(new GimpleCallStatement(
            result,
            callee,
            arguments.ToImmutable(),
            expression.FunctionType,
            expression.Type,
            expression.Syntax,
            isTailCall: false,
            isNoReturn: IsNoReturnCallee(callee)));

        return (GimpleValue?)result ?? new GimpleConstantValue(null, expression.Type, expression.Syntax);
    }

    private enum MemoryRoutine : byte
    {
        None,
        Copy,
        Move,
        Fill,
    }

    private const int InlineMemoryLimit = 64;
    private readonly Dictionary<CType, (FieldSymbol Field, QualifiedType Pointer)> _rawAccesses = new(ReferenceEqualityComparer.Instance);

    /// <summary>One pointer argument of a memory routine, with the lvalue it takes the address of when there is one</summary>
    private readonly record struct MemoryArgument(BoundExpression Pointer, BoundExpression? Place, bool IsDeclaredObject)
    {
        public QualifiedType Type => Place?.Type ?? TypeCatalog.Instance.Builtin(BuiltinTypeKind.Void);
        // A type fixes the alignment of a declared object only, a pointer handed to memcpy may be misaligned
        public int KnownAlignment(TargetInfo target)
            => IsDeclaredObject ? Math.Max(1, target.AlignOf(Type)) : 1;
    }

    /// <summary>Replaces a memcpy, memmove or memset of a small constant size with plain loads and stores</summary>
    private bool TryExpandMemoryCall(BoundCallExpression call, GimpleValue callee, bool discardResult, out GimpleValue result)
    {
        result = null!;
        MemoryRoutine routine = ClassifyMemoryRoutine(call, callee);
        if (routine == MemoryRoutine.None || !IntegerConstantEvaluator.TryEvaluate(call.Arguments[2], _target, out long size) ||
            size <= 0 || size > (_target.IsRegisterBytecode ? int.MaxValue : InlineMemoryLimit))
        {
            return false;
        }

        MemoryArgument destination = DescribeMemoryArgument(call.Arguments[0]);
        if (routine == MemoryRoutine.Fill)
            return TryExpandFill(call, destination, size, discardResult, out result);

        MemoryArgument source = DescribeMemoryArgument(call.Arguments[1]);
        QualifiedType loaded;
        QualifiedType stored;
        if (size is 1 or 2 or 4 or 8)
        {
            QualifiedType raw = UnsignedOfSize((int)size);
            bool typedDestination = IsScalarOfSize(destination.Type, size);
            bool typedSource = IsScalarOfSize(source.Type, size);
            stored = typedDestination ? destination.Type : typedSource ? source.Type : raw;
            loaded = typedSource ? source.Type : stored;
            if (!CanAccessAs(destination, ref stored) || !CanAccessAs(source, ref loaded))
                return false;
        }
        else
        {
            // The emitted copy interleaves its loads and stores, which an overlapping move does not allow
            if (routine == MemoryRoutine.Move)
                return false;
            if (!TryGetBlockType(size, destination, source, out stored))
                return false;
            loaded = stored;
        }

        bool storesDirectly = destination.IsDeclaredObject && SameUnqualified(destination.Type, stored);
        bool loadsDirectly = source.IsDeclaredObject && SameUnqualified(source.Type, loaded);
        GimpleValue target = LowerMemoryArgument(destination, storesDirectly);
        GimpleValue origin = LowerMemoryArgument(source, loadsDirectly);
        GimpleValue value = loadsDirectly ? origin : RawAccess(origin, loaded, call.Syntax);
        if (!GimpleTypes.IsAggregate(loaded))
            value = Reinterpret(GimplifyValue(value), stored, call.Syntax);
        EmitStore(storesDirectly ? (GimplePlace)target : RawAccess(target, stored, call.Syntax), value, call.Syntax);
        result = MemoryCallResult(call, target, storesDirectly, discardResult);
        return true;
    }

    private bool TryExpandFill(BoundCallExpression call, MemoryArgument destination, long size, bool discardResult, out GimpleValue result)
    {
        result = null!;
        bool isConstant = IntegerConstantEvaluator.TryEvaluate(call.Arguments[1], _target, out long fill);
        bool isZero = isConstant && (byte)fill == 0;
        QualifiedType stored;
        if (size is 1 or 2 or 4 or 8 && !(isZero && GimpleTypes.IsAggregate(destination.Type)))
        {
            stored = IsScalarOfSize(destination.Type, size) ? destination.Type : UnsignedOfSize((int)size);
            if (size > _target.RegisterSize && !isConstant || !CanAccessAs(destination, ref stored))
                return false;
        }
        else if (!isZero || !TryGetBlockType(size, destination, destination, out stored))
        {
            return false;
        }

        bool storesDirectly = destination.IsDeclaredObject && SameUnqualified(destination.Type, stored);
        GimpleValue target = LowerMemoryArgument(destination, storesDirectly);
        GimplePlace place = storesDirectly ? (GimplePlace)target : RawAccess(target, stored, call.Syntax);
        if (isZero)
        {
            EmitZeroInitialize(place, call.Syntax);
        }
        else
        {
            QualifiedType raw = UnsignedOfSize((int)size);
            const ulong everyByte = 0x0101010101010101;
            ulong mask = ulong.MaxValue >> (64 - (int)size * 8);
            GimpleValue pattern;
            if (isConstant)
            {
                pattern = CreateStorageConstant((everyByte * (byte)fill) & mask, raw, call.Syntax);
            }
            else
            {
                pattern = EmitConvert(LowerExpression(call.Arguments[1]), _types.Builtin(BuiltinTypeKind.UnsignedChar), call.Syntax);
                if (size > 1)
                {
                    pattern = EmitBinary(GimpleTreeCode.MultExpr, EmitConvert(pattern, raw, call.Syntax),
                        CreateStorageConstant(everyByte & mask, raw, call.Syntax), raw, call.Syntax);
                }
            }
            EmitStore(place, Reinterpret(pattern, stored, call.Syntax), call.Syntax);
        }

        result = MemoryCallResult(call, target, storesDirectly, discardResult);
        return true;
    }

    // An external name is the library routine whoever defines it, C11 7.1.3 reserves it
    private static MemoryRoutine ClassifyMemoryRoutine(BoundCallExpression call, GimpleValue callee)
    {
        if (callee is not GimpleSymbolValue symbol || symbol.Symbol is not FunctionSymbol function || function.StorageClass == StorageClass.Static ||
            call.Arguments.Length != 3 || function.FunctionType is not FunctionType type || type.Parameters.Length != 3 ||
            type.ReturnType.Type is not PointerType || type.Parameters[0].Type.Type is not PointerType ||
            !GimpleTypes.IsIntegerLike(type.Parameters[2].Type))
        {
            return MemoryRoutine.None;
        }

        bool takesSource = type.Parameters[1].Type.Type is PointerType;
        return function.Name switch
        {
            "memcpy" when takesSource => MemoryRoutine.Copy,
            "memmove" when takesSource => MemoryRoutine.Move,
            "memset" when GimpleTypes.IsIntegerLike(type.Parameters[1].Type) => MemoryRoutine.Fill,
            _ => MemoryRoutine.None,
        };
    }

    private static MemoryArgument DescribeMemoryArgument(BoundExpression pointer)
    {
        BoundExpression current = pointer;
        while (true)
        {
            switch (current)
            {
                case BoundParenthesizedExpression parenthesized:
                    current = parenthesized.Expression;
                    continue;
                case BoundCastExpression cast when cast.Type.Type is PointerType && cast.Expression.Type.Type is PointerType:
                    current = cast.Expression;
                    continue;
                case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.ArrayToPointer:
                    return Describe(conversion.Expression);
                case BoundConversionExpression conversion when conversion.ConversionKind != BoundConversionKind.Error &&
                                                               conversion.Type.Type is PointerType && conversion.Expression.Type.Type is PointerType:
                    current = conversion.Expression;
                    continue;
                case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.AmpersandToken:
                    return Describe(unary.Operand);
                default:
                    return new MemoryArgument(pointer, null, false);
            }
        }

        MemoryArgument Describe(BoundExpression place)
            => ArrayType.HasVariableSize(place.Type) || place.Type.Type is FunctionType || place.Type.IsError
                ? new MemoryArgument(pointer, null, false)
                : new MemoryArgument(pointer, place, IsDeclaredObject(place));
    }

    private static bool IsDeclaredObject(BoundExpression place)
        => place switch
        {
            BoundParenthesizedExpression parenthesized => IsDeclaredObject(parenthesized.Expression),
            BoundNameExpression name => name.Symbol is VariableSymbol or ParameterSymbol && !GimpleTypes.IsVolatileOrAtomic(name.Type),
            BoundMemberAccessExpression member => member.Field is not null && member.OperatorToken.Kind == SyntaxKind.DotToken &&
                !GimpleTypes.IsVolatileOrAtomic(member.Type) && IsDeclaredObject(member.Expression),
            BoundElementAccessExpression element => element.Index is not null && !GimpleTypes.IsVolatileOrAtomic(element.Type) &&
                StripArrayDecay(element.Expression) is BoundExpression array && array.Type.Type is ArrayType && IsDeclaredObject(array),
            _ => false,
        };

    private static BoundExpression StripArrayDecay(BoundExpression expression)
    {
        expression = StripParentheses(expression);
        return expression is BoundConversionExpression conversion && conversion.ConversionKind == BoundConversionKind.ArrayToPointer
            ? StripParentheses(conversion.Expression)
            : expression;
    }

    // A _Bool holds only zero and one, and long double keeps padding, so both move as raw bytes
    private bool IsScalarOfSize(QualifiedType type, long size)
        => type.Type switch
        {
            BuiltinType builtin => builtin.BuiltinKind is not (BuiltinTypeKind.Void or BuiltinTypeKind.Bool or BuiltinTypeKind.LongDouble) && _target.SizeOf(type) == size,
            _ => type.Type.Kind is TypeKind.Enum or TypeKind.Pointer && _target.SizeOf(type) == size,
        };

    private bool CanAccessAs(MemoryArgument argument, ref QualifiedType type)
    {
        int size = _target.SizeOf(type);
        if (argument.KnownAlignment(_target) >= size || argument.IsDeclaredObject && SameUnqualified(argument.Type, type))
            return true;
        if (!_target.SupportsMisalignedAccess)
            return false;
        // ARM32 lets a misaligned word through the integer registers but not through the floating ones
        if (_target.Architecture == TargetArchitectureKind.Arm32 && GimpleTypes.IsFloating(type))
            type = UnsignedOfSize(size);
        return true;
    }

    /// <summary>Picks the type a block moves as unless a call is the better choice</summary>
    private bool TryGetBlockType(long size, MemoryArgument destination, MemoryArgument source, out QualifiedType type)
    {
        int alignment = Math.Min(destination.KnownAlignment(_target), source.KnownAlignment(_target));
        foreach (MemoryArgument argument in new[] { destination, source })
        {
            if (argument.Type.Type is TagType && GimpleTypes.IsAggregate(argument.Type) && _target.SizeOf(argument.Type) == size &&
                UnpaddedSize(argument.Type) == size && (_target.SupportsMisalignedAccess || alignment >= _target.AlignOf(argument.Type)))
            {
                type = new QualifiedType(argument.Type.Type);
                return true;
            }
        }

        int element = 1;
        while (element * 2 <= Math.Min(alignment, _target.RegisterSize) && size % (element * 2) == 0)
            element *= 2;
        type = new QualifiedType(_types.ArrayOf(UnsignedOfSize(element), size / element));
        return _target.SupportsMisalignedAccess || (element == 1 ? size <= 4 : size / element <= 8);
    }

    // Copying members one by one drops padding, which a byte copy has to keep
    private long UnpaddedSize(QualifiedType type)
    {
        if (type.Type is ArrayType array)
            return array.Length is long length ? length * UnpaddedSize(array.ElementType) : 0;
        if (type.Type is not TagType tag || !GimpleTypes.IsAggregate(type))
            return GimpleTypes.IsVolatileOrAtomic(type) || type.Type is BuiltinType builtin && builtin.BuiltinKind == BuiltinTypeKind.LongDouble ? 0 : _target.SizeOf(type);
        if (tag.Symbol.TagKind != TagKind.Struct)
            return 0;

        long total = 0;
        foreach (FieldSymbol field in tag.Symbol.Fields)
        {
            if (field.IsBitField)
                return 0;
            total += UnpaddedSize(field.Type);
        }
        return total;
    }

    private GimpleValue LowerMemoryArgument(MemoryArgument argument, bool asPlace)
        => asPlace ? GimplifyReference(LowerPlace(argument.Place!)) : GimplifyValue(LowerExpression(argument.Pointer));

    // A union member is the one access that may read an object of any type
    private GimpleMemberAccessExpression RawAccess(GimpleValue pointer, QualifiedType type, SyntaxNode? syntax)
    {
        if (!_rawAccesses.TryGetValue(type.Type, out (FieldSymbol Field, QualifiedType Pointer) access))
        {
            var tag = new TagSymbol("<raw>", TagKind.Union, declaringSyntax: null);
            var field = new FieldSymbol("value", new QualifiedType(type.Type), tag, ordinal: 0, declaringSyntax: null);
            tag.TryDefineFields(ImmutableArray.Create(field));
            access = (field, new QualifiedType(_types.PointerTo(new QualifiedType(new TagType(tag)))));
            _rawAccesses.Add(type.Type, access);
        }

        return new GimpleMemberAccessExpression(GimplifyValue(EmitConvert(pointer, access.Pointer, syntax)), throughPointer: true, default,
            access.Field, access.Field.Type, syntax);
    }

    /// <summary>Gives the bits of a scalar to another scalar type of the same size</summary>
    private GimpleValue Reinterpret(GimpleValue value, QualifiedType type, SyntaxNode? syntax)
    {
        if (SameRepresentation(value.Type, type))
            return value;
        if (GimpleTypes.IsFloating(value.Type) == GimpleTypes.IsFloating(type))
            return EmitConvert(value, new QualifiedType(type.Type), syntax);

        QualifiedType raw = UnsignedOfSize(_target.SizeOf(type));
        if (!GimpleTypes.IsFloating(value.Type) && !SameRepresentation(value.Type, raw))
            value = EmitConvert(value, raw, syntax);
        QualifiedType viewed = GimpleTypes.IsFloating(type) ? new QualifiedType(type.Type) : raw;
        value = EmitUnary(GimpleTreeCode.ViewConvertExpr, value, viewed, syntax);
        return SameRepresentation(viewed, type) ? value : EmitConvert(value, new QualifiedType(type.Type), syntax);
    }

    private GimpleValue MemoryCallResult(BoundCallExpression call, GimpleValue target, bool isPlace, bool discardResult)
        => discardResult ? new GimpleConstantValue(null, call.Type, call.Syntax)
            : isPlace ? AddressOf((GimplePlace)target, call.Type, call.Syntax)
            : EmitConvert(target, call.Type, call.Syntax);

    private QualifiedType UnsignedOfSize(int size)
        => _types.Builtin(size switch
        {
            1 => BuiltinTypeKind.UnsignedChar,
            2 => BuiltinTypeKind.UnsignedShort,
            4 => BuiltinTypeKind.UnsignedInt,
            _ => BuiltinTypeKind.UnsignedLongLong,
        });

    private static bool SameUnqualified(QualifiedType left, QualifiedType right)
        => ReferenceEquals(left.Type, right.Type) ||
           left.Type is TagType a && right.Type is TagType b && ReferenceEquals(a.Symbol, b.Symbol);

    // A direct callee stays a function declaration so the call site keeps its symbol
    private GimpleValue LowerCallCalleeExpression(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundParenthesizedExpression parenthesized:
                return LowerCallCalleeExpression(parenthesized.Expression);

            case BoundConversionExpression conversion
                when conversion.ConversionKind is BoundConversionKind.Identity or BoundConversionKind.FunctionToPointer:
                return LowerCallCalleeExpression(conversion.Expression);

            case BoundNameExpression name when name.Symbol is FunctionSymbol:
                return LowerNameExpression(name);

            default:
                return GimplifyValue(LowerExpression(expression));
        }
    }

    private static bool IsNoReturnCallee(GimpleValue callee)
        => callee is GimpleSymbolValue symbol && symbol.Symbol is FunctionSymbol function &&
           (function.FunctionSpecifiers & FunctionSpecifiers.NoReturn) != 0;

    private GimplePlace LowerElementAccessExpression(BoundElementAccessExpression expression)
    {
        var target = LowerExpression(expression.Expression);
        var index = expression.Index is null ? null : GimplifyValue(LowerExpression(expression.Index));

        return new GimpleElementAccessExpression(
            GimplifyReferenceBase(target),
            index,
            expression.Type,
            expression.Syntax);
    }

    private GimplePlace LowerMemberAccessExpression(BoundMemberAccessExpression expression)
    {
        var throughPointer = expression.OperatorToken.Kind == SyntaxKind.ArrowToken;
        var target = LowerExpression(expression.Expression);
        var current = throughPointer ? GimplifyValue(target) : GimplifyReferenceBase(target);

        // A member of an anonymous aggregate lies at that aggregate's offset, so the unnamed hops are spelled out
        var aggregate = throughPointer && expression.Expression.Type.Type is PointerType pointer ? pointer.PointeeType : expression.Expression.Type;
        if (expression.Field is FieldSymbol field && aggregate.Type is TagType tag && !ReferenceEquals(field.ContainingTag, tag.Symbol) &&
            TryFindFieldPath(aggregate, field.Name, out var path))
        {
            for (var i = 0; i < path.Length - 1; i++)
            {
                current = new GimpleMemberAccessExpression(current, throughPointer, CreateSyntheticToken(SyntaxKind.IdentifierToken, path[i].Name),
                    path[i], new QualifiedType(path[i].Type.Type, path[i].Type.Qualifiers | aggregate.Qualifiers), expression.Syntax);
                throughPointer = false;
            }
        }

        return new GimpleMemberAccessExpression(
            current,
            throughPointer,
            expression.NameToken,
            expression.Field,
            expression.Type,
            expression.Syntax);
    }

    /// <summary>Lowers an assignable expression and recovers with a temporary when needed</summary>
    private GimplePlace LowerPlace(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundNameExpression name when name.Symbol is not null:
                return new GimpleSymbolValue(Resolve(name.Symbol), name.Type, name.Syntax);

            case BoundParenthesizedExpression parenthesized:
                return LowerPlace(parenthesized.Expression);

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.StarToken:
                return new GimpleIndirectExpression(GimplifyValue(LowerExpression(unary.Operand)), unary.Type, unary.Syntax);

            case BoundElementAccessExpression elementAccess:
                return LowerElementAccessExpression(elementAccess);

            case BoundMemberAccessExpression memberAccess:
                return LowerMemberAccessExpression(memberAccess);

            case BoundCompoundLiteralExpression compoundLiteral:
                return (GimplePlace)LowerCompoundLiteralExpression(compoundLiteral);

            case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.Identity:
                return LowerPlace(conversion.Expression);

            default:
                var lowered = LowerExpression(expression);
                return lowered as GimplePlace ?? CreateTemporary(expression.Type, expression.Syntax);
        }
    }

    /// <summary>Emits short-circuit control flow for a condition</summary>
    private void EmitConditional(BoundExpression condition, GimpleLabel whenTrue, GimpleLabel whenFalse)
    {
        switch (condition)
        {
            case BoundParenthesizedExpression parenthesized:
                EmitConditional(parenthesized.Expression, whenTrue, whenFalse);
                return;

            case BoundConversionExpression conversion when conversion.ConversionKind == BoundConversionKind.LValueToRValue && !ReadsAtomicObject(conversion) ||
                                                        conversion.ConversionKind == BoundConversionKind.Identity:
                EmitConditional(conversion.Expression, whenTrue, whenFalse);
                return;

            case BoundUnaryExpression negation when negation.OperatorToken.Kind == SyntaxKind.BangToken:
                EmitConditional(negation.Operand, whenFalse, whenTrue);
                return;

            case BoundBinaryExpression binary when binary.OperatorToken.Kind == SyntaxKind.AmpersandAmpersandToken:
                {
                    if (TryEmitRangeTestBranch(binary, whenTrue, whenFalse))
                        return;
                    var rightLabel = CreateGeneratedLabel("logical_rhs");
                    EmitConditional(binary.Left, rightLabel, whenFalse);
                    StartBlock(rightLabel);
                    EmitConditional(binary.Right, whenTrue, whenFalse);
                    return;
                }

            case BoundBinaryExpression binary when binary.OperatorToken.Kind == SyntaxKind.PipePipeToken:
                {
                    if (TryEmitRangeTestBranch(binary, whenTrue, whenFalse))
                        return;
                    var rightLabel = CreateGeneratedLabel("logical_rhs");
                    EmitConditional(binary.Left, whenTrue, rightLabel);
                    StartBlock(rightLabel);
                    EmitConditional(binary.Right, whenTrue, whenFalse);
                    return;
                }

            case BoundConditionalExpression conditional:
                {
                    var trueArm = CreateGeneratedLabel("cond_branch_true");
                    var falseArm = CreateGeneratedLabel("cond_branch_false");
                    EmitConditional(conditional.Condition, trueArm, falseArm);
                    StartBlock(trueArm);
                    EmitConditional(conditional.WhenTrue, whenTrue, whenFalse);
                    StartBlock(falseArm);
                    EmitConditional(conditional.WhenFalse, whenTrue, whenFalse);
                    return;
                }
        }

        EmitBranch(condition, whenTrue, whenFalse);
    }

    /// <summary>Emits the comparison terminator that selects between two labels</summary>
    /// <remarks>A condition that is not already a comparison is tested against zero</remarks>
    private void EmitBranch(BoundExpression condition, GimpleLabel whenTrue, GimpleLabel whenFalse)
    {
        if (condition is BoundBinaryExpression binary)
        {
            var comparison = GimpleOperators.FromBinaryOperator(
                binary.OperatorToken.Kind,
                binary.Left.Type,
                binary.Right.Type);

            if (GimpleOperators.IsComparison(comparison))
            {
                var left = GimplifyValue(LowerExpression(binary.Left));
                var right = GimplifyValue(LowerExpression(binary.Right));
                Emit(new GimpleCondStatement(comparison, left, right, whenTrue, whenFalse, condition.Syntax));
                return;
            }
        }

        var value = GimplifyValue(LowerExpression(condition));
        Emit(new GimpleCondStatement(
            GimpleTreeCode.NeExpr,
            value,
            CreateIntegerZero(value.Type, condition.Syntax),
            whenTrue,
            whenFalse,
            condition.Syntax));
    }

    /// <summary>Stores a value into a fresh temporary and returns it</summary>
    private GimpleTemporaryValue Materialize(GimpleValue value)
    {
        if (value is GimpleTemporaryValue temporary)
            return temporary;

        if (TryGetBitFieldAccess(value, out var member, out var placement))
            return Materialize(ExtractBitField(member, placement));

        var target = CreateTemporary(value.Type, value.Syntax);
        Emit(GimpleAssignStatement.Single(target, value, value.Syntax));
        return target;
    }

    // A register takes the computation of a temporary made for it, so no copy is left between the variable and its own phis
    private bool TryRetarget(GimplePlace target, GimpleValue value)
    {
        if (value is not GimpleTemporaryValue temporary || target is not GimpleSymbolValue || !IsRegister(target) ||
            !SameRepresentation(temporary.Type, target.Type) || _currentBlock is null || _currentBlock.Statements.Count == 0 ||
            _currentBlock.Statements[^1] is not GimpleAssignStatement assign || !ReferenceEquals(assign.Lhs, temporary))
        {
            return false;
        }
        _currentBlock.Statements[^1] = new GimpleAssignStatement(target, assign.Subcode, assign.Operands, assign.Syntax);
        return true;
    }

    /// <summary>Emits the store that gives a place its value</summary>
    private void EmitStore(GimplePlace target, GimpleValue value, SyntaxNode? syntax)
    {
        if (TryGetBitFieldAccess(target, out var member, out var placement))
        {
            InsertBitField(member, placement, value, syntax);
            return;
        }

        GimplePlace place = GimplifyReference(target);
        // A register is loaded in the one statement, only a store to memory needs the value in a register first
        GimpleValue stored = value is GimplePlace source && IsRegister(place) && !IsRegister(source) && !GimpleTypes.IsAggregate(source.Type) &&
                             !TryGetBitFieldAccess(source, out _, out _) && SameRepresentation(source.Type, place.Type)
            ? GimplifyReference(source)
            : GimplifyStoredValue(value);
        Emit(GimpleAssignStatement.Single(place, stored, syntax));
    }

    private bool TryGetBitFieldAccess(GimpleValue value, out GimpleMemberAccessExpression member, out FieldPlacement placement)
    {
        member = null!;
        placement = default;
        if (value is not GimpleMemberAccessExpression access || !access.Field!.IsBitField)
            return false;

        placement = _target.GetFieldPlacement(access.Field);
        if (!placement.IsBitField || placement.BitWidth <= 0)
            return false;

        member = access;
        return placement.BitWidth < StorageBits(access.Field.Type);
    }

    /// <summary>Reads the storage a bit-field shares and shifts its own bits down into place</summary>
    private GimpleValue ExtractBitField(GimpleMemberAccessExpression member, FieldPlacement placement)
    {
        var unitType = member.Field!.Type;
        var unitBits = StorageBits(unitType);
        var syntax = member.Syntax;
        var unit = ReadBitFieldStorage(member);

        if (!GimpleTypes.IsSigned(unitType, _target))
        {
            var shifted = placement.BitOffset == 0
                ? unit
                : EmitBinary(GimpleTreeCode.RshiftExpr, unit, CreateIntegerConstant(placement.BitOffset, unitType, syntax), unitType, syntax);
            return EmitBinary(GimpleTreeCode.BitAndExpr, shifted, CreateMaskConstant(placement.BitWidth, unitType, syntax), unitType, syntax);
        }

        // A signed field takes its sign from its own top bit, which only an arithmetic pair can spread
        var upper = unitBits - placement.BitOffset - placement.BitWidth;
        var raised = upper == 0
            ? unit
            : EmitBinary(GimpleTreeCode.LshiftExpr, unit, CreateIntegerConstant(upper, unitType, syntax), unitType, syntax);
        return EmitBinary(
            GimpleTreeCode.RshiftExpr,
            raised,
            CreateIntegerConstant(unitBits - placement.BitWidth, unitType, syntax),
            unitType,
            syntax);
    }

    /// <summary>Writes a bit-field back by clearing its bits in the shared storage and merging the new ones</summary>
    private void InsertBitField(GimpleMemberAccessExpression member, FieldPlacement placement, GimpleValue value, SyntaxNode? syntax)
    {
        var unitType = member.Field!.Type;
        var unit = ReadBitFieldStorage(member);
        var keepMask = ~(MaskBits(placement.BitWidth) << placement.BitOffset) & MaskBits(StorageBits(unitType));

        var cleared = EmitBinary(
            GimpleTreeCode.BitAndExpr,
            unit,
            CreateStorageConstant(keepMask, unitType, syntax),
            unitType,
            syntax);
        var narrowed = EmitBinary(
            GimpleTreeCode.BitAndExpr,
            ConvertToStorage(value, unitType, syntax),
            CreateMaskConstant(placement.BitWidth, unitType, syntax),
            unitType,
            syntax);
        var placed = placement.BitOffset == 0
            ? narrowed
            : EmitBinary(GimpleTreeCode.LshiftExpr, narrowed, CreateIntegerConstant(placement.BitOffset, unitType, syntax), unitType, syntax);
        var merged = EmitBinary(GimpleTreeCode.BitIorExpr, cleared, placed, unitType, syntax);

        Emit(GimpleAssignStatement.Single(GimplifyReference(member), GimplifyValue(merged), syntax));
    }

    private GimpleValue ReadBitFieldStorage(GimpleMemberAccessExpression member)
    {
        var target = CreateTemporary(member.Field!.Type, member.Syntax);
        Emit(GimpleAssignStatement.Single(target, GimplifyReference(member), member.Syntax));
        return target;
    }

    private GimpleValue ConvertToStorage(GimpleValue value, QualifiedType unitType, SyntaxNode? syntax)
    {
        var operand = GimplifyValue(value);
        if (ReferenceEquals(operand.Type.Type, unitType.Type))
            return operand;

        return EmitConvert(operand, unitType, syntax);
    }

    private GimpleConstantValue CreateMaskConstant(int bitWidth, QualifiedType unitType, SyntaxNode? syntax)
        => CreateStorageConstant(MaskBits(bitWidth), unitType, syntax);

    private GimpleConstantValue CreateStorageConstant(UInt128 bits, QualifiedType type, SyntaxNode? syntax)
        => _target.SizeOf(type) == 16
            ? new GimpleConstantValue(GimpleTypes.IsSigned(type, _target) ? (object)unchecked((Int128)bits) : bits, type, syntax)
            : CreateIntegerConstant(unchecked((long)bits), type, syntax);

    private static UInt128 MaskBits(int bitWidth)
        => bitWidth >= 128 ? UInt128.MaxValue : ((UInt128)1 << bitWidth) - 1;

    private int StorageBits(QualifiedType type)
        => Math.Max(1, _target.SizeOf(type)) * 8;

    /// <summary>Emits a unary computation into a fresh temporary</summary>
    private GimpleValue EmitUnary(GimpleTreeCode code, GimpleValue operand, QualifiedType type, SyntaxNode? syntax)
    {
        if (code == GimpleTreeCode.None || code == GimpleTreeCode.ErrorMark)
            return new GimpleErrorValue(syntax);

        var target = CreateTemporary(type, syntax);
        Emit(GimpleAssignStatement.Unary(target, code, GimplifyValue(operand), syntax));
        return target;
    }

    /// <summary>Emits a binary computation into a fresh temporary</summary>
    private GimpleValue EmitBinary(GimpleTreeCode code, GimpleValue left, GimpleValue right, QualifiedType type, SyntaxNode? syntax)
    {
        if (code == GimpleTreeCode.None || code == GimpleTreeCode.ErrorMark)
            return new GimpleErrorValue(syntax);

        var target = CreateTemporary(type, syntax);
        Emit(GimpleAssignStatement.Binary(target, code, GimplifyValue(left), GimplifyValue(right), syntax));
        return target;
    }

    /// <summary>Reduces an operand to a register or an invariant a computation may consume</summary>
    private GimpleValue GimplifyValue(GimpleValue value)
    {
        if (IsRegister(value))
            return value;

        if (value is GimplePlace place)
            return Materialize(GimplifyReference(place));

        return Materialize(value);
    }

    // A global, a static, a volatile object and a local whose address is taken live in memory, and an operation reads them into a temporary
    private bool IsRegister(GimpleValue value)
    {
        if (!GimpleOperandRules.IsRegisterOperand(value))
            return false;
        if (value is not GimpleSymbolValue symbol || GimpleTypes.IsAggregate(symbol.Type))
            return true;
        if (GimpleTypes.IsVolatileOrAtomic(symbol.Type))
            return false;
        return symbol.Symbol switch
        {
            ParameterSymbol parameter => !parameter.IsAddressTaken,
            VariableSymbol variable => _localVariables.Contains(variable) && !variable.IsAddressTaken &&
                variable.StorageClass is not (StorageClass.Extern or StorageClass.Static or StorageClass.ThreadLocal),
            _ => true,
        };
    }

    /// <summary>Reduces a call argument to an operand the call statement may carry</summary>
    private GimpleValue GimplifyArgument(GimpleValue value)
        => GimpleTypes.IsAggregate(value.Type) && value is GimplePlace aggregate
            ? GimplifyReference(aggregate)
            : GimplifyValue(value);

    /// <summary>Reduces a returned operand to a shape the return statement may carry</summary>
    private GimpleValue GimplifyReturnOperand(GimpleValue value)
        => GimpleTypes.IsAggregate(value.Type) && value is GimplePlace aggregate
            ? GimplifyReference(aggregate)
            : GimplifyValue(value);

    /// <summary>Reduces a stored value to a single right-hand side</summary>
    /// <remarks>An aggregate keeps its reference form so the store copies memory in place</remarks>
    private GimpleValue GimplifyStoredValue(GimpleValue value)
    {
        if (GimpleTypes.IsAggregate(value.Type) && value is GimplePlace aggregate)
            return GimplifyReference(aggregate);

        return GimplifyValue(value);
    }

    /// <summary>Reduces a reference tree so each of its operands satisfies the operand rules</summary>
    private GimplePlace GimplifyReference(GimplePlace place)
    {
        switch (place)
        {
            case GimpleIndirectExpression indirect:
                {
                    var address = GimplifyValue(indirect.Address);
                    return ReferenceEquals(address, indirect.Address)
                        ? indirect
                        : new GimpleIndirectExpression(address, indirect.Type, indirect.Syntax);
                }

            case GimpleElementAccessExpression element:
                {
                    if (ScaledElementAddress(element) is GimpleValue address)
                        return new GimpleIndirectExpression(address, element.Type, element.Syntax);

                    var target = GimplifyReferenceBase(element.Expression);
                    var index = element.Index is null ? null : GimplifyValue(element.Index);
                    return ReferenceEquals(target, element.Expression) && ReferenceEquals(index, element.Index)
                        ? element
                        : new GimpleElementAccessExpression(target, index, element.Type, element.Syntax);
                }

            case GimpleMemberAccessExpression member:
                {
                    var target = member.ThroughPointer
                        ? GimplifyValue(member.Expression)
                        : GimplifyReferenceBase(member.Expression);

                    return ReferenceEquals(target, member.Expression)
                        ? member
                        : new GimpleMemberAccessExpression(
                            target,
                            member.ThroughPointer,
                            member.NameToken,
                            member.Field,
                            member.Type,
                            member.Syntax);
                }

            default:
                return place;
        }
    }

    // An element size no addressing mode scales by leaves a multiply, which the optimizer sees only as statements of its own
    private GimpleValue? ScaledElementAddress(GimpleElementAccessExpression element)
    {
        if (element.Index is null or GimpleConstantValue || ArrayType.IsVariablyModified(element.Type))
            return null;
        int size = _target.SizeOf(element.Type);
        if (size <= 1 || TargetRegisterInfo.ScalesIndex(_target, size))
            return null;

        GimpleValue start;
        if (element.Expression.Type.Type is PointerType)
            start = GimplifyValue(element.Expression);
        else if (element.Expression is GimplePlace array && !ReachesThroughUnion(array))
            start = AddressOf(array, new QualifiedType(_types.PointerTo(array.Type)), element.Syntax);
        else
            return null;

        SyntaxNode? syntax = element.Syntax;
        QualifiedType difference = PointerDifferenceType();
        GimpleValue index = EmitConvert(GimplifyValue(element.Index), difference, syntax);
        GimpleValue offset = EmitBinary(GimpleTreeCode.MultExpr, index, CreateIntegerConstant(size, difference, syntax), difference, syntax);
        GimpleValue bytes = EmitBinary(GimpleTreeCode.PointerPlusExpr, EmitConvert(start, BytePointerType(), syntax), offset, BytePointerType(), syntax);
        return EmitConvert(bytes, new QualifiedType(_types.PointerTo(element.Type)), syntax);
    }

    // A union member read through an indirection would lose the union that lets it alias every type
    internal static bool ReachesThroughUnion(GimpleValue place)
    {
        GimpleValue current = place;
        while (true)
        {
            if (current is GimpleMemberAccessExpression member)
            {
                QualifiedType container = member.ThroughPointer && member.Expression.Type.Type is PointerType pointer
                    ? pointer.PointeeType
                    : member.Expression.Type;
                if (container.Type.Kind == TypeKind.Union)
                    return true;
                if (member.ThroughPointer)
                    return false;
                current = member.Expression;
            }
            else if (current is GimpleElementAccessExpression element && element.Expression.Type.Type is ArrayType)
            {
                current = element.Expression;
            }
            else
            {
                return false;
            }
        }
    }

    private GimpleValue AddressOf(GimplePlace place, QualifiedType type, SyntaxNode? syntax)
    {
        GimplePlace reference = GimplifyReference(place);
        if (reference is GimpleIndirectExpression indirect)
            return EmitConvert(indirect.Address, type, syntax);

        GimpleTemporaryValue target = CreateTemporary(type, syntax);
        Emit(GimpleAssignStatement.Single(target, new GimpleAddressOfExpression(reference, type, syntax), syntax));
        return target;
    }

    /// <summary>Reduces the base of a reference tree, which may stay a nested reference</summary>
    private GimpleValue GimplifyReferenceBase(GimpleValue value)
    {
        if (value is GimpleSymbolValue && value.Type.Type is PointerType)
            return GimplifyValue(value);
        if (value is GimpleSymbolValue or GimpleTemporaryValue)
            return value;

        if (value is GimplePlace place)
        {
            var reference = GimplifyReference(place);

            // A pointer base is addressed indirectly, so it has to be a plain value
            if (reference is GimpleIndirectExpression && GimpleTypes.IsPointerLike(reference.Type))
                return GimplifyValue(reference);

            return reference;
        }

        return GimplifyValue(value);
    }

    private static bool DeclaresVariableArray(BoundDeclaration declaration)
        => declaration.StorageClass is not (StorageClass.Static or StorageClass.Extern or StorageClass.Typedef) &&
           declaration.Declarators.Any(static declarator => declarator.Symbol is VariableSymbol && ArrayType.HasVariableSize(declarator.Type));

    private void CollectLabelRegions(BoundStatement statement, ImmutableArray<BoundDeclaration> regions)
    {
        switch (statement)
        {
            case BoundCompoundStatement compound:
                foreach (var member in compound.Members)
                {
                    if (member is BoundDeclaration declaration && DeclaresVariableArray(declaration))
                    {
                        regions = regions.Add(declaration);
                        _declaresVariableArrays = true;
                    }
                    else if (member is BoundStatement nested)
                        CollectLabelRegions(nested, regions);
                }
                break;
            case BoundLabelStatement label:
                if (label.Label is not null)
                    _labelRegions[label.Label] = regions;
                CollectLabelRegions(label.Statement, regions);
                break;
            case BoundIfStatement ifStatement:
                CollectLabelRegions(ifStatement.ThenStatement, regions);
                if (ifStatement.ElseStatement is not null)
                    CollectLabelRegions(ifStatement.ElseStatement, regions);
                break;
            case BoundForStatement forStatement:
                if (forStatement.Initializer is BoundDeclaration initializer && DeclaresVariableArray(initializer))
                {
                    regions = regions.Add(initializer);
                    _declaresVariableArrays = true;
                }
                CollectLabelRegions(forStatement.Statement, regions);
                break;
            case BoundWhileStatement whileStatement:
                CollectLabelRegions(whileStatement.Statement, regions);
                break;
            case BoundDoStatement doStatement:
                CollectLabelRegions(doStatement.Statement, regions);
                break;
            case BoundSwitchStatement switchStatement:
                CollectLabelRegions(switchStatement.Statement, regions);
                break;
            case BoundCaseStatement caseStatement:
                CollectLabelRegions(caseStatement.Statement, regions);
                break;
            case BoundDefaultStatement defaultStatement:
                CollectLabelRegions(defaultStatement.Statement, regions);
                break;
        }
    }

    private GimpleLabel AtCurrentRegionDepth(GimpleLabel label)
    {
        _jumpTargetRegionDepths[label] = _stackRegions.Count;
        return label;
    }

    private void EmitJump(GimpleLabel target, SyntaxNode? syntax)
    {
        if (_jumpTargetRegionDepths.TryGetValue(target, out var depth) && depth < _stackRegions.Count)
            EmitStackRestore(_stackRegions[depth].SavedStack, syntax);
        Emit(new GimpleGotoStatement(target, syntax));
    }

    private void RestoreStackForLabel(LabelSymbol label, SyntaxNode? syntax)
    {
        var target = _labelRegions.TryGetValue(label, out var regions) ? regions : ImmutableArray<BoundDeclaration>.Empty;
        var shared = 0;
        while (shared < _stackRegions.Count && shared < target.Length && ReferenceEquals(target[shared], _stackRegions[shared].Declaration))
            shared++;
        if (shared < _stackRegions.Count)
            EmitStackRestore(_stackRegions[shared].SavedStack, syntax);
    }

    private void CloseStackRegions(int depth, SyntaxNode? syntax)
    {
        if (_stackRegions.Count <= depth)
            return;
        if (!IsCurrentBlockTerminated())
            EmitStackRestore(_stackRegions[depth].SavedStack, syntax);
        _stackRegions.RemoveRange(depth, _stackRegions.Count - depth);
    }

    private void EvaluateVariableLengths(QualifiedType type, SyntaxNode? syntax)
    {
        for (var current = type.Type; current is not null;)
        {
            if (current is VariableArrayType variable && !_lengths.ContainsKey(variable))
            {
                var length = _boundLengths.TryGetValue(variable, out var bound)
                    ? EmitConvert(LowerRValue(bound), SizeType(), syntax)
                    : CreateIntegerZero(SizeType(), syntax);
                var captured = CreateTemporary(SizeType(), syntax);
                EmitStore(captured, length, syntax);
                _lengths[variable] = captured;
            }
            current = current switch
            {
                ArrayType array => array.ElementType.Type,
                PointerType pointer => pointer.PointeeType.Type,
                _ => null,
            };
        }
    }

    private GimpleValue ElementCount(QualifiedType type, SyntaxNode? syntax)
    {
        if (type.Type is not ArrayType array)
            return CreateIntegerConstant(1, SizeType(), syntax);

        GimpleValue length;
        if (array is VariableArrayType variable)
        {
            if (!_lengths.ContainsKey(variable))
                EvaluateVariableLengths(type, syntax);
            length = _lengths[variable];
        }
        else
        {
            length = CreateIntegerConstant(array.Length ?? 0, SizeType(), syntax);
        }
        return MultiplySizes(length, ElementCount(array.ElementType, syntax), syntax);
    }

    private GimpleValue VariableSize(QualifiedType type, SyntaxNode? syntax)
        => MultiplySizes(ElementCount(type, syntax), CreateIntegerConstant(_target.SizeOf(InnermostElementType(type)), SizeType(), syntax), syntax);

    private GimpleValue MultiplySizes(GimpleValue left, GimpleValue right, SyntaxNode? syntax)
    {
        var leftConstant = left is GimpleConstantValue constant && constant.Value is var a && IntegerConstantEvaluator.TryConvertConstantToLong(a, out var leftValue) ? leftValue : (long?)null;
        var rightConstant = right is GimpleConstantValue gimpleConstant && gimpleConstant.Value is var b && IntegerConstantEvaluator.TryConvertConstantToLong(b, out var rightValue) ? rightValue : (long?)null;
        if (leftConstant is long l && rightConstant is long r)
            return CreateIntegerConstant(unchecked(l * r), SizeType(), syntax);
        if (leftConstant == 1)
            return right;
        if (rightConstant == 1)
            return left;
        return EmitBinary(GimpleTreeCode.MultExpr, left, right, SizeType(), syntax);
    }

    private static QualifiedType InnermostElementType(QualifiedType type)
    {
        while (type.Type is ArrayType array)
            type = array.ElementType;
        return type;
    }

    private QualifiedType ElementPointerType(QualifiedType arrayType)
        => new QualifiedType(_types.PointerTo(InnermostElementType(arrayType)));

    private static bool HasVariableSizePointee(QualifiedType type)
        => type.Type is PointerType pointer && ArrayType.HasVariableSize(pointer.PointeeType);

    private GimpleValue LowerVariableArrayAddress(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundParenthesizedExpression parenthesized:
                return LowerVariableArrayAddress(parenthesized.Expression);

            case BoundConversionExpression conversion when conversion.ConversionKind is BoundConversionKind.Identity or BoundConversionKind.LValueToRValue:
                return LowerVariableArrayAddress(conversion.Expression);

            case BoundNameExpression name when name.Symbol is Symbol symbol && _variableArrays.TryGetValue(symbol, out var address):
                return address;

            case BoundUnaryExpression unary when unary.OperatorToken.Kind == SyntaxKind.StarToken:
                return EmitConvert(GimplifyValue(LowerExpression(unary.Operand)), ElementPointerType(expression.Type), expression.Syntax);

            case BoundElementAccessExpression elementAccess when elementAccess.Index is not null:
                {
                    var pointer = GimplifyValue(LowerExpression(elementAccess.Expression));
                    var index = GimplifyValue(LowerExpression(elementAccess.Index));
                    return EmitConvert(EmitVariablePointerPlus(pointer, index, expression.Syntax), ElementPointerType(expression.Type), expression.Syntax);
                }

            default:
                return new GimpleErrorValue(expression.Syntax);
        }
    }

    private GimpleValue EmitVariablePointerPlus(GimpleValue pointer, GimpleValue offset, SyntaxNode? syntax)
    {
        var pointee = ((PointerType)pointer.Type.Type).PointeeType;
        var stride = EmitConvert(ElementCount(pointee, syntax), PointerDifferenceType(), syntax);
        var scaled = EmitBinary(GimpleTreeCode.MultExpr, EmitConvert(offset, PointerDifferenceType(), syntax), stride, PointerDifferenceType(), syntax);
        var elementPointer = ElementPointerType(pointee);
        var stepped = EmitBinary(GimpleTreeCode.PointerPlusExpr, EmitConvert(pointer, elementPointer, syntax), scaled, elementPointer, syntax);
        return EmitConvert(stepped, pointer.Type, syntax);
    }

    private GimpleValue EmitVariablePointerDifference(GimpleValue left, GimpleValue right, QualifiedType type, SyntaxNode? syntax)
    {
        var pointee = ((PointerType)left.Type.Type).PointeeType;
        var elementPointer = ElementPointerType(pointee);
        var elements = EmitBinary(GimpleTreeCode.PointerDiffExpr, EmitConvert(left, elementPointer, syntax), EmitConvert(right, elementPointer, syntax),
            PointerDifferenceType(), syntax);
        var stride = EmitConvert(ElementCount(pointee, syntax), PointerDifferenceType(), syntax);
        return EmitConvert(EmitBinary(GimpleTreeCode.ExactDivExpr, elements, stride, PointerDifferenceType(), syntax), type, syntax);
    }

    private GimpleValue LowerVariableSizeof(BoundSizeofExpression expression, QualifiedType operandType)
    {
        if (expression.Expression is not null)
            _ = LowerVariableArrayAddress(expression.Expression);
        else
            EvaluateVariableLengths(operandType, expression.Syntax);
        return EmitConvert(VariableSize(operandType, expression.Syntax), expression.Type, expression.Syntax);
    }

    private QualifiedType SizeType()
        => IntegerTypeOfPointerSize(BuiltinTypeKind.UnsignedInt, BuiltinTypeKind.UnsignedLong, BuiltinTypeKind.UnsignedLongLong);

    private QualifiedType PointerDifferenceType()
        => IntegerTypeOfPointerSize(BuiltinTypeKind.Int, BuiltinTypeKind.Long, BuiltinTypeKind.LongLong);

    private QualifiedType IntegerTypeOfPointerSize(params BuiltinTypeKind[] candidates)
    {
        foreach (var candidate in candidates)
        {
            var type = _types.Builtin(candidate);
            if (_target.SizeOf(type) >= _target.PointerSize)
                return type;
        }
        return _types.Builtin(candidates[^1]);
    }

    // The bytecode machine frees stack only when a frame returns, so a function keeps its own top and reuses space it gives back
    private bool CanMoveStackBack => _target.Architecture != TargetArchitectureKind.RegisterBytecode;

    private QualifiedType BytePointerType()
        => new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Char)));

    private void InitializeStackTop(SyntaxNode? syntax)
    {
        var top = CreateTemporary(BytePointerType(), syntax);
        EmitStore(top, EmitConvert(EmitStackIntrinsic(RuntimeIntrinsicKind.StackSave, null, syntax), BytePointerType(), syntax), syntax);
        _stackTop = top;
    }

    private GimpleValue EmitStackSave(SyntaxNode? syntax)
    {
        if (CanMoveStackBack)
            return EmitStackIntrinsic(RuntimeIntrinsicKind.StackSave, null, syntax);
        if (_stackTop is null)
            InitializeStackTop(syntax);
        return Materialize(EmitConvert(_stackTop!, BytePointerType(), syntax));
    }

    private void EmitStackRestore(GimpleValue saved, SyntaxNode? syntax)
    {
        if (CanMoveStackBack)
            EmitStackIntrinsic(RuntimeIntrinsicKind.StackRestore, saved, syntax);
        else
            EmitStore((GimplePlace)_stackTop!, saved, syntax);
    }

    private GimpleValue EmitStackAllocate(GimpleValue bytes, SyntaxNode? syntax)
    {
        if (CanMoveStackBack)
            return EmitStackIntrinsic(RuntimeIntrinsicKind.StackAllocate, bytes, syntax);
        if (_stackTop is null)
            InitializeStackTop(syntax);

        var rounded = EmitBinary(GimpleTreeCode.BitAndExpr,
            EmitBinary(GimpleTreeCode.PlusExpr, bytes, CreateIntegerConstant(15, SizeType(), syntax), SizeType(), syntax),
            CreateIntegerConstant(-16, SizeType(), syntax), SizeType(), syntax);
        var offset = EmitUnary(GimpleTreeCode.NegateExpr, EmitConvert(rounded, PointerDifferenceType(), syntax), PointerDifferenceType(), syntax);
        var top = Materialize(EmitBinary(GimpleTreeCode.PointerPlusExpr, _stackTop!, offset, BytePointerType(), syntax));
        var lowest = Materialize(EmitConvert(EmitStackIntrinsic(RuntimeIntrinsicKind.StackSave, null, syntax), BytePointerType(), syntax));

        var grow = CreateGeneratedLabel("stack_grow");
        var done = CreateGeneratedLabel("stack_ready");
        Emit(new GimpleCondStatement(GimpleTreeCode.LtExpr, top, lowest, grow, done, syntax));
        StartBlock(grow);
        var shortfall = EmitConvert(EmitBinary(GimpleTreeCode.PointerDiffExpr, lowest, top, PointerDifferenceType(), syntax), SizeType(), syntax);
        EmitStackIntrinsic(RuntimeIntrinsicKind.StackAllocate, shortfall, syntax);
        Emit(new GimpleGotoStatement(done, syntax));
        StartBlock(done);

        EmitStore((GimplePlace)_stackTop!, top, syntax);
        return top;
    }

    private GimpleValue EmitStackIntrinsic(RuntimeIntrinsicKind kind, GimpleValue? operand, SyntaxNode? syntax)
    {
        if (!_stackIntrinsics.TryGetValue(kind, out var function))
        {
            var voidPointer = new QualifiedType(_types.PointerTo(_types.Builtin(BuiltinTypeKind.Void)));
            var (name, returnType, parameterType) = kind switch
            {
                RuntimeIntrinsicKind.StackAllocate => ("__builtin_alloca", voidPointer, SizeType()),
                RuntimeIntrinsicKind.StackSave => ("__builtin_stack_save", voidPointer, (QualifiedType?)null),
                _ => ("__builtin_stack_restore", _types.Builtin(BuiltinTypeKind.Void), voidPointer),
            };
            var parameters = parameterType is QualifiedType p
                ? ImmutableArray.Create(new ParameterSymbol("value", p, declaringSyntax: null))
                : ImmutableArray<ParameterSymbol>.Empty;
            var functionType = _types.FunctionReturning(returnType, parameters, hasPrototype: true, isVariadic: false);
            function = new FunctionSymbol(name, new QualifiedType(functionType), StorageClass.Extern, FunctionSpecifiers.None,
                isDefinition: false, declaringSyntax: null, kind);
            _stackIntrinsics.Add(kind, function);
        }

        var signature = function.FunctionType!;
        var arguments = operand is null
            ? ImmutableArray<GimpleValue>.Empty
            : ImmutableArray.Create(GimplifyArgument(EmitConvert(operand, signature.Parameters[0].Type, syntax)));
        var result = GimpleTypes.IsVoid(signature.ReturnType) ? null : CreateTemporary(signature.ReturnType, syntax);
        Emit(new GimpleCallStatement(result, new GimpleSymbolValue(function, function.Type, syntax), arguments, signature,
            signature.ReturnType, syntax));
        return (GimpleValue?)result ?? new GimpleConstantValue(null, signature.ReturnType, syntax);
    }

    // Only the object a value was read from is volatile or atomic, the value is not
    private GimpleTemporaryValue CreateTemporary(QualifiedType type, SyntaxNode? syntax)
        => CreateObjectTemporary(WithoutOrdering(type), syntax);

    private GimpleTemporaryValue CreateObjectTemporary(QualifiedType type, SyntaxNode? syntax)
    {
        var temporary = new GimpleTemporaryValue(_temporaryOrdinal++, type, syntax);
        _temporaries.Add(temporary);
        return temporary;
    }

    private static QualifiedType WithoutOrdering(QualifiedType type)
        => GimpleTypes.IsVolatileOrAtomic(type) ? new QualifiedType(type.Type, type.Qualifiers & ~(TypeQualifiers.Volatile | TypeQualifiers.Atomic)) : type;

    private GimpleConstantValue CreateIntegerZero(QualifiedType type, SyntaxNode? syntax)
        => CreateIntegerConstant(0, type, syntax);

    private GimpleConstantValue CreateIntegerOne(QualifiedType type, SyntaxNode? syntax)
        => CreateIntegerConstant(1, type, syntax);

    private GimpleConstantValue CreateIntegerConstant(long value, QualifiedType type, SyntaxNode? syntax)
    {
        var constantType = type.IsError || GimpleTypes.IsPointerLike(type)
            ? _types.Builtin(BuiltinTypeKind.Int)
            : WithoutOrdering(type);

        return new GimpleConstantValue((int)value == value ? (int)value : value, constantType, syntax);
    }

    // Statements after a terminator begin a distinct unreachable block
    private void Emit(GimpleStatement statement)
    {
        if (_currentBlock is null || _currentBlock.HasTerminator)
            StartBlock(CreateGeneratedLabel("unreachable"));

        _currentBlock!.Statements.Add(statement);
    }

    // Preserve fallthrough explicitly when the previous block has no terminator
    private void StartBlock(GimpleLabel label)
    {
        if (label is null)
            throw new ArgumentNullException(nameof(label));

        if (_currentBlock is not null && !_currentBlock.HasTerminator)
            _currentBlock.Statements.Add(new GimpleGotoStatement(label));

        _currentBlock = new BlockBuilder(label);
        _blocks.Add(_currentBlock);
    }

    private bool IsCurrentBlockTerminated() => _currentBlock?.HasTerminator == true;

    private GimpleLabel CreateGeneratedLabel(string prefix)
        => new GimpleLabel($"{prefix}_{_labelOrdinal++.ToString(CultureInfo.InvariantCulture)}");

    private GimpleLabel GetLabel(LabelSymbol? symbol, SyntaxNode? syntax = null)
    {
        if (symbol is null)
            return CreateGeneratedLabel("missing_label");

        if (!_labels.TryGetValue(symbol, out var label))
        {
            label = new GimpleLabel(symbol.Name, symbol, syntax ?? symbol.DeclaringSyntax);
            _labels.Add(symbol, label);
        }

        return label;
    }

    // An address names a block of its own that only the indirect goto enters, so no edge from that goto ever needs splitting
    private GimpleConstantValue LowerLabelAddress(BoundLabelAddressExpression expression, QualifiedType type)
    {
        if (!_labelAddresses.TryGetValue(expression.Label, out GimpleLabel? landing))
        {
            landing = CreateGeneratedLabel(expression.Label.Name + "_address");
            _labelAddresses.Add(expression.Label, landing);
        }

        return new GimpleConstantValue(new GimpleLabelAddress(landing, GetLabel(expression.Label), _currentFunction), type, expression.Syntax);
    }

    // Every indirect goto of a function shares one dispatch block, whose successors are the blocks of all label addresses
    private void EmitIndirectGotoBlocks()
    {
        if (_indirectGotoLabel is null)
            return;

        ImmutableArray<KeyValuePair<LabelSymbol, GimpleLabel>> landings = _labelAddresses.ToImmutableArray();
        StartBlock(_indirectGotoLabel);
        Emit(new GimpleIndirectGotoStatement(_indirectGotoTarget!, landings.Select(static pair => pair.Value).ToImmutableArray()));
        foreach ((LabelSymbol label, GimpleLabel landing) in landings)
        {
            StartBlock(landing);
            Emit(new GimpleGotoStatement(GetLabel(label)));
        }
    }

    private GimpleLabel GetBreakTarget()
        => _breakTargets.Count != 0 ? _breakTargets.Peek() : CreateGeneratedLabel("invalid_break");

    private GimpleLabel GetContinueTarget()
        => _continueTargets.Count != 0 ? _continueTargets.Peek() : CreateGeneratedLabel("invalid_continue");

    private GimpleLabel GetCaseLabel(BoundCaseStatement statement)
    {
        if (_switches.Count != 0 && _switches.Peek().CaseLabels.TryGetValue(statement, out var label))
            return label;

        return CreateGeneratedLabel("case");
    }

    private GimpleLabel GetDefaultLabel(BoundDefaultStatement statement)
    {
        if (_switches.Count != 0)
            return _switches.Peek().DefaultLabel;

        return CreateGeneratedLabel("default");
    }

    /// <summary>Collects case labels owned by one switch while skipping nested switches</summary>
    private SwitchLabels CollectSwitchLabels(BoundStatement statement)
    {
        var cases = ImmutableArray.CreateBuilder<GimpleSwitchCase>();
        var caseLabels = new Dictionary<BoundCaseStatement, GimpleLabel>();
        GimpleLabel? defaultLabel = null;

        void Visit(BoundStatement current)
        {
            switch (current)
            {
                case BoundCaseStatement caseStatement:
                    {
                        var label = CreateGeneratedLabel("case");
                        caseLabels.Add(caseStatement, label);
                        var value = IntegerConstantEvaluator.TryEvaluateConstant(caseStatement.Expression, _target, out object? constantValue)
                            ? new GimpleConstantValue(constantValue, caseStatement.Expression.Type, caseStatement.Expression.Syntax)
                            : new GimpleConstantValue(null, caseStatement.Expression.Type, caseStatement.Expression.Syntax);

                        cases.Add(new GimpleSwitchCase(value, label));
                        Visit(caseStatement.Statement);
                        break;
                    }

                case BoundDefaultStatement defaultStatement:
                    defaultLabel ??= CreateGeneratedLabel("default");
                    Visit(defaultStatement.Statement);
                    break;

                case BoundCompoundStatement compound:
                    foreach (var member in compound.Members)
                    {
                        if (member is BoundStatement nested)
                            Visit(nested);
                    }
                    break;

                case BoundLabelStatement labelStatement:
                    Visit(labelStatement.Statement);
                    break;

                // A case label may sit anywhere in the switch body, inside an if or a loop as well
                case BoundIfStatement ifStatement:
                    Visit(ifStatement.ThenStatement);
                    if (ifStatement.ElseStatement is not null)
                        Visit(ifStatement.ElseStatement);
                    break;

                case BoundWhileStatement whileStatement:
                    Visit(whileStatement.Statement);
                    break;

                case BoundDoStatement doStatement:
                    Visit(doStatement.Statement);
                    break;

                case BoundForStatement forStatement:
                    Visit(forStatement.Statement);
                    break;

                case BoundSwitchStatement:
                    break;
            }
        }

        Visit(statement);
        return new SwitchLabels(cases.ToImmutable(), caseLabels, defaultLabel);
    }

    /// <summary>Evaluates the supported syntax-only integer constant expression subset</summary>
    private static bool TryEvaluateIntegerConstantExpression(ExpressionSyntax expression, out long value)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax literal:
                return IntegerConstantEvaluator.TryConvertConstantToLong(literal.LiteralToken.Value, out value) ||
                       SyntaxFacts.TryParseIntegerLiteral(literal.LiteralToken.Text, out value);

            case ParenthesizedExpressionSyntax parenthesized:
                return TryEvaluateIntegerConstantExpression(parenthesized.Expression, out value);

            case CastExpressionSyntax cast:
                return TryEvaluateIntegerConstantExpression(cast.Expression, out value);

            case UnaryExpressionSyntax unary:
                return TryEvaluateUnaryIntegerConstant(unary.OperatorToken.Kind, unary.Operand, out value);

            case BinaryExpressionSyntax binary:
                return TryEvaluateBinaryIntegerConstant(binary.Left, binary.OperatorToken.Kind, binary.Right, out value);

            case ConditionalExpressionSyntax conditional:
                return TryEvaluateConditionalIntegerConstant(
                    conditional.Condition,
                    conditional.WhenTrue,
                    conditional.WhenFalse,
                    out value);

            default:
                value = 0;
                return false;
        }
    }

    private static bool TryEvaluateUnaryIntegerConstant(
        SyntaxKind operatorKind,
        ExpressionSyntax operandExpression,
        out long value)
    {
        value = 0;
        if (!TryEvaluateIntegerConstantExpression(operandExpression, out var operand))
            return false;

        return TryEvaluateUnaryIntegerConstant(operatorKind, operand, out value);
    }

    // Checked arithmetic turns overflow into a failed constant evaluation
    private static bool TryEvaluateUnaryIntegerConstant(SyntaxKind operatorKind, long operand, out long value)
    {
        value = 0;

        try
        {
            switch (operatorKind)
            {
                case SyntaxKind.PlusToken:
                    value = operand;
                    return true;
                case SyntaxKind.MinusToken:
                    value = checked(-operand);
                    return true;
                case SyntaxKind.TildeToken:
                    value = ~operand;
                    return true;
                case SyntaxKind.BangToken:
                    value = operand == 0 ? 1 : 0;
                    return true;
                default:
                    return false;
            }
        }
        catch (OverflowException)
        {
            value = 0;
            return false;
        }
    }

    private static bool TryEvaluateBinaryIntegerConstant(
        ExpressionSyntax leftExpression,
        SyntaxKind operatorKind,
        ExpressionSyntax rightExpression,
        out long value)
    {
        value = 0;

        if (!TryEvaluateIntegerConstantExpression(leftExpression, out var left) ||
            !TryEvaluateIntegerConstantExpression(rightExpression, out var right))
        {
            return false;
        }

        return TryEvaluateBinaryIntegerConstant(left, operatorKind, right, out value);
    }

    // Reject invalid shifts, division by zero, and arithmetic overflow
    private static bool TryEvaluateBinaryIntegerConstant(
        long left,
        SyntaxKind operatorKind,
        long right,
        out long value)
    {
        value = 0;

        try
        {
            switch (operatorKind)
            {
                case SyntaxKind.StarToken:
                    value = checked(left * right);
                    return true;
                case SyntaxKind.SlashToken:
                    if (right == 0)
                        return false;
                    value = left / right;
                    return true;
                case SyntaxKind.PercentToken:
                    if (right == 0)
                        return false;
                    value = left % right;
                    return true;
                case SyntaxKind.PlusToken:
                    value = checked(left + right);
                    return true;
                case SyntaxKind.MinusToken:
                    value = checked(left - right);
                    return true;
                case SyntaxKind.LessThanLessThanToken:
                    if (right < 0 || right >= 64)
                        return false;
                    value = checked(left << (int)right);
                    return true;
                case SyntaxKind.GreaterThanGreaterThanToken:
                    if (right < 0 || right >= 64)
                        return false;
                    value = left >> (int)right;
                    return true;
                case SyntaxKind.LessThanToken:
                    value = left < right ? 1 : 0;
                    return true;
                case SyntaxKind.LessThanEqualsToken:
                    value = left <= right ? 1 : 0;
                    return true;
                case SyntaxKind.GreaterThanToken:
                    value = left > right ? 1 : 0;
                    return true;
                case SyntaxKind.GreaterThanEqualsToken:
                    value = left >= right ? 1 : 0;
                    return true;
                case SyntaxKind.EqualsEqualsToken:
                    value = left == right ? 1 : 0;
                    return true;
                case SyntaxKind.BangEqualsToken:
                    value = left != right ? 1 : 0;
                    return true;
                case SyntaxKind.AmpersandToken:
                    value = left & right;
                    return true;
                case SyntaxKind.PipeToken:
                    value = left | right;
                    return true;
                case SyntaxKind.HatToken:
                    value = left ^ right;
                    return true;
                case SyntaxKind.AmpersandAmpersandToken:
                    value = left != 0 && right != 0 ? 1 : 0;
                    return true;
                case SyntaxKind.PipePipeToken:
                    value = left != 0 || right != 0 ? 1 : 0;
                    return true;
                case SyntaxKind.CommaToken:
                    value = right;
                    return true;
                default:
                    return false;
            }
        }
        catch (OverflowException)
        {
            value = 0;
            return false;
        }
    }

    private static bool TryEvaluateConditionalIntegerConstant(
        ExpressionSyntax condition,
        ExpressionSyntax whenTrue,
        ExpressionSyntax whenFalse,
        out long value)
    {
        value = 0;

        if (!TryEvaluateIntegerConstantExpression(condition, out var conditionValue))
            return false;

        return conditionValue != 0
            ? TryEvaluateIntegerConstantExpression(whenTrue, out value)
            : TryEvaluateIntegerConstantExpression(whenFalse, out value);
    }

    private static GimpleConversionKind ToGimpleConversionKind(BoundConversionKind kind)
    {
        return kind switch
        {
            BoundConversionKind.Identity => GimpleConversionKind.Identity,
            BoundConversionKind.LValueToRValue => GimpleConversionKind.LValueToRValue,
            BoundConversionKind.ArrayToPointer => GimpleConversionKind.ArrayToPointer,
            BoundConversionKind.FunctionToPointer => GimpleConversionKind.FunctionToPointer,
            BoundConversionKind.Implicit => GimpleConversionKind.Implicit,
            BoundConversionKind.Explicit => GimpleConversionKind.Explicit,
            BoundConversionKind.Error => GimpleConversionKind.Error,
            _ => GimpleConversionKind.Error,
        };
    }

    private static bool IsLogicalOperator(SyntaxKind kind)
        => kind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken;

    private static SyntaxToken CreateSyntheticToken(SyntaxKind kind, string text)
    {
        return new SyntaxToken(
            kind,
            0,
            text,
            value: null,
            ImmutableArray<SyntaxTrivia>.Empty,
            ImmutableArray<SyntaxTrivia>.Empty);
    }

    /// <summary>Tracks labels active while lowering one switch body</summary>
    private sealed class SwitchContext
    {
        public GimpleLabel BreakLabel { get; }
        internal Dictionary<BoundCaseStatement, GimpleLabel> CaseLabels { get; }
        public GimpleLabel DefaultLabel { get; }

        public SwitchContext(
            GimpleLabel breakLabel,
            Dictionary<BoundCaseStatement, GimpleLabel> caseLabels,
            GimpleLabel defaultLabel)
        {
            BreakLabel = breakLabel;
            CaseLabels = caseLabels ?? throw new ArgumentNullException(nameof(caseLabels));
            DefaultLabel = defaultLabel ?? throw new ArgumentNullException(nameof(defaultLabel));
        }
    }

    /// <summary>Stores labels collected before a switch body is emitted</summary>
    private readonly struct SwitchLabels
    {
        public ImmutableArray<GimpleSwitchCase> Cases { get; }
        internal Dictionary<BoundCaseStatement, GimpleLabel> CaseLabels { get; }
        public GimpleLabel? DefaultLabel { get; }

        public SwitchLabels(
            ImmutableArray<GimpleSwitchCase> cases,
            Dictionary<BoundCaseStatement, GimpleLabel> caseLabels,
            GimpleLabel? defaultLabel)
        {
            Cases = cases.IsDefault ? ImmutableArray<GimpleSwitchCase>.Empty : cases;
            CaseLabels = caseLabels ?? throw new ArgumentNullException(nameof(caseLabels));
            DefaultLabel = defaultLabel;
        }
    }

    /// <summary>Accumulates statements for one basic block</summary>
    private sealed class BlockBuilder
    {
        public GimpleLabel Label { get; }
        public List<GimpleStatement> Statements { get; } = new();
        public bool HasTerminator => Statements.Count != 0 && Statements[^1].IsTerminator;

        public BlockBuilder(GimpleLabel label)
        {
            Label = label ?? throw new ArgumentNullException(nameof(label));
        }

        public GimpleBasicBlock ToImmutable()
            => new GimpleBasicBlock(Label, Statements.ToImmutableArray());
    }
}
