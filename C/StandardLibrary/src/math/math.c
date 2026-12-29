#include <math.h>
#include <errno.h>
#include <stdint.h>

#define SIGN 0x8000000000000000ULL
#define FRACTION 0x000fffffffffffffULL
#define IMPLICIT 0x0010000000000000ULL
#define INFINITY_BITS 0x7ff0000000000000ULL

typedef union
{
    double value;
    uint64_t bits;
} double_cell;

static uint64_t bits_of(double value)
{
    double_cell cell;
    cell.value = value;
    return cell.bits;
}

static double value_of(uint64_t bits)
{
    double_cell cell;
    cell.bits = bits;
    return cell.value;
}

int __fpclassify(double value)
{
    uint64_t bits = bits_of(value) & ~SIGN;
    if (bits >= INFINITY_BITS)
        return bits == INFINITY_BITS ? FP_INFINITE : FP_NAN;
    if (bits < IMPLICIT)
        return bits == 0 ? FP_ZERO : FP_SUBNORMAL;
    return FP_NORMAL;
}

int __fpclassifyf(float value)
{
    if (value != value)
        return FP_NAN;
    double magnitude = fabs(value);
    if (magnitude > 3.4028234663852886e38)
        return FP_INFINITE;
    if (magnitude < 1.1754943508222875e-38)
        return magnitude == 0 ? FP_ZERO : FP_SUBNORMAL;
    return FP_NORMAL;
}

int __signbit(double value)
{
    return (int)(bits_of(value) >> 63);
}

double fabs(double value)
{
    return value_of(bits_of(value) & ~SIGN);
}

double copysign(double value, double sign)
{
    return value_of((bits_of(value) & ~SIGN) | (bits_of(sign) & SIGN));
}

double nan(const char* tag)
{
    return value_of(INFINITY_BITS | (IMPLICIT >> 1));
}

double trunc(double value)
{
    uint64_t bits = bits_of(value);
    int exponent = (int)((bits >> 52) & 2047) - 1023;
    if (exponent < 0)
        return value_of(bits & SIGN);
    if (exponent >= 52)
        return value;
    return value_of(bits & ~((1ULL << (52 - exponent)) - 1));
}

double floor(double value)
{
    double integral = trunc(value);
    return integral > value ? integral - 1 : integral;
}

double ceil(double value)
{
    double integral = trunc(value);
    return integral < value ? integral + 1 : integral;
}

double round(double value)
{
    double integral = trunc(value);
    if (fabs(value - integral) >= 0.5)
        integral += copysign(1, value);
    return integral;
}

double modf(double value, double* integral)
{
    *integral = trunc(value);
    if (isinf(value))
        return copysign(0, value);
    return copysign(value - *integral, value);
}

double frexp(double value, int* exponent)
{
    uint64_t bits = bits_of(value);
    int biased = (int)((bits >> 52) & 2047);
    *exponent = 0;
    if (biased == 2047 || value == 0)
        return value;
    if (biased == 0)
    {
        value *= 18014398509481984.0;
        bits = bits_of(value);
        biased = (int)((bits >> 52) & 2047);
        *exponent = -54;
    }
    *exponent += biased - 1022;
    return value_of((bits & (SIGN | FRACTION)) | (1022ULL << 52));
}

double scalbn(double value, int exponent)
{
    if (value == 0 || !isfinite(value))
        return value;
    if (exponent > 1023)
    {
        value *= 8.9884656743115795e307;
        exponent -= 1023;
        if (exponent > 1023)
        {
            value *= 8.9884656743115795e307;
            exponent -= 1023;
            if (exponent > 1023)
                exponent = 1023;
        }
    }
    else if (exponent < -1022)
    {
        // Scale by 2^-969 first so only the last multiplication can round a subnormal
        value *= 2.0041683600089728e-292;
        exponent += 969;
        if (exponent < -1022)
        {
            value *= 2.0041683600089728e-292;
            exponent += 969;
            if (exponent < -1022)
                exponent = -1022;
        }
    }
    double result = value * value_of((uint64_t)(1023 + exponent) << 52);
    if (isinf(result) || fabs(result) < 2.2250738585072014e-308)
        errno = ERANGE;
    return result;
}

