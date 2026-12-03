#ifndef __XMMINTRIN_H
#define __XMMINTRIN_H

typedef float __m128 __attribute__((__vector_size__(16)));
typedef float __m128_u __attribute__((__vector_size__(16)));
typedef float __v4sf __attribute__((__vector_size__(16)));

#define _MM_SHUFFLE(z, y, x, w) (((z) << 6) | ((y) << 4) | ((x) << 2) | (w))
#define _MM_HINT_ET0 7
#define _MM_HINT_ET1 6
#define _MM_HINT_T0 3
#define _MM_HINT_T1 2
#define _MM_HINT_T2 1
#define _MM_HINT_NTA 0
#define _MM_EXCEPT_MASK 0x003f
#define _MM_EXCEPT_INVALID 0x0001
#define _MM_EXCEPT_DENORM 0x0002
#define _MM_EXCEPT_DIV_ZERO 0x0004
#define _MM_EXCEPT_OVERFLOW 0x0008
#define _MM_EXCEPT_UNDERFLOW 0x0010
#define _MM_EXCEPT_INEXACT 0x0020
#define _MM_MASK_MASK 0x1f80
#define _MM_MASK_INVALID 0x0080
#define _MM_MASK_DENORM 0x0100
#define _MM_MASK_DIV_ZERO 0x0200
#define _MM_MASK_OVERFLOW 0x0400
#define _MM_MASK_UNDERFLOW 0x0800
#define _MM_MASK_INEXACT 0x1000
#define _MM_ROUND_MASK 0x6000
#define _MM_ROUND_NEAREST 0x0000
#define _MM_ROUND_DOWN 0x2000
#define _MM_ROUND_UP 0x4000
#define _MM_ROUND_TOWARD_ZERO 0x6000
#define _MM_FLUSH_ZERO_MASK 0x8000
#define _MM_FLUSH_ZERO_ON 0x8000
#define _MM_FLUSH_ZERO_OFF 0x0000

#define _MM_TRANSPOSE4_PS(row0, row1, row2, row3) \
    do { \
        __m128 __t0 = _mm_unpacklo_ps((row0), (row1)); \
        __m128 __t1 = _mm_unpacklo_ps((row2), (row3)); \
        __m128 __t2 = _mm_unpackhi_ps((row0), (row1)); \
        __m128 __t3 = _mm_unpackhi_ps((row2), (row3)); \
        (row0) = _mm_movelh_ps(__t0, __t1); \
        (row1) = _mm_movehl_ps(__t1, __t0); \
        (row2) = _mm_movelh_ps(__t2, __t3); \
        (row3) = _mm_movehl_ps(__t3, __t2); \
    } while (0)

