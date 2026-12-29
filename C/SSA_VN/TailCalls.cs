using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Cnidaria.C;

/// <summary>
/// Marks the calls that leave through their callee: the function returns the call's value unchanged, so the frame goes before
/// the call and the callee returns straight to this function's caller. Stack arguments go into the incoming argument area,
/// which therefore has to be large enough for them, and nothing the callee could reach may live in the frame.
/// </summary>
internal sealed class TailCalls
{
    // Bounds the walk through blocks that only hand the value on, which an empty loop would otherwise never leave
    private const int MaxForwarders = 16;

    private readonly GimpleFunctionAnnotations _function;
    private readonly TargetInfo _target;
    private readonly FunctionType _functionType;

    private TailCalls(GimpleFunctionAnnotations function, TargetInfo target, FunctionType functionType)
    {
        _function = function;
        _target = target;
        _functionType = functionType;
    }

    public static GimpleFunctionAnnotations Mark(GimpleFunctionAnnotations function, TargetInfo target, ValueNumberingOptions valueNumberingOptions)
    {
        if (!TargetRegisterInfo.SupportsTailCalls(target, indirect: false) || function.Symbol?.FunctionType is not FunctionType functionType || functionType.IsVariadic ||
            CAbi.RequiresHiddenReturnBuffer(target, functionType.ReturnType) || !KeepsFrameToItself(function))
            return function;

        var marker = new TailCalls(function, target, functionType);
        int callerStackSize = marker.IncomingArgumentAreaSize(out bool callerHasStackAggregate);
        var replacements = new Dictionary<GimpleStatementAnnotations, GimpleStatementAnnotations>();
        var redefinitions = new Dictionary<GimpleDefinition, GimpleDefinition>();
        foreach (GimpleBlockAnnotations block in function.Blocks)
        {
            if (marker.FindTailCall(block, callerStackSize, callerHasStackAggregate) is not GimpleStatementAnnotations instruction)
                continue;
            var call = (GimpleCallStatement)instruction.Statement;
            var tailCall = new GimpleCallStatement(call.Lhs, call.Function, call.Arguments, call.FunctionType, call.Type, call.Syntax, isTailCall: true, virtualTarget: call.Virtual, unwind: call.Unwind);
            replacements.Add(instruction, SsaRewriting.Restate(instruction, tailCall, redefinitions));
        }

        return replacements.Count == 0 ? function : SsaRewriting.Replace(function, replacements, redefinitions, valueNumberingOptions);
    }

    // A frame address the callee could hold, a frame that grows, or a jump buffer that saved it all need the frame to outlive the call
    private static bool KeepsFrameToItself(GimpleFunctionAnnotations function)
    {
        var locals = new HashSet<Symbol>();
        var addressed = new HashSet<Symbol>();
        foreach (GimpleBlockAnnotations block in function.Blocks)
        {
            foreach (GimpleStatementAnnotations instruction in block.Statements)
            {
                switch (instruction.Statement)
                {
                    case GimpleDeclarationStatement declaration:
                        if (declaration.Symbol is VariableSymbol variable && variable.StorageClass is StorageClass.None or StorageClass.Auto or StorageClass.Register)
                            locals.Add(variable);
                        break;

                    case GimpleAssignStatement assign:
                        if (!CollectFrameAddresses(assign.Lhs, addressed))
                            return false;
                        foreach (GimpleValue operand in assign.Operands)
                        {
                            if (!CollectFrameAddresses(operand, addressed))
                                return false;
                        }
                        break;

                    case GimpleCallStatement call:
                        if (DirectCallee(call.Function) is FunctionSymbol callee &&
                            (callee.IntrinsicKind is RuntimeIntrinsicKind.StackAllocate or RuntimeIntrinsicKind.StackSave or RuntimeIntrinsicKind.BuiltinVaStart ||
                             ReturnsTwice(callee.Name)))
                            return false;
                        if (call.Lhs is not null && !CollectFrameAddresses(call.Lhs, addressed) || !CollectFrameAddresses(call.Function, addressed))
                            return false;
                        foreach (GimpleValue argument in call.Arguments)
                        {
                            if (!CollectFrameAddresses(argument, addressed))
                                return false;
                        }
                        break;

                    case GimpleAsmStatement asmStatement:
                        if (!CollectAsmFrameAddresses(asmStatement.Outputs, addressed) || !CollectAsmFrameAddresses(asmStatement.Inputs, addressed))
                            return false;
                        break;

                    case GimpleCondStatement conditional:
                        if (!CollectFrameAddresses(conditional.Lhs, addressed) || !CollectFrameAddresses(conditional.Rhs, addressed))
                            return false;
                        break;

                    case GimpleSwitchStatement switchStatement:
                        if (!CollectFrameAddresses(switchStatement.Expression, addressed))
                            return false;
                        break;

                    case GimpleIndirectGotoStatement indirectGoto:
                        if (!CollectFrameAddresses(indirectGoto.Target, addressed))
                            return false;
                        break;

                    case GimpleReturnStatement returnStatement:
                        if (returnStatement.Expression is not null && !CollectFrameAddresses(returnStatement.Expression, addressed))
                            return false;
                        break;

                    case GimpleVectorStatement vector:
                        foreach (GimpleValue operand in vector.Operands)
                        {
                            if (!CollectFrameAddresses(operand, addressed))
                                return false;
                        }
                        break;
                }
            }
        }

        return !addressed.Overlaps(locals);
    }

