using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.X86;
using static Cnidaria.X86.X86InstrKind;

namespace Cnidaria.C;

public sealed partial class X86CodeGenerator
{
    private sealed partial class FunctionEmissionContext
    {
        private bool IsX86Intrinsic(LirInstruction instruction, out X86IntrinsicCall call)
        {
            call = default;
            return instruction.Kind == LirInstructionKind.Call && instruction.Operands.Length != 0 &&
                   instruction.Operands[0].Symbol is FunctionSymbol function && X86Intrinsics.TryParse(function.Name, out call);
        }

        private bool TryEmitX86Intrinsic(LirInstruction instruction)
        {
            if (!IsX86Intrinsic(instruction, out X86IntrinsicCall call))
                return false;

            ImmutableArray<LirOperand> arguments = instruction.Operands[1..];
            if (call.Intrinsic.Form == X86IntrinsicForm.Sequence)
                EmitIntrinsicSequence(instruction, call, arguments);
            else
                EmitIntrinsicOperation(instruction, call, arguments);

            return true;
        }

        private void EmitIntrinsicOperation(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            X86Intrinsic intrinsic = call.Intrinsic;
            X86InstrKind kind = intrinsic.Kind;
            LirOperand? mask = null;
            LirOperand? initial = null;
            List<LirOperand> sources = [.. arguments];
            X86RoundingMode rounding = call.Rounds ? TakeRounding(sources, kind, instruction) : X86RoundingMode.None;
            bool maskLeads = intrinsic.Form is X86IntrinsicForm.Mask || (intrinsic.Flags & X86IntrinsicFlags.MaskLeads) != 0;
            switch (call.Masking)
            {
                case X86IntrinsicMasking.Merge when intrinsic.Form == X86IntrinsicForm.Store:
                    mask = TakeArgument(sources, 1, instruction);
                    break;
                case X86IntrinsicMasking.Merge when maskLeads:
                case X86IntrinsicMasking.Zero:
                    mask = TakeArgument(sources, 0, instruction);
                    break;
                case X86IntrinsicMasking.Merge:
                    initial = TakeArgument(sources, 0, instruction);
                    mask = TakeArgument(sources, 0, instruction);
                    break;
                case X86IntrinsicMasking.MergeLast:
                    mask = TakeArgument(sources, sources.Count - 1, instruction);
                    initial = TakeArgument(sources, sources.Count - 1, instruction);
                    kind = intrinsic.Alternate;
                    break;
                case X86IntrinsicMasking.MergeIndex:
                    mask = TakeArgument(sources, 2, instruction);
                    initial = TakeArgument(sources, 1, instruction);
                    kind = intrinsic.Alternate;
                    break;
            }
            if (kind == Invalid)
                throw Unsupported(instruction, $"'{call.Name}' has no masked form.");
            if (intrinsic.Form == X86IntrinsicForm.Accumulate && initial is null)
                initial = TakeArgument(sources, 0, instruction);

            if ((intrinsic.Flags & X86IntrinsicFlags.DuplicateFirst) != 0 && sources.Count == 1)
                sources.Insert(0, sources[0]);
            if ((intrinsic.Flags & X86IntrinsicFlags.Swapped) != 0)
                (sources[0], sources[1]) = (sources[1], sources[0]);
            if ((intrinsic.Flags & X86IntrinsicFlags.MantissaImmediate) != 0)
                CombineMantissaImmediates(sources, instruction);
            int explicitOperands = sources.Count + (intrinsic.Immediate >= 0 ? 2 : 1);
            bool avx = _owner._machineTarget.HasAvx;
            bool destructive = initial is null && intrinsic.Form == X86IntrinsicForm.Vector &&
                               !X86Forms.ForKind(kind).Any(form => (avx || form.Space == X86EncodingSpace.Legacy) && form.ExplicitOperandCount == explicitOperands);
            if (destructive)
                initial = TakeArgument(sources, 0, instruction);

            int opMask = 0;
            if (mask is LirOperand maskOperand)
            {
                LoadMaskRegister(maskOperand, X86Register.K1, instruction);
                opMask = 1;
            }

            var pool = new IntrinsicScratch(this);
            bool hasImmediate = HasImmediateForm(kind);
            var operands = new List<X86Operand>();
            for (int i = 0; i < sources.Count; i++)
            {
                bool last = i == sources.Count - 1;
                operands.Add(IntrinsicOperand(sources[i], call, intrinsic, kind, last && hasImmediate, pool, instruction));
            }
            if (intrinsic.Immediate >= 0)
                operands.Add(Imm(intrinsic.Immediate));

            switch (intrinsic.Form)
            {
                case X86IntrinsicForm.Store:
                    EmitIntrinsicInstruction(kind, operands, opMask, zeroing: false, rounding);
                    return;
                case X86IntrinsicForm.Mask:
                    operands.Insert(0, Reg(X86Register.K1, 8));
                    EmitIntrinsicInstruction(kind, operands, opMask, zeroing: false, rounding);
                    StoreMaskResult(instruction, X86Register.K1);
                    return;
                case X86IntrinsicForm.Gpr:
                {
                    LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, $"'{call.Name}' produces a value.");
                    int size = SizeOfStorage(result.Type) == 8 ? 8 : 4;
                    X86Register destination = GetWritableRegister(result, Scratch0);
                    operands.Insert(0, Reg(destination, size));
                    EmitIntrinsicInstruction(kind, operands, opMask, zeroing: false, rounding);
                    StoreWritableRegisterIfSpilled(result, destination);
                    return;
                }
            }

            LirVirtualRegister vectorResult = instruction.Result ?? throw Unsupported(instruction, $"'{call.Name}' produces a value.");
            int width = ResultWidth(vectorResult);
            X86Register initialRegister = initial is LirOperand start ? pool.Vector(start) : X86Register.Invalid;
            X86Register target = GetWritableRegister(vectorResult, pool.Free(initialRegister));
            X86Register work = target;
            if (initial is not null && target != initialRegister && operands.Any(operand => UsesRegister(operand, target)))
                work = pool.IsScratch(initialRegister) ? initialRegister : pool.Free(initialRegister);
            if (initial is not null)
                MoveVector(work, initialRegister, Math.Max(width, OperandWidth(initial)));
            operands.Insert(0, Reg(work, width));
            EmitIntrinsicInstruction(kind, operands, opMask, call.Masking == X86IntrinsicMasking.Zero, rounding);
            MoveVector(target, work, width);
            StoreWritableRegisterIfSpilled(vectorResult, target);
        }

        // The norm interval sits in bits 0 and 1 of the immediate and the sign control in bits 2 and 3
        private void CombineMantissaImmediates(List<LirOperand> sources, LirInstruction instruction)
        {
            LirOperand sign = TakeArgument(sources, sources.Count - 1, instruction);
            LirOperand interval = TakeArgument(sources, sources.Count - 1, instruction);
            if (sign.Kind != LirOperandKind.Immediate || interval.Kind != LirOperandKind.Immediate)
                throw Unsupported(instruction, "The mantissa controls must be constants.");
            long value = (ImmediateToInt64(sign) & 3) << 2 | ImmediateToInt64(interval) & 3;
            sources.Add(LirOperand.ImmediateValue(value, interval.Type));
        }

        private static LirOperand TakeArgument(List<LirOperand> sources, int index, LirInstruction instruction)
        {
            if (index < 0 || index >= sources.Count)
                throw new NotSupportedException($"Intrinsic call at {instruction.Ordinal} has too few arguments.");
            LirOperand operand = sources[index];
            sources.RemoveAt(index);

            return operand;
        }

        private X86RoundingMode TakeRounding(List<LirOperand> sources, X86InstrKind kind, LirInstruction instruction)
        {
            LirOperand operand = TakeArgument(sources, sources.Count - 1, instruction);
            if (operand.Kind != LirOperandKind.Immediate)
                throw Unsupported(instruction, "A rounding mode must be a constant.");
            long value = ImmediateToInt64(operand);
            if (value == 4 || !X86Forms.ForKind(kind).Any(static form => form.Has(X86FormFlags.Rounding)))
                return X86RoundingMode.None;

            return (value & 3) switch
            {
                0 => X86RoundingMode.Nearest,
                1 => X86RoundingMode.Down,
                2 => X86RoundingMode.Up,
                _ => X86RoundingMode.Zero,
            };
        }

        private static bool HasImmediateForm(X86InstrKind kind)
            => X86Forms.ForKind(kind).Any(static form => form.Operands.Any(static operand => operand.Role == X86OperandRole.Immediate));