extern __m128 _mm_add_ps(__m128 __A, __m128 __B);
extern __m128 _mm_add_ss(__m128 __A, __m128 __B);
extern __m128 _mm_and_ps(__m128 __A, __m128 __B);
extern __m128 _mm_andnot_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpeq_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpeq_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpge_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpge_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpgt_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpgt_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmple_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmple_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmplt_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmplt_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpneq_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpneq_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnge_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnge_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpngt_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpngt_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnle_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnle_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnlt_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpnlt_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpord_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpord_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cmpunord_ps(__m128 __A, __m128 __B);
extern __m128 _mm_cmpunord_ss(__m128 __A, __m128 __B);
extern int _mm_comieq_ss(__m128 __A, __m128 __B);
extern int _mm_comige_ss(__m128 __A, __m128 __B);
extern int _mm_comigt_ss(__m128 __A, __m128 __B);
extern int _mm_comile_ss(__m128 __A, __m128 __B);
extern int _mm_comilt_ss(__m128 __A, __m128 __B);
extern int _mm_comineq_ss(__m128 __A, __m128 __B);
extern __m128 _mm_cvt_si2ss(__m128 __A, int __B);
extern int _mm_cvt_ss2si(__m128 __A);
extern __m128 _mm_cvtsi32_ss(__m128 __A, int __B);
extern __m128 _mm_cvtsi64_ss(__m128 __A, long long __B);
extern float _mm_cvtss_f32(__m128 __A);
extern int _mm_cvtss_si32(__m128 __A);
extern long long _mm_cvtss_si64(__m128 __A);
extern int _mm_cvtt_ss2si(__m128 __A);
extern int _mm_cvttss_si32(__m128 __A);
extern long long _mm_cvttss_si64(__m128 __A);
extern __m128 _mm_div_ps(__m128 __A, __m128 __B);
extern __m128 _mm_div_ss(__m128 __A, __m128 __B);
extern unsigned int _mm_getcsr(void);
extern __m128 _mm_load1_ps(float const *__P);
extern __m128 _mm_load_ps(float const *__P);
extern __m128 _mm_load_ps1(float const *__P);
extern __m128 _mm_load_ss(float const *__P);
extern __m128 _mm_loadr_ps(float const *__P);
extern __m128 _mm_loadu_ps(float const *__P);
extern __m128 _mm_max_ps(__m128 __A, __m128 __B);
extern __m128 _mm_max_ss(__m128 __A, __m128 __B);
extern __m128 _mm_min_ps(__m128 __A, __m128 __B);
extern __m128 _mm_min_ss(__m128 __A, __m128 __B);
extern __m128 _mm_move_ss(__m128 __A, __m128 __B);
extern __m128 _mm_movehl_ps(__m128 __A, __m128 __B);
extern __m128 _mm_movelh_ps(__m128 __A, __m128 __B);
extern int _mm_movemask_ps(__m128 __A);
extern __m128 _mm_mul_ps(__m128 __A, __m128 __B);
extern __m128 _mm_mul_ss(__m128 __A, __m128 __B);
extern __m128 _mm_or_ps(__m128 __A, __m128 __B);
extern void _mm_pause(void);
extern void _mm_prefetch(char const *__P, int __I);
extern __m128 _mm_rcp_ps(__m128 __A);
extern __m128 _mm_rcp_ss(__m128 __A);
extern __m128 _mm_rsqrt_ps(__m128 __A);
extern __m128 _mm_rsqrt_ss(__m128 __A);
extern __m128 _mm_set1_ps(float __F);
extern __m128 _mm_set_ps(const float __Z, const float __Y, const float __X, const float __W);
extern __m128 _mm_set_ps1(float __F);
extern __m128 _mm_set_ss(float __F);
extern void _mm_setcsr(unsigned int __I);
extern __m128 _mm_setr_ps(float __Z, float __Y, float __X, float __W);
extern __m128 _mm_setzero_ps(void);
extern void _mm_sfence(void);
extern __m128 _mm_shuffle_ps(__m128 __A, __m128 __B, int const __mask);
extern __m128 _mm_sqrt_ps(__m128 __A);
extern __m128 _mm_sqrt_ss(__m128 __A);
extern void _mm_store1_ps(float *__P, __m128 __A);
extern void _mm_store_ps(float *__P, __m128 __A);
extern void _mm_store_ps1(float *__P, __m128 __A);
extern void _mm_store_ss(float *__P, __m128 __A);
extern void _mm_storer_ps(float *__P, __m128 __A);
extern void _mm_storeu_ps(float *__P, __m128 __A);
extern void _mm_stream_ps(float *__P, __m128 __A);
extern __m128 _mm_sub_ps(__m128 __A, __m128 __B);
extern __m128 _mm_sub_ss(__m128 __A, __m128 __B);
extern int _mm_ucomieq_ss(__m128 __A, __m128 __B);
extern int _mm_ucomige_ss(__m128 __A, __m128 __B);
extern int _mm_ucomigt_ss(__m128 __A, __m128 __B);
extern int _mm_ucomile_ss(__m128 __A, __m128 __B);
extern int _mm_ucomilt_ss(__m128 __A, __m128 __B);
extern int _mm_ucomineq_ss(__m128 __A, __m128 __B);
extern __m128 _mm_undefined_ps(void);
extern __m128 _mm_unpackhi_ps(__m128 __A, __m128 __B);
extern __m128 _mm_unpacklo_ps(__m128 __A, __m128 __B);
extern __m128 _mm_xor_ps(__m128 __A, __m128 __B);

#endif
