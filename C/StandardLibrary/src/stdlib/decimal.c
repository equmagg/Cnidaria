#include <errno.h>
#include "decimal-internal.h"

#define __DECIMAL_BASE 1000000000u

static const unsigned int __decimal_powers[9] = { 1, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000 };

static unsigned int __decimal_word(const __decimal* number, int index)
{
    return index >= number->start && index < number->end ? number->words[index] : 0;
}

static void __decimal_shift_left(__decimal* number, int count)
{
    unsigned int carry = 0;
    int index;
    for (index = number->end - 1; index >= number->start; index--)
    {
        unsigned long long value = ((unsigned long long)number->words[index] << count) + carry;
        carry = (unsigned int)(value / __DECIMAL_BASE);
        number->words[index] = (unsigned int)(value - (unsigned long long)carry * __DECIMAL_BASE);
    }
    if (carry != 0)
    {
        number->start = number->start - 1;
        number->words[number->start] = carry;
    }
    while (number->end > number->start && number->words[number->end - 1] == 0)
        number->end = number->end - 1;
}

// The base has nine factors of two, so up to nine bits move into the next word exactly
static void __decimal_shift_right(__decimal* number, int count)
{
    unsigned int carry = 0;
    int index;
    for (index = number->start; index < number->end; index++)
    {
        unsigned int value = number->words[index];
        number->words[index] = (value >> count) + carry;
        carry = (__DECIMAL_BASE >> count) * (value & ((1u << count) - 1));
    }
    if (carry != 0 && number->end < __DECIMAL_WORDS)
    {
        number->words[number->end] = carry;
        number->end = number->end + 1;
    }
    else if (carry != 0)
        number->words[__DECIMAL_WORDS - 1] = number->words[__DECIMAL_WORDS - 1] | 1;
    while (number->start < number->end && number->words[number->start] == 0)
        number->start = number->start + 1;
}

void __decimal_set(__decimal* number, unsigned long long mantissa, int exponent)
{
    number->start = __DECIMAL_POINT - 2;
    number->end = __DECIMAL_POINT;
    number->words[__DECIMAL_POINT - 2] = (unsigned int)(mantissa / __DECIMAL_BASE);
    number->words[__DECIMAL_POINT - 1] = (unsigned int)(mantissa % __DECIMAL_BASE);

    while (exponent > 0)
    {
        int count = exponent < 29 ? exponent : 29;
        __decimal_shift_left(number, count);
        exponent = exponent - count;
    }
    while (exponent < 0 && number->start < number->end)
    {
        int count = exponent > -9 ? -exponent : 9;
        __decimal_shift_right(number, count);
        exponent = exponent + count;
    }
}

// Drops the places under the lowest one, taking the even neighbour when both are as near
void __decimal_round(__decimal* number, int lowest)
{
    int offset;
    int index;
    int next;
    unsigned int unit;
    unsigned int half;
    unsigned int rest;
    unsigned int kept;
    int has_more = 0;

    if (lowest < -(__DECIMAL_WORDS - __DECIMAL_POINT) * 9)
        return;
    offset = __DECIMAL_POINT * 9 - 1 - lowest;
    index = offset / 9;
    if (index >= number->end)
        return;

    unit = __decimal_powers[8 - offset % 9];
    kept = __decimal_word(number, index);
    if (unit == 1)
    {
        rest = __decimal_word(number, index + 1);
        half = __DECIMAL_BASE / 2;
        next = index + 2;
    }
    else
    {
        rest = kept % unit;
        kept = kept - rest;
        half = unit / 2;
        next = index + 1;
    }
    while (next < number->end && has_more == 0)
    {
        has_more = __decimal_word(number, next) != 0;
        next = next + 1;
    }

    if (rest > half || (rest == half && (has_more || ((kept / unit) & 1) != 0)))
        kept = kept + unit;
    if (index < number->start)
        number->start = index;
    number->words[index] = kept;
    number->end = index + 1;
    while (number->words[index] >= __DECIMAL_BASE)
    {
        number->words[index] = number->words[index] - __DECIMAL_BASE;
        index = index - 1;
        if (index < number->start)
        {
            number->start = index;
            number->words[index] = 0;
        }
        number->words[index] = number->words[index] + 1;
    }
}

