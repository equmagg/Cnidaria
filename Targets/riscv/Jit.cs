using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Cnidaria.RiscV;

public readonly record struct RVJitStatistics(ulong CompiledBlocks, ulong ExecutedBlocks, ulong NativeInstructions, ulong InterpretedInstructions, TimeSpan CompilationTime);

public sealed partial class RiscVEmulator
{
    private JitState? _jit;
    private bool _disposed;
    private int _running;

    public RVJitStatistics JitStatistics => _jit is JitState jit
        ? new(jit.CompiledBlocks, jit.ExecutedBlocks, jit.NativeInstructions, jit.InterpretedInstructions, TimeSpan.FromSeconds((double)jit.CompilationTicks / Stopwatch.Frequency))
        : default;

    public void Dispose()
    {
        if (_disposed)
            return;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("The machine is running.");
        try
        {
            _disposed = true;
            _jit?.Dispose();
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
        GC.SuppressFinalize(this);
    }

    private unsafe RVRunResult RunJit(ulong instructionLimit)
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The RISC-V JIT requires a Windows or Linux x64 host.");

        JitState jit = _jit ??= new JitState(_ram.Length);
        jit.FlushTlb();
        jit.Select(_mode, _virtual);
        ulong steps = 0;
        ulong retired = 0;
        fixed (ulong* registers = &_x[0], floats = &_f[0], vectors = &_v[0])
        fixed (byte* ram = _ram, framebuffer = _framebufferPixels)
        {
            JitContext context = new()
            {
                Registers = registers,
                Floats = floats,
                Vectors = (byte*)vectors,
                NativeMxcsr = 0x1F80,
                RamOffset = (ulong)ram - _ramBase,
                FramebufferStart = (ulong)framebuffer,
                FramebufferEnd = (ulong)framebuffer + (ulong)_framebufferPixels.Length,
                FramebufferOffset = (ulong)framebuffer - _framebufferPixelBase,
            };

            while (steps < instructionLimit && !_stopped)
            {
                // Polling ahead with the time the next step ticks to lets native code run it; the interpreter then skips its poll
                if ((_cycle & (DevicePollInterval - 1)) == DevicePollInterval - 1 && !_devicesPolledAhead)
                {
                    ulong completions = DeviceCompletions();
                    if (_polledDevices.Length != 0)
                        PollDevices(_clint.MTime + 1);
                    _devicesPolledAhead = true;
                    if (completions != DeviceCompletions())
                        jit.FlushTlb();
                }
                UpdatePendingInterrupts();
                ulong available = Math.Min(instructionLimit - steps, DevicePollInterval);
                available = Math.Min(available, DevicePollInterval - 1 - (_cycle & (DevicePollInterval - 1)) + (_devicesPolledAhead ? DevicePollInterval : 0));
                if (_clint.MTimeCmp > _clint.MTime)
                    available = Math.Min(available, _clint.MTimeCmp - _clint.MTime - 1);
                if (SupervisorTimerEnabled && _stimecmp > _clint.MTime)
                    available = Math.Min(available, _stimecmp - _clint.MTime - 1);

                JitBlock? block = null;
                int coldLength = 1;
                if (available != 0 && !_waiting && SelectInterrupt() == ulong.MaxValue && (_pc & 1) == 0
                    && TryGetJitBlock(jit, out block, out coldLength) && block is not null
                    && (block.Count <= (int)available || TryGetPrefix(jit, ref block, (int)available)))
                {
                    JitRegime regime = jit.Regime;
                    if (block.Skipped == 0 && !block.Prefix)
                    {
                        regime.Dispatch[(int)((_pc >> 1) & JitState.DispatchMask)] = new()
                        {
                            Pc = _pc,
                            Entry = block.Entry + block.ChainOffset,
                            Generation = jit.Generation,
                        };
                    }
                    context.ResumeTarget = block.ResumeTarget;
                    context.ResumeSkipped = block.Skipped;
                    context.Generation = jit.Generation;
                    context.Pc = _pc;
                    context.Remaining = (int)available;
                    context.Blocks = 0;
                    context.MemorySize = 0;
                    context.Fallback = 0;
                    context.Rounding = (int)_frm;
                    context.VectorLength = _vl;
                    context.VectorType = _vtype;
                    context.VectorStart = _vstart;
                    context.VectorDirty = 0;
                    context.FixedRounding = (int)_vxrm;
                    context.FixedSaturated = 0;
                    context.ReservationAddress = _reservationAddress;
                    context.HasReservation = _hasReservation ? 1 : 0;
                    // Bounded by DevicePollInterval; no blocking or managed callbacks
                    fixed (JitTlbEntry* reads = regime.ReadTlb.Entries, writes = regime.WriteTlb.Entries)
                    fixed (JitDispatchEntry* dispatch = regime.Dispatch)
                    {
                        context.ReadTlb = reads;
                        context.WriteTlb = writes;
                        context.Dispatch = dispatch;
                        ((delegate* unmanaged[SuppressGCTransition]<JitContext*, void>)block.Entry)(&context);
                    }
                    int executed = (int)available - context.Remaining;
                    if (executed != 0)
                        _devicesPolledAhead = false;
                    jit.ExecutedBlocks += (ulong)context.Blocks;
                    jit.NativeInstructions += (ulong)executed;
                    _pc = context.Pc;
                    _vstart = context.VectorStart;
                    _vl = context.VectorLength;
                    if (_vtype != context.VectorType)
                    {
                        _vtype = context.VectorType;
                        TryDecodeVectorType(_vtype, out _vsewBytes, out _vgroupBytes, out _vgroupRegisters, out _vvlmax);
                    }
                    _mstatus |= context.VectorDirty;
                    if (context.FixedSaturated != 0)
                        _vxsat = 1;
                    _reservationAddress = context.ReservationAddress;
                    _hasReservation = context.HasReservation != 0;
                    _cycle += (ulong)executed;
                    _instret += (ulong)executed;
                    _clint.Advance((ulong)executed);
                    steps += (ulong)executed;
                    retired += (ulong)executed;
                    if (context.MemorySize == 0 && context.Fallback == 0)
                        continue;
                    if (context.MemorySize != 0 && TryFillJitTlb(jit, context.MemoryAddress, context.MemorySize, context.MemoryAccess, ram, framebuffer))
                        continue;
                }

                ulong fallbackBudget = Math.Min(available, block is not null && block.Count > 0 ? (ulong)block.Count : (ulong)coldLength);
                fallbackBudget = Math.Max(fallbackBudget, 1);
                var translation = TranslationState();
                ulong deviceCompletions = DeviceCompletions();
                RVRunResult result = RunInterpreter(fallbackBudget);
                jit.InterpretedInstructions += result.InstructionsRetired;
                steps += result.Steps;
                retired += result.InstructionsRetired;
                // Fences and the interpreter's writes to protected pages flush on their own; devices write RAM directly
                if (translation != TranslationState() || deviceCompletions != DeviceCompletions())
                    jit.FlushTlb();
                jit.Select(_mode, _virtual);
                if (result.StopReason is RVStopReason.WaitingForInterrupt or RVStopReason.Stopped or RVStopReason.MachineFatalTrap)
                    break;
            }
        }

        RVStopReason reason = _machineFatalTrap ? RVStopReason.MachineFatalTrap
            : _stopped ? RVStopReason.Stopped
            : _waiting ? RVStopReason.WaitingForInterrupt
            : steps == instructionLimit ? RVStopReason.InstructionLimit : RVStopReason.None;
        return new RVRunResult(retired, steps, reason, _lastTrap, _hasTrap);
    }

