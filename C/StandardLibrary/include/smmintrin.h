#ifndef __SMMINTRIN_H
#define __SMMINTRIN_H

#include <tmmintrin.h>

#define _MM_FROUND_TO_NEAREST_INT 0x00
#define _MM_FROUND_TO_NEG_INF 0x01
#define _MM_FROUND_TO_POS_INF 0x02
#define _MM_FROUND_TO_ZERO 0x03
#define _MM_FROUND_CUR_DIRECTION 0x04
#define _MM_FROUND_RAISE_EXC 0x00
#define _MM_FROUND_NO_EXC 0x08
#define _MM_FROUND_NINT (_MM_FROUND_TO_NEAREST_INT | _MM_FROUND_RAISE_EXC)
#define _MM_FROUND_FLOOR (_MM_FROUND_TO_NEG_INF | _MM_FROUND_RAISE_EXC)
#define _MM_FROUND_CEIL (_MM_FROUND_TO_POS_INF | _MM_FROUND_RAISE_EXC)
#define _MM_FROUND_TRUNC (_MM_FROUND_TO_ZERO | _MM_FROUND_RAISE_EXC)
#define _MM_FROUND_RINT (_MM_FROUND_CUR_DIRECTION | _MM_FROUND_RAISE_EXC)
#define _MM_FROUND_NEARBYINT (_MM_FROUND_CUR_DIRECTION | _MM_FROUND_NO_EXC)

extern __m128i _mm_blend_epi16(__m128i __X, __m128i __Y, const int __M);
extern __m128d _mm_blend_pd(__m128d __X, __m128d __Y, const int __M);
extern __m128 _mm_blend_ps(__m128 __X, __m128 __Y, const int __M);
extern __m128i _mm_blendv_epi8(__m128i __X, __m128i __Y, __m128i __M);
extern __m128d _mm_blendv_pd(__m128d __X, __m128d __Y, __m128d __M);
extern __m128 _mm_blendv_ps(__m128 __X, __m128 __Y, __m128 __M);
extern __m128d _mm_ceil_pd(__m128d __V);
extern __m128 _mm_ceil_ps(__m128 __V);
extern __m128d _mm_ceil_sd(__m128d __D, __m128d __V);
extern __m128 _mm_ceil_ss(__m128 __D, __m128 __V);
extern __m128i _mm_cmpeq_epi64(__m128i __X, __m128i __Y);
extern int _mm_cmpestra(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern int _mm_cmpestrc(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern int _mm_cmpestri(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern __m128i _mm_cmpestrm(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern int _mm_cmpestro(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern int _mm_cmpestrs(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern int _mm_cmpestrz(__m128i __X, int __LX, __m128i __Y, int __LY, const int __M);
extern __m128i _mm_cmpgt_epi64(__m128i __X, __m128i __Y);
extern int _mm_cmpistra(__m128i __X, __m128i __Y, const int __M);
extern int _mm_cmpistrc(__m128i __X, __m128i __Y, const int __M);
extern int _mm_cmpistri(__m128i __X, __m128i __Y, const int __M);
extern __m128i _mm_cmpistrm(__m128i __X, __m128i __Y, const int __M);
extern int _mm_cmpistro(__m128i __X, __m128i __Y, const int __M);
extern int _mm_cmpistrs(__m128i __X, __m128i __Y, const int __M);
extern int _mm_cmpistrz(__m128i __X, __m128i __Y, const int __M);
extern unsigned int _mm_crc32_u16(unsigned int __C, unsigned short __V);
extern unsigned int _mm_crc32_u32(unsigned int __C, unsigned int __V);
extern unsigned long long _mm_crc32_u64(unsigned long long __C, unsigned long long __V);
extern unsigned int _mm_crc32_u8(unsigned int __C, unsigned char __V);
extern __m128i _mm_cvtepi16_epi32(__m128i __X);
extern __m128i _mm_cvtepi16_epi64(__m128i __X);
extern __m128i _mm_cvtepi32_epi64(__m128i __X);
extern __m128i _mm_cvtepi8_epi16(__m128i __X);
extern __m128i _mm_cvtepi8_epi32(__m128i __X);
extern __m128i _mm_cvtepi8_epi64(__m128i __X);
extern __m128i _mm_cvtepu16_epi32(__m128i __X);
extern __m128i _mm_cvtepu16_epi64(__m128i __X);
extern __m128i _mm_cvtepu32_epi64(__m128i __X);
extern __m128i _mm_cvtepu8_epi16(__m128i __X);
extern __m128i _mm_cvtepu8_epi32(__m128i __X);
extern __m128i _mm_cvtepu8_epi64(__m128i __X);
extern __m128d _mm_dp_pd(__m128d __X, __m128d __Y, const int __M);
extern __m128 _mm_dp_ps(__m128 __X, __m128 __Y, const int __M);
extern int _mm_extract_epi32(__m128i __X, const int __N);
extern long long _mm_extract_epi64(__m128i __X, const int __N);
extern int _mm_extract_epi8(__m128i __X, const int __N);
extern int _mm_extract_ps(__m128 __X, const int __N);
extern __m128d _mm_floor_pd(__m128d __V);
extern __m128 _mm_floor_ps(__m128 __V);
extern __m128d _mm_floor_sd(__m128d __D, __m128d __V);
extern __m128 _mm_floor_ss(__m128 __D, __m128 __V);
extern __m128i _mm_insert_epi32(__m128i __D, int __S, const int __N);
extern __m128i _mm_insert_epi64(__m128i __D, long long __S, const int __N);
extern __m128i _mm_insert_epi8(__m128i __D, int __S, const int __N);
extern __m128 _mm_insert_ps(__m128 __D, __m128 __S, const int __N);
extern __m128i _mm_max_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_max_epi8(__m128i __X, __m128i __Y);
extern __m128i _mm_max_epu16(__m128i __X, __m128i __Y);
extern __m128i _mm_max_epu32(__m128i __X, __m128i __Y);
extern __m128i _mm_min_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_min_epi8(__m128i __X, __m128i __Y);
extern __m128i _mm_min_epu16(__m128i __X, __m128i __Y);
extern __m128i _mm_min_epu32(__m128i __X, __m128i __Y);
extern __m128i _mm_minpos_epu16(__m128i __X);
extern __m128i _mm_mpsadbw_epu8(__m128i __X, __m128i __Y, const int __M);
extern __m128i _mm_mul_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_mullo_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_packus_epi32(__m128i __X, __m128i __Y);
extern __m128d _mm_round_pd(__m128d __V, const int __M);
extern __m128 _mm_round_ps(__m128 __V, const int __M);
extern __m128d _mm_round_sd(__m128d __D, __m128d __V, const int __M);
extern __m128 _mm_round_ss(__m128 __D, __m128 __V, const int __M);
extern __m128i _mm_stream_load_si128(__m128i *__X);
extern int _mm_test_all_ones(__m128i __V);
extern int _mm_test_all_zeros(__m128i __M, __m128i __V);
extern int _mm_test_mix_ones_zeros(__m128i __M, __m128i __V);
extern int _mm_testc_si128(__m128i __M, __m128i __V);
extern int _mm_testnzc_si128(__m128i __M, __m128i __V);
extern int _mm_testz_si128(__m128i __M, __m128i __V);

#endif
