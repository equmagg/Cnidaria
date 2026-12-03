using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cnidaria.X86;
using static Cnidaria.X86.X86InstrKind;

namespace Cnidaria.C;

internal enum X86IntrinsicForm : byte
{
    Vector,
    Accumulate,
    Store,
    Mask,
    Gpr,
    Sequence,
}

[Flags]
internal enum X86IntrinsicFlags : byte
{
    None = 0,
    Swapped = 1 << 0,
    DuplicateFirst = 1 << 1,
    ShiftCount = 1 << 2,
    MaskLeads = 1 << 3,
    MaskSource = 1 << 4,
    MantissaImmediate = 1 << 5,
}

internal enum X86IntrinsicMasking : byte
{
    None,
    Merge,
    Zero,
    MergeLast,
    MergeIndex,
}

internal enum X86IntrinsicSequence : byte
{
    None,
    SetZero,
    Set1,
    Set,
    SetReversed,
    Cast,
    ZeroExtend,
    ScalarValue,
    CompareScalarReversed,
    TestZero,
    TestCarry,
    TestMixed,
    TestAllOnes,
    CompareFlags,
    ExtractWide,
    InsertWide,
    Blendv,
    LoadBroadcast,
    StoreBroadcast,
    LoadReversed,
    StoreReversed,
    BroadcastLanes,
    LoadWord,
    StoreWord,
    MaskOperation,
    MaskTest,
    MaskConvert,
    Integer,
    Barrier,
    Prefetch,
    Reduce,
    Gather,
    Scatter,
    AbsoluteFloat,
    HalfFloat,
    LoadPair,
    StorePair,
    Flush,
    RandomStep,
    ControlStatus,
    TimeStamp,
    MultiplyExtended,
    Rotate,
    StringCompare,
    MaskMove,
    ShaRounds,
}

internal readonly record struct X86Intrinsic(
    X86InstrKind Kind,
    X86IntrinsicForm Form,
    int Immediate = -1,
    int MemorySize = 0,
    X86IntrinsicFlags Flags = X86IntrinsicFlags.None,
    X86InstrKind Alternate = Invalid,
    X86IntrinsicSequence Sequence = X86IntrinsicSequence.None,
    int Parameter = 0);

internal readonly record struct X86IntrinsicCall(string Name, int Width, X86IntrinsicMasking Masking, string Base, X86Intrinsic Intrinsic, bool Rounds);

internal static class X86Intrinsics
{
    public const int SetFloat = 0x10;
    public const int SetRepeat = 0x20;
    public const int SetHalves = 0x40;

    private static readonly FrozenDictionary<string, X86Intrinsic> Table = Build();

    public static bool IsIntrinsic(string name)
        => TryParse(name, out _);

    public static bool TryParse(string name, out X86IntrinsicCall call)
    {
        if (Table.TryGetValue(name, out X86Intrinsic exact))
        {
            call = new X86IntrinsicCall(name, 0, X86IntrinsicMasking.None, name, exact, false);
            return true;
        }

        call = default;
        int width;
        string rest;
        if (name.StartsWith("_mm512_", StringComparison.Ordinal))
            (width, rest) = (64, name[7..]);
        else if (name.StartsWith("_mm256_", StringComparison.Ordinal))
            (width, rest) = (32, name[7..]);
        else if (name.StartsWith("_mm_", StringComparison.Ordinal))
            (width, rest) = (16, name[4..]);
        else
            (width, rest) = (0, name);

        X86IntrinsicMasking masking = X86IntrinsicMasking.None;
        if (width != 0)
        {
            foreach ((string prefix, X86IntrinsicMasking kind) in MaskPrefixes)
            {
                if (rest.StartsWith(prefix, StringComparison.Ordinal))
                {
                    masking = kind;
                    rest = rest[prefix.Length..];
                    break;
                }
            }
        }

        bool rounds = false;
        string lookup = rest;
        if (rest.Contains("_round", StringComparison.Ordinal) && !TryFind(width, masking, rest, out _))
        {
            lookup = rest.Replace("_round_", "_", StringComparison.Ordinal).Replace("_round", "", StringComparison.Ordinal);
            rounds = true;
        }

        if (!TryFind(width, masking, lookup, out X86Intrinsic intrinsic))
            return false;
        call = new X86IntrinsicCall(name, width, masking, lookup, intrinsic, rounds);

        return true;
    }

    private static bool TryFind(int width, X86IntrinsicMasking masking, string name, out X86Intrinsic intrinsic)
    {
        if (masking != X86IntrinsicMasking.None && Table.TryGetValue("mask:" + name, out intrinsic))
            return true;
        if (Table.TryGetValue(width + ":" + name, out intrinsic))
            return true;

        return Table.TryGetValue(name, out intrinsic);
    }

    private static readonly (string Prefix, X86IntrinsicMasking Masking)[] MaskPrefixes =
    [
        ("mask_", X86IntrinsicMasking.Merge),
        ("maskz_", X86IntrinsicMasking.Zero),
        ("mask3_", X86IntrinsicMasking.MergeLast),
        ("mask2_", X86IntrinsicMasking.MergeIndex),
    ];