    private ulong DeviceCompletions()
    {
        ulong completions = 0;
        foreach (var device in _virtioDevices)
            completions += device.Completions;
        return completions;
    }

    /// <summary>Finds a shorter form of a block that does not fit what is left before a poll or a timer, compiling it once it is hot</summary>
    private bool TryGetPrefix(JitState jit, ref JitBlock block, int count)
    {
        if (count == 0)
            return false;
        block.Prefixes ??= new JitBlock?[block.Count];
        ref JitBlock? prefix = ref block.Prefixes[count];
        if (prefix is null || prefix.Count < 0)
        {
            prefix ??= new JitBlock { Count = -1, Source = Array.Empty<byte>(), Bytes = Array.Empty<byte>() };
            if (++prefix.Hits < JitState.CompilationThreshold)
                return false;
            long compilationStart = Stopwatch.GetTimestamp();
            JitBlock compiled = JitCompiler.Compile(this, _pc, block.Source, count);
            if (compiled.Bytes.Length > jit.Code.Remaining)
            {
                jit.ResetCache();
                return false;
            }
            try
            {
                compiled.Entry = jit.Code.Add(compiled.Bytes);
            }
            catch
            {
                _jit = null;
                jit.Dispose();
                throw;
            }
            compiled.Prefix = true;
            prefix = compiled;
            jit.CompiledBlocks++;
            jit.CompilationTicks += Stopwatch.GetTimestamp() - compilationStart;
        }
        if (prefix.Count != count)
            return false;
        block = prefix;
        return true;
    }