double ldexp(double value, int exponent)
{
    return scalbn(value, exponent);
}

static uint64_t significand(uint64_t bits, int* exponent)
{
    *exponent = (int)(bits >> 52);
    if (*exponent != 0)
        return (bits & FRACTION) | IMPLICIT;
    *exponent = 1;
    while ((bits & IMPLICIT) == 0)
    {
        bits <<= 1;
        --*exponent;
    }
    return bits;
}

double fmod(double left, double right)
{
    uint64_t a = bits_of(left) & ~SIGN;
    uint64_t b = bits_of(right) & ~SIGN;
    if (a > INFINITY_BITS || b > INFINITY_BITS)
        return left + right;
    if (a == INFINITY_BITS || b == 0)
    {
        errno = EDOM;
        return nan("");
    }
    if (a < b)
        return left;
    if (a == b)
        return copysign(0, left);
    int ae;
    int be;
    a = significand(a, &ae);
    b = significand(b, &be);

    // Divide the significands exactly without forming an overflowing floating quotient
    while (ae > be)
    {
        if (a >= b)
            a -= b;
        if (a == 0)
            return copysign(0, left);
        a <<= 1;
        --ae;
    }
    if (a >= b)
        a -= b;
    if (a == 0)
        return copysign(0, left);
    while (a < IMPLICIT)
    {
        a <<= 1;
        --ae;
    }
    if (ae > 0)
        a = (a & FRACTION) | ((uint64_t)ae << 52);
    else
        a >>= 1 - ae;
    return value_of(a | (bits_of(left) & SIGN));
}

double remainder(double left, double right)
{
    double magnitude = fabs(right);
    double result;
    if (magnitude <= 8.9884656743115785e307)
        result = fmod(left, magnitude * 2);
    else
        result = isfinite(left) && isfinite(magnitude) ? left : fmod(left, magnitude);
    if (!isfinite(result) || !isfinite(magnitude))
        return result;
    double reduced = fabs(result);
    // Compare 2*r to y by subtraction to avoid overflow and subnormal rounding
    if (reduced > magnitude - reduced)
    {
        reduced -= magnitude;
        if (reduced >= magnitude - reduced)
            reduced -= magnitude;
    }
    return signbit(left) ? -reduced : reduced;
}

double fmin(double left, double right)
{
    if (isnan(left))
        return right;
    if (isnan(right))
        return left;
    if (left == right)
        return signbit(left) ? left : right;
    return left < right ? left : right;
}

double fmax(double left, double right)
{
    if (isnan(left))
        return right;
    if (isnan(right))
        return left;
    if (left == right)
        return signbit(left) ? right : left;
    return left > right ? left : right;
}

double fdim(double left, double right)
{
    if (isnan(left) || isnan(right))
        return left + right;
    if (left <= right)
        return 0;
    double result = left - right;
    if (isinf(result) && isfinite(left) && isfinite(right))
        errno = ERANGE;
    return result;
}

double sqrt(double value)
{
    uint64_t bits = bits_of(value);
    if (isnan(value) || value == 0)
        return value;
    if (signbit(value))
    {
        errno = EDOM;
        return nan("");
    }
    if (isinf(value))
        return value;
    int exponent;
    uint64_t mantissa = significand(bits, &exponent);
    exponent -= 1023;
    if (exponent % 2 != 0)
    {
        mantissa <<= 1;
        --exponent;
    }

    // Extract 54 root bits from the 108-bit radicand, retaining a rounding bit and remainder
    uint64_t high = mantissa >> 10;
    uint64_t low = mantissa << 54;
    uint64_t root = 0;
    uint64_t rest = 0;
    int i;
    for (i = 0; i < 54; ++i)
    {
        rest = (rest << 2) | (high >> 42);
        high = ((high << 2) | (low >> 62)) & 0x00000fffffffffffULL;
        low <<= 2;
        uint64_t trial = (root << 2) | 1;
        root <<= 1;
        if (rest >= trial)
        {
            rest -= trial;
            ++root;
        }
    }
    uint64_t rounded = (root >> 1) + ((root & 1) && (rest != 0 || (root & 2)));
    exponent = exponent / 2 + 1023;
    if (rounded == (IMPLICIT << 1))
    {
        rounded >>= 1;
        ++exponent;
    }
    return value_of(((uint64_t)exponent << 52) | (rounded & FRACTION));
}