        private X86Operand IntrinsicOperand(LirOperand operand, X86IntrinsicCall call, X86Intrinsic intrinsic, X86InstrKind kind, bool immediate,
            IntrinsicScratch pool, LirInstruction instruction)
        {
            if (operand.Type.Type is VectorType vector)
                return Reg(pool.Vector(operand), vector.FixedSize);
            if (IsFloatType(operand.Type))
                return Reg(pool.Floating(operand), 16);
            if (IsPointerLike(operand.Type))
            {
                int size = intrinsic.MemorySize != 0 ? intrinsic.MemorySize : call.Width != 0 ? call.Width : 16;
                return pool.Memory(operand, size);
            }
            if (immediate && operand.Kind == LirOperandKind.Immediate)
                return Imm(ImmediateToInt64(operand) & 0xFF);
            if ((intrinsic.Flags & X86IntrinsicFlags.MaskSource) != 0)
            {
                LoadMaskRegister(operand, X86Register.K2, instruction);
                return Reg(X86Register.K2, 8);
            }
            if (immediate && (intrinsic.Flags & X86IntrinsicFlags.ShiftCount) != 0)
            {
                X86Register count = pool.FreeVector();
                Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(count, 16), Reg(pool.General(operand, 4), 4)));
                return Reg(count, 16);
            }
            if (immediate)
                throw Unsupported(instruction, $"The last argument of '{call.Name}' must be a constant.");
            int width = SizeOfStorage(operand.Type) == 8 ? 8 : 4;
            if (kind == Pinsrw && width == 4)
                return Reg(pool.General(operand, 4), 4);

            return Reg(pool.General(operand, width), width);
        }

        private int ResultWidth(LirVirtualRegister result)
            => result.Type.Type is VectorType vector ? vector.FixedSize : 16;

        private int OperandWidth(LirOperand operand)
            => operand.Type.Type is VectorType vector ? vector.FixedSize : 16;

        private static bool UsesRegister(X86Operand operand, X86Register register)
            => operand.Kind == X86OperandKind.Register && X86Registers.IsVector(operand.Register) && X86Registers.IsVector(register) &&
               X86Registers.Index(operand.Register) == X86Registers.Index(register) ||
               operand.Kind == X86OperandKind.Register && operand.Register == register;

        private void EmitIntrinsicInstruction(X86InstrKind kind, List<X86Operand> operands, int opMask, bool zeroing, X86RoundingMode rounding)
        {
            X86Instruction instruction = operands.Count switch
            {
                0 => new X86Instruction(kind),
                1 => X86Instruction.Unary(kind, operands[0]),
                2 => X86Instruction.Binary(kind, operands[0], operands[1]),
                3 => X86Instruction.Ternary(kind, operands[0], operands[1], operands[2]),
                4 => X86Instruction.Quaternary(kind, operands[0], operands[1], operands[2], operands[3]),
                _ => throw new NotSupportedException($"{kind} takes at most four operands."),
            };
            if (opMask != 0 || zeroing)
                instruction = instruction.WithMask(opMask, zeroing);
            if (rounding != X86RoundingMode.None)
                instruction = instruction.WithRounding(rounding);
            Emit(instruction);
        }

        private void LoadMaskRegister(LirOperand operand, X86Register mask, LirInstruction instruction)
        {
            int size = SizeOfStorage(operand.Type);
            X86Register source = LoadOperand(operand, Scratch0, instruction, size == 8 ? 8 : 4);
            X86InstrKind move = size switch { 8 => X86InstrKind.Kmovq, 4 => X86InstrKind.Kmovd, _ => X86InstrKind.Kmovw };
            Emit(X86Instruction.Binary(move, Reg(mask, 8), Reg(source, size == 8 ? 8 : 4)));
        }

        private void StoreMaskResult(LirInstruction instruction, X86Register mask)
        {
            LirVirtualRegister result = instruction.Result ?? throw Unsupported(instruction, "A mask intrinsic produces a value.");
            int size = SizeOfStorage(result.Type);
            X86Register destination = GetWritableRegister(result, Scratch0);
            X86InstrKind move = size switch { 8 => X86InstrKind.Kmovq, 4 => X86InstrKind.Kmovd, _ => X86InstrKind.Kmovw };
            Emit(X86Instruction.Binary(move, Reg(destination, size == 8 ? 8 : 4), Reg(mask, 8)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        // A spilled source loads into a scratch no other source of the call uses
        private sealed class IntrinsicScratch(FunctionEmissionContext context)
        {
            private readonly List<X86Register> _vectors = [];
            private int _generals;

            public X86Register Vector(LirOperand operand)
            {
                X86Register scratch = NextVector();
                X86Register register = context.LoadVector(operand, scratch);
                if (register != scratch)
                    _vectors.Remove(scratch);

                return register;
            }

            public X86Register Floating(LirOperand operand)
            {
                X86Register scratch = NextVector();
                X86Register register = context.LoadFloatingOperand(operand, scratch, context._currentInstruction!);
                if (register != scratch)
                    _vectors.Remove(scratch);

                return register;
            }

            public X86Register General(LirOperand operand, int size)
            {
                X86Register scratch = _generals++ switch { 0 => context.Scratch1, 1 => context.Scratch0, _ => throw new NotSupportedException("An intrinsic takes at most two integer operands.") };
                return context.LoadOperand(operand, scratch, context._currentInstruction!, size);
            }

            public X86Register FreeVector()
                => NextVector();

            public X86Operand Memory(LirOperand pointer, int size)
            {
                if (pointer.Kind != LirOperandKind.Address || pointer.Address is not LirAddress address)
                    return RegMem(General(pointer, context._wordSize), size);
                _generals = 2;
                if (context.TryBuildAddressOperand(address, size, context.Scratch1, context.Scratch0, context._currentInstruction!, out X86Operand memory))
                    return memory;

                return RegMem(context.MaterializeAddress(address, context.Scratch1, context._currentInstruction!, context.Scratch0), size);
            }

            public X86Register Free(X86Register busy)
            {
                foreach (X86Register candidate in Candidates)
                {
                    if (!_vectors.Contains(candidate) && candidate != busy)
                        return candidate;
                }

                return context.FpScratch0;
            }

            public bool IsScratch(X86Register register)
                => _vectors.Contains(register);

            private X86Register NextVector()
            {
                foreach (X86Register candidate in Candidates)
                {
                    if (!_vectors.Contains(candidate))
                    {
                        _vectors.Add(candidate);
                        return candidate;
                    }
                }

                throw new NotSupportedException("An intrinsic takes at most three vector operands.");
            }

            private X86Register[] Candidates => [context.FpScratch0, context.FpScratch1, context.BlockCopyScratch];
        }

        private void EmitIntrinsicSequence(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            X86Intrinsic intrinsic = call.Intrinsic;
            switch (intrinsic.Sequence)
            {
                case X86IntrinsicSequence.SetZero:
                {
                    LirVirtualRegister result = RequireResult(instruction, call);
                    X86Register destination = GetWritableRegister(result, FpScratch0);
                    ZeroVector(destination);
                    StoreWritableRegisterIfSpilled(result, destination);
                    return;
                }
                case X86IntrinsicSequence.Set1:
                    EmitSet1(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Set:
                case X86IntrinsicSequence.SetReversed:
                    EmitSet(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Cast:
                case X86IntrinsicSequence.ZeroExtend:
                {
                    LirVirtualRegister result = RequireResult(instruction, call);
                    int width = Math.Min(ResultWidth(result), OperandWidth(arguments[0]));
                    X86Register source = LoadVector(arguments[0], FpScratch0);
                    X86Register destination = GetWritableRegister(result, FpScratch0);
                    if (intrinsic.Sequence == X86IntrinsicSequence.ZeroExtend)
                        Emit(X86Instruction.Binary(width == 64 ? X86InstrKind.Movaps : X86InstrKind.Movdqa, Reg(destination, width), Reg(source, width)));
                    else
                        MoveVector(destination, source, width);
                    StoreWritableRegisterIfSpilled(result, destination);
                    return;
                }
                case X86IntrinsicSequence.ScalarValue:
                    EmitScalarValue(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.CompareScalarReversed:
                    EmitCompareScalarReversed(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.TestZero:
                case X86IntrinsicSequence.TestCarry:
                case X86IntrinsicSequence.TestMixed:
                case X86IntrinsicSequence.TestAllOnes:
                    EmitVectorTest(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.CompareFlags:
                    EmitCompareFlags(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.ExtractWide:
                case X86IntrinsicSequence.InsertWide:
                    EmitWideElement(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Blendv:
                    EmitBlendv(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.LoadBroadcast:
                case X86IntrinsicSequence.LoadReversed:
                case X86IntrinsicSequence.StoreBroadcast:
                case X86IntrinsicSequence.StoreReversed:
                    EmitShuffledMemory(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.BroadcastLanes:
                    EmitBroadcastLanes(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.LoadWord:
                {
                    LirVirtualRegister result = RequireResult(instruction, call);
                    X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), RegMem(address, 2)));
                    X86Register destination = GetWritableRegister(result, FpScratch0);
                    Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(destination, 16), Reg(Scratch1, 4)));
                    StoreWritableRegisterIfSpilled(result, destination);
                    return;
                }
                case X86IntrinsicSequence.StoreWord:
                {
                    X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
                    X86Register source = LoadVector(arguments[1], FpScratch0);
                    Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(Scratch0, 4), Reg(source, 16)));
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(address, 2), Reg(Scratch0, 2)));
                    return;
                }
                case X86IntrinsicSequence.MaskOperation:
                    EmitMaskOperation(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.MaskTest:
                    EmitMaskTest(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.MaskConvert:
                    EmitMaskConvert(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Integer:
                    EmitIntegerIntrinsic(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Barrier:
                    Emit(new X86Instruction(intrinsic.Kind));
                    return;
                case X86IntrinsicSequence.Prefetch:
                {
                    long hint = arguments[1].Kind == LirOperandKind.Immediate ? ImmediateToInt64(arguments[1]) & 3 : 3;
                    X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
                    X86InstrKind kind = hint switch { 0 => X86InstrKind.Prefetchnta, 1 => X86InstrKind.Prefetcht2, 2 => X86InstrKind.Prefetcht1, _ => X86InstrKind.Prefetcht0 };
                    Emit(X86Instruction.Unary(kind, RegMem(address, 1)));
                    return;
                }
                case X86IntrinsicSequence.Reduce:
                    EmitReduce(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Gather:
                    EmitGather(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Scatter:
                    EmitScatter(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.AbsoluteFloat:
                    EmitAbsoluteFloat(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.HalfFloat:
                    EmitHalfFloat(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.LoadPair:
                case X86IntrinsicSequence.StorePair:
                    EmitPair(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Flush:
                    Emit(X86Instruction.Unary(intrinsic.Kind, RegMem(LoadOperand(arguments[0], Scratch1, instruction, _wordSize), 1)));
                    return;
                case X86IntrinsicSequence.RandomStep:
                    EmitRandomStep(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.ControlStatus:
                    EmitControlStatus(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.TimeStamp:
                    EmitTimeStamp(instruction, call);
                    return;
                case X86IntrinsicSequence.MultiplyExtended:
                    EmitMultiplyExtended(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.Rotate:
                    EmitRotate(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.StringCompare:
                    EmitStringCompare(instruction, call, arguments);
                    return;
                case X86IntrinsicSequence.MaskMove:
                    EmitMaskMove(instruction, arguments);
                    return;
                case X86IntrinsicSequence.ShaRounds:
                    EmitShaRounds(instruction, call, arguments);
                    return;
            }

            throw Unsupported(instruction, $"'{call.Name}' is not supported.");
        }

        private LirVirtualRegister RequireResult(LirInstruction instruction, X86IntrinsicCall call)
            => instruction.Result ?? throw Unsupported(instruction, $"'{call.Name}' produces a value.");

        private void ZeroVector(X86Register register)
        {
            if (_owner._machineTarget.HasAvx)
                Emit(X86Instruction.Ternary(X86InstrKind.Pxor, Reg(register, 16), Reg(register, 16), Reg(register, 16)));
            else
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(register, 16), Reg(register, 16)));
        }

        private (LirOperand? Mask, LirOperand? Initial, List<LirOperand> Sources) SplitMask(X86IntrinsicCall call, ImmutableArray<LirOperand> arguments, LirInstruction instruction)
        {
            List<LirOperand> rest = [.. arguments];
            return call.Masking switch
            {
                X86IntrinsicMasking.Merge => (TakeArgument(rest, 1, instruction), TakeArgument(rest, 0, instruction), rest),
                X86IntrinsicMasking.Zero => (TakeArgument(rest, 0, instruction), null, rest),
                X86IntrinsicMasking.None => (null, null, rest),
                _ => throw Unsupported(instruction, $"'{call.Name}' has no such masked form."),
            };
        }

        private void FinishMaskedVector(LirInstruction instruction, X86IntrinsicCall call, LirOperand? mask, LirOperand? initial, X86Register value, int width, int element)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            if (mask is not LirOperand maskOperand)
            {
                X86Register plain = GetWritableRegister(result, value);
                MoveVector(plain, value, width);
                StoreWritableRegisterIfSpilled(result, plain);
                return;
            }

            LoadMaskRegister(maskOperand, X86Register.K1, instruction);
            X86Register merged = value == FpScratch1 ? BlockCopyScratch : FpScratch1;
            if (initial is LirOperand start)
                MoveVector(merged, LoadVector(start, merged), width);
            X86InstrKind move = element switch { 1 => X86InstrKind.Vmovdqu8, 2 => X86InstrKind.Vmovdqu16, 4 => X86InstrKind.Vmovdqu32, _ => X86InstrKind.Vmovdqu64 };
            Emit(X86Instruction.Binary(move, Reg(merged, width), Reg(value, width)).WithMask(1, initial is null));
            X86Register destination = GetWritableRegister(result, merged);
            MoveVector(destination, merged, width);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitSet1(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            (LirOperand? mask, LirOperand? initial, List<LirOperand> rest) = SplitMask(call, arguments, instruction);
            int element = call.Intrinsic.Parameter & 0xF;
            bool floating = (call.Intrinsic.Parameter & X86Intrinsics.SetFloat) != 0;
            int width = ResultWidth(RequireResult(instruction, call));
            LirOperand scalar = rest[0];
            X86Register value = FpScratch0;
            if (scalar.Kind == LirOperandKind.Immediate && !floating)
                LoadConstantVector(value, Enumerable.Repeat(ImmediateToInt64(scalar), width / element).ToArray(), element, width);
            else
                BroadcastScalar(value, scalar, element, floating, width, instruction);
            FinishMaskedVector(instruction, call, mask, initial, value, width, element);
        }

        private void BroadcastScalar(X86Register destination, LirOperand scalar, int element, bool floating, int width, LirInstruction instruction)
        {
            X86Target machine = _owner._machineTarget;
            if (!floating && machine.Has(X86IsaFlags.Avx512F) && (element >= 4 || machine.Has(X86IsaFlags.Avx512BW)))
            {
                X86Register general = LoadOperand(scalar, Scratch1, instruction, element == 8 ? 8 : 4);
                Emit(X86Instruction.Binary(BroadcastKind(element), Reg(destination, width), Reg(general, element == 8 ? 8 : 4)));
                return;
            }

            if (floating)
            {
                X86Register source = LoadFloatingOperand(scalar, destination, instruction);
                if (machine.HasAvx2 || machine.Has(X86IsaFlags.Avx512F))
                {
                    Emit(X86Instruction.Binary(element == 8 && width == 16 ? X86InstrKind.Movddup : element == 8 ? X86InstrKind.Vbroadcastsd : X86InstrKind.Vbroadcastss,
                        Reg(destination, width), Reg(source, 16)));
                    return;
                }
                MoveVector(destination, source);
                if (element == 8)
                    Emit(X86Instruction.Binary(X86InstrKind.Unpcklpd, Reg(destination, 16), Reg(destination, 16)));
                else
                    Emit(X86Instruction.Ternary(X86InstrKind.Shufps, Reg(destination, 16), Reg(destination, 16), Imm(0)));
            }
            else
            {
                X86Register general = LoadOperand(scalar, Scratch1, instruction, element == 8 ? 8 : 4);
                Emit(X86Instruction.Binary(element == 8 ? X86InstrKind.Movq : X86InstrKind.Movd, Reg(destination, 16), Reg(general, element == 8 ? 8 : 4)));
                if (machine.HasAvx2)
                {
                    Emit(X86Instruction.Binary(BroadcastKind(element), Reg(destination, width), Reg(destination, 16)));
                    return;
                }
                if (element == 1)
                    Emit(X86Instruction.Binary(X86InstrKind.Punpcklbw, Reg(destination, 16), Reg(destination, 16)));
                if (element <= 2)
                    Emit(X86Instruction.Binary(X86InstrKind.Punpcklwd, Reg(destination, 16), Reg(destination, 16)));
                if (element <= 4)
                    Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(destination, 16), Reg(destination, 16), Imm(0)));
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Punpcklqdq, Reg(destination, 16), Reg(destination, 16)));
            }
            if (width == 32)
                Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(destination, 32), Reg(destination, 32), Reg(destination, 16), Imm(1)));
        }

        private static X86InstrKind BroadcastKind(int element)
            => element switch { 1 => X86InstrKind.Vpbroadcastb, 2 => X86InstrKind.Vpbroadcastw, 4 => X86InstrKind.Vpbroadcastd, _ => X86InstrKind.Vpbroadcastq };

        private void LoadConstantVector(X86Register destination, long[] elements, int element, int width)
        {
            var bytes = new byte[width];
            for (int i = 0; i < width / element; i++)
            {
                long value = elements[i];
                for (int b = 0; b < element; b++)
                    bytes[i * element + b] = (byte)(value >> (b * 8));
            }
            if (bytes.All(static b => b == 0))
            {
                ZeroVector(destination);
                return;
            }
            if (bytes.All(static b => b == 0xFF) && width == 16)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Pcmpeqd, Reg(destination, 16), Reg(destination, 16)));
                return;
            }

            string label = _owner.CreateReadOnlyBytesLiteral("vector:" + Convert.ToHexString(bytes), bytes, width, "vector");
            X86Operand source;
            if (_owner._machineTarget.Is64Bit)
                source = X86Operand.RipRelative(label, 0, width);
            else
            {
                EmitSymbolAddress(Scratch1, label);
                source = RegMem(Scratch1, width);
            }
            Emit(X86Instruction.Binary(width == 64 ? X86InstrKind.Movups : X86InstrKind.Movdqu, Reg(destination, width), source));
        }

        private void EmitSet(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int width = ResultWidth(result);
            int parameter = call.Intrinsic.Parameter;
            bool reversed = call.Intrinsic.Sequence == X86IntrinsicSequence.SetReversed;
            List<LirOperand> elements = [.. arguments];
            if (!reversed)
                elements.Reverse();

            if (parameter == X86Intrinsics.SetHalves)
            {
                X86Register low = LoadVector(elements[0], FpScratch0);
                X86Register high = LoadVector(elements[1], FpScratch1);
                X86Register destination = GetWritableRegister(result, BlockCopyScratch);
                X86InstrKind insert = width == 64 ? X86InstrKind.Vinserti64x4 : X86InstrKind.Vinsertf128;
                Emit(X86Instruction.Quaternary(insert, Reg(destination, width), Reg(low, width), Reg(high, width / 2), Imm(1)));
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }

            int element = parameter & 0xF;
            bool floating = (parameter & X86Intrinsics.SetFloat) != 0;
            if ((parameter & X86Intrinsics.SetRepeat) != 0)
            {
                int repeat = elements.Count;
                for (int i = repeat; i < width / element; i++)
                    elements.Add(elements[i % repeat]);
            }

            if (elements.All(static operand => operand.Kind == LirOperandKind.Immediate))
            {
                long[] values = elements.Select(operand => floating ? FloatingBits(operand, element) : ImmediateToInt64(operand)).ToArray();
                X86Register constant = GetWritableRegister(result, FpScratch0);
                LoadConstantVector(constant, values, element, width);
                StoreWritableRegisterIfSpilled(result, constant);
                return;
            }

            int lanes = 16 / element;
            for (int lane = 0; lane < width / 16; lane++)
            {
                X86Register target = lane == 0 ? FpScratch0 : FpScratch1;
                BuildLane(target, elements.Skip(lane * lanes).Take(lanes).ToList(), element, floating, instruction);
                if (lane != 0)
                {
                    X86InstrKind insert = width == 64 ? X86InstrKind.Vinserti32x4 : X86InstrKind.Vinserti128;
                    Emit(X86Instruction.Quaternary(insert, Reg(FpScratch0, width), Reg(FpScratch0, width), Reg(FpScratch1, 16), Imm(lane)));
                }
            }
            X86Register built = GetWritableRegister(result, FpScratch0);
            MoveVector(built, FpScratch0, width);
            StoreWritableRegisterIfSpilled(result, built);
        }

        private long FloatingBits(LirOperand operand, int element)
        {
            double value = Convert.ToDouble(operand.Immediate, System.Globalization.CultureInfo.InvariantCulture);
            return element == 4 ? BitConverter.SingleToInt32Bits((float)value) : BitConverter.DoubleToInt64Bits(value);
        }

        private void BuildLane(X86Register lane, List<LirOperand> elements, int element, bool floating, LirInstruction instruction)
        {
            X86Target machine = _owner._machineTarget;
            if (floating)
            {
                X86Register first = LoadFloatingOperand(elements[0], lane, instruction);
                MoveVector(lane, first);
                for (int i = 1; i < elements.Count; i++)
                {
                    X86Register value = LoadFloatingOperand(elements[i], BlockCopyScratch, instruction);
                    if (element == 8)
                        Emit(X86Instruction.Binary(X86InstrKind.Movlhps, Reg(lane, 16), Reg(value, 16)));
                    else if (machine.Has(X86IsaFlags.Sse41))
                        Emit(X86Instruction.Ternary(X86InstrKind.Insertps, Reg(lane, 16), Reg(value, 16), Imm(i << 4)));
                    else
                        InsertFloatWithoutSse41(lane, value, i);
                }
                return;
            }

            if (element == 1 && !machine.Has(X86IsaFlags.Sse41))
            {
                for (int pair = 0; pair < elements.Count / 2; pair++)
                {
                    X86Register low = LoadOperand(elements[pair * 2], Scratch1, instruction, 4);
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), Reg(low, 1)));
                    X86Register high = LoadOperand(elements[pair * 2 + 1], Scratch0, instruction, 4);
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch0, 4), Reg(high, 1)));
                    Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(Scratch0, 4), Imm(8)));
                    Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(Scratch1, 4), Reg(Scratch0, 4)));
                    InsertWord(lane, Scratch1, pair);
                }
                return;
            }

            int size = element == 8 ? 8 : 4;
            X86Register firstValue = LoadOperand(elements[0], Scratch1, instruction, size);
            Emit(X86Instruction.Binary(element == 8 ? X86InstrKind.Movq : X86InstrKind.Movd, Reg(lane, 16), Reg(firstValue, size)));
            for (int i = 1; i < elements.Count; i++)
            {
                X86Register value = LoadOperand(elements[i], Scratch1, instruction, size);
                if (element == 2)
                    InsertWord(lane, value, i);
                else if (machine.Has(X86IsaFlags.Sse41))
                {
                    X86InstrKind insert = element switch { 1 => X86InstrKind.Pinsrb, 4 => X86InstrKind.Pinsrd, _ => X86InstrKind.Pinsrq };
                    InsertElement(insert, lane, Reg(value, size), i);
                }
                else if (element == 4)
                {
                    MoveRegister(Scratch0, value, 4);
                    InsertWord(lane, Scratch0, i * 2);
                    Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(Scratch0, 4), Imm(16)));
                    InsertWord(lane, Scratch0, i * 2 + 1);
                }
                else
                {
                    Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(BlockCopyScratch, 16), Reg(value, 8)));
                    Emit(X86Instruction.Binary(X86InstrKind.Punpcklqdq, Reg(lane, 16), Reg(BlockCopyScratch, 16)));
                }
            }
        }

        private void InsertWord(X86Register lane, X86Register value, int index)
            => InsertElement(X86InstrKind.Pinsrw, lane, Reg(value, 4), index);

        private void InsertElement(X86InstrKind kind, X86Register lane, X86Operand value, int index)
        {
            if (_owner._machineTarget.HasAvx)
                Emit(X86Instruction.Quaternary(kind, Reg(lane, 16), Reg(lane, 16), value, Imm(index)));
            else
                Emit(X86Instruction.Ternary(kind, Reg(lane, 16), value, Imm(index)));
        }

        private void InsertFloatWithoutSse41(X86Register lane, X86Register value, int index)
        {
            switch (index)
            {
                case 1:
                    Emit(X86Instruction.Binary(X86InstrKind.Unpcklps, Reg(lane, 16), Reg(value, 16)));
                    return;
                case 2:
                    Emit(X86Instruction.Binary(X86InstrKind.Movlhps, Reg(lane, 16), Reg(value, 16)));
                    return;
                default:
                    // Without insertps the last lane goes in as two words
                    Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(Scratch0, 4), Reg(value, 16)));
                    Emit(X86Instruction.Ternary(X86InstrKind.Pinsrw, Reg(lane, 16), Reg(Scratch0, 4), Imm(6)));
                    Emit(X86Instruction.Binary(X86InstrKind.Shr, Reg(Scratch0, 4), Imm(16)));
                    Emit(X86Instruction.Ternary(X86InstrKind.Pinsrw, Reg(lane, 16), Reg(Scratch0, 4), Imm(7)));
                    return;
            }
        }

        private void EmitScalarValue(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int parameter = call.Intrinsic.Parameter;
            if (parameter == 4)
            {
                X86Register vector = LoadVector(arguments[0], FpScratch0);
                X86Register general = GetWritableRegister(result, Scratch0);
                Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(general, 4), Reg(vector, 16)));
                StoreWritableRegisterIfSpilled(result, general);
                return;
            }
            if (parameter == 0)
            {
                X86Register vector = LoadVector(arguments[0], FpScratch0);
                X86Register scalar = GetWritableRegister(result, FpScratch0);
                MoveVector(scalar, vector);
                StoreWritableRegisterIfSpilled(result, scalar);
                return;
            }

            X86Register value = LoadFloatingOperand(arguments[0], FpScratch1, instruction);
            ZeroVector(FpScratch0);
            X86InstrKind move = parameter == -8 ? X86InstrKind.Movsd : X86InstrKind.Movss;
            if (_owner._machineTarget.HasAvx)
                Emit(X86Instruction.Ternary(move, Reg(FpScratch0, 16), Reg(FpScratch0, 16), Reg(value, 16)));
            else
                Emit(X86Instruction.Binary(move, Reg(FpScratch0, 16), Reg(value, 16)));
            X86Register destination = GetWritableRegister(result, FpScratch0);
            MoveVector(destination, FpScratch0);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitCompareScalarReversed(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            if (call.Masking != X86IntrinsicMasking.None)
                throw Unsupported(instruction, $"'{call.Name}' has no masked form.");
            LirVirtualRegister result = RequireResult(instruction, call);
            X86InstrKind kind = call.Intrinsic.Kind;
            X86Register left = LoadVector(arguments[0], FpScratch0);
            X86Register right = LoadVector(arguments[1], FpScratch1);
            if (_owner._machineTarget.HasAvx)
            {
                int predicate = call.Intrinsic.Parameter switch { 1 => 14, 2 => 13, 5 => 10, _ => 9 };
                X86Register target = GetWritableRegister(result, FpScratch0);
                Emit(X86Instruction.Quaternary(kind, Reg(target, 16), Reg(left, 16), Reg(right, 16), Imm(predicate)));
                StoreWritableRegisterIfSpilled(result, target);
                return;
            }

            MoveVector(BlockCopyScratch, right);
            Emit(X86Instruction.Ternary(kind, Reg(BlockCopyScratch, 16), Reg(left, 16), Imm(call.Intrinsic.Parameter)));
            MoveVector(FpScratch0, left);
            Emit(X86Instruction.Binary(kind == X86InstrKind.Cmpss ? X86InstrKind.Movss : X86InstrKind.Movsd, Reg(FpScratch0, 16), Reg(BlockCopyScratch, 16)));
            X86Register destination = GetWritableRegister(result, FpScratch0);
            MoveVector(destination, FpScratch0);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitVectorTest(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            X86Register destination = GetWritableRegister(result, Scratch0);
            X86Register left = LoadVector(arguments[0], FpScratch0);
            int width = OperandWidth(arguments[0]);
            X86Register right;
            if (call.Intrinsic.Sequence == X86IntrinsicSequence.TestAllOnes)
            {
                right = FpScratch1;
                Emit(X86Instruction.Binary(X86InstrKind.Pcmpeqd, Reg(right, 16), Reg(right, 16)));
            }
            else
                right = LoadVector(arguments[1], FpScratch1);
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
            Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(left, width), Reg(right, width)));
            X86Condition condition = call.Intrinsic.Sequence switch
            {
                X86IntrinsicSequence.TestZero => X86Condition.E,
                X86IntrinsicSequence.TestMixed => X86Condition.A,
                _ => X86Condition.B,
            };
            Emit(X86Instruction.Setcc(condition, Reg(destination, 1)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitCompareFlags(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int condition = call.Intrinsic.Parameter;
            X86Register left = LoadVector(arguments[0], FpScratch0);
            X86Register right = LoadVector(arguments[1], FpScratch1);
            if (condition is 1 or 2)
                (left, right) = (right, left);
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(destination, 4), Reg(destination, 4)));
            Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(left, 16), Reg(right, 16)));
            switch (condition)
            {
                case 0:
                case 5:
                    Emit(X86Instruction.Setcc(condition == 0 ? X86Condition.E : X86Condition.Ne, Reg(destination, 1)));
                    Emit(X86Instruction.Setcc(condition == 0 ? X86Condition.Np : X86Condition.P, Reg(Scratch1, 1)));
                    Emit(X86Instruction.Binary(condition == 0 ? X86InstrKind.And : X86InstrKind.Or, Reg(destination, 1), Reg(Scratch1, 1)));
                    break;
                default:
                    Emit(X86Instruction.Setcc(condition is 1 or 3 ? X86Condition.A : X86Condition.Ae, Reg(destination, 1)));
                    break;
            }
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitWideElement(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int element = call.Intrinsic.Parameter;
            bool insert = call.Intrinsic.Sequence == X86IntrinsicSequence.InsertWide;
            LirOperand position = arguments[insert ? 2 : 1];
            if (position.Kind != LirOperandKind.Immediate)
                throw Unsupported(instruction, $"The index of '{call.Name}' must be a constant.");
            int width = OperandWidth(arguments[0]);
            int perLane = 16 / element;
            int index = (int)(ImmediateToInt64(position) & (width / element - 1));
            int lane = index / perLane;
            X86Register source = LoadVector(arguments[0], FpScratch0);
            X86Register part = source;
            if (lane != 0)
            {
                part = FpScratch1;
                Emit(X86Instruction.Ternary(width == 64 ? X86InstrKind.Vextracti32x4 : X86InstrKind.Vextracti128, Reg(part, 16), Reg(source, width), Imm(lane)));
            }
            X86InstrKind kind = (element, insert) switch
            {
                (1, false) => X86InstrKind.Pextrb, (2, false) => X86InstrKind.Pextrw, (4, false) => X86InstrKind.Pextrd, (8, false) => X86InstrKind.Pextrq,
                (1, true) => X86InstrKind.Pinsrb, (2, true) => X86InstrKind.Pinsrw, (4, true) => X86InstrKind.Pinsrd, _ => X86InstrKind.Pinsrq,
            };
            int size = element == 8 ? 8 : 4;
            if (!insert)
            {
                X86Register general = GetWritableRegister(result, Scratch0);
                Emit(X86Instruction.Ternary(kind, Reg(general, size), Reg(part, 16), Imm(index % perLane)));
                StoreWritableRegisterIfSpilled(result, general);
                return;
            }

            X86Register value = LoadOperand(arguments[1], Scratch1, instruction, size);
            Emit(X86Instruction.Quaternary(kind, Reg(BlockCopyScratch, 16), Reg(part, 16), Reg(value, size), Imm(index % perLane)));
            X86Register destination = GetWritableRegister(result, FpScratch1);
            X86InstrKind lanes = width == 64 ? X86InstrKind.Vinserti32x4 : X86InstrKind.Vinserti128;
            Emit(X86Instruction.Quaternary(lanes, Reg(destination, width), Reg(source, width), Reg(BlockCopyScratch, 16), Imm(lane)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitBlendv(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int width = ResultWidth(result);
            if (_owner._machineTarget.HasAvx)
            {
                X86Register left = LoadVector(arguments[0], FpScratch0);
                X86Register right = LoadVector(arguments[1], FpScratch1);
                X86Register selector = LoadVector(arguments[2], BlockCopyScratch);
                X86Register target = GetWritableRegister(result, FpScratch0);
                Emit(X86Instruction.Quaternary(call.Intrinsic.Kind, Reg(target, width), Reg(left, width), Reg(right, width), Reg(selector, width)));
                StoreWritableRegisterIfSpilled(result, target);
                return;
            }

            int element = call.Intrinsic.Parameter;
            MoveVector(FpScratch0, LoadVector(arguments[2], FpScratch0));
            if (element == 1)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Pxor, Reg(FpScratch1, 16), Reg(FpScratch1, 16)));
                Emit(X86Instruction.Binary(X86InstrKind.Pcmpgtb, Reg(FpScratch1, 16), Reg(FpScratch0, 16)));
                MoveVector(FpScratch0, FpScratch1);
            }
            else
            {
                Emit(X86Instruction.Binary(X86InstrKind.Psrad, Reg(FpScratch0, 16), Imm(31)));
                if (element == 8)
                    Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(FpScratch0, 16), Reg(FpScratch0, 16), Imm(0xF5)));
            }
            MoveVector(FpScratch1, LoadVector(arguments[1], BlockCopyScratch));
            Emit(X86Instruction.Binary(X86InstrKind.Pand, Reg(FpScratch1, 16), Reg(FpScratch0, 16)));
            Emit(X86Instruction.Binary(X86InstrKind.Pandn, Reg(FpScratch0, 16), Reg(LoadVector(arguments[0], BlockCopyScratch), 16)));
            Emit(X86Instruction.Binary(X86InstrKind.Por, Reg(FpScratch0, 16), Reg(FpScratch1, 16)));
            X86Register destination = GetWritableRegister(result, FpScratch0);
            MoveVector(destination, FpScratch0);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitShuffledMemory(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            int element = call.Intrinsic.Parameter;
            X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
            X86InstrKind move = element == 8 ? X86InstrKind.Movupd : X86InstrKind.Movups;
            switch (call.Intrinsic.Sequence)
            {
                case X86IntrinsicSequence.LoadBroadcast:
                case X86IntrinsicSequence.LoadReversed:
                {
                    LirVirtualRegister result = RequireResult(instruction, call);
                    X86Register destination = GetWritableRegister(result, FpScratch0);
                    if (call.Intrinsic.Sequence == X86IntrinsicSequence.LoadBroadcast && element == 8 && _owner._machineTarget.Has(X86IsaFlags.Sse3))
                        Emit(X86Instruction.Binary(X86InstrKind.Movddup, Reg(destination, 16), RegMem(address, 8)));
                    else if (call.Intrinsic.Sequence == X86IntrinsicSequence.LoadBroadcast && element == 4 && _owner._machineTarget.HasAvx)
                        Emit(X86Instruction.Binary(X86InstrKind.Vbroadcastss, Reg(destination, 16), RegMem(address, 4)));
                    else if (call.Intrinsic.Sequence == X86IntrinsicSequence.LoadBroadcast)
                    {
                        Emit(X86Instruction.Binary(element == 8 ? X86InstrKind.Movsd : X86InstrKind.Movss, Reg(destination, 16), RegMem(address, element)));
                        ShuffleInPlace(destination, element, reverse: false);
                    }
                    else
                    {
                        Emit(X86Instruction.Binary(move, Reg(destination, 16), RegMem(address, 16)));
                        ShuffleInPlace(destination, element, reverse: true);
                    }
                    StoreWritableRegisterIfSpilled(result, destination);
                    return;
                }
                default:
                {
                    MoveVector(FpScratch0, LoadVector(arguments[1], FpScratch0));
                    ShuffleInPlace(FpScratch0, element, call.Intrinsic.Sequence == X86IntrinsicSequence.StoreReversed);
                    Emit(X86Instruction.Binary(move, RegMem(address, 16), Reg(FpScratch0, 16)));
                    return;
                }
            }
        }

        private void ShuffleInPlace(X86Register register, int element, bool reverse)
        {
            if (element == 8)
                Emit(X86Instruction.Ternary(X86InstrKind.Shufpd, Reg(register, 16), Reg(register, 16), Imm(reverse ? 1 : 0)));
            else
                Emit(X86Instruction.Ternary(X86InstrKind.Shufps, Reg(register, 16), Reg(register, 16), Imm(reverse ? 0x1B : 0)));
        }

        private void EmitBroadcastLanes(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            (LirOperand? mask, LirOperand? initial, List<LirOperand> rest) = SplitMask(call, arguments, instruction);
            int width = ResultWidth(RequireResult(instruction, call));
            int part = call.Intrinsic.Parameter;
            X86Register source = LoadVector(rest[0], FpScratch0);
            bool doubles = call.Name.Contains("64x", StringComparison.Ordinal);
            if (width == 32 && !_owner._machineTarget.Has(X86IsaFlags.Avx512F))
            {
                MoveVector(BlockCopyScratch, source, 16);
                Emit(X86Instruction.Quaternary(X86InstrKind.Vinserti128, Reg(BlockCopyScratch, 32), Reg(BlockCopyScratch, 32), Reg(source, 16), Imm(1)));
            }
            else
            {
                X86InstrKind shuffle = doubles ? X86InstrKind.Vshufi64x2 : X86InstrKind.Vshufi32x4;
                Emit(X86Instruction.Quaternary(shuffle, Reg(BlockCopyScratch, width), Reg(source, width), Reg(source, width), Imm(part == 32 ? 0x44 : 0)));
            }
            FinishMaskedVector(instruction, call, mask, initial, BlockCopyScratch, width, doubles ? 8 : 4);
        }

        private void EmitMaskOperation(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int operation = call.Intrinsic.Parameter & 0xFF;
            int bits = call.Intrinsic.Parameter >> 8;
            int size = bits == 64 ? 8 : 4;
            X86Register value = Scratch1;
            MoveRegister(value, LoadOperand(arguments[0], Scratch1, instruction, size), size);
            X86Operand other = arguments.Length > 1 && operation is not (7 or 8) ? Reg(LoadOperand(arguments[1], Scratch0, instruction, size), size) : default;
            switch (operation)
            {
                case 0: Emit(X86Instruction.Binary(X86InstrKind.And, Reg(value, size), other)); break;
                case 1:
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(value, size)));
                    Emit(X86Instruction.Binary(X86InstrKind.And, Reg(value, size), other));
                    break;
                case 2: Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(value, size), other)); break;
                case 3: Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(value, size), other)); break;
                case 4:
                    Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(value, size), other));
                    Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(value, size)));
                    break;
                case 5: Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(value, size))); break;
                case 6: Emit(X86Instruction.Binary(X86InstrKind.Add, Reg(value, size), other)); break;
                case 7:
                case 8:
                {
                    long count = arguments[1].Kind == LirOperandKind.Immediate ? ImmediateToInt64(arguments[1]) : throw Unsupported(instruction, "A mask shift count must be a constant.");
                    if (count >= bits)
                        Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(value, 4), Reg(value, 4)));
                    else
                    {
                        TruncateMask(value, bits, size);
                        Emit(X86Instruction.Binary(operation == 7 ? X86InstrKind.Shl : X86InstrKind.Shr, Reg(value, size), Imm(count)));
                    }
                    break;
                }
                case 9:
                case 10:
                case 11:
                {
                    int half = 8 << (operation - 9);
                    X86Register low = Scratch0;
                    MoveRegister(low, other.Register, size);
                    TruncateMask(low, half, size);
                    TruncateMask(value, half, size);
                    Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(value, size), Imm(half)));
                    Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(value, size), Reg(low, size)));
                    break;
                }
            }
            TruncateMask(value, bits, size);
            X86Register destination = GetWritableRegister(result, Scratch1);
            MoveRegister(destination, value, size);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void TruncateMask(X86Register register, int bits, int size)
        {
            if (bits <= 16)
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(register, 4), Reg(register, bits / 8)));
            else if (bits == 32 && size == 8)
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(register, 4), Reg(register, 4)));
        }

        private void EmitMaskTest(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int bits = SizeOfStorage(arguments[0].Type) * 8;
            int size = bits == 64 ? 8 : 4;
            bool carry = (call.Intrinsic.Parameter & 1) != 0;
            bool test = (call.Intrinsic.Parameter & 2) != 0;
            if ((call.Intrinsic.Parameter & 4) != 0)
            {
                MaskTestValue(arguments, bits, size, carry: true, test, instruction);
                Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(Scratch1, size), Reg(Scratch1, size)));
                Emit(X86Instruction.Setcc(X86Condition.E, Reg(Scratch1, 1)));
                X86Register flag = LoadOperand(arguments[2], Scratch0, instruction, _wordSize);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(flag, 1), Reg(Scratch1, 1)));
                carry = false;
            }
            MaskTestValue(arguments, bits, size, carry, test, instruction);
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Test, Reg(Scratch1, size), Reg(Scratch1, size)));
            Emit(X86Instruction.Setcc(X86Condition.E, Reg(destination, 1)));
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void MaskTestValue(ImmutableArray<LirOperand> arguments, int bits, int size, bool carry, bool test, LirInstruction instruction)
        {
            X86Register value = Scratch1;
            MoveRegister(value, LoadOperand(arguments[0], Scratch1, instruction, size), size);
            X86Register other = LoadOperand(arguments[1], Scratch0, instruction, size);
            if (test && carry)
                Emit(X86Instruction.Unary(X86InstrKind.Not, Reg(value, size)));
            Emit(X86Instruction.Binary(test ? X86InstrKind.And : X86InstrKind.Or, Reg(value, size), Reg(other, size)));
            TruncateMask(value, bits, size);
            if (!test && carry)
                Emit(X86Instruction.Binary(X86InstrKind.Xor, Reg(value, size), Imm(bits == 64 ? -1 : (1L << bits) - 1)));
        }

        private void EmitMaskConvert(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            if (call.Name.StartsWith("_store_", StringComparison.Ordinal))
            {
                int bytes = SizeOfStorage(arguments[1].Type);
                X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
                X86Register stored = LoadOperand(arguments[1], Scratch0, instruction, bytes == 8 ? 8 : 4);
                Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(address, bytes), Reg(stored, bytes)));
                return;
            }

            LirVirtualRegister result = RequireResult(instruction, call);
            int size = SizeOfStorage(result.Type) == 8 ? 8 : 4;
            X86Register destination = GetWritableRegister(result, Scratch0);
            if (call.Name.StartsWith("_load_", StringComparison.Ordinal))
            {
                int bytes = SizeOfStorage(result.Type);
                X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
                if (bytes <= 2)
                    Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), RegMem(address, bytes)));
                else
                    Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(destination, bytes), RegMem(address, bytes)));
            }
            else
            {
                MoveRegister(destination, LoadOperand(arguments[0], Scratch1, instruction, size), size);
                TruncateMask(destination, Math.Min(SizeOfStorage(result.Type), SizeOfStorage(arguments[0].Type)) * 8, size);
            }
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitIntegerIntrinsic(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            X86InstrKind kind = call.Intrinsic.Kind;
            int size = SizeOfStorage(result.Type) == 8 ? 8 : 4;
            X86Register destination = GetWritableRegister(result, Scratch0);
            switch (kind)
            {
                case X86InstrKind.Crc32:
                {
                    int width = SizeOfStorage(arguments[1].Type);
                    X86Register value = LoadOperand(arguments[1], Scratch0, instruction, width == 8 ? 8 : 4);
                    X86Register work = Scratch1;
                    MoveRegister(work, LoadOperand(arguments[0], Scratch1, instruction, size), size);
                    Emit(X86Instruction.Binary(kind, Reg(work, width == 8 ? 8 : 4), Reg(value, width)));
                    MoveRegister(destination, work, size);
                    break;
                }
                case X86InstrKind.Andn:
                case X86InstrKind.Pdep:
                case X86InstrKind.Pext:
                case X86InstrKind.Bzhi:
                case X86InstrKind.Bextr:
                {
                    int operandSize = SizeOfStorage(arguments[0].Type) == 8 ? 8 : 4;
                    X86Register first = LoadOperand(arguments[0], Scratch1, instruction, operandSize);
                    X86Register second;
                    if (kind == X86InstrKind.Bextr && arguments.Length == 3)
                    {
                        second = Scratch0;
                        MoveRegister(second, LoadOperand(arguments[2], Scratch0, instruction, 4), 4);
                        Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(second, 4), Imm(8)));
                        Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(second, 4), Reg(second, 2)));
                        Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(second, 1), LoadOperandForRead(arguments[1], Scratch0, instruction, 1)));
                    }
                    else
                        second = LoadOperand(arguments[1], Scratch0, instruction, operandSize);
                    Emit(X86Instruction.Ternary(kind, Reg(destination, operandSize), Reg(first, operandSize), Reg(second, operandSize)));
                    break;
                }
                case X86InstrKind.Bswap:
                {
                    MoveRegister(destination, LoadOperand(arguments[0], Scratch1, instruction, size), size);
                    Emit(X86Instruction.Unary(kind, Reg(destination, size)));
                    break;
                }
                case X86InstrKind.Lzcnt:
                case X86InstrKind.Tzcnt:
                case X86InstrKind.Popcnt:
                {
                    int operandSize = SizeOfStorage(arguments[0].Type);
                    X86Register value = LoadOperand(arguments[0], Scratch1, instruction, operandSize == 8 ? 8 : 4);
                    if (operandSize == 2)
                    {
                        Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), Reg(value, 2)));
                        if (kind == X86InstrKind.Tzcnt)
                            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(Scratch1, 4), Imm(0x10000)));
                        Emit(X86Instruction.Binary(kind, Reg(destination, 4), Reg(Scratch1, 4)));
                        if (kind == X86InstrKind.Lzcnt)
                            Emit(X86Instruction.Binary(X86InstrKind.Sub, Reg(destination, 4), Imm(16)));
                        break;
                    }
                    Emit(X86Instruction.Binary(kind, Reg(destination, operandSize == 8 ? 8 : 4), Reg(value, operandSize == 8 ? 8 : 4)));
                    break;
                }
                default:
                {
                    int operandSize = SizeOfStorage(arguments[0].Type) == 8 ? 8 : 4;
                    X86Register value = LoadOperand(arguments[0], Scratch1, instruction, operandSize);
                    Emit(X86Instruction.Binary(kind, Reg(destination, operandSize), Reg(value, operandSize)));
                    break;
                }
            }
            StoreWritableRegisterIfSpilled(result, destination);
        }

        // Floating sums round by the order of the halving, which follows GCC's headers
        private void EmitReduce(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            (LirOperand? mask, _, List<LirOperand> rest) = call.Masking == X86IntrinsicMasking.Merge
                ? (arguments[0], (LirOperand?)null, arguments[1..].ToList())
                : (null, null, arguments.ToList());
            string suffix = call.Base[(call.Base.LastIndexOf('_') + 1)..];
            int element = suffix.EndsWith("64", StringComparison.Ordinal) || suffix == "pd" ? 8 : 4;
            bool floating = suffix is "ps" or "pd";
            bool unsigned = suffix.StartsWith("epu", StringComparison.Ordinal);
            int operation = call.Intrinsic.Parameter;
            int width = OperandWidth(rest[0]);
            X86InstrKind kind = ReduceKind(operation, element, floating, unsigned);

            X86Register value = FpScratch0;
            MoveVector(value, LoadVector(rest[0], FpScratch0), width);
            if (mask is LirOperand maskOperand)
            {
                long identity = ReduceIdentity(operation, element, floating, unsigned);
                LoadConstantVector(FpScratch1, Enumerable.Repeat(identity, width / element).ToArray(), element, width);
                LoadMaskRegister(maskOperand, X86Register.K1, instruction);
                Emit(X86Instruction.Binary(element == 8 ? X86InstrKind.Vmovdqu64 : X86InstrKind.Vmovdqu32, Reg(FpScratch1, width), Reg(value, width)).WithMask(1, false));
                MoveVector(value, FpScratch1, width);
            }
            for (int half = width / 2; half >= 16; half /= 2)
            {
                X86InstrKind extract = half == 32 ? X86InstrKind.Vextracti64x4 : X86InstrKind.Vextracti128;
                Emit(X86Instruction.Ternary(extract, Reg(FpScratch1, half), Reg(value, half * 2), Imm(1)));
                Emit(X86Instruction.Ternary(kind, Reg(value, half), Reg(FpScratch1, half), Reg(value, half)));
            }
            foreach (int pattern in element == 8 ? new[] { 0x4E } : new[] { 0x4E, 0xB1 })
            {
                Emit(X86Instruction.Ternary(X86InstrKind.Pshufd, Reg(FpScratch1, 16), Reg(value, 16), Imm(pattern)));
                Emit(X86Instruction.Ternary(kind, Reg(value, 16), Reg(value, 16), Reg(FpScratch1, 16)));
            }
            X86Register destination = GetWritableRegister(result, floating ? FpScratch0 : Scratch0);
            if (floating)
                MoveVector(destination, value);
            else
                Emit(X86Instruction.Binary(element == 8 ? X86InstrKind.Movq : X86InstrKind.Movd, Reg(destination, element), Reg(value, 16)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private static X86InstrKind ReduceKind(int operation, int element, bool floating, bool unsigned)
            => (operation, element, floating, unsigned) switch
            {
                (0, 4, false, _) => X86InstrKind.Paddd, (0, 8, false, _) => X86InstrKind.Paddq, (0, 4, true, _) => X86InstrKind.Addps, (0, 8, true, _) => X86InstrKind.Addpd,
                (1, 4, false, _) => X86InstrKind.Pmulld, (1, 8, false, _) => X86InstrKind.Vpmullq, (1, 4, true, _) => X86InstrKind.Mulps, (1, 8, true, _) => X86InstrKind.Mulpd,
                (2, 4, false, false) => X86InstrKind.Pminsd, (2, 8, false, false) => X86InstrKind.Vpminsq, (2, 4, false, true) => X86InstrKind.Pminud,
                (2, 8, false, true) => X86InstrKind.Vpminuq, (2, 4, true, _) => X86InstrKind.Minps, (2, 8, true, _) => X86InstrKind.Minpd,
                (3, 4, false, false) => X86InstrKind.Pmaxsd, (3, 8, false, false) => X86InstrKind.Vpmaxsq, (3, 4, false, true) => X86InstrKind.Pmaxud,
                (3, 8, false, true) => X86InstrKind.Vpmaxuq, (3, 4, true, _) => X86InstrKind.Maxps, (3, 8, true, _) => X86InstrKind.Maxpd,
                (4, _, _, _) => X86InstrKind.Pand,
                _ => X86InstrKind.Por,
            };

        private static long ReduceIdentity(int operation, int element, bool floating, bool unsigned)
        {
            long all = element == 8 ? -1 : 0xFFFFFFFF;
            long signBit = element == 8 ? long.MinValue : 0x80000000;
            return (operation, floating) switch
            {
                (0, false) or (5, _) => 0,
                (0, true) => element == 8 ? BitConverter.DoubleToInt64Bits(0.0) : BitConverter.SingleToInt32Bits(0.0f),
                (1, false) => 1,
                (1, true) => element == 8 ? BitConverter.DoubleToInt64Bits(1.0) : BitConverter.SingleToInt32Bits(1.0f),
                (2, true) => element == 8 ? BitConverter.DoubleToInt64Bits(double.PositiveInfinity) : BitConverter.SingleToInt32Bits(float.PositiveInfinity),
                (3, true) => element == 8 ? BitConverter.DoubleToInt64Bits(double.NegativeInfinity) : BitConverter.SingleToInt32Bits(float.NegativeInfinity),
                (2, false) => unsigned ? all : all ^ signBit,
                (3, false) => unsigned ? 0 : signBit,
                _ => all,
            };
        }

        private static X86Register VectorView(X86Register register, int width)
            => X86Registers.Vector(X86Registers.Index(register), width);

        // The instruction clears its mask as it goes, and index, mask and destination must be three different registers
        private void EmitGather(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int width = ResultWidth(result);
            bool kMask = !IsPointerLike(arguments[0].Type) && (arguments.Length == 3 || !IsPointerLike(arguments[1].Type));
            LirOperand? initial = null;
            LirOperand? mask = null;
            LirOperand index;
            LirOperand baseAddress;
            LirOperand scale;
            if (kMask)
            {
                (initial, mask, index, baseAddress, scale) = arguments.Length == 3
                    ? (null, null, arguments[0], arguments[1], arguments[2])
                    : (arguments[0], arguments[1], arguments[2], arguments[3], arguments[4]);
            }
            else
            {
                (initial, baseAddress, index, mask, scale) = arguments.Length == 3
                    ? (null, arguments[0], arguments[1], null, arguments[2])
                    : (arguments[0], arguments[1], arguments[2], arguments[3], arguments[4]);
            }

            X86Register indexRegister = LoadVector(index, BlockCopyScratch);
            X86Operand memory = GatherAddress(baseAddress, indexRegister, OperandWidth(index), scale, call.Intrinsic.Parameter, instruction);
            X86Register work = FpScratch0;
            if (initial is LirOperand start)
                MoveVector(work, LoadVector(start, work), width);
            else
                ZeroVector(work);
            if (kMask)
            {
                LoadGatherMask(mask, instruction);
                Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(work, width), memory).WithMask(1, false));
            }
            else
            {
                X86Register selector = FpScratch1;
                if (mask is LirOperand vectorMask)
                    MoveVector(selector, LoadVector(vectorMask, selector), width);
                else
                    Emit(X86Instruction.Ternary(X86InstrKind.Pcmpeqd, Reg(selector, width), Reg(selector, width), Reg(selector, width)));
                Emit(X86Instruction.Ternary(call.Intrinsic.Kind, Reg(work, width), memory, Reg(selector, width)));
            }
            X86Register destination = GetWritableRegister(result, work);
            MoveVector(destination, work, width);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitScatter(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            (LirOperand baseAddress, LirOperand? mask, LirOperand index, LirOperand value, LirOperand scale) = arguments.Length == 4
                ? (arguments[0], (LirOperand?)null, arguments[1], arguments[2], arguments[3])
                : (arguments[0], arguments[1], arguments[2], arguments[3], arguments[4]);
            X86Register indexRegister = LoadVector(index, BlockCopyScratch);
            X86Register data = LoadVector(value, FpScratch0);
            LoadGatherMask(mask, instruction);
            X86Operand memory = GatherAddress(baseAddress, indexRegister, OperandWidth(index), scale, call.Intrinsic.Parameter, instruction);
            Emit(X86Instruction.Binary(call.Intrinsic.Kind, memory, Reg(data, OperandWidth(value))).WithMask(1, false));
        }

        private X86Operand GatherAddress(LirOperand baseAddress, X86Register index, int indexWidth, LirOperand scale, int element, LirInstruction instruction)
        {
            if (scale.Kind != LirOperandKind.Immediate || ImmediateToInt64(scale) is not (1 or 2 or 4 or 8))
                throw Unsupported(instruction, "A gather or scatter scale must be the constant 1, 2, 4 or 8.");
            X86Register address = LoadOperand(baseAddress, Scratch1, instruction, _wordSize);
            return X86Operand.Memory(address, 0, element, VectorView(index, indexWidth), (int)ImmediateToInt64(scale));
        }

        private void LoadGatherMask(LirOperand? mask, LirInstruction instruction)
        {
            if (mask is LirOperand operand)
            {
                LoadMaskRegister(operand, X86Register.K1, instruction);
                return;
            }
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch0, 4), Imm(-1)));
            Emit(X86Instruction.Binary(X86InstrKind.Kmovw, Reg(X86Register.K1, 8), Reg(Scratch0, 4)));
        }

        private void EmitAbsoluteFloat(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            (LirOperand? mask, LirOperand? initial, List<LirOperand> rest) = SplitMask(call, arguments, instruction);
            int element = call.Intrinsic.Parameter;
            int width = ResultWidth(RequireResult(instruction, call));
            long magnitude = element == 8 ? long.MaxValue : int.MaxValue;
            LoadConstantVector(FpScratch1, Enumerable.Repeat(magnitude, width / element).ToArray(), element, width);
            X86Register source = LoadVector(rest[0], FpScratch0);
            Emit(X86Instruction.Ternary(element == 8 ? X86InstrKind.Vpandq : X86InstrKind.Pand, Reg(BlockCopyScratch, width), Reg(source, width), Reg(FpScratch1, width)));
            FinishMaskedVector(instruction, call, mask, initial, BlockCopyScratch, width, element);
        }

        private void EmitHalfFloat(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            if (call.Intrinsic.Parameter == 0)
            {
                X86Register half = LoadOperand(arguments[0], Scratch1, instruction, 4);
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), Reg(half, 2)));
                Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(FpScratch0, 16), Reg(Scratch1, 4)));
                X86Register single = GetWritableRegister(result, FpScratch0);
                Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(single, 16), Reg(FpScratch0, 16)));
                StoreWritableRegisterIfSpilled(result, single);
                return;
            }

            if (arguments[1].Kind != LirOperandKind.Immediate)
                throw Unsupported(instruction, "The rounding control of '_cvtss_sh' must be a constant.");
            X86Register value = LoadFloatingOperand(arguments[0], FpScratch1, instruction);
            Emit(X86Instruction.Ternary(call.Intrinsic.Kind, Reg(FpScratch0, 16), Reg(value, 16), Imm(ImmediateToInt64(arguments[1]) & 0xFF)));
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Movd, Reg(destination, 4), Reg(FpScratch0, 16)));
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 2)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitPair(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            X86Register high = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
            X86Register low = LoadOperand(arguments[1], Scratch0, instruction, _wordSize);
            if (call.Intrinsic.Sequence == X86IntrinsicSequence.LoadPair)
            {
                LirVirtualRegister result = RequireResult(instruction, call);
                X86Register destination = GetWritableRegister(result, FpScratch0);
                Emit(X86Instruction.Binary(X86InstrKind.Movdqu, Reg(destination, 16), RegMem(low, 16)));
                Emit(X86Instruction.Quaternary(X86InstrKind.Vinsertf128, Reg(destination, 32), Reg(destination, 32), RegMem(high, 16), Imm(1)));
                StoreWritableRegisterIfSpilled(result, destination);
                return;
            }

            X86Register value = LoadVector(arguments[2], FpScratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Movdqu, RegMem(low, 16), Reg(value, 16)));
            Emit(X86Instruction.Ternary(X86InstrKind.Vextractf128, RegMem(high, 16), Reg(value, 32), Imm(1)));
        }

        private void EmitRandomStep(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int size = SizeOfStorage(((PointerType)arguments[0].Type.Type).PointeeType);
            X86Register address = LoadOperand(arguments[0], Scratch1, instruction, _wordSize);
            Emit(X86Instruction.Unary(call.Intrinsic.Kind, Reg(Scratch0, size)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(address, size), Reg(Scratch0, size)));
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Setcc(X86Condition.B, Reg(destination, 1)));
            Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(destination, 1)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitControlStatus(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            if (call.Intrinsic.Parameter == 1)
            {
                X86Register value = LoadOperand(arguments[0], Scratch1, instruction, 4);
                Emit(X86Instruction.Binary(X86InstrKind.Sub, StackPointer(), Imm(_wordSize)));
                Emit(X86Instruction.Binary(X86InstrKind.Mov, Mem(X86Register.Rsp, 0, 4), Reg(value, 4)));
                Emit(X86Instruction.Unary(call.Intrinsic.Kind, Mem(X86Register.Rsp, 0, 4)));
                Emit(X86Instruction.Binary(X86InstrKind.Add, StackPointer(), Imm(_wordSize)));
                return;
            }

            LirVirtualRegister result = RequireResult(instruction, call);
            Emit(X86Instruction.Binary(X86InstrKind.Sub, StackPointer(), Imm(_wordSize)));
            Emit(X86Instruction.Unary(call.Intrinsic.Kind, Mem(X86Register.Rsp, 0, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, Reg(Scratch1, 4), Mem(X86Register.Rsp, 0, 4)));
            Emit(X86Instruction.Binary(X86InstrKind.Add, StackPointer(), Imm(_wordSize)));
            X86Register destination = GetWritableRegister(result, Scratch1);
            MoveRegister(destination, Scratch1, 4);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void RequireLongMode(LirInstruction instruction, X86IntrinsicCall call)
        {
            if (!_owner._machineTarget.Is64Bit)
                throw Unsupported(instruction, $"'{call.Name}' is only supported on x86-64.");
        }

        private void EmitTimeStamp(LirInstruction instruction, X86IntrinsicCall call)
        {
            RequireLongMode(instruction, call);
            LirVirtualRegister result = RequireResult(instruction, call);
            MoveRegister(Scratch0, X86Register.Rax, 8);
            MoveRegister(Scratch1, X86Register.Rdx, 8);
            Emit(new X86Instruction(X86InstrKind.Rdtsc));
            Emit(X86Instruction.Binary(X86InstrKind.Shl, Reg(X86Register.Rdx, 8), Imm(32)));
            Emit(X86Instruction.Binary(X86InstrKind.Or, Reg(X86Register.Rdx, 8), Reg(X86Register.Rax, 8)));
            Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(FpScratch0, 16), Reg(X86Register.Rdx, 8)));
            MoveRegister(X86Register.Rax, Scratch0, 8);
            MoveRegister(X86Register.Rdx, Scratch1, 8);
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(destination, 8), Reg(FpScratch0, 16)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitMultiplyExtended(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            RequireLongMode(instruction, call);
            LirVirtualRegister result = RequireResult(instruction, call);
            int size = SizeOfStorage(arguments[0].Type) == 8 ? 8 : 4;
            X86InstrKind transfer = size == 8 ? X86InstrKind.Movq : X86InstrKind.Movd;
            Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(FpScratch1, 16), Reg(X86Register.Rdx, 8)));
            LoadOperandInto(arguments[2], Scratch0, instruction, _wordSize);
            X86Register multiplier = LoadOperand(arguments[1], Scratch1, instruction, size);
            MoveRegister(Scratch1, multiplier, size);
            LoadOperandInto(arguments[0], X86Register.Rdx, instruction, size);
            Emit(X86Instruction.Ternary(X86InstrKind.Mulx, Reg(Scratch1, size), Reg(X86Register.Rdx, size), Reg(Scratch1, size)));
            Emit(X86Instruction.Binary(X86InstrKind.Mov, RegMem(Scratch0, size), Reg(Scratch1, size)));
            Emit(X86Instruction.Binary(transfer, Reg(BlockCopyScratch, 16), Reg(X86Register.Rdx, size)));
            Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(X86Register.Rdx, 8), Reg(FpScratch1, 16)));
            X86Register destination = GetWritableRegister(result, Scratch0);
            Emit(X86Instruction.Binary(transfer, Reg(destination, size), Reg(BlockCopyScratch, 16)));
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitRotate(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            LirVirtualRegister result = RequireResult(instruction, call);
            int size = call.Intrinsic.Parameter;
            X86Register value = LoadOperand(arguments[0], Scratch1, instruction, Math.Max(4, size));
            MoveRegister(Scratch1, value, Math.Max(4, size));
            if (arguments[1].Kind == LirOperandKind.Immediate)
                Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(Scratch1, size), Imm(ImmediateToInt64(arguments[1]) & (size * 8 - 1))));
            else
            {
                MoveRegister(Scratch0, X86Register.Rcx, _wordSize);
                LoadOperandInto(arguments[1], X86Register.Rcx, instruction, 4);
                Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(Scratch1, size), Reg(X86Register.Rcx, 1)));
                MoveRegister(X86Register.Rcx, Scratch0, _wordSize);
            }
            X86Register destination = GetWritableRegister(result, Scratch1);
            if (size < 4)
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(destination, 4), Reg(Scratch1, size)));
            else
                MoveRegister(destination, Scratch1, size);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        // The string compares read lengths from eax and edx and leave an index in ecx or a mask in xmm0, all parked around the instruction
        private void EmitStringCompare(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            RequireLongMode(instruction, call);
            LirVirtualRegister result = RequireResult(instruction, call);
            X86InstrKind kind = call.Intrinsic.Kind;
            bool explicitLengths = kind is X86InstrKind.Pcmpestri or X86InstrKind.Pcmpestrm;
            LirOperand control = arguments[^1];
            if (control.Kind != LirOperandKind.Immediate)
                throw Unsupported(instruction, $"The control of '{call.Name}' must be a constant.");
            if (FpScratch0 != X86Register.Xmm0)
                throw Unsupported(instruction, $"'{call.Name}' needs xmm0 free.");

            X86Register left = LoadVector(arguments[0], FpScratch0);
            X86Operand right = GetRegisterReadOperand(arguments[explicitLengths ? 2 : 1].Register ?? throw Unsupported(instruction, "A string operand must be a vector."), BlockCopyScratch, 16);
            if (explicitLengths)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(FpScratch1, 16), Reg(X86Register.Rax, 8)));
                Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(BlockCopyScratch, 16), Reg(X86Register.Rdx, 8)));
                LoadOperandInto(arguments[1], Scratch0, instruction, 4);
                LoadOperandInto(arguments[3], Scratch1, instruction, 4);
                MoveRegister(X86Register.Rax, Scratch0, 4);
                MoveRegister(X86Register.Rdx, Scratch1, 4);
            }
            bool index = kind is X86InstrKind.Pcmpestri or X86InstrKind.Pcmpistri;
            if (index)
                MoveRegister(Scratch0, X86Register.Rcx, 8);
            Emit(X86Instruction.Ternary(kind, Reg(left, 16), right, Imm(ImmediateToInt64(control) & 0xFF)));
            if (index)
            {
                MoveRegister(Scratch1, X86Register.Rcx, 4);
                MoveRegister(X86Register.Rcx, Scratch0, 8);
            }
            else if (call.Intrinsic.Parameter >= 0)
            {
                Emit(X86Instruction.Setcc((X86Condition)call.Intrinsic.Parameter, Reg(Scratch1, 1)));
                Emit(X86Instruction.Binary(X86InstrKind.Movzx, Reg(Scratch1, 4), Reg(Scratch1, 1)));
            }
            if (explicitLengths)
            {
                Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(X86Register.Rax, 8), Reg(FpScratch1, 16)));
                Emit(X86Instruction.Binary(X86InstrKind.Movq, Reg(X86Register.Rdx, 8), Reg(BlockCopyScratch, 16)));
            }
            if (!index && call.Intrinsic.Parameter < 0)
            {
                X86Register vector = GetWritableRegister(result, X86Register.Xmm0);
                MoveVector(vector, X86Register.Xmm0);
                StoreWritableRegisterIfSpilled(result, vector);
                return;
            }
            X86Register destination = GetWritableRegister(result, Scratch1);
            MoveRegister(destination, Scratch1, 4);
            StoreWritableRegisterIfSpilled(result, destination);
        }

        private void EmitMaskMove(LirInstruction instruction, ImmutableArray<LirOperand> arguments)
        {
            X86Register value = LoadVector(arguments[0], FpScratch0);
            X86Register selector = LoadVector(arguments[1], FpScratch1);
            LoadOperandInto(arguments[2], Scratch1, instruction, _wordSize);
            MoveRegister(Scratch0, X86Register.Rdi, _wordSize);
            MoveRegister(X86Register.Rdi, Scratch1, _wordSize);
            Emit(X86Instruction.Binary(X86InstrKind.Maskmovdqu, Reg(value, 16), Reg(selector, 16)));
            MoveRegister(X86Register.Rdi, Scratch0, _wordSize);
        }

        private void EmitShaRounds(LirInstruction instruction, X86IntrinsicCall call, ImmutableArray<LirOperand> arguments)
        {
            if (FpScratch0 != X86Register.Xmm0)
                throw Unsupported(instruction, $"'{call.Name}' needs xmm0 free.");
            LirVirtualRegister result = RequireResult(instruction, call);
            MoveVector(FpScratch1, LoadVector(arguments[0], FpScratch1));
            X86Register message = LoadVector(arguments[1], BlockCopyScratch);
            MoveVector(X86Register.Xmm0, LoadVector(arguments[2], X86Register.Xmm0));
            Emit(X86Instruction.Binary(call.Intrinsic.Kind, Reg(FpScratch1, 16), Reg(message, 16)));
            X86Register destination = GetWritableRegister(result, FpScratch1);
            MoveVector(destination, FpScratch1);
            StoreWritableRegisterIfSpilled(result, destination);
        }
    }
}