    // Each privilege mode keeps its own TLBs, so only what all of them depend on flushes; MPP matters only under MPRV
    private (ulong, ulong, ulong, ulong, ulong) TranslationState()
        => (_satp, _vsatp, _hgatp, _mstatus & ((_mstatus & MstatusMprv) != 0 ? MstatusMprv | MstatusMppMask | MstatusMpv | MstatusSum | MstatusMxr : MstatusSum | MstatusMxr),
            _vsstatus & (MstatusSum | MstatusMxr));

    private bool TryJitTranslate(JitState jit, ulong address, RVMemoryAccess access, out ulong physical)
    {
        jit.TrackingPageTables = true;
        try
        {
            return TryTranslate(address, access, out physical, out _, out _);
        }
        finally
        {
            jit.TrackingPageTables = false;
        }
    }

    // Without a block, coldLength says how many instructions to interpret before looking for one again
    private bool TryGetJitBlock(JitState jit, out JitBlock? block, out int coldLength)
    {
        block = null;
        coldLength = 1;
        ref JitLookup lookup = ref jit.Regime.Lookups[(int)((_pc >> 1) & JitState.DispatchMask)];
        if (lookup.Generation == jit.Generation && lookup.Pc == _pc && lookup.Block is JitBlock found
            && (!found.VectorSpecialized || lookup.VectorType == _vtype))
        {
            block = found;
            return found.Count != 0;
        }
        ulong page = _pc & ~PageMask;
        ref JitTlbEntry entry = ref jit.Regime.ExecuteTlb.Entries[(int)((page >> 12) & JitState.TlbMask)];
        ulong physical;
        if (entry.Tag == page)
        {
            physical = _pc + entry.Addend;
        }
        else
        {
            if (!TryJitTranslate(jit, _pc, RVMemoryAccess.Execute, out physical))
                return false;
            jit.Regime.ExecuteTlb.Set(page, physical - _pc);
        }
        ulong offset = physical - _ramBase;
        if (physical < _ramBase || offset >= (ulong)_ram.Length)
            return false;
        int start = (int)offset;
        var key = (_pc, start, _vtype);
        var scalarKey = (_pc, start, JitState.ScalarType);
        if (jit.Blocks.TryGetValue(scalarKey, out JitBlock? cached))
            key = scalarKey;
        else
            jit.Blocks.TryGetValue(key, out cached);
        if (cached is not null
            && _ram.AsSpan(start, cached.Source.Length).SequenceEqual(cached.Source))
        {
            if (cached.Count < 0 && ++cached.Hits < JitState.CompilationThreshold)
                return TryGetInterior(jit, start, out block) || Cold(start, out coldLength);
            if (cached.Count >= 0)
            {
                lookup = new() { Pc = _pc, Generation = jit.Generation, VectorType = _vtype, Block = cached };
                block = cached;
                return cached.Count != 0;
            }
        }
        else
        {
            jit.MakeRoomForBlock();
            jit.Blocks[key] = new JitBlock { Count = -1, Hits = 1, Source = _ram.AsSpan(start, Math.Min(4, _ram.Length - start)).ToArray(), Bytes = Array.Empty<byte>() };
            return TryGetInterior(jit, start, out block) || Cold(start, out coldLength);
        }

        int length = Math.Min(_ram.Length - start, (int)(PageSize - (_pc & PageMask)));
        length = Math.Min(length, (int)(PageSize - (physical & PageMask)));
        long compilationStart = Stopwatch.GetTimestamp();
        block = JitCompiler.Compile(this, _pc, _ram.AsSpan(start, length));
        if (block.Bytes.Length > jit.Code.Remaining)
        {
            jit.ResetCache();
            if (!TryJitTranslate(jit, _pc, RVMemoryAccess.Execute, out physical) || physical - _ramBase != (ulong)start)
                return false;
        }
        try
        {
            block.Entry = jit.Code.Add(block.Bytes);
        }
        catch
        {
            _jit = null;
            jit.Dispose();
            throw;
        }
        jit.Blocks.Remove(key);
        key = block.VectorSpecialized ? (_pc, start, _vtype) : scalarKey;
        jit.Blocks[key] = block;
        for (int i = 0; i < block.Interior.Length; i++)
        {
            (int source, int native) = block.Interior[i];
            jit.Interiors[(_pc + (ulong)source, start + source, key.Item3)] = new JitBlock
            {
                Count = block.Count - i - 1,
                Skipped = i + 1,
                Entry = block.Entry + block.ResumeOffset,
                ResumeTarget = block.Entry + native,
                Source = block.Source[source..],
                Bytes = Array.Empty<byte>(),
            };
        }
        jit.ProtectCode(start >> 12);
        jit.ProtectCode((start + block.Source.Length - 1) >> 12);
        jit.CompiledBlocks++;
        jit.CompilationTicks += Stopwatch.GetTimestamp() - compilationStart;
        return block.Count != 0;
    }

