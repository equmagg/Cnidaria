#ifndef __WMMINTRIN_H
#define __WMMINTRIN_H

#include <emmintrin.h>

extern __m128i _mm_aesdec_si128(__m128i __X, __m128i __Y);
extern __m128i _mm_aesdeclast_si128(__m128i __X, __m128i __Y);
extern __m128i _mm_aesenc_si128(__m128i __X, __m128i __Y);
extern __m128i _mm_aesenclast_si128(__m128i __X, __m128i __Y);
extern __m128i _mm_aesimc_si128(__m128i __X);
extern __m128i _mm_aeskeygenassist_si128(__m128i __X, const int __C);
extern __m128i _mm_clmulepi64_si128(__m128i __X, __m128i __Y, const int __I);

#endif