int __decimal_exponent(const __decimal* number)
{
    int index = number->start;
    int digits = 1;
    while (index < number->end && number->words[index] == 0)
        index = index + 1;
    if (index >= number->end)
        return 0;
    while (digits < 9 && number->words[index] >= __decimal_powers[digits])
        digits = digits + 1;
    return (__DECIMAL_POINT - 1 - index) * 9 + digits - 1;
}

int __decimal_digit(const __decimal* number, int place)
{
    int offset = __DECIMAL_POINT * 9 - 1 - place;
    return offset < 0 ? 0 : (int)(__decimal_word(number, offset / 9) / __decimal_powers[8 - offset % 9] % 10);
}

// Gives the nearest number with the bits of a double or a float, which the integer part and what is left tell once it has more bits than that
double __decimal_parse(const char* digits, int count, int exponent, int precision)
{
    union { double value; unsigned long long bits; } result;
    int lowest = precision == 53 ? -1074 : -149;
    int highest = precision == 53 ? 971 : 104;
    int place = exponent + count - 1;
    int scale = 0;
    int shift;
    int has_more;
    unsigned long long mantissa;
    unsigned long long rest;
    unsigned long long half;
    __decimal number;

    if (place > 309)
    {
        errno = ERANGE;
        result.bits = 0x7ff0000000000000ull;
        return result.value;
    }
    if (place < -330)
    {
        errno = ERANGE;
        return 0.0;
    }

    number.start = (__DECIMAL_POINT * 9 - 1 - place) / 9;
    number.end = number.start;
    while (count > 0)
    {
        int offset = __DECIMAL_POINT * 9 - 1 - place;
        int index = offset / 9;
        if (*digits == '.')
        {
            digits = digits + 1;
            continue;
        }
        if (index >= __DECIMAL_WORDS)
        {
            if (*digits != '0')
                number.words[__DECIMAL_WORDS - 1] = number.words[__DECIMAL_WORDS - 1] | 1;
        }
        else
        {
            if (index == number.end)
            {
                number.words[index] = 0;
                number.end = index + 1;
            }
            number.words[index] = number.words[index] + (unsigned int)(*digits - '0') * __decimal_powers[8 - offset % 9];
        }
        digits = digits + 1;
        count = count - 1;
        place = place - 1;
    }

    for (;;)
    {
        mantissa = (unsigned long long)__decimal_word(&number, __DECIMAL_POINT - 2) * __DECIMAL_BASE + __decimal_word(&number, __DECIMAL_POINT - 1);
        if (number.start < __DECIMAL_POINT - 2)
        {
            __decimal_shift_right(&number, 9);
            scale = scale + 9;
        }
        else if (mantissa < 1ull << 53)
        {
            int step = mantissa < __DECIMAL_BASE ? 29 : 6;
            __decimal_shift_left(&number, step);
            scale = scale - step;
        }
        else
            break;
    }

    // The last word is never zero, so any word behind the point counts
    has_more = number.end > __DECIMAL_POINT;
    shift = 1;
    while (mantissa >> shift >= 1ull << precision)
        shift = shift + 1;
    if (scale + shift < lowest)
        shift = lowest - scale;
    if (shift > 63)
    {
        errno = ERANGE;
        return 0.0;
    }

    half = 1ull << (shift - 1);
    rest = mantissa & (half * 2 - 1);
    mantissa = mantissa >> shift;
    scale = scale + shift;
    if (rest > half || (rest == half && (has_more || (mantissa & 1) != 0)))
        mantissa = mantissa + 1;
    if (mantissa == 1ull << precision)
    {
        mantissa = mantissa >> 1;
        scale = scale + 1;
    }

    if (scale > highest)
    {
        errno = ERANGE;
        result.bits = 0x7ff0000000000000ull;
        return result.value;
    }
    if (mantissa >> (precision - 1) == 0 && (rest != 0 || has_more))
        errno = ERANGE;
    if (precision != 53)
    {
        result.bits = (unsigned long long)(scale + 1023) << 52;
        return (double)mantissa * result.value;
    }
    result.bits = mantissa >> 52 == 0 ? mantissa : ((unsigned long long)(scale + 1075) << 52) | (mantissa & 0xfffffffffffffull);
    return result.value;
}