    // Blocks begin where control arrives, so cold code is interpreted up to its next transfer of control
    private bool Cold(int start, out int length)
    {
        int end = Math.Min(_ram.Length - start, (int)(PageSize - (_pc & PageMask)));
        int consumed = 0;
        length = 0;
        while (length < JitState.MaxBlockInstructions && consumed + 2 <= end)
        {
            uint instruction = BinaryPrimitives.ReadUInt16LittleEndian(_ram.AsSpan(start + consumed));
            if ((instruction & 3) == 3)
            {
                if (consumed + 4 > end)
                    break;
                instruction = BinaryPrimitives.ReadUInt32LittleEndian(_ram.AsSpan(start + consumed));
                consumed += 4;
            }
            else
            {
                instruction = ExpandCompressed((ushort)instruction);
                consumed += 2;
            }
            length++;
            if ((instruction & 127) is 0x63 or 0x67 or 0x6F or 0x73)
                break;
        }
        length = Math.Max(length, 1);
        return false;
    }

    /// <summary>Finds a compiled block that runs through the program counter, so code not worth a block of its own need not be interpreted</summary>
    private bool TryGetInterior(JitState jit, int start, out JitBlock? block)
    {
        if (!jit.Interiors.TryGetValue((_pc, start, JitState.ScalarType), out block))
            jit.Interiors.TryGetValue((_pc, start, _vtype), out block);
        if (block is not null && _ram.AsSpan(start, block.Source.Length).SequenceEqual(block.Source))
            return true;
        block = null;
        return false;
    }

