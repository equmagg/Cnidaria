#ifndef __DECIMAL_INTERNAL_H
#define __DECIMAL_INTERNAL_H

// Words of nine decimal digits, the first ones before the point and the rest behind it, which hold any double exactly
#define __DECIMAL_POINT 35
#define __DECIMAL_WORDS 160

typedef struct __decimal
{
    int start;
    int end;
    unsigned int words[__DECIMAL_WORDS];
} __decimal;

// Places count from the units, with those behind the point negative
void __decimal_set(__decimal* number, unsigned long long mantissa, int exponent);
void __decimal_round(__decimal* number, int lowest);
int __decimal_exponent(const __decimal* number);
int __decimal_digit(const __decimal* number, int place);

double __decimal_parse(const char* digits, int count, int exponent, int precision);

#endif
