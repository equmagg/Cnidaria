#ifndef __MATH_H
#define __MATH_H

#if defined(__cplusplus)
extern "C" {
#endif

typedef float float_t;
typedef double double_t;

#define HUGE_VAL (1.0 / 0.0)
#define HUGE_VALF (1.0f / 0.0f)
#define HUGE_VALL (1.0L / 0.0L)
#define INFINITY HUGE_VALF
#define NAN (0.0f / 0.0f)

#define FP_NAN 0
#define FP_INFINITE 1
#define FP_ZERO 2
#define FP_SUBNORMAL 3
#define FP_NORMAL 4

#define MATH_ERRNO 1
#define MATH_ERREXCEPT 2
#define math_errhandling MATH_ERRNO

int __fpclassify(double value);
int __fpclassifyf(float value);
int __signbit(double value);

#if defined(__cplusplus)
#define fpclassify(value) (sizeof(value) == sizeof(float) ? __fpclassifyf(value) : __fpclassify(value))
#else
#define fpclassify(value) _Generic((value), float: __fpclassifyf, default: __fpclassify)(value)
#endif
#define isfinite(value) (fpclassify(value) >= FP_ZERO)
#define isinf(value) (fpclassify(value) == FP_INFINITE)
#define isnan(value) (fpclassify(value) == FP_NAN)
#define isnormal(value) (fpclassify(value) == FP_NORMAL)
#define signbit(value) __signbit(value)

double fabs(double value);
float fabsf(float value);
long double fabsl(long double value);

double ceil(double value);
float ceilf(float value);
long double ceill(long double value);

double floor(double value);
float floorf(float value);
long double floorl(long double value);

double trunc(double value);
float truncf(float value);
long double truncl(long double value);

double round(double value);
float roundf(float value);
long double roundl(long double value);

double sqrt(double value);
float sqrtf(float value);
long double sqrtl(long double value);

double exp(double value);
float expf(float value);
long double expl(long double value);

double exp2(double value);
float exp2f(float value);
long double exp2l(long double value);

double expm1(double value);
float expm1f(float value);
long double expm1l(long double value);

double log(double value);
float logf(float value);
long double logl(long double value);

double log2(double value);
float log2f(float value);
long double log2l(long double value);

double log10(double value);
float log10f(float value);
long double log10l(long double value);

double log1p(double value);
float log1pf(float value);
long double log1pl(long double value);

double copysign(double left, double right);
float copysignf(float left, float right);
long double copysignl(long double left, long double right);

double fmod(double left, double right);
float fmodf(float left, float right);
long double fmodl(long double left, long double right);

double remainder(double left, double right);
float remainderf(float left, float right);
long double remainderl(long double left, long double right);

double fmin(double left, double right);
float fminf(float left, float right);
long double fminl(long double left, long double right);

double fmax(double left, double right);
float fmaxf(float left, float right);
long double fmaxl(long double left, long double right);

double fdim(double left, double right);
float fdimf(float left, float right);
long double fdiml(long double left, long double right);

double fma(double left, double right, double addend);
float fmaf(float left, float right, float addend);
long double fmal(long double left, long double right, long double addend);

double pow(double left, double right);
float powf(float left, float right);
long double powl(long double left, long double right);

double frexp(double value, int* exponent);
double ldexp(double value, int exponent);
double scalbn(double value, int exponent);
double modf(double value, double* integral);
double nan(const char* tag);

float frexpf(float value, int* exponent);
float ldexpf(float value, int exponent);
float scalbnf(float value, int exponent);
float modff(float value, float* integral);
float nanf(const char* tag);

long double frexpl(long double value, int* exponent);
long double ldexpl(long double value, int exponent);
long double scalbnl(long double value, int exponent);
long double modfl(long double value, long double* integral);
long double nanl(const char* tag);

#if defined(__cplusplus)
}
#endif

#endif