    // Collects the symbols whose address is taken, and fails on a frame object no declaration names
    private static bool CollectFrameAddresses(GimpleValue value, HashSet<Symbol> addressed)
    {
        switch (value)
        {
            case GimpleAddressOfExpression addressOf:
                return AddressRoot(addressOf.Target, addressed) && CollectFrameAddresses(addressOf.Target, addressed);
            case GimpleUnaryExpression unary:
                return CollectFrameAddresses(unary.Operand, addressed);
            case GimpleBinaryExpression binary:
                return CollectFrameAddresses(binary.Left, addressed) && CollectFrameAddresses(binary.Right, addressed);
            case GimpleConversionExpression conversion:
                return CollectFrameAddresses(conversion.Operand, addressed);
            case GimpleCastExpression cast:
                return CollectFrameAddresses(cast.Operand, addressed);
            case GimpleIndirectExpression indirect:
                return CollectFrameAddresses(indirect.Address, addressed);
            case GimpleElementAccessExpression elementAccess:
                return CollectFrameAddresses(elementAccess.Expression, addressed) &&
                       (elementAccess.Index is null || CollectFrameAddresses(elementAccess.Index, addressed));
            case GimpleMemberAccessExpression memberAccess:
                return CollectFrameAddresses(memberAccess.Expression, addressed);
            default:
                return true;
        }
    }

    private static bool CollectAsmFrameAddresses(ImmutableArray<GimpleAsmOperand> operands, HashSet<Symbol> addressed)
    {
        foreach (GimpleAsmOperand operand in operands)
        {
            GimpleValue? value = operand.Target ?? operand.Value;
            if (value is null)
                continue;
            if (value is GimplePlace place && InlineAsmConstraints.PreferredStorage(operand.Constraint, value.Type) == InlineAsmOperandStorage.Memory &&
                !AddressRoot(place, addressed))
                return false;
            if (!CollectFrameAddresses(value, addressed) || operand.Target is not null && operand.Value is not null && !CollectFrameAddresses(operand.Value, addressed))
                return false;
        }

        return true;
    }

    // Parameters live in the frame whatever declares them, and so does every temporary
    private static bool AddressRoot(GimpleValue place, HashSet<Symbol> addressed)
    {
        switch (place)
        {
            case GimpleSymbolValue symbolValue:
                if (symbolValue.Symbol is ParameterSymbol)
                    return false;
                addressed.Add(symbolValue.Symbol);
                return true;
            case GimpleTemporaryValue:
                return false;
            case GimpleElementAccessExpression elementAccess:
                return elementAccess.Expression.Type.Type is PointerType || AddressRoot(elementAccess.Expression, addressed);
            case GimpleMemberAccessExpression memberAccess:
                return memberAccess.ThroughPointer || AddressRoot(memberAccess.Expression, addressed);
            default:
                return true;
        }
    }