float fabsf(float value) { return (float)fabs(value); }
long double fabsl(long double value) { return fabs(value); }
#if defined(__FMA__) || defined(__ARM_FEATURE_FMA) || defined(__riscv_flen) && __riscv_flen >= 64
// The call is one instruction on these targets
double fma(double left, double right, double addend) { return fma(left, right, addend); }
#else
typedef struct
{
    uint64_t high;
    uint64_t low;
} wide;

static wide shift_left(wide value, int count)
{
    if (count >= 64)
        return (wide){ value.low << (count - 64), 0 };
    if (count == 0)
        return value;
    return (wide){ value.high << count | value.low >> (64 - count), value.low << count };
}

// The lowest bit of the result tells whether any bit below it was set
static wide shift_right(wide value, int count)
{
    if (count == 0)
        return value;
    if (count >= 128)
        return (wide){ 0, (value.high | value.low) != 0 };
    wide lost = shift_left(value, 128 - count);
    wide result = count >= 64 ? (wide){ 0, count == 64 ? value.high : value.high >> (count - 64) }
                              : (wide){ value.high >> count, value.high << (64 - count) | value.low >> count };
    result.low |= (lost.high | lost.low) != 0;
    return result;
}

static wide multiply(uint64_t left, uint64_t right)
{
    uint64_t low = (left & 0xffffffff) * (right & 0xffffffff);
    uint64_t first = (left >> 32) * (right & 0xffffffff) + (low >> 32);
    uint64_t second = (left & 0xffffffff) * (right >> 32) + (first & 0xffffffff);
    return (wide){ (left >> 32) * (right >> 32) + (first >> 32) + (second >> 32), second << 32 | (low & 0xffffffff) };
}

double fma(double left, double right, double addend)
{
    if (!isfinite(left) || !isfinite(right) || left == 0 || right == 0)
        return left * right + addend;
    if (addend == 0)
        return left * right;
    if (!isfinite(addend))
        return addend;

    uint64_t sign = (bits_of(left) ^ bits_of(right)) & SIGN;
    uint64_t addend_sign = bits_of(addend) & SIGN;
    int exponent, right_exponent, addend_exponent;
    uint64_t factor = significand(bits_of(left) & ~SIGN, &exponent);
    wide sum = multiply(factor, significand(bits_of(right) & ~SIGN, &right_exponent));
    wide other = { significand(bits_of(addend) & ~SIGN, &addend_exponent), 0 };

    // Both leave the top bit free for a carry, and enough zeros below that losing bits means a distance the difference cannot cancel
    sum = shift_left(sum, 20);
    exponent += right_exponent - 2 * 1075 - 20;
    other = shift_left(other, 9);
    addend_exponent -= 1075 + 73;
    if (exponent < addend_exponent)
    {
        sum = shift_right(sum, addend_exponent - exponent);
        exponent = addend_exponent;
    }
    else
        other = shift_right(other, exponent - addend_exponent);

    if (sign == addend_sign)
    {
        sum.low += other.low;
        sum.high += other.high + (sum.low < other.low);
    }
    else
    {
        if (sum.high < other.high || sum.high == other.high && sum.low < other.low)
        {
            wide larger = other;
            other = sum;
            sum = larger;
            sign = addend_sign;
        }
        sum.high -= other.high + (sum.low < other.low);
        sum.low -= other.low;
        if ((sum.high | sum.low) == 0)
            return 0;
    }

    while (sum.high >> 63 == 0)
    {
        int count = sum.high == 0 ? 64 : 1;
        sum = shift_left(sum, count);
        exponent -= count;
    }

    // The value lies between 2 to the power of this exponent and twice that
    exponent += 127;
    if (exponent > 1023)
        return value_of(sign | INFINITY_BITS);
    int dropped = exponent >= -1022 ? 75 : -947 - exponent;
    wide rounded = shift_right(sum, dropped - 2);
    uint64_t bits = rounded.low >> 2;
    bits += (rounded.low & 3) + (bits & 1) > 2;
    if (exponent >= -1022)
        bits += (uint64_t)(exponent + 1022) << 52;
    return value_of(sign | bits);
}
#endif