    private static FrozenDictionary<string, X86Intrinsic> Build()
    {
        var table = new Dictionary<string, X86Intrinsic>(StringComparer.Ordinal);
        void V(string name, X86InstrKind kind, int immediate = -1, int memory = 0, X86IntrinsicFlags flags = X86IntrinsicFlags.None)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Vector, immediate, memory, flags));
        void A(string name, X86InstrKind kind, X86InstrKind alternate = Invalid)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Accumulate, Alternate: alternate));
        void S(string name, X86InstrKind kind, int memory = 0)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Store, MemorySize: memory));
        void M(string name, X86InstrKind kind, int immediate = -1)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Mask, immediate, Flags: X86IntrinsicFlags.MaskLeads));
        void G(string name, X86InstrKind kind)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Gpr));
        void P(string name, X86InstrKind kind)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Vector, Flags: X86IntrinsicFlags.MantissaImmediate));
        void X(string name, X86IntrinsicSequence sequence, int parameter = 0, X86InstrKind kind = Invalid)
            => table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Sequence, Sequence: sequence, Parameter: parameter));

        string[] widths = ["si128", "si256", "si512"];
        string[] integers = ["epi8", "epi16", "epi32", "epi64"];
        void Each(string name, params X86InstrKind[] kinds)
        {
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i] != Invalid)
                    V(name + "_" + integers[i], kinds[i]);
            }
        }

        Each("add", Paddb, Paddw, Paddd, Paddq);
        Each("sub", Psubb, Psubw, Psubd, Psubq);
        V("adds_epi8", Paddsb); V("adds_epi16", Paddsw); V("adds_epu8", Paddusb); V("adds_epu16", Paddusw);
        V("subs_epi8", Psubsb); V("subs_epi16", Psubsw); V("subs_epu8", Psubusb); V("subs_epu16", Psubusw);
        V("mullo_epi16", Pmullw); V("mullo_epi32", Pmulld); V("mullo_epi64", Vpmullq); V("mulhi_epi16", Pmulhw); V("mulhi_epu16", Pmulhuw);
        V("mulhrs_epi16", Pmulhrsw); V("mul_epu32", Pmuludq); V("mul_epi32", Pmuldq);
        V("madd_epi16", Pmaddwd); V("maddubs_epi16", Pmaddubsw); V("sad_epu8", Psadbw); V("avg_epu8", Pavgb); V("avg_epu16", Pavgw);
        Each("min", Pminsb, Pminsw, Pminsd, Vpminsq);
        Each("max", Pmaxsb, Pmaxsw, Pmaxsd, Vpmaxsq);
        V("min_epu8", Pminub); V("min_epu16", Pminuw); V("min_epu32", Pminud); V("min_epu64", Vpminuq);
        V("max_epu8", Pmaxub); V("max_epu16", Pmaxuw); V("max_epu32", Pmaxud); V("max_epu64", Vpmaxuq);
        Each("abs", Pabsb, Pabsw, Pabsd, Vpabsq);
        Each("sign", Psignb, Psignw, Psignd, Invalid);
        V("hadd_epi16", Phaddw); V("hadd_epi32", Phaddd); V("hadds_epi16", Phaddsw);
        V("hsub_epi16", Phsubw); V("hsub_epi32", Phsubd); V("hsubs_epi16", Phsubsw);
        foreach (string width in widths)
        {
            V("and_" + width, Pand); V("andnot_" + width, Pandn); V("or_" + width, Por); V("xor_" + width, Pxor);
        }
        V("and_epi32", Pand); V("andnot_epi32", Pandn); V("or_epi32", Por); V("xor_epi32", Pxor);
        V("and_epi64", Vpandq); V("andnot_epi64", Vpandnq); V("or_epi64", Vporq); V("xor_epi64", Vpxorq);
        Each("cmpeq", Pcmpeqb, Pcmpeqw, Pcmpeqd, Pcmpeqq);
        Each("cmpgt", Pcmpgtb, Pcmpgtw, Pcmpgtd, Pcmpgtq);
        V("cmplt_epi8", Pcmpgtb, flags: X86IntrinsicFlags.Swapped); V("cmplt_epi16", Pcmpgtw, flags: X86IntrinsicFlags.Swapped);
        V("cmplt_epi32", Pcmpgtd, flags: X86IntrinsicFlags.Swapped);

        foreach ((string name, X86InstrKind kind) in new[]
        {
            ("slli_epi16", Psllw), ("slli_epi32", Pslld), ("slli_epi64", Psllq), ("srli_epi16", Psrlw), ("srli_epi32", Psrld), ("srli_epi64", Psrlq),
            ("srai_epi16", Psraw), ("srai_epi32", Psrad), ("srai_epi64", Vpsraq),
        })
        {
            V(name, kind, flags: X86IntrinsicFlags.ShiftCount);
        }
        V("sll_epi16", Psllw); V("sll_epi32", Pslld); V("sll_epi64", Psllq); V("srl_epi16", Psrlw); V("srl_epi32", Psrld); V("srl_epi64", Psrlq);
        V("sra_epi16", Psraw); V("sra_epi32", Psrad); V("sra_epi64", Vpsraq);
        V("sllv_epi16", Vpsllvw); V("sllv_epi32", Vpsllvd); V("sllv_epi64", Vpsllvq); V("srlv_epi16", Vpsrlvw); V("srlv_epi32", Vpsrlvd); V("srlv_epi64", Vpsrlvq);
        V("srav_epi16", Vpsravw); V("srav_epi32", Vpsravd); V("srav_epi64", Vpsravq);
        V("rol_epi32", Vprold); V("rol_epi64", Vprolq); V("ror_epi32", Vprord); V("ror_epi64", Vprorq);
        V("rolv_epi32", Vprolvd); V("rolv_epi64", Vprolvq); V("rorv_epi32", Vprorvd); V("rorv_epi64", Vprorvq);
        foreach (string name in new[] { "slli_si128", "bslli_si128", "slli_si256", "bslli_epi128" })
            V(name, Pslldq);
        foreach (string name in new[] { "srli_si128", "bsrli_si128", "srli_si256", "bsrli_epi128" })
            V(name, Psrldq);

        V("shuffle_epi32", Pshufd); V("shufflelo_epi16", Pshuflw); V("shufflehi_epi16", Pshufhw); V("shuffle_epi8", Pshufb);
        V("shuffle_ps", Shufps); V("shuffle_pd", Shufpd);
        Each("unpacklo", Punpcklbw, Punpcklwd, Punpckldq, Punpcklqdq);
        Each("unpackhi", Punpckhbw, Punpckhwd, Punpckhdq, Punpckhqdq);
        V("unpacklo_ps", Unpcklps); V("unpacklo_pd", Unpcklpd); V("unpackhi_ps", Unpckhps); V("unpackhi_pd", Unpckhpd);
        V("movehl_ps", Movhlps); V("movelh_ps", Movlhps); V("moveldup_ps", Movsldup); V("movehdup_ps", Movshdup); V("movedup_pd", Movddup);
        V("alignr_epi8", Palignr); V("alignr_epi32", Valignd); V("alignr_epi64", Valignq);
        V("blend_epi16", Pblendw); V("blend_ps", Blendps); V("blend_pd", Blendpd); V("blend_epi32", Vpblendd);
        foreach ((string name, X86InstrKind kind) in new[]
        {
            ("blend_epi8", Vpblendmb), ("blend_epi16", Vpblendmw), ("blend_epi32", Vpblendmd), ("blend_epi64", Vpblendmq), ("blend_ps", Vblendmps), ("blend_pd", Vblendmpd),
        })
        {
            V("mask:" + name, kind, flags: X86IntrinsicFlags.MaskLeads);
        }
        V("permute_ps", Vpermilps); V("permute_pd", Vpermilpd); V("permutevar_ps", Vpermilps); V("permutevar_pd", Vpermilpd);
        V("permute4x64_epi64", Vpermq); V("permute4x64_pd", Vpermpd);
        V("permutevar8x32_epi32", Vpermd, flags: X86IntrinsicFlags.Swapped); V("permutevar8x32_ps", Vpermps, flags: X86IntrinsicFlags.Swapped);
        V("permute2x128_si256", Vperm2i128); V("permute2f128_ps", Vperm2f128); V("permute2f128_pd", Vperm2f128); V("permute2f128_si256", Vperm2f128);
        Each("permutexvar", Vpermb, Vpermw, Vpermd, Vpermq);
        V("permutexvar_ps", Vpermps); V("permutexvar_pd", Vpermpd); V("permutex_epi64", Vpermq); V("permutex_pd", Vpermpd);
        A("permutex2var_epi8", Vpermt2b, Vpermi2b); A("permutex2var_epi16", Vpermt2w, Vpermi2w); A("permutex2var_epi32", Vpermt2d, Vpermi2d);
        A("permutex2var_epi64", Vpermt2q, Vpermi2q); A("permutex2var_ps", Vpermt2ps, Vpermi2ps); A("permutex2var_pd", Vpermt2pd, Vpermi2pd);
        V("shuffle_i32x4", Vshufi32x4); V("shuffle_i64x2", Vshufi64x2); V("shuffle_f32x4", Vshuff32x4); V("shuffle_f64x2", Vshuff64x2);
        V("insertf128_ps", Vinsertf128); V("insertf128_pd", Vinsertf128); V("insertf128_si256", Vinsertf128); V("inserti128_si256", Vinserti128);
        V("insertf32x4", Vinsertf32x4); V("inserti32x4", Vinserti32x4); V("insertf64x2", Vinsertf64x2); V("inserti64x2", Vinserti64x2);
        V("insertf32x8", Vinsertf32x8); V("inserti32x8", Vinserti32x8); V("insertf64x4", Vinsertf64x4); V("inserti64x4", Vinserti64x4);
        V("extractf128_ps", Vextractf128); V("extractf128_pd", Vextractf128); V("extractf128_si256", Vextractf128); V("extracti128_si256", Vextracti128);
        V("extractf32x4_ps", Vextractf32x4); V("extracti32x4_epi32", Vextracti32x4); V("extractf64x2_pd", Vextractf64x2); V("extracti64x2_epi64", Vextracti64x2);
        V("extractf32x8_ps", Vextractf32x8); V("extracti32x8_epi32", Vextracti32x8); V("extractf64x4_pd", Vextractf64x4); V("extracti64x4_epi64", Vextracti64x4);
        V("broadcastb_epi8", Vpbroadcastb); V("broadcastw_epi16", Vpbroadcastw); V("broadcastd_epi32", Vpbroadcastd); V("broadcastq_epi64", Vpbroadcastq);
        V("broadcastss_ps", Vbroadcastss); V("broadcastsd_pd", Vbroadcastsd); V("16:broadcastsd_pd", Movddup);
        V("broadcast_f32x2", Vbroadcastf32x2); V("broadcast_i32x2", Vbroadcasti32x2);
        V("cvtepi8_epi16", Pmovsxbw); V("cvtepi8_epi32", Pmovsxbd); V("cvtepi8_epi64", Pmovsxbq); V("cvtepi16_epi32", Pmovsxwd); V("cvtepi16_epi64", Pmovsxwq);
        V("cvtepi32_epi64", Pmovsxdq); V("cvtepu8_epi16", Pmovzxbw); V("cvtepu8_epi32", Pmovzxbd); V("cvtepu8_epi64", Pmovzxbq); V("cvtepu16_epi32", Pmovzxwd);
        V("cvtepu16_epi64", Pmovzxwq); V("cvtepu32_epi64", Pmovzxdq);
        foreach ((string from, string to, X86InstrKind plain, X86InstrKind signed, X86InstrKind unsigned) in new[]
        {
            ("epi16", "epi8", Vpmovwb, Vpmovswb, Vpmovuswb), ("epi32", "epi8", Vpmovdb, Vpmovsdb, Vpmovusdb), ("epi64", "epi8", Vpmovqb, Vpmovsqb, Vpmovusqb),
            ("epi32", "epi16", Vpmovdw, Vpmovsdw, Vpmovusdw), ("epi64", "epi16", Vpmovqw, Vpmovsqw, Vpmovusqw), ("epi64", "epi32", Vpmovqd, Vpmovsqd, Vpmovusqd),
        })
        {
            V($"cvt{from}_{to}", plain); V($"cvts{from}_{to}", signed); V($"cvtus{from}_{to}", unsigned);
            S($"cvt{from}_storeu_{to}", plain); S($"cvts{from}_storeu_{to}", signed); S($"cvtus{from}_storeu_{to}", unsigned);
        }
        V("packs_epi16", Packsswb); V("packs_epi32", Packssdw); V("packus_epi16", Packuswb); V("packus_epi32", Packusdw);

        foreach ((string op, X86InstrKind single, X86InstrKind dbl) in new[]
        {
            ("add", Addps, Addpd), ("sub", Subps, Subpd), ("mul", Mulps, Mulpd), ("div", Divps, Divpd), ("min", Minps, Minpd), ("max", Maxps, Maxpd),
            ("sqrt", Sqrtps, Sqrtpd), ("and", Andps, Andpd), ("andnot", Andnps, Andnpd), ("or", Orps, Orpd), ("xor", Xorps, Xorpd),
            ("addsub", Addsubps, Addsubpd), ("hadd", Haddps, Haddpd), ("hsub", Hsubps, Hsubpd), ("rcp14", Vrcp14ps, Vrcp14pd), ("rsqrt14", Vrsqrt14ps, Vrsqrt14pd),
            ("getexp", Vgetexpps, Vgetexppd), ("scalef", Vscalefps, Vscalefpd), ("round", Roundps, Roundpd), ("roundscale", Vrndscaleps, Vrndscalepd),
            ("reduce", Vreduceps, Vreducepd), ("range", Vrangeps, Vrangepd), ("mov", Movaps, Movapd), ("compress", Vcompressps, Vcompresspd),
            ("expand", Vexpandps, Vexpandpd), ("permutexvar", Vpermps, Vpermpd),
        })
        {
            table.TryAdd(op + "_ps", new X86Intrinsic(single, X86IntrinsicForm.Vector));
            table.TryAdd(op + "_pd", new X86Intrinsic(dbl, X86IntrinsicForm.Vector));
        }
        V("rcp_ps", Rcpps); V("rsqrt_ps", Rsqrtps); V("dp_ps", Dpps); V("dp_pd", Dppd);
        A("fixupimm_ps", Vfixupimmps); A("fixupimm_pd", Vfixupimmpd); A("fixupimm_ss", Vfixupimmss); A("fixupimm_sd", Vfixupimmsd);
        V("floor_ps", Roundps, 9); V("ceil_ps", Roundps, 10); V("floor_pd", Roundpd, 9); V("ceil_pd", Roundpd, 10);
        V("64:floor_ps", Vrndscaleps, 9); V("64:ceil_ps", Vrndscaleps, 10); V("64:floor_pd", Vrndscalepd, 9); V("64:ceil_pd", Vrndscalepd, 10);
        foreach ((string op, X86InstrKind single, X86InstrKind dbl) in new[]
        {
            ("add", Addss, Addsd), ("sub", Subss, Subsd), ("mul", Mulss, Mulsd), ("div", Divss, Divsd), ("min", Minss, Minsd), ("max", Maxss, Maxsd),
            ("round", Roundss, Roundsd), ("move", Movss, Movsd), ("getexp", Vgetexpss, Vgetexpsd), ("rcp14", Vrcp14ss, Vrcp14sd),
            ("rsqrt14", Vrsqrt14ss, Vrsqrt14sd), ("scalef", Vscalefss, Vscalefsd), ("roundscale", Vrndscaless, Vrndscalesd), ("reduce", Vreducess, Vreducesd),
            ("range", Vrangess, Vrangesd),
        })
        {
            V(op + "_ss", single); V(op + "_sd", dbl);
        }
        V("sqrt_ss", Sqrtss, flags: X86IntrinsicFlags.DuplicateFirst); V("sqrt_sd", Sqrtsd);
        V("rcp_ss", Rcpss, flags: X86IntrinsicFlags.DuplicateFirst); V("rsqrt_ss", Rsqrtss, flags: X86IntrinsicFlags.DuplicateFirst);
        V("floor_ss", Roundss, 9); V("ceil_ss", Roundss, 10); V("floor_sd", Roundsd, 9); V("ceil_sd", Roundsd, 10);
        V("cvtss_sd", Cvtss2sd); V("cvtsd_ss", Cvtsd2ss);
        foreach (string name in new[] { "cvtsi32_ss", "cvt_si2ss", "cvtsi64_ss", "cvti32_ss", "cvti64_ss" })
            V(name, Cvtsi2ss);
        foreach (string name in new[] { "cvtsi32_sd", "cvtsi64_sd", "cvtsi64x_sd", "cvti32_sd", "cvti64_sd" })
            V(name, Cvtsi2sd);
        V("cvtu32_ss", Vcvtusi2ss); V("cvtu64_ss", Vcvtusi2ss); V("cvtu32_sd", Vcvtusi2sd); V("cvtu64_sd", Vcvtusi2sd);

        (string Name, int Predicate)[] predicates =
        [
            ("eq", 0), ("lt", 1), ("le", 2), ("unord", 3), ("neq", 4), ("nlt", 5), ("nle", 6), ("ord", 7),
        ];
        foreach ((string name, int predicate) in predicates)
        {
            V($"cmp{name}_ps", Cmpps, predicate); V($"cmp{name}_pd", Cmppd, predicate);
            V($"cmp{name}_ss", Cmpss, predicate); V($"cmp{name}_sd", Cmpsd, predicate);
            M($"cmp{name}_ps_mask", Cmpps, predicate); M($"cmp{name}_pd_mask", Cmppd, predicate);
        }
        foreach ((string name, int predicate) in new[] { ("gt", 1), ("ge", 2), ("ngt", 5), ("nge", 6) })
        {
            V($"cmp{name}_ps", Cmpps, predicate, flags: X86IntrinsicFlags.Swapped); V($"cmp{name}_pd", Cmppd, predicate, flags: X86IntrinsicFlags.Swapped);
            X($"cmp{name}_ss", X86IntrinsicSequence.CompareScalarReversed, predicate, Cmpss);
            X($"cmp{name}_sd", X86IntrinsicSequence.CompareScalarReversed, predicate, Cmpsd);
        }
        V("cmp_ps", Cmpps); V("cmp_pd", Cmppd); V("cmp_ss", Cmpss); V("cmp_sd", Cmpsd);
        M("cmp_ps_mask", Cmpps); M("cmp_pd_mask", Cmppd);
        foreach ((string element, X86InstrKind signed, X86InstrKind unsigned) in new[]
        {
            ("8", Vpcmpb, Vpcmpub), ("16", Vpcmpw, Vpcmpuw), ("32", Vpcmpd, Vpcmpud), ("64", Vpcmpq, Vpcmpuq),
        })
        {
            foreach ((string name, int predicate) in new[] { ("eq", 0), ("lt", 1), ("le", 2), ("neq", 4), ("ge", 5), ("nlt", 5), ("gt", 6), ("nle", 6) })
            {
                M($"cmp{name}_epi{element}_mask", signed, predicate);
                M($"cmp{name}_epu{element}_mask", unsigned, predicate);
            }
            M($"cmp_epi{element}_mask", signed);
            M($"cmp_epu{element}_mask", unsigned);
        }
        foreach ((string element, X86InstrKind test, X86InstrKind testNot, X86InstrKind toMask, X86InstrKind fromMask) in new[]
        {
            ("8", Vptestmb, Vptestnmb, Vpmovb2m, Vpmovm2b), ("16", Vptestmw, Vptestnmw, Vpmovw2m, Vpmovm2w),
            ("32", Vptestmd, Vptestnmd, Vpmovd2m, Vpmovm2d), ("64", Vptestmq, Vptestnmq, Vpmovq2m, Vpmovm2q),
        })
        {
            M($"test_epi{element}_mask", test); M($"testn_epi{element}_mask", testNot); M($"movepi{element}_mask", toMask);
            V($"movm_epi{element}", fromMask, flags: X86IntrinsicFlags.MaskSource);
        }
        M("fpclass_ps_mask", Vfpclassps); M("fpclass_pd_mask", Vfpclasspd); M("fpclass_ss_mask", Vfpclassss); M("fpclass_sd_mask", Vfpclasssd);

        foreach ((string name, X86InstrKind kind) in new[]
        {
            ("cvtepi32_ps", Cvtdq2ps), ("cvtps_epi32", Cvtps2dq), ("cvttps_epi32", Cvttps2dq), ("cvtepi32_pd", Cvtdq2pd), ("cvtpd_epi32", Cvtpd2dq),
            ("cvttpd_epi32", Cvttpd2dq), ("cvtps_pd", Cvtps2pd), ("cvtpd_ps", Cvtpd2ps), ("cvtepu32_ps", Vcvtudq2ps), ("cvtps_epu32", Vcvtps2udq),
            ("cvttps_epu32", Vcvttps2udq), ("cvtepu32_pd", Vcvtudq2pd), ("cvtpd_epu32", Vcvtpd2udq), ("cvttpd_epu32", Vcvttpd2udq),
            ("cvtepi64_pd", Vcvtqq2pd), ("cvtepu64_pd", Vcvtuqq2pd), ("cvtpd_epi64", Vcvtpd2qq), ("cvttpd_epi64", Vcvttpd2qq), ("cvtpd_epu64", Vcvtpd2uqq),
            ("cvttpd_epu64", Vcvttpd2uqq), ("cvtps_epi64", Vcvtps2qq), ("cvttps_epi64", Vcvttps2qq), ("cvtps_epu64", Vcvtps2uqq), ("cvttps_epu64", Vcvttps2uqq),
            ("cvtepi64_ps", Vcvtqq2ps), ("cvtepu64_ps", Vcvtuqq2ps),
        })
        {
            V(name, kind);
        }
        foreach ((string name, X86InstrKind kind) in new[]
        {
            ("cvtss_si32", Cvtss2si), ("cvt_ss2si", Cvtss2si), ("cvtss_si64", Cvtss2si), ("cvtss_i32", Cvtss2si), ("cvtss_i64", Cvtss2si),
            ("cvttss_si32", Cvttss2si), ("cvtt_ss2si", Cvttss2si), ("cvttss_si64", Cvttss2si), ("cvttss_i32", Cvttss2si), ("cvttss_i64", Cvttss2si),
            ("cvtsd_si32", Cvtsd2si), ("cvtsd_si64", Cvtsd2si), ("cvtsd_si64x", Cvtsd2si), ("cvtsd_i32", Cvtsd2si), ("cvtsd_i64", Cvtsd2si),
            ("cvttsd_si32", Cvttsd2si), ("cvttsd_si64", Cvttsd2si), ("cvttsd_si64x", Cvttsd2si), ("cvttsd_i32", Cvttsd2si), ("cvttsd_i64", Cvttsd2si),
            ("cvtss_u32", Vcvtss2usi), ("cvtss_u64", Vcvtss2usi), ("cvttss_u32", Vcvttss2usi), ("cvttss_u64", Vcvttss2usi),
            ("cvtsd_u32", Vcvtsd2usi), ("cvtsd_u64", Vcvtsd2usi), ("cvttsd_u32", Vcvttsd2usi), ("cvttsd_u64", Vcvttsd2usi),
            ("movemask_epi8", Pmovmskb), ("movemask_ps", Movmskps), ("movemask_pd", Movmskpd),
            ("extract_epi8", Pextrb), ("extract_epi16", Pextrw), ("extract_epi32", Pextrd), ("extract_epi64", Pextrq), ("extract_ps", Extractps),
            ("cvtsi128_si32", Movd), ("cvtsi128_si64", Movq), ("cvtsi128_si64x", Movq),
        })
        {
            G(name, kind);
        }
        V("cvtsi32_si128", Movd); V("cvtsi64_si128", Movq); V("cvtsi64x_si128", Movq);
        V("insert_epi8", Pinsrb); V("insert_epi16", Pinsrw); V("insert_epi32", Pinsrd); V("insert_epi64", Pinsrq); V("insert_ps", Insertps);

        V("aesenc_si128", Aesenc); V("aesenclast_si128", Aesenclast); V("aesdec_si128", Aesdec); V("aesdeclast_si128", Aesdeclast);
        V("aesimc_si128", Aesimc); V("aeskeygenassist_si128", Aeskeygenassist); V("clmulepi64_si128", Pclmulqdq); V("clmulepi64_epi128", Pclmulqdq);
        V("gf2p8mul_epi8", Gf2p8mulb); V("gf2p8affine_epi64_epi8", Gf2p8affineqb); V("gf2p8affineinv_epi64_epi8", Gf2p8affineinvqb);
        V("dbsad_epu8", Vdbpsadbw); V("mpsadbw_epu8", Mpsadbw); V("minpos_epu16", Phminposuw); V("multishift_epi64_epi8", Vpmultishiftqb);
        V("conflict_epi32", Vpconflictd); V("conflict_epi64", Vpconflictq); V("lzcnt_epi32", Vplzcntd); V("lzcnt_epi64", Vplzcntq);
        A("ternarylogic_epi32", Vpternlogd); A("ternarylogic_epi64", Vpternlogq);
        Each("compress", Vpcompressb, Vpcompressw, Vpcompressd, Vpcompressq);
        Each("expand", Vpexpandb, Vpexpandw, Vpexpandd, Vpexpandq);
        Each("mov", Vmovdqu8, Vmovdqu16, Vmovdqa32, Vmovdqa64);
        foreach ((string op, X86InstrKind kind) in new[] { ("fmadd", Vfmadd213ps), ("fmsub", Vfmsub213ps), ("fnmadd", Vfnmadd213ps), ("fnmsub", Vfnmsub213ps), ("fmaddsub", Vfmaddsub213ps), ("fmsubadd", Vfmsubadd213ps) })
        {
            string root = kind.ToString()[..^5];
            foreach (string suffix in op is "fmaddsub" or "fmsubadd" ? new[] { "ps", "pd" } : new[] { "ps", "pd", "ss", "sd" })
                A($"{op}_{suffix}", Enum.Parse<X86InstrKind>(root + "213" + suffix), Enum.Parse<X86InstrKind>(root + "231" + suffix));
        }

        foreach ((string name, X86InstrKind kind, int memory) in new[]
        {
            ("load_si128", Movdqu, 0), ("loadu_si128", Movdqu, 0), ("load_si256", Movdqu, 0), ("loadu_si256", Movdqu, 0), ("load_si512", Vmovdqu64, 0),
            ("loadu_si512", Vmovdqu64, 0), ("load_epi32", Vmovdqu32, 0), ("loadu_epi32", Vmovdqu32, 0), ("load_epi64", Vmovdqu64, 0), ("loadu_epi64", Vmovdqu64, 0),
            ("loadu_epi8", Vmovdqu8, 0), ("loadu_epi16", Vmovdqu16, 0), ("load_ps", Movups, 0), ("loadu_ps", Movups, 0), ("load_pd", Movupd, 0), ("loadu_pd", Movupd, 0),
            ("lddqu_si128", Lddqu, 0), ("lddqu_si256", Lddqu, 0), ("stream_load_si128", Movntdqa, 0), ("stream_load_si256", Movntdqa, 0), ("stream_load_si512", Movntdqa, 0),
            ("load_ss", Movss, 4), ("load_sd", Movsd, 8), ("loadl_epi64", Movq, 8), ("loadu_si64", Movq, 8), ("loadu_si32", Movd, 4), ("loaddup_pd", Movddup, 8), ("broadcast_ss", Vbroadcastss, 4), ("broadcast_sd", Vbroadcastsd, 8), ("broadcast_ps", Vbroadcastf128, 16),
            ("broadcast_pd", Vbroadcastf128, 16), ("loadh_pd", Movhpd, 8), ("loadl_pd", Movlpd, 8),
            ("expandloadu_epi8", Vpexpandb, 0), ("expandloadu_epi16", Vpexpandw, 0), ("expandloadu_epi32", Vpexpandd, 0), ("expandloadu_epi64", Vpexpandq, 0),
            ("expandloadu_ps", Vexpandps, 0), ("expandloadu_pd", Vexpandpd, 0),
        })
        {
            V(name, kind, memory: memory);
        }
        V("maskload_ps", Vmaskmovps, flags: X86IntrinsicFlags.Swapped); V("maskload_pd", Vmaskmovpd, flags: X86IntrinsicFlags.Swapped);
        V("maskload_epi32", Vpmaskmovd, flags: X86IntrinsicFlags.Swapped); V("maskload_epi64", Vpmaskmovq, flags: X86IntrinsicFlags.Swapped);
        foreach ((string name, X86InstrKind kind, int memory) in new[]
        {
            ("store_si128", Movdqu, 0), ("storeu_si128", Movdqu, 0), ("store_si256", Movdqu, 0), ("storeu_si256", Movdqu, 0), ("store_si512", Vmovdqu64, 0),
            ("storeu_si512", Vmovdqu64, 0), ("store_epi32", Vmovdqu32, 0), ("storeu_epi32", Vmovdqu32, 0), ("store_epi64", Vmovdqu64, 0), ("storeu_epi64", Vmovdqu64, 0),
            ("storeu_epi8", Vmovdqu8, 0), ("storeu_epi16", Vmovdqu16, 0), ("store_ps", Movups, 0), ("storeu_ps", Movups, 0), ("store_pd", Movupd, 0),
            ("storeu_pd", Movupd, 0), ("stream_si128", Movntdq, 0), ("stream_si256", Movntdq, 0), ("stream_si512", Movntdq, 0), ("stream_ps", Movntps, 0),
            ("stream_pd", Movntpd, 0), ("stream_si32", Movnti, 4), ("stream_si64", Movnti, 8), ("store_ss", Movss, 4), ("store_sd", Movsd, 8),
            ("storel_epi64", Movq, 8), ("storeu_si64", Movq, 8), ("storeu_si32", Movd, 4), ("storeh_pd", Movhpd, 8), ("storel_pd", Movlpd, 8),
            ("maskstore_ps", Vmaskmovps, 0), ("maskstore_pd", Vmaskmovpd, 0), ("maskstore_epi32", Vpmaskmovd, 0), ("maskstore_epi64", Vpmaskmovq, 0),
            ("compressstoreu_epi8", Vpcompressb, 0), ("compressstoreu_epi16", Vpcompressw, 0), ("compressstoreu_epi32", Vpcompressd, 0),
            ("compressstoreu_epi64", Vpcompressq, 0), ("compressstoreu_ps", Vcompressps, 0), ("compressstoreu_pd", Vcompresspd, 0),
        })
        {
            S(name, kind, memory);
        }

        foreach (string suffix in new[] { "si128", "si256", "si512", "ps", "pd", "ph", "epi32" })
        {
            X("setzero_" + suffix, X86IntrinsicSequence.SetZero);
            X("undefined_" + suffix, X86IntrinsicSequence.SetZero);
        }
        X("setzero", X86IntrinsicSequence.SetZero);
        foreach ((string suffix, int element) in new[] { ("epi8", 1), ("epi16", 2), ("epi32", 4), ("epi64x", 8), ("epi64", 8), ("ps", 4 | SetFloat), ("pd", 8 | SetFloat) })
        {
            X("set1_" + suffix, X86IntrinsicSequence.Set1, element);
            X("set_" + suffix, X86IntrinsicSequence.Set, element);
            X("setr_" + suffix, X86IntrinsicSequence.SetReversed, element);
        }
        X("set_ps1", X86IntrinsicSequence.Set1, 4 | SetFloat); X("set_pd1", X86IntrinsicSequence.Set1, 8 | SetFloat);
        X("set_ss", X86IntrinsicSequence.ScalarValue, -4); X("set_sd", X86IntrinsicSequence.ScalarValue, -8);
        X("set4_epi32", X86IntrinsicSequence.Set, 4 | SetRepeat); X("set4_epi64", X86IntrinsicSequence.Set, 8 | SetRepeat);
        X("set4_ps", X86IntrinsicSequence.Set, 4 | SetFloat | SetRepeat); X("set4_pd", X86IntrinsicSequence.Set, 8 | SetFloat | SetRepeat);
        X("setr4_epi32", X86IntrinsicSequence.SetReversed, 4 | SetRepeat); X("setr4_epi64", X86IntrinsicSequence.SetReversed, 8 | SetRepeat);
        X("setr4_ps", X86IntrinsicSequence.SetReversed, 4 | SetFloat | SetRepeat); X("setr4_pd", X86IntrinsicSequence.SetReversed, 8 | SetFloat | SetRepeat);
        foreach (string pair in new[] { "set_m128", "set_m128d", "set_m128i", "setr_m128", "setr_m128d", "setr_m128i" })
            X(pair, pair.StartsWith("setr", StringComparison.Ordinal) ? X86IntrinsicSequence.SetReversed : X86IntrinsicSequence.Set, SetHalves);
        foreach (string from in new[] { "ps", "pd", "si128", "si256", "si512" })
        {
            foreach (string to in new[] { "ps", "pd", "si128", "si256", "si512" })
            {
                if (from != to)
                    X($"cast{from}_{to}", X86IntrinsicSequence.Cast);
            }
        }
        foreach (string name in new[] { "castps128_ps256", "castps256_ps128", "castpd128_pd256", "castpd256_pd128", "castsi128_si256", "castsi256_si128",
            "castps128_ps512", "castps256_ps512", "castps512_ps128", "castps512_ps256", "castpd128_pd512", "castpd256_pd512", "castpd512_pd128", "castpd512_pd256",
            "castsi128_si512", "castsi256_si512", "castsi512_si128", "castsi512_si256" })
        {
            table.TryAdd(name, new X86Intrinsic(Invalid, X86IntrinsicForm.Sequence, Sequence: X86IntrinsicSequence.Cast));
        }
        foreach (string name in new[] { "zextps128_ps256", "zextpd128_pd256", "zextsi128_si256", "zextps128_ps512", "zextpd128_pd512", "zextsi128_si512",
            "zextps256_ps512", "zextpd256_pd512", "zextsi256_si512" })
        {
            X(name, X86IntrinsicSequence.ZeroExtend);
        }
        X("cvtss_f32", X86IntrinsicSequence.ScalarValue); X("cvtsd_f64", X86IntrinsicSequence.ScalarValue);
        X("cvtsi256_si32", X86IntrinsicSequence.ScalarValue, 4); X("cvtsi512_si32", X86IntrinsicSequence.ScalarValue, 4);
        foreach ((string name, X86IntrinsicSequence sequence, X86InstrKind kind) in new[]
        {
            ("testz_si128", X86IntrinsicSequence.TestZero, Ptest), ("testc_si128", X86IntrinsicSequence.TestCarry, Ptest), ("testnzc_si128", X86IntrinsicSequence.TestMixed, Ptest),
            ("testz_si256", X86IntrinsicSequence.TestZero, Ptest), ("testc_si256", X86IntrinsicSequence.TestCarry, Ptest), ("testnzc_si256", X86IntrinsicSequence.TestMixed, Ptest),
            ("test_all_zeros", X86IntrinsicSequence.TestZero, Ptest), ("test_mix_ones_zeros", X86IntrinsicSequence.TestMixed, Ptest),
            ("test_all_ones", X86IntrinsicSequence.TestAllOnes, Ptest),
            ("testz_ps", X86IntrinsicSequence.TestZero, Vtestps), ("testc_ps", X86IntrinsicSequence.TestCarry, Vtestps), ("testnzc_ps", X86IntrinsicSequence.TestMixed, Vtestps),
            ("testz_pd", X86IntrinsicSequence.TestZero, Vtestpd), ("testc_pd", X86IntrinsicSequence.TestCarry, Vtestpd), ("testnzc_pd", X86IntrinsicSequence.TestMixed, Vtestpd),
        })
        {
            X(name, sequence, kind: kind);
        }
        foreach ((string name, int condition) in new[] { ("eq", 0), ("lt", 1), ("le", 2), ("gt", 3), ("ge", 4), ("neq", 5) })
        {
            X($"comi{name}_ss", X86IntrinsicSequence.CompareFlags, condition, Comiss); X($"comi{name}_sd", X86IntrinsicSequence.CompareFlags, condition, Comisd);
            X($"ucomi{name}_ss", X86IntrinsicSequence.CompareFlags, condition, Ucomiss); X($"ucomi{name}_sd", X86IntrinsicSequence.CompareFlags, condition, Ucomisd);
        }
        foreach ((string name, int element) in new[] { ("epi8", 1), ("epi16", 2), ("epi32", 4), ("epi64", 8) })
        {
            X("32:extract_" + name, X86IntrinsicSequence.ExtractWide, element);
            X("64:extract_" + name, X86IntrinsicSequence.ExtractWide, element);
            X("32:insert_" + name, X86IntrinsicSequence.InsertWide, element);
            X("64:insert_" + name, X86IntrinsicSequence.InsertWide, element);
        }
        X("blendv_epi8", X86IntrinsicSequence.Blendv, 1, Pblendvb); X("blendv_ps", X86IntrinsicSequence.Blendv, 4, Blendvps); X("blendv_pd", X86IntrinsicSequence.Blendv, 8, Blendvpd);
        X("load1_ps", X86IntrinsicSequence.LoadBroadcast, 4); X("load_ps1", X86IntrinsicSequence.LoadBroadcast, 4);
        X("load1_pd", X86IntrinsicSequence.LoadBroadcast, 8); X("load_pd1", X86IntrinsicSequence.LoadBroadcast, 8);
        X("store1_ps", X86IntrinsicSequence.StoreBroadcast, 4); X("store_ps1", X86IntrinsicSequence.StoreBroadcast, 4);
        X("store1_pd", X86IntrinsicSequence.StoreBroadcast, 8); X("store_pd1", X86IntrinsicSequence.StoreBroadcast, 8);
        X("loadr_ps", X86IntrinsicSequence.LoadReversed, 4); X("loadr_pd", X86IntrinsicSequence.LoadReversed, 8);
        X("storer_ps", X86IntrinsicSequence.StoreReversed, 4); X("storer_pd", X86IntrinsicSequence.StoreReversed, 8);
        foreach (string name in new[] { "broadcastsi128_si256", "broadcast_f32x4", "broadcast_i32x4", "broadcast_f64x2", "broadcast_i64x2" })
            X(name, X86IntrinsicSequence.BroadcastLanes, 16);
        foreach (string name in new[] { "broadcast_f32x8", "broadcast_i32x8", "broadcast_f64x4", "broadcast_i64x4" })
            X(name, X86IntrinsicSequence.BroadcastLanes, 32);
        X("loadu_si16", X86IntrinsicSequence.LoadWord); X("storeu_si16", X86IntrinsicSequence.StoreWord);
        foreach ((string op, int code) in new[] { ("add", 0), ("mul", 1), ("min", 2), ("max", 3), ("and", 4), ("or", 5) })
        {
            foreach (string suffix in new[] { "epi32", "epi64", "epu32", "epu64", "ps", "pd" })
            {
                if (op is "and" or "or" && suffix is "ps" or "pd" or "epu32" or "epu64" || op is "add" or "mul" && suffix is "epu32" or "epu64")
                    continue;
                X($"reduce_{op}_{suffix}", X86IntrinsicSequence.Reduce, code);
            }
        }

        foreach ((string op, int code) in new[] { ("and", 0), ("andn", 1), ("or", 2), ("xor", 3), ("xnor", 4), ("not", 5), ("add", 6), ("shiftli", 7), ("shiftri", 8), ("unpackb", 9), ("unpackw", 10), ("unpackd", 11), ("mov", 12) })
        {
            foreach (string mask in new[] { "mask8", "mask16", "mask32", "mask64" })
                X($"_k{op}_{mask}", X86IntrinsicSequence.MaskOperation, code | (int.Parse(mask[4..]) << 8));
        }
        foreach ((string op, int code) in new[] { ("kand", 0), ("kandn", 1), ("kor", 2), ("kxor", 3), ("kxnor", 4), ("knot", 5), ("kmov", 12) })
            X("64:" + op, X86IntrinsicSequence.MaskOperation, code | (16 << 8));
        X("64:kunpackb", X86IntrinsicSequence.MaskOperation, 9 | (16 << 8)); X("64:kunpackw", X86IntrinsicSequence.MaskOperation, 10 | (32 << 8));
        X("64:kunpackd", X86IntrinsicSequence.MaskOperation, 11 | (64 << 8));
        foreach (string test in new[] { "kortestz", "kortestc", "ktestz", "ktestc" })
        {
            foreach (string mask in new[] { "mask8", "mask16", "mask32", "mask64" })
                X($"_{test}_{mask}_u8", X86IntrinsicSequence.MaskTest, (test.EndsWith('z') ? 0 : 1) | (test[1] == 'o' ? 0 : 2));
        }
        foreach (string mask in new[] { "mask8", "mask16", "mask32", "mask64" })
        {
            X($"_kortest_{mask}_u8", X86IntrinsicSequence.MaskTest, 4);
            X($"_ktest_{mask}_u8", X86IntrinsicSequence.MaskTest, 4 | 2);
        }
        X("64:kortestz", X86IntrinsicSequence.MaskTest, 0); X("64:kortestc", X86IntrinsicSequence.MaskTest, 1);
        foreach (string name in new[] { "_cvtmask8_u32", "_cvtmask16_u32", "_cvtmask32_u32", "_cvtmask64_u64", "_cvtu32_mask8", "_cvtu32_mask16", "_cvtu32_mask32",
            "_cvtu64_mask64", "_load_mask8", "_load_mask16", "_load_mask32", "_load_mask64", "_store_mask8", "_store_mask16", "_store_mask32", "_store_mask64", "64:int2mask", "64:mask2int" })
        {
            X(name, X86IntrinsicSequence.MaskConvert);
        }

        foreach ((string name, X86InstrKind kind) in new[]
        {
            ("_mm_popcnt_u32", Popcnt), ("_mm_popcnt_u64", Popcnt), ("_popcnt32", Popcnt), ("_popcnt64", Popcnt),
            ("_lzcnt_u32", Lzcnt), ("_lzcnt_u64", Lzcnt), ("__lzcnt", Lzcnt), ("__lzcnt16", Lzcnt), ("__lzcnt64", Lzcnt),
            ("_tzcnt_u32", Tzcnt), ("_tzcnt_u64", Tzcnt), ("__tzcnt_u16", Tzcnt), ("_mm_tzcnt_32", Tzcnt), ("_mm_tzcnt_64", Tzcnt),
            ("_andn_u32", Andn), ("_andn_u64", Andn), ("__andn_u32", Andn), ("__andn_u64", Andn), ("_bextr_u32", Bextr), ("_bextr_u64", Bextr),
            ("__bextr_u32", Bextr), ("__bextr_u64", Bextr), ("_blsr_u32", Blsr), ("_blsr_u64", Blsr), ("__blsr_u32", Blsr), ("__blsr_u64", Blsr),
            ("_blsmsk_u32", Blsmsk), ("_blsmsk_u64", Blsmsk), ("__blsmsk_u32", Blsmsk), ("__blsmsk_u64", Blsmsk), ("_blsi_u32", Blsi), ("_blsi_u64", Blsi),
            ("__blsi_u32", Blsi), ("__blsi_u64", Blsi), ("_bzhi_u32", Bzhi), ("_bzhi_u64", Bzhi), ("_pdep_u32", Pdep), ("_pdep_u64", Pdep),
            ("_pext_u32", Pext), ("_pext_u64", Pext), ("_bit_scan_forward", Bsf), ("_bit_scan_reverse", Bsr),
            ("__bsfd", Bsf), ("__bsfq", Bsf), ("__bsrd", Bsr), ("__bsrq", Bsr), ("__popcntd", Popcnt), ("__popcntq", Popcnt),
            ("__tzcnt_u32", Tzcnt), ("__tzcnt_u64", Tzcnt), ("_tzcnt_u16", Tzcnt), ("__lzcnt32", Lzcnt),
            ("__bswapd", Bswap), ("__bswapq", Bswap), ("_bswap", Bswap), ("_bswap64", Bswap),
            ("_mm_crc32_u8", Crc32), ("_mm_crc32_u16", Crc32), ("_mm_crc32_u32", Crc32), ("_mm_crc32_u64", Crc32),
            ("__crc32b", Crc32), ("__crc32w", Crc32), ("__crc32d", Crc32), ("__crc32q", Crc32),
        })
        {
            table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Sequence, Sequence: X86IntrinsicSequence.Integer));
        }
        foreach ((string name, X86InstrKind kind) in new[] { ("_mm_pause", Pause), ("__pause", Pause), ("_mm_sfence", Sfence), ("_mm_lfence", Lfence), ("_mm_mfence", Mfence), ("_mm256_zeroupper", Vzeroupper), ("_mm256_zeroall", Vzeroall), ("_mm_serialize", Serialize) })
            table.Add(name, new X86Intrinsic(kind, X86IntrinsicForm.Sequence, Sequence: X86IntrinsicSequence.Barrier));
        X("prefetch", X86IntrinsicSequence.Prefetch);
        V("move_epi64", Movq); V("mullox_epi64", Vpmullq);

        Each("popcnt", Vpopcntb, Vpopcntw, Vpopcntd, Vpopcntq);
        M("bitshuffle_epi64_mask", Vpshufbitqmb);
        foreach ((string element, X86InstrKind left, X86InstrKind right, X86InstrKind leftVariable, X86InstrKind rightVariable) in new[]
        {
            ("epi16", Vpshldw, Vpshrdw, Vpshldvw, Vpshrdvw), ("epi32", Vpshldd, Vpshrdd, Vpshldvd, Vpshrdvd), ("epi64", Vpshldq, Vpshrdq, Vpshldvq, Vpshrdvq),
        })
        {
            V("shldi_" + element, left); V("shrdi_" + element, right); A("shldv_" + element, leftVariable); A("shrdv_" + element, rightVariable);
        }
        foreach ((string name, X86InstrKind kind) in new[] { ("dpbusd", Vpdpbusd), ("dpbusds", Vpdpbusds), ("dpwssd", Vpdpwssd), ("dpwssds", Vpdpwssds) })
        {
            A(name + "_epi32", kind);
            A(name + "_avx_epi32", kind);
        }
        A("madd52lo_epu64", Vpmadd52luq); A("madd52hi_epu64", Vpmadd52huq);
        V("cvtph_ps", Vcvtph2ps); V("cvtps_ph", Vcvtps2ph); V("cvt_roundps_ph", Vcvtps2ph);
        X("_cvtsh_ss", X86IntrinsicSequence.HalfFloat, 0, Vcvtph2ps); X("_cvtss_sh", X86IntrinsicSequence.HalfFloat, 1, Vcvtps2ph);
        V("aesenc_epi128", Aesenc); V("aesenclast_epi128", Aesenclast); V("aesdec_epi128", Aesdec); V("aesdeclast_epi128", Aesdeclast);
        V("broadcastmb_epi64", Vpbroadcastmb2q, flags: X86IntrinsicFlags.MaskSource); V("broadcastmw_epi32", Vpbroadcastmw2d, flags: X86IntrinsicFlags.MaskSource);
        M("cmp_ss_mask", Cmpss); M("cmp_sd_mask", Cmpsd); M("comi_ss", Cmpss); M("comi_sd", Cmpsd);
        P("getmant_ps", Vgetmantps); P("getmant_pd", Vgetmantpd); P("getmant_ss", Vgetmantss); P("getmant_sd", Vgetmantsd);
        X("abs_ps", X86IntrinsicSequence.AbsoluteFloat, 4); X("abs_pd", X86IntrinsicSequence.AbsoluteFloat, 8);
        V("sha1rnds4_epu32", Sha1rnds4); V("sha1nexte_epu32", Sha1nexte); V("sha1msg1_epu32", Sha1msg1); V("sha1msg2_epu32", Sha1msg2);
        V("sha256msg1_epu32", Sha256msg1); V("sha256msg2_epu32", Sha256msg2); X("sha256rnds2_epu32", X86IntrinsicSequence.ShaRounds, 0, Sha256rnds2);

        foreach ((string index, string data, X86InstrKind gather, X86InstrKind scatter) in new[]
        {
            ("i32", "epi32", Vpgatherdd, Vpscatterdd), ("i32", "epi64", Vpgatherdq, Vpscatterdq), ("i64", "epi32", Vpgatherqd, Vpscatterqd), ("i64", "epi64", Vpgatherqq, Vpscatterqq),
            ("i32", "ps", Vgatherdps, Vscatterdps), ("i32", "pd", Vgatherdpd, Vscatterdpd), ("i64", "ps", Vgatherqps, Vscatterqps), ("i64", "pd", Vgatherqpd, Vscatterqpd),
        })
        {
            int element = data is "epi64" or "pd" ? 8 : 4;
            X($"{index}gather_{data}", X86IntrinsicSequence.Gather, element, gather);
            X($"mmask_{index}gather_{data}", X86IntrinsicSequence.Gather, element, gather);
            X($"{index}scatter_{data}", X86IntrinsicSequence.Scatter, element, scatter);
        }
        foreach (string pair in new[] { "loadu2_m128", "loadu2_m128d", "loadu2_m128i" })
            X(pair, X86IntrinsicSequence.LoadPair);
        foreach (string pair in new[] { "storeu2_m128", "storeu2_m128d", "storeu2_m128i" })
            X(pair, X86IntrinsicSequence.StorePair);
        X("_mm_clflush", X86IntrinsicSequence.Flush, 0, Clflush); X("_mm_clflushopt", X86IntrinsicSequence.Flush, 0, Clflushopt);
        X("_mm_clwb", X86IntrinsicSequence.Flush, 0, Clwb);
        foreach (string width in new[] { "16", "32", "64" })
        {
            X($"_rdrand{width}_step", X86IntrinsicSequence.RandomStep, 0, Rdrand);
            X($"_rdseed{width}_step", X86IntrinsicSequence.RandomStep, 0, Rdseed);
        }
        X("_mm_getcsr", X86IntrinsicSequence.ControlStatus, 0, Stmxcsr); X("_mm_setcsr", X86IntrinsicSequence.ControlStatus, 1, Ldmxcsr);
        X("__rdtsc", X86IntrinsicSequence.TimeStamp, 0, Rdtsc); X("_rdtsc", X86IntrinsicSequence.TimeStamp, 0, Rdtsc);
        X("_mulx_u32", X86IntrinsicSequence.MultiplyExtended, 0, Mulx); X("_mulx_u64", X86IntrinsicSequence.MultiplyExtended, 0, Mulx);
        foreach ((string suffix, int size) in new[] { ("b", 1), ("w", 2), ("d", 4), ("q", 8) })
        {
            X("__rol" + suffix, X86IntrinsicSequence.Rotate, size, Rol);
            X("__ror" + suffix, X86IntrinsicSequence.Rotate, size, Ror);
        }
        foreach ((string name, X86InstrKind kind, int flags) in new[]
        {
            ("cmpistri", Pcmpistri, -1), ("cmpistrm", Pcmpistrm, -1), ("cmpestri", Pcmpestri, -1), ("cmpestrm", Pcmpestrm, -1),
            ("cmpistra", Pcmpistrm, (int)X86Condition.A), ("cmpistrc", Pcmpistrm, (int)X86Condition.B), ("cmpistro", Pcmpistrm, (int)X86Condition.O),
            ("cmpistrs", Pcmpistrm, (int)X86Condition.S), ("cmpistrz", Pcmpistrm, (int)X86Condition.E),
            ("cmpestra", Pcmpestrm, (int)X86Condition.A), ("cmpestrc", Pcmpestrm, (int)X86Condition.B), ("cmpestro", Pcmpestrm, (int)X86Condition.O),
            ("cmpestrs", Pcmpestrm, (int)X86Condition.S), ("cmpestrz", Pcmpestrm, (int)X86Condition.E),
        })
        {
            X(name, X86IntrinsicSequence.StringCompare, flags, kind);
        }
        X("maskmoveu_si128", X86IntrinsicSequence.MaskMove, 0, Maskmovdqu);

        return table.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