    // The names GCC's special_function_p gives returns_twice: a later longjmp comes back into this frame
    private static bool ReturnsTwice(string name)
    {
        string bare = name.StartsWith("__", StringComparison.Ordinal) ? name[2..] : name.StartsWith('_') ? name[1..] : name;
        return bare is "setjmp" or "sigsetjmp" || name is "savectx" or "vfork" or "getcontext";
    }

    private static FunctionSymbol? DirectCallee(GimpleValue function)
        => function switch
        {
            GimpleAddressOfExpression addressOf => DirectCallee(addressOf.Target),
            GimpleSymbolValue symbolValue => symbolValue.Symbol as FunctionSymbol,
            _ => null,
        };

    private GimpleStatementAnnotations? FindTailCall(GimpleBlockAnnotations block, int callerStackSize, bool callerHasStackAggregate)
    {
        ImmutableArray<GimpleStatementAnnotations> statements = block.Statements;
        int index = statements.Length - 1;
        if (index >= 0 && statements[index].Statement is GimpleGotoStatement or GimpleReturnStatement)
            index--;
        while (index >= 0 && statements[index].Statement is GimpleNopStatement or GimpleDeclarationStatement)
            index--;
        if (index < 0 || statements[index].Statement is not GimpleCallStatement call || call.IsTerminator || ReferenceEquals(call.Unwind, GimpleUnwind.Terminate))
            return null;
        if (DirectCallee(call.Function) is FunctionSymbol callee
                ? callee.IsIntrinsic || TargetRegisterInfo.IsInlineVectorIntrinsic(_target, callee) || TargetRegisterInfo.IsInlineMultiplyAdd(_target, callee)
                : !TargetRegisterInfo.SupportsTailCalls(_target, indirect: true))
            return null;

        GimpleStatementAnnotations instruction = statements[index];
        GimpleName? value = null;
        foreach (GimpleDefinition definition in instruction.Definitions)
        {
            if (definition.Name.Variable.Kind != GimpleVariableKind.Memory)
            {
                value = definition.Name;
                break;
            }
        }
        if (call.Lhs is not null && value is null ||
            !ReturnsCallValue(block, index + 1, value, out bool returnsValue) ||
            !FitsTailCall(call, returnsValue, callerStackSize, callerHasStackAggregate))
            return null;

        return instruction;
    }

    // Follows blocks that only hand the value on, through the phis that rename it, to the return
    private bool ReturnsCallValue(GimpleBlockAnnotations block, int start, GimpleName? value, out bool returnsValue)
    {
        returnsValue = false;
        GimpleBlockAnnotations current = block;
        for (int step = 0; step <= MaxForwarders; step++)
        {
            ImmutableArray<GimpleStatementAnnotations> statements = current.Statements;
            ControlFlowBlock? next = null;
            for (int i = start; i < statements.Length; i++)
            {
                GimpleStatement statement = statements[i].Statement;
                if (statement is GimpleNopStatement or GimpleDeclarationStatement)
                    continue;
                if (i != statements.Length - 1)
                    return false;
                if (statement is GimpleReturnStatement returnStatement)
                {
                    if (returnStatement.Expression is null)
                        return true;
                    returnsValue = true;
                    return value is not null && statements[i].Operands.Length != 0 && ReferenceEquals(statements[i].Operands[0].Name, value);
                }
                if (statement is not GimpleGotoStatement jump || !_function.ControlFlowFunction.TryGetBlock(jump.Target, out next) || next is null)
                    return false;
            }

            if (next is null)
            {
                foreach (ControlFlowEdge edge in current.ControlFlowBlock.Successors)
                {
                    if (edge.Target.IsExit)
                        continue;
                    if (next is not null)
                        return false;
                    next = edge.Target;
                }
                if (next is null)
                    return true;
            }

            if (!_function.TryGetBlock(next, out GimpleBlockAnnotations? nextBlock) || nextBlock is null)
                return false;
            if (value is not null)
                value = PhiCarrying(nextBlock, current.ControlFlowBlock, value) ?? value;
            current = nextBlock;
            start = 0;
        }

        return false;
    }

