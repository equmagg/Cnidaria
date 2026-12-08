#include <math.h>
#include <errno.h>
#include <stdint.h>

typedef struct
{
    double high;
    double low;
} extended;

static extended sum(double left, double right)
{
    extended result;
    result.high = left + right;
    double recovered = result.high - left;
    result.low = (left - (result.high - recovered)) + (right - recovered);
    return result;
}

static extended add(extended left, extended right)
{
    extended result = sum(left.high, right.high);
    return sum(result.high, result.low + left.low + right.low);
}

static extended negate(extended value)
{
    value.high = -value.high;
    value.low = -value.low;
    return value;
}

static double high_part(double value)
{
    union { double value; uint64_t bits; } cell;
    cell.value = value;
    cell.bits &= ~0x7ffffffULL;
    return cell.value;
}

static extended multiply(extended left, extended right)
{
    double a = high_part(left.high);
    double b = high_part(right.high);
    double al = left.high - a;
    double bl = right.high - b;
    double product = left.high * right.high;
    double error = ((a * b - product) + a * bl + al * b) + al * bl;
    error += left.high * right.low + left.low * right.high;
    return sum(product, error);
}

static extended divide(extended left, extended right)
{
    extended quotient = { left.high / right.high, 0 };
    extended rest = add(left, negate(multiply(right, quotient)));
    return sum(quotient.high, (rest.high + rest.low) / right.high);
}

// The split constant preserves the residual of ln(2) after rounding to binary64
static const extended log_two = { 0.6931471805599453, 2.3190468138462996e-17 };

static extended logarithm(double value)
{
    int exponent;
    double mantissa = frexp(value, &exponent);
    if (mantissa < 0.7071067811865476)
    {
        mantissa *= 2;
        --exponent;
    }
    extended scale = { (double)exponent, 0 };
    if (mantissa == 1)
        return multiply(scale, log_two);
    extended t = divide(sum(mantissa, -1), sum(mantissa, 1));
    extended square = multiply(t, t);
    extended term = t;
    extended result = t;
    int i;
    // |t| <= (sqrt(2)-1)/(sqrt(2)+1), so the omitted terms contribute less than 2^-103
    for (i = 3; i <= 39; i += 2)
    {
        term = multiply(term, square);
        extended divisor = { (double)i, 0 };
        result = add(result, divide(term, divisor));
    }
    extended twice = { 2, 0 };
    return add(multiply(result, twice), multiply(scale, log_two));
}

static double exponential(extended value)
{
    if (value.high > 710)
    {
        errno = ERANGE;
        return HUGE_VAL;
    }
    if (value.high < -746)
    {
        errno = ERANGE;
        return 0;
    }
    int exponent = (int)round(value.high * 1.4426950408889634);
    extended scale = { (double)exponent, 0 };
    extended reduced = add(value, negate(multiply(scale, log_two)));
    if (reduced.high == 0 && reduced.low == 0)
        return scalbn(1, exponent);
    extended term = { 1, 0 };
    extended result = term;
    int i;
    // |r| <= ln(2)/2, with a degree-20 remainder below 2^-96 before scaling
    for (i = 1; i <= 20; ++i)
    {
        extended divisor = { (double)i, 0 };
        term = divide(multiply(term, reduced), divisor);
        result = add(result, term);
    }
    return scalbn(result.high, exponent);
}

double log(double value)
{
    if (isnan(value))
        return value;
    if (value == 0)
    {
        errno = ERANGE;
        return -HUGE_VAL;
    }
    if (value < 0)
    {
        errno = EDOM;
        return nan("");
    }
    if (isinf(value))
        return value;
    return logarithm(value).high;
}

double log2(double value)
{
    if (!(value > 0) || !isfinite(value))
        return log(value);
    return divide(logarithm(value), log_two).high;
}

double log10(double value)
{
    if (!(value > 0) || !isfinite(value))
        return log(value);
    extended log_ten = { 2.302585092994046, -2.1707562233822494e-16 };
    return divide(logarithm(value), log_ten).high;
}

