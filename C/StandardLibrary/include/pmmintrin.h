#ifndef __PMMINTRIN_H
#define __PMMINTRIN_H

#include <emmintrin.h>

extern __m128d _mm_addsub_pd(__m128d __X, __m128d __Y);
extern __m128 _mm_addsub_ps(__m128 __X, __m128 __Y);
extern __m128d _mm_hadd_pd(__m128d __X, __m128d __Y);
extern __m128 _mm_hadd_ps(__m128 __X, __m128 __Y);
extern __m128d _mm_hsub_pd(__m128d __X, __m128d __Y);
extern __m128 _mm_hsub_ps(__m128 __X, __m128 __Y);
extern __m128i _mm_lddqu_si128(__m128i const *__P);
extern __m128d _mm_loaddup_pd(double const *__P);
extern __m128d _mm_movedup_pd(__m128d __X);
extern __m128 _mm_movehdup_ps(__m128 __X);
extern __m128 _mm_moveldup_ps(__m128 __X);

#endif