    private static GimpleName? PhiCarrying(GimpleBlockAnnotations block, ControlFlowBlock predecessor, GimpleName value)
    {
        foreach (GimplePhi phi in block.Phis)
        {
            foreach (GimplePhiOperand operand in phi.Operands)
            {
                if (ReferenceEquals(operand.Predecessor, predecessor) && ReferenceEquals(operand.Value, value))
                    return phi.Result;
            }
        }

        return null;
    }

    // The callee's arguments, return buffer and return convention have to be ones this function's frame can hand over
    private bool FitsTailCall(GimpleCallStatement call, bool returnsValue, int callerStackSize, bool callerHasStackAggregate)
    {
        if (CAbi.RequiresHiddenReturnBuffer(_target, call.Type) || returnsValue && !SharesReturnConvention(_functionType.ReturnType, call.Type))
            return false;

        FunctionType? signature = call.FunctionType;
        bool variadic = signature?.IsVariadic == true;
        int slotSize = _target.RegisterSize;
        int minimum = TargetRegisterInfo.MinimumOutgoingArgumentAreaSize(_target, slotSize);
        int calleeStackSize = minimum;
        var cursor = new AbiCursor();
        for (int i = 0; i < call.Arguments.Length; i++)
        {
            bool unnamed = variadic && i >= signature!.Parameters.Length;
            AbiValue value = CAbi.ClassifyValue(_target, call.Arguments[i].Type, isReturn: false, unnamed, variadic);
            if (value.PassingKind is AbiPassingKind.Indirect or AbiPassingKind.Unsupported)
                return false;
            foreach (AbiLocation location in CAbi.AssignArgumentLocations(value, ref cursor, slotSize))
            {
                if (location.Kind == AbiLocationKind.Stack)
                    calleeStackSize = Math.Max(calleeStackSize, location.EndByte(slotSize));
            }
        }

        // An aggregate parameter is read where it arrived, which the stack arguments overwrite
        return calleeStackSize == minimum || calleeStackSize <= callerStackSize && !callerHasStackAggregate;
    }

    private int IncomingArgumentAreaSize(out bool hasStackAggregate)
    {
        hasStackAggregate = false;
        int slotSize = _target.RegisterSize;
        int size = TargetRegisterInfo.MinimumOutgoingArgumentAreaSize(_target, slotSize);
        var cursor = new AbiCursor();
        foreach (ParameterSymbol parameter in _functionType.Parameters)
        {
            AbiValue value = CAbi.ClassifyValue(_target, parameter.Type, isReturn: false, isVariadicUnnamedArgument: false);
            foreach (AbiLocation location in CAbi.AssignArgumentLocations(value, ref cursor, slotSize))
            {
                if (location.Kind != AbiLocationKind.Stack)
                    continue;
                size = Math.Max(size, location.EndByte(slotSize));
                hasStackAggregate |= GimpleTypes.IsAggregate(parameter.Type);
            }
        }

        return size;
    }

    // Narrow integers come back extended by their own signedness, which the caller's caller relies on
    private bool SharesReturnConvention(QualifiedType callerType, QualifiedType calleeType)
    {
        AbiValue caller = CAbi.ClassifyValue(_target, callerType, isReturn: true, isVariadicUnnamedArgument: false);
        AbiValue callee = CAbi.ClassifyValue(_target, calleeType, isReturn: true, isVariadicUnnamedArgument: false);
        if (caller.PassingKind != callee.PassingKind || caller.PassingKind is not (AbiPassingKind.Scalar or AbiPassingKind.MultiRegister) ||
            caller.Size != callee.Size || caller.Segments.Length != callee.Segments.Length)
            return false;
        for (int i = 0; i < caller.Segments.Length; i++)
        {
            if (caller.Segments[i].Offset != callee.Segments[i].Offset || caller.Segments[i].Size != callee.Segments[i].Size ||
                caller.Segments[i].RegisterClass != callee.Segments[i].RegisterClass)
                return false;
        }

        return caller.Size >= 4 || !GimpleTypes.IsIntegerLike(callerType) ||
               GimpleTypes.IsSigned(callerType, _target) == GimpleTypes.IsSigned(calleeType, _target);
    }
}