#if defined(__FMA__) || defined(__ARM_FEATURE_FMA) || defined(__riscv_flen)
float fmaf(float left, float right, float addend) { return fmaf(left, right, addend); }
#else
float fmaf(float left, float right, float addend)
{
    // The product is exact, and a sum rounded to odd does not change what the second rounding gives
    double product = (double)left * right;
    double sum = product + addend;
    if (!isfinite(sum) || (bits_of(sum) & 1) != 0)
        return (float)sum;
    double part = sum - product;
    double error = (product - (sum - part)) + (addend - part);
    if (error != 0)
        sum = value_of(bits_of(sum) + ((error > 0) == (sum > 0) ? 1 : -1));
    return (float)sum;
}
#endif
long double fmal(long double left, long double right, long double addend) { return fma(left, right, addend); }

float ceilf(float value) { return (float)ceil(value); }
long double ceill(long double value) { return ceil(value); }
float floorf(float value) { return (float)floor(value); }
long double floorl(long double value) { return floor(value); }
float truncf(float value) { return (float)trunc(value); }
long double truncl(long double value) { return trunc(value); }
float roundf(float value) { return (float)round(value); }
long double roundl(long double value) { return round(value); }
float sqrtf(float value) { return (float)sqrt(value); }
long double sqrtl(long double value) { return sqrt(value); }
float copysignf(float left, float right) { return (float)copysign(left, right); }
long double copysignl(long double left, long double right) { return copysign(left, right); }
float fmodf(float left, float right) { return (float)fmod(left, right); }
long double fmodl(long double left, long double right) { return fmod(left, right); }
float remainderf(float left, float right) { return (float)remainder(left, right); }
long double remainderl(long double left, long double right) { return remainder(left, right); }
float fminf(float left, float right) { return (float)fmin(left, right); }
long double fminl(long double left, long double right) { return fmin(left, right); }
float fmaxf(float left, float right) { return (float)fmax(left, right); }
long double fmaxl(long double left, long double right) { return fmax(left, right); }
float fdimf(float left, float right)
{
    float result = (float)fdim(left, right);
    if (isinf(result) && isfinite(left) && isfinite(right))
        errno = ERANGE;
    return result;
}
long double fdiml(long double left, long double right) { return fdim(left, right); }

float frexpf(float value, int* exponent) { return (float)frexp(value, exponent); }
long double frexpl(long double value, int* exponent) { return frexp(value, exponent); }
long double scalbnl(long double value, int exponent) { return scalbn(value, exponent); }
float ldexpf(float value, int exponent) { return scalbnf(value, exponent); }
long double ldexpl(long double value, int exponent) { return scalbn(value, exponent); }
float nanf(const char* tag) { return (float)nan(tag); }
long double nanl(const char* tag) { return nan(tag); }

float scalbnf(float value, int exponent)
{
    float result = (float)scalbn(value, exponent);
    if (isfinite(value) && value != 0 && (isinf(result) || fabs(result) < 1.1754943508222875e-38))
        errno = ERANGE;
    return result;
}

float modff(float value, float* integral)
{
    double whole;
    float result = (float)modf(value, &whole);
    *integral = (float)whole;
    return result;
}

long double modfl(long double value, long double* integral)
{
    double whole;
    long double result = modf(value, &whole);
    *integral = whole;
    return result;
}