double log1p(double value)
{
    if (isnan(value) || isinf(value))
        return log(1 + value);
    if (value == 0)
        return value;
    extended argument = sum(1, value);
    if (argument.high <= 0)
        return log(argument.high);
    extended correction = { argument.low / argument.high, 0 };
    return add(logarithm(argument.high), correction).high;
}

double exp(double value)
{
    if (isnan(value))
        return value;
    if (isinf(value))
        return value > 0 ? value : 0;
    extended argument = { value, 0 };
    return exponential(argument);
}

double exp2(double value)
{
    if (!isfinite(value))
        return exp(value);
    if (value > 1024 || value < -1075)
    {
        errno = ERANGE;
        return value > 0 ? HUGE_VAL : 0;
    }
    if (value == trunc(value))
        return scalbn(1, (int)value);
    extended argument = { value, 0 };
    return exponential(multiply(argument, log_two));
}

double expm1(double value)
{
    if (value == 0)
        return value;
    if (fabs(value) > 0.5 || !isfinite(value))
        return exp(value) - 1;
    extended argument = { value, 0 };
    extended term = argument;
    extended result = term;
    int i;
    for (i = 2; i <= 24; ++i)
    {
        extended divisor = { (double)i, 0 };
        term = divide(multiply(term, argument), divisor);
        result = add(result, term);
    }
    return result.high;
}

double pow(double value, double exponent)
{
    if (exponent == 0 || value == 1)
        return 1;
    if (isnan(value) || isnan(exponent))
        return value + exponent;
    double magnitude = fabs(value);
    if (isinf(exponent))
    {
        if (magnitude == 1)
            return 1;
        return (magnitude > 1) == (exponent > 0) ? HUGE_VAL : 0;
    }
    int integral = exponent == trunc(exponent);
    int odd = integral && fabs(exponent) < 9007199254740992.0 && ((int64_t)exponent & 1);
    double sign = signbit(value) && odd ? -1 : 1;
    if (value == 0)
    {
        if (exponent < 0)
            errno = ERANGE;
        return copysign(exponent < 0 ? HUGE_VAL : 0, sign);
    }
    if (isinf(value))
        return copysign(exponent > 0 ? HUGE_VAL : 0, sign);
    if (value < 0 && !integral)
    {
        errno = EDOM;
        return nan("");
    }
    if (exponent == 1)
        return value;
    if (exponent == 0.5)
        return sqrt(value);
    if (exponent == 2 || exponent == -1)
    {
        double result = exponent == 2 ? value * value : 1 / value;
        if (isinf(result) || fabs(result) < 2.2250738585072014e-308)
            errno = ERANGE;
        return result;
    }
    extended logarithm_value = logarithm(magnitude);
    double estimate = logarithm_value.high * exponent;
    if (estimate > 710 || estimate < -746)
    {
        errno = ERANGE;
        return copysign(estimate > 0 ? HUGE_VAL : 0, sign);
    }
    extended power = { exponent, 0 };
    return copysign(exponential(multiply(logarithm_value, power)), sign);
}

static float narrow(double value)
{
    float result = (float)value;
    if (isfinite(value) && value != 0 && (isinf(result) || fabs(result) < 1.1754943508222875e-38))
        errno = ERANGE;
    return result;
}

float expf(float value) { return narrow(exp(value)); }
long double expl(long double value) { return exp(value); }
float exp2f(float value) { return narrow(exp2(value)); }
long double exp2l(long double value) { return exp2(value); }
float expm1f(float value) { return narrow(expm1(value)); }
long double expm1l(long double value) { return expm1(value); }
float logf(float value) { return narrow(log(value)); }
long double logl(long double value) { return log(value); }
float log2f(float value) { return narrow(log2(value)); }
long double log2l(long double value) { return log2(value); }
float log10f(float value) { return narrow(log10(value)); }
long double log10l(long double value) { return log10(value); }
float log1pf(float value) { return narrow(log1p(value)); }
long double log1pl(long double value) { return log1p(value); }
float powf(float value, float exponent) { return narrow(pow(value, exponent)); }
long double powl(long double value, long double exponent) { return pow(value, exponent); }
