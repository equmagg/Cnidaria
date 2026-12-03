#ifndef __TMMINTRIN_H
#define __TMMINTRIN_H

#include <pmmintrin.h>

extern __m128i _mm_abs_epi16(__m128i __X);
extern __m128i _mm_abs_epi32(__m128i __X);
extern __m128i _mm_abs_epi8(__m128i __X);
extern __m128i _mm_alignr_epi8(__m128i __X, __m128i __Y, const int __N);
extern __m128i _mm_hadd_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_hadd_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_hadds_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_hsub_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_hsub_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_hsubs_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_maddubs_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_mulhrs_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_shuffle_epi8(__m128i __X, __m128i __Y);
extern __m128i _mm_sign_epi16(__m128i __X, __m128i __Y);
extern __m128i _mm_sign_epi32(__m128i __X, __m128i __Y);
extern __m128i _mm_sign_epi8(__m128i __X, __m128i __Y);

#endif