    private unsafe bool TryFillJitTlb(JitState jit, ulong address, int size, RVMemoryAccess access, byte* ram, byte* framebuffer)
    {
        ref JitTlbEntry read = ref jit.Regime.ReadTlb.Entries[(int)((address >> 12) & JitState.TlbMask)];
        ulong readOffset = address + read.Addend - (ulong)ram;
        if (access == RVMemoryAccess.Store && read.Tag == (address & ~PageMask)
            && readOffset < (ulong)_ram.Length && jit.ProtectedPages[(int)(readOffset >> 12)])
            return false;
        if ((_ramBase & PageMask) != 0 || (address & PageMask) > PageSize - (ulong)size
            || !TryJitTranslate(jit, address, access, out ulong physical))
            return false;
        ulong pageOffset = address & PageMask;
        ulong offset = physical - _ramBase;
        byte* backing = ram;
        if (offset >= (ulong)_ram.Length)
        {
            offset = physical - _framebufferPixelBase;
            if (offset < pageOffset || offset - pageOffset >= (ulong)_framebufferPixels.Length
                || (ulong)_framebufferPixels.Length - (offset - pageOffset) < PageSize)
                return false;
            backing = framebuffer;
        }
        else
        {
            if (offset < pageOffset || (ulong)_ram.Length - (offset - pageOffset) < PageSize)
                return false;
            if (access == RVMemoryAccess.Store && jit.ProtectedPages[(int)(offset >> 12)])
                return false;
        }

        JitTlb entries = access == RVMemoryAccess.Store ? jit.Regime.WriteTlb : jit.Regime.ReadTlb;
        entries.Set(address & ~PageMask, (ulong)backing + offset - address);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct JitContext
    {
        public ulong* Registers;
        public ulong* Floats;
        public byte* Vectors;
        public ulong VectorLength;
        public ulong VectorType;
        public ulong VectorStart;
        public ulong VectorDirty;
        public ulong VectorScratch;
        public int FixedRounding;
        public int FixedSaturated;
        public int VectorIndex;
        public ulong RamOffset;
        public ulong FramebufferStart;
        public ulong FramebufferEnd;
        public ulong FramebufferOffset;
        public ulong ReservationAddress;
        public int HasReservation;
        public JitTlbEntry* ReadTlb;
        public JitTlbEntry* WriteTlb;
        public JitDispatchEntry* Dispatch;
        public nint ResumeTarget;
        public int ResumeSkipped;
        public ulong Generation;
        public ulong Pc;
        public ulong MemoryAddress;
        public RVMemoryAccess MemoryAccess;
        public int MemorySize;
        public int Remaining;
        public int Blocks;
        public int Fallback;
        public int Rounding;
        public int NativeMxcsr;
        public int SavedMxcsr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JitTlbEntry
    {
        public ulong Tag;
        public ulong Addend;
    }

    private sealed class JitTlb
    {
        public readonly JitTlbEntry[] Entries = new JitTlbEntry[JitState.TlbMask + 1];
        private readonly int[] _used = new int[JitState.TlbMask + 1];
        private int _count;

        public JitTlb()
        {
            for (int i = 0; i < Entries.Length; i++)
                Entries[i].Tag = ulong.MaxValue;
        }

        public void Set(ulong page, ulong addend)
        {
            int index = (int)((page >> 12) & JitState.TlbMask);
            if (Entries[index].Tag == ulong.MaxValue)
                _used[_count++] = index;
            Entries[index] = new() { Tag = page, Addend = addend };
        }

        public void Clear()
        {
            for (int i = 0; i < _count; i++)
                Entries[_used[i]].Tag = ulong.MaxValue;
            _count = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct JitDispatchEntry
    {
        public ulong Pc;
        public nint Entry;
        public ulong Generation;
    }

    /// <summary>The TLBs and block chains of one privilege mode, in or out of a guest, which survive traps between modes</summary>
    private sealed class JitRegime
    {
        public readonly JitTlb ReadTlb = new();
        public readonly JitTlb WriteTlb = new();
        public readonly JitTlb ExecuteTlb = new();
        public readonly JitDispatchEntry[] Dispatch = new JitDispatchEntry[JitState.DispatchMask + 1];
        public readonly JitLookup[] Lookups = new JitLookup[JitState.DispatchMask + 1];
    }

    /// <summary>A block found for a program counter, valid while the dispatch generation is, like a dispatch entry</summary>
    private struct JitLookup
    {
        public ulong Pc;
        public ulong Generation;
        public ulong VectorType;
        public JitBlock? Block;
    }

    private sealed class JitBlock
    {
        public required byte[] Source;
        public required byte[] Bytes;
        public required int Count;
        public int Hits;
        public nint Entry;
        public int ChainOffset;
        public bool VectorSpecialized;
        public int ResumeOffset;
        public (int Source, int Native)[] Interior = [];
        /// <summary>For an entry into the middle of a block, the instructions before it and where the one at it starts</summary>
        public int Skipped;
        public nint ResumeTarget;
        /// <summary>Whether this is the start of a longer block, cut short to stop at a poll or a timer</summary>
        public bool Prefix;
        public JitBlock?[]? Prefixes;
    }

    private sealed class JitState : IDisposable
    {
        internal const ulong ScalarType = ulong.MaxValue;
        internal const int MaxBlockInstructions = 64;
        internal const int CompilationThreshold = 32;
        internal const int TlbMask = 4095;
        internal const int DispatchMask = 16383;
        private readonly JitRegime?[] _regimes = new JitRegime?[8];
        public ulong Generation;
        public readonly Dictionary<(ulong, int, ulong), JitBlock> Blocks = new();
        public readonly Dictionary<(ulong, int, ulong), JitBlock> Interiors = new();
        public readonly bool[] ProtectedPages;
        private readonly bool[] _codePages;
        // The page-table entries cached translations were read from; the rest of their pages may change freely
        private readonly HashSet<int> _tableEntries = new();
        public readonly JitCodeMemory Code = new();
        public bool TrackingPageTables;
        public long CompilationTicks;
        public ulong CompiledBlocks;
        public ulong ExecutedBlocks;
        public ulong NativeInstructions;
        public ulong InterpretedInstructions;

        public JitState(int ramSize)
        {
            ProtectedPages = new bool[((long)ramSize + 4095) >> 12];
            _codePages = new bool[ProtectedPages.Length];
            Regime = Select(RVPrivilegeMode.Machine, false);
            FlushTlb();
        }

        public JitRegime Regime { get; private set; }

        public JitRegime Select(RVPrivilegeMode mode, bool virtualized)
            => Regime = _regimes[(int)mode | (virtualized ? 4 : 0)] ??= new JitRegime();

        public void ProtectCode(int page)
        {
            _codePages[page] = true;
            ProtectPage(page);
        }

        public void ProtectTableEntry(int offset)
        {
            _tableEntries.Add(offset & ~7);
            ProtectPage(offset >> 12);
        }

        /// <summary>Whether a write to protected RAM changes compiled code or an entry a cached translation came from</summary>
        public bool Invalidates(int offset, int length)
        {
            if (_codePages[offset >> 12] || _codePages[(offset + length - 1) >> 12])
                return true;
            for (int entry = offset & ~7; entry < offset + length; entry += 8)
                if (_tableEntries.Contains(entry))
                    return true;
            return false;
        }

        private void ProtectPage(int page)
        {
            // Native stores must not alter executable bytes or cached page-table mappings
            if (ProtectedPages[page])
                return;
            ProtectedPages[page] = true;
            foreach (JitRegime? regime in _regimes)
                regime?.WriteTlb.Clear();
        }

        public void FlushTlb()
        {
            ClearDispatch();
            _tableEntries.Clear();
            foreach (JitRegime? regime in _regimes)
            {
                if (regime is null)
                    continue;
                regime.ReadTlb.Clear();
                regime.WriteTlb.Clear();
                regime.ExecuteTlb.Clear();
            }
        }

        public void ClearDispatch()
        {
            if (++Generation == 0)
            {
                foreach (JitRegime? regime in _regimes)
                {
                    if (regime is null)
                        continue;
                    Array.Clear(regime.Dispatch);
                    Array.Clear(regime.Lookups);
                }
                Generation = 1;
            }
        }

        public void MakeRoomForBlock()
        {
            if (Blocks.Count < 16384)
                return;
            foreach (var pair in Blocks)
                if (pair.Value.Count < 0)
                    Blocks.Remove(pair.Key);
            if (Blocks.Count >= 16384)
                ResetCache();
        }

        public void ResetCache()
        {
            Blocks.Clear();
            Interiors.Clear();
            Array.Clear(ProtectedPages);
            Array.Clear(_codePages);
            FlushTlb();
            Code.Reset();
        }

        public void Dispose() => Code.Dispose();
    }

    private sealed partial class JitCodeMemory : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const int Capacity = 16 * 1024 * 1024;
        private int _used;
        public int Remaining => Capacity - _used;

        public JitCodeMemory() : base(true)
        {
            SetHandle(OperatingSystem.IsWindows() ? VirtualAlloc(0, Capacity, 0x3000, 0x04) : Mmap(0, Capacity, 3, 0x22, -1, 0));
            if (IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        public nint Add(byte[] bytes)
        {
            if (bytes.Length == 0)
                return 0;
            int size = checked((bytes.Length + 15) & ~15);
            int pageOffset = _used & ~4095;
            nuint pageSize = (nuint)((_used + size - pageOffset + 4095) & ~4095);
            nint entry = handle + _used;
            Protect(handle + pageOffset, pageSize, executable: false);
            Marshal.Copy(bytes, 0, entry, bytes.Length);
            Protect(handle + pageOffset, pageSize, executable: true);
            if (OperatingSystem.IsWindows() && !FlushInstructionCache(new nint(-1), entry, (nuint)bytes.Length))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            _used += size;
            return entry;
        }

        public void Reset()
        {
            Protect(handle, Capacity, executable: false);
            _used = 0;
        }

        private static void Protect(nint address, nuint size, bool executable)
        {
            bool success = OperatingSystem.IsWindows()
                ? VirtualProtect(address, size, executable ? 0x20U : 0x04U, out _)
                : Mprotect(address, size, executable ? 5 : 3) == 0;
            if (!success)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        protected override bool ReleaseHandle()
            => OperatingSystem.IsWindows() ? VirtualFree(handle, 0, 0x8000) : Munmap(handle, Capacity) == 0;

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);
        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);
        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool VirtualFree(nint address, nuint size, uint freeType);
        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool FlushInstructionCache(nint process, nint address, nuint size);
        [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
        private static partial nint Mmap(nint address, nuint size, int protection, int flags, int descriptor, long offset);
        [LibraryImport("libc", EntryPoint = "mprotect", SetLastError = true)]
        private static partial int Mprotect(nint address, nuint size, int protection);
        [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
        private static partial int Munmap(nint address, nuint size);
    }
}
