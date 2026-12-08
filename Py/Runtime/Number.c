#include "Runtime.h"
#include <math.h>
#include <errno.h>

#define DIGIT_BITS 30
#define DIGIT_BASE 1073741824U
#define DIGIT_MASK 1073741823U

PyTypeObject PyLong_Type = { { { -1, &PyType_Type }, 0 }, "int", sizeof(_PyLong), 0, (destructor)PyObject_Free, 0, _PyLongString, 0, _PyLongString, 0, 0, 0, 0, 0, 0, 0, 0 };
PyTypeObject PyBool_Type = { { { -1, &PyType_Type }, 0 }, "bool", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &PyLong_Type, 0, 0 };
PyTypeObject PyFloat_Type = { { { -1, &PyType_Type }, 0 }, "float", sizeof(_PyFloat), 0, (destructor)PyObject_Free, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
static _PyLong small_integers[262];

void _PyInitNumbers(void)
{
    int i;
    for (i = 0; i < 262; ++i)
    {
        small_integers[i].ob_base.ob_refcnt = -1;
        small_integers[i].ob_base.ob_type = &PyLong_Type;
        small_integers[i].count = i < 5 ? -1 : i == 5 ? 0 : 1;
        small_integers[i].digits[0] = (uint32_t)(i < 5 ? 5 - i : i - 5);
    }
}

static _PyLong* integer(PyObject* object)
{
    if (Py_TYPE(object) == &PyBool_Type)
        return &small_integers[object == Py_True ? 6 : 5];
    return (_PyLong*)object;
}

static Py_ssize_t digits(_PyLong* value)
{
    return value->count < 0 ? -value->count : value->count;
}

static _PyLong* long_new(Py_ssize_t count)
{
    if (count < 0 || (size_t)count > (SIZE_MAX - sizeof(_PyLong)) / sizeof(uint32_t))
        return (_PyLong*)PyErr_NoMemory();
    _PyLong* result = (_PyLong*)_PyAlloc(&PyLong_Type, sizeof(_PyLong) + (size_t)count * sizeof(uint32_t));
    if (result != NULL)
        result->count = count;
    return result;
}

static PyObject* finish(_PyLong* value, int negative)
{
    Py_ssize_t count = digits(value);
    while (count != 0 && value->digits[count - 1] == 0)
        --count;
    value->count = negative ? -count : count;
    if (count == 0 || (count == 1 && value->digits[0] <= (negative ? 5U : 256U)))
    {
        int index = count == 0 ? 5 : negative ? 5 - (int)value->digits[0] : 5 + (int)value->digits[0];
        Py_DECREF(value);
        return (PyObject*)&small_integers[index];
    }
    return (PyObject*)value;
}

PyObject* PyLong_FromUnsignedLongLong(unsigned long long value)
{
    if (value <= 256)
        return (PyObject*)&small_integers[5 + (int)value];
    _PyLong* result = long_new(3);
    if (result == NULL)
        return NULL;
    result->digits[0] = (uint32_t)(value & DIGIT_MASK);
    result->digits[1] = (uint32_t)((value >> DIGIT_BITS) & DIGIT_MASK);
    result->digits[2] = (uint32_t)(value >> (DIGIT_BITS * 2));
    return finish(result, 0);
}

PyObject* PyLong_FromLongLong(long long value)
{
    if (value >= -5 && value <= 256)
        return (PyObject*)&small_integers[5 + (int)value];
    unsigned long long magnitude = value < 0 ? 0ULL - (unsigned long long)value : (unsigned long long)value;
    _PyLong* result = (_PyLong*)PyLong_FromUnsignedLongLong(magnitude);
    if (result != NULL && value < 0)
    {
        if (result->ob_base.ob_refcnt < 0)
        {
            _PyLong* copy = long_new(1);
            if (copy == NULL)
                return NULL;
            copy->digits[0] = (uint32_t)magnitude;
            result = copy;
        }
        result->count = -result->count;
    }
    return (PyObject*)result;
}

PyObject* PyLong_FromLong(long value) { return PyLong_FromLongLong(value); }
PyObject* PyBool_FromLong(long value) { return Py_NewRef(value ? Py_True : Py_False); }

long long PyLong_AsLongLong(PyObject* object)
{
    if (!PyLong_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected an integer");
        return -1;
    }
    _PyLong* value = integer(object);
    Py_ssize_t count = digits(value);
    unsigned long long result = 0;
    if (count > 3 || (count == 3 && value->digits[2] > 8))
        goto overflow;
    while (count != 0)
        result = (result << DIGIT_BITS) | value->digits[--count];
    if (result > (value->count < 0 ? 9223372036854775808ULL : 9223372036854775807ULL))
        goto overflow;
    if (value->count < 0)
        return result == 9223372036854775808ULL ? INT64_MIN : -(long long)result;
    return (long long)result;
overflow:
    PyErr_SetString(PyExc_OverflowError, "integer does not fit in long long");
    return -1;
}

long PyLong_AsLong(PyObject* object)
{
    long long value = PyLong_AsLongLong(object);
    if (value < LONG_MIN || value > LONG_MAX)
    {
        PyErr_SetString(PyExc_OverflowError, "integer does not fit in long");
        return -1;
    }
    return (long)value;
}

Py_ssize_t PyLong_AsSsize_t(PyObject* object)
{
    long long value = PyLong_AsLongLong(object);
    if (value < PTRDIFF_MIN || value > PTRDIFF_MAX)
    {
        PyErr_SetString(PyExc_OverflowError, "integer does not fit in Py_ssize_t");
        return -1;
    }
    return (Py_ssize_t)value;
}

double PyLong_AsDouble(PyObject* object)
{
    if (!PyLong_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected an integer");
        return -1.0;
    }
    _PyLong* value = integer(object);
    Py_ssize_t count = digits(value);
    double result = 0;
    while (count != 0)
        result = result * DIGIT_BASE + value->digits[--count];
    if (result > 1.7976931348623157e308)
    {
        PyErr_SetString(PyExc_OverflowError, "integer too large to convert to float");
        return -1.0;
    }
    return value->count < 0 ? -result : result;
}

static int magnitude_compare(_PyLong* left, _PyLong* right)
{
    Py_ssize_t a = digits(left);
    Py_ssize_t b = digits(right);
    if (a != b)
        return a < b ? -1 : 1;
    while (a != 0)
    {
        --a;
        if (left->digits[a] != right->digits[a])
            return left->digits[a] < right->digits[a] ? -1 : 1;
    }
    return 0;
}

int _PyLongCompare(PyObject* a, PyObject* b)
{
    _PyLong* left = integer(a);
    _PyLong* right = integer(b);
    if ((left->count < 0) != (right->count < 0))
        return left->count < 0 ? -1 : 1;
    int result = magnitude_compare(left, right);
    return left->count < 0 ? -result : result;
}

static PyObject* add(_PyLong* left, _PyLong* right, int subtract)
{
    int negative = left->count < 0;
    int right_negative = (right->count < 0) != subtract;
    Py_ssize_t a = digits(left);
    Py_ssize_t b = digits(right);
    if (negative != right_negative && magnitude_compare(left, right) < 0)
    {
        _PyLong* temporary = left;
        left = right;
        right = temporary;
        Py_ssize_t length = a;
        a = b;
        b = length;
        negative = right_negative;
    }
    Py_ssize_t count = a > b ? a : b;
    _PyLong* result = long_new(count + 1);
    if (result == NULL)
        return NULL;
    uint32_t carry = 0;
    Py_ssize_t i;
    for (i = 0; i < count; ++i)
    {
        uint32_t x = i < a ? left->digits[i] : 0;
        uint32_t y = i < b ? right->digits[i] : 0;
        if ((left->count < 0) == ((right->count < 0) != subtract))
        {
            uint32_t sum = x + y + carry;
            result->digits[i] = sum & DIGIT_MASK;
            carry = sum >> DIGIT_BITS;
        }
        else
        {
            uint32_t difference = x - y - carry;
            result->digits[i] = difference & DIGIT_MASK;
            carry = difference >> 31;
        }
    }
    result->digits[count] = carry;
    return finish(result, negative);
}

static PyObject* multiply(_PyLong* left, _PyLong* right)
{
    Py_ssize_t a = digits(left);
    Py_ssize_t b = digits(right);
    if (a > PTRDIFF_MAX - b)
        return PyErr_NoMemory();
    _PyLong* result = long_new(a + b);
    if (result == NULL)
        return NULL;
    Py_ssize_t i;
    Py_ssize_t j;
    for (i = 0; i < a; ++i)
    {
        uint64_t carry = 0;
        for (j = 0; j < b; ++j)
        {
            carry += (uint64_t)left->digits[i] * right->digits[j] + result->digits[i + j];
            result->digits[i + j] = (uint32_t)carry & DIGIT_MASK;
            carry >>= DIGIT_BITS;
        }
        result->digits[i + b] = (uint32_t)carry;
    }
    return finish(result, (left->count < 0) != (right->count < 0));
}

static PyObject* divide(_PyLong* left, _PyLong* right, int modulo)
{
    Py_ssize_t a = digits(left);
    Py_ssize_t b = digits(right);
    if (b == 0)
        return _PyErrorString(PyExc_ZeroDivisionError, "integer division or modulo by zero");
    _PyLong* quotient = long_new(a);
    _PyLong* remainder = long_new(b + 1);
    if (quotient == NULL || remainder == NULL)
    {
        Py_XDECREF(quotient);
        Py_XDECREF(remainder);
        return NULL;
    }
    Py_ssize_t i;
    if (b == 1)
    {
        uint64_t carry = 0;
        for (i = a; i != 0;)
        {
            --i;
            carry = (carry << DIGIT_BITS) | left->digits[i];
            quotient->digits[i] = (uint32_t)(carry / right->digits[0]);
            carry %= right->digits[0];
        }
        remainder->digits[0] = (uint32_t)carry;
    }
    else
    {
        // Binary long division keeps the remainder below the divisor after every bit
        for (i = a; i != 0;)
        {
            --i;
            int bit;
            for (bit = DIGIT_BITS - 1; bit >= 0; --bit)
            {
                uint32_t carry = (left->digits[i] >> bit) & 1;
                Py_ssize_t j;
                for (j = 0; j <= b; ++j)
                {
                    uint32_t value = (remainder->digits[j] << 1) | carry;
                    remainder->digits[j] = value & DIGIT_MASK;
                    carry = value >> DIGIT_BITS;
                }
                remainder->count = b + (remainder->digits[b] != 0);
                if (magnitude_compare(remainder, right) >= 0)
                {
                    uint32_t borrow = 0;
                    for (j = 0; j <= b; ++j)
                    {
                        uint32_t value = remainder->digits[j] - (j < b ? right->digits[j] : 0) - borrow;
                        remainder->digits[j] = value & DIGIT_MASK;
                        borrow = value >> 31;
                    }
                    quotient->digits[i] |= 1U << bit;
                }
            }
        }
    }
    remainder->count = b + 1;
    PyObject* q = finish(quotient, (left->count < 0) != (right->count < 0));
    PyObject* r = finish(remainder, left->count < 0);
    if ((left->count < 0) != (right->count < 0) && integer(r)->count != 0)
    {
        PyObject* adjusted = add(integer(q), &small_integers[6], 1);
        Py_DECREF(q);
        q = adjusted;
        if (q == NULL)
        {
            Py_DECREF(r);
            return NULL;
        }
        adjusted = add(integer(r), right, 0);
        Py_DECREF(r);
        r = adjusted;
        if (r == NULL)
        {
            Py_DECREF(q);
            return NULL;
        }
    }
    if (modulo)
    {
        Py_XDECREF(q);
        return r;
    }
    Py_XDECREF(r);
    return q;
}

static PyObject* shift(_PyLong* left, PyObject* right, int down)
{
    long long distance = PyLong_AsLongLong(right);
    if (PyErr_Occurred() != NULL)
        return NULL;
    if (distance < 0)
        return _PyErrorString(PyExc_ValueError, "negative shift count");
    Py_ssize_t a = digits(left);
    if (a == 0)
        return PyLong_FromLong(0);
    if (down && (unsigned long long)distance / DIGIT_BITS >= (unsigned long long)a)
        return PyLong_FromLong(left->count < 0 ? -1 : 0);
    if ((unsigned long long)distance / DIGIT_BITS > (unsigned long long)PTRDIFF_MAX - a - 1)
        return PyErr_NoMemory();
    Py_ssize_t words = (Py_ssize_t)(distance / DIGIT_BITS);
    int bits = (int)(distance % DIGIT_BITS);
    Py_ssize_t count = down ? a - words : a + words + 1;
    _PyLong* result = long_new(count);
    if (result == NULL)
        return NULL;
    Py_ssize_t i;
    if (!down)
    {
        uint64_t carry = 0;
        for (i = 0; i < a; ++i)
        {
            carry |= (uint64_t)left->digits[i] << bits;
            result->digits[i + words] = (uint32_t)carry & DIGIT_MASK;
            carry >>= DIGIT_BITS;
        }
        result->digits[a + words] = (uint32_t)carry;
    }
    else
    {
        for (i = 0; i < count; ++i)
        {
            uint64_t value = left->digits[i + words];
            if (i + words + 1 < a)
                value |= (uint64_t)left->digits[i + words + 1] << DIGIT_BITS;
            result->digits[i] = (uint32_t)(value >> bits) & DIGIT_MASK;
        }
        int discarded = (left->digits[words] & ((1U << bits) - 1)) != 0;
        for (i = 0; i < words; ++i)
            discarded |= left->digits[i] != 0;
        if (left->count < 0 && discarded)
        {
            uint32_t carry = 1;
            for (i = 0; i < count && carry; ++i)
            {
                uint32_t value = result->digits[i] + carry;
                result->digits[i] = value & DIGIT_MASK;
                carry = value >> DIGIT_BITS;
            }
            if (carry != 0)
                result->digits[result->count++] = carry;
        }
    }
    return finish(result, left->count < 0);
}

static PyObject* bitwise(int operation, _PyLong* left, _PyLong* right)
{
    Py_ssize_t a = digits(left);
    Py_ssize_t b = digits(right);
    Py_ssize_t count = (a > b ? a : b) + 1;
    _PyLong* result = long_new(count);
    if (result == NULL)
        return NULL;
    uint32_t carry_a = left->count < 0;
    uint32_t carry_b = right->count < 0;
    Py_ssize_t i;
    for (i = 0; i < count; ++i)
    {
        uint32_t x = i < a ? left->digits[i] : 0;
        uint32_t y = i < b ? right->digits[i] : 0;
        if (left->count < 0)
        {
            x = (x ^ DIGIT_MASK) + carry_a;
            carry_a = x >> DIGIT_BITS;
            x &= DIGIT_MASK;
        }
        if (right->count < 0)
        {
            y = (y ^ DIGIT_MASK) + carry_b;
            carry_b = y >> DIGIT_BITS;
            y &= DIGIT_MASK;
        }
        result->digits[i] = operation == 1 ? x & y : operation == 7 ? x | y : x ^ y;
    }
    int negative = (result->digits[count - 1] & (1U << (DIGIT_BITS - 1))) != 0;
    if (negative)
    {
        uint32_t carry = 1;
        for (i = 0; i < count; ++i)
        {
            uint32_t value = (result->digits[i] ^ DIGIT_MASK) + carry;
            result->digits[i] = value & DIGIT_MASK;
            carry = value >> DIGIT_BITS;
        }
    }
    return finish(result, negative);
}

PyObject* _PyLongBinary(int operation, PyObject* a, PyObject* b)
{
    _PyLong* left = integer(a);
    _PyLong* right = integer(b);
    if (digits(left) <= 1 && digits(right) <= 1)
    {
        long long x = left->count == 0 ? 0 : left->count < 0 ? -(long long)left->digits[0] : left->digits[0];
        long long y = right->count == 0 ? 0 : right->count < 0 ? -(long long)right->digits[0] : right->digits[0];
        // Two base-2^30 digits fit a signed 64-bit product without overflow
        switch (operation)
        {
            case 0: return PyLong_FromLongLong(x + y);
            case 10: return PyLong_FromLongLong(x - y);
            case 5: return PyLong_FromLongLong(x * y);
            case 1: return PyLong_FromLongLong(x & y);
            case 7: return PyLong_FromLongLong(x | y);
            case 12: return PyLong_FromLongLong(x ^ y);
            case 2: case 6:
            {
                if (y == 0)
                    return _PyErrorString(PyExc_ZeroDivisionError, "integer division or modulo by zero");
                long long quotient = x / y;
                long long remainder = x % y;
                if (remainder != 0 && (remainder < 0) != (y < 0))
                {
                    --quotient;
                    remainder += y;
                }
                return PyLong_FromLongLong(operation == 2 ? quotient : remainder);
            }
        }
    }
    switch (operation)
    {
        case 0: return add(left, right, 0);
        case 10: return add(left, right, 1);
        case 5: return multiply(left, right);
        case 2: return divide(left, right, 0);
        case 6: return divide(left, right, 1);
        case 3: return shift(left, b, 0);
        case 9: return shift(left, b, 1);
        case 1: case 7: case 12: return bitwise(operation, left, right);
        case 8:
        {
            long long exponent = PyLong_AsLongLong(b);
            if (PyErr_Occurred() != NULL)
                return NULL;
            if (exponent < 0)
                return _PyFloatBinary(operation, a, b);
            PyObject* result = PyLong_FromLong(1);
            PyObject* power = Py_NewRef(a);
            while (exponent != 0 && result != NULL && power != NULL)
            {
                if (exponent & 1)
                {
                    PyObject* next = multiply(integer(result), integer(power));
                    Py_DECREF(result);
                    result = next;
                }
                exponent >>= 1;
                if (exponent != 0)
                {
                    PyObject* next = multiply(integer(power), integer(power));
                    Py_DECREF(power);
                    power = next;
                }
            }
            Py_XDECREF(power);
            if (PyErr_Occurred() != NULL)
                Py_CLEAR(result);
            return result;
        }
    }
    return _PyErrorString(PyExc_TypeError, "unsupported integer operation");
}

PyObject* _PyFloatBinary(int operation, PyObject* left, PyObject* right)
{
    double a = PyFloat_AsDouble(left);
    if (PyErr_Occurred() != NULL)
        return NULL;
    double b = PyFloat_AsDouble(right);
    if (PyErr_Occurred() != NULL)
        return NULL;
    switch (operation)
    {
        case 0: return PyFloat_FromDouble(a + b);
        case 10: return PyFloat_FromDouble(a - b);
        case 5: return PyFloat_FromDouble(a * b);
        case 11:
            if (b == 0)
                return _PyErrorString(PyExc_ZeroDivisionError, "division by zero");
            return PyFloat_FromDouble(a / b);
        case 2: case 6:
        {
            if (b == 0)
                return _PyErrorString(PyExc_ZeroDivisionError, "float division or modulo by zero");
            double remainder = fmod(a, b);
            double quotient = (a - remainder) / b;
            if (remainder != 0)
            {
                if ((remainder < 0) != (b < 0))
                {
                    remainder += b;
                    quotient -= 1;
                }
            }
            else
                remainder = copysign(0, b);
            if (operation == 6)
                return PyFloat_FromDouble(remainder);
            if (quotient == 0)
                return PyFloat_FromDouble(copysign(0, a / b));
            // Subtracting the exact remainder leaves a quotient within rounding error of an integer
            double integral = floor(quotient);
            if (quotient - integral > 0.5)
                integral += 1;
            return PyFloat_FromDouble(integral);
        }
        case 8:
        {
            if (a == 0 && b < 0)
                return _PyErrorString(PyExc_ZeroDivisionError, "zero cannot be raised to a negative power");
            if (a < 0 && isfinite(a) && isfinite(b) && b != trunc(b))
                return _PyErrorString(PyExc_NotImplementedError, "complex powers are not available");
            errno = 0;
            double result = pow(a, b);
            if (errno == ERANGE && isinf(result) && isfinite(a) && isfinite(b))
                return _PyErrorString(PyExc_OverflowError, "floating power overflow");
            return PyFloat_FromDouble(result);
        }
    }
    return _PyErrorString(PyExc_TypeError, "unsupported floating operation");
}

PyObject* PyNumber_Negative(PyObject* object)
{
    if (PyFloat_Check(object))
        return PyFloat_FromDouble(-((_PyFloat*)object)->value);
    if (!PyLong_Check(object))
        return _PyErrorString(PyExc_TypeError, "bad operand for unary minus");
    _PyLong* value = integer(object);
    Py_ssize_t count = digits(value);
    _PyLong* result = long_new(count);
    if (result == NULL)
        return NULL;
    memcpy(result->digits, value->digits, (size_t)count * sizeof(uint32_t));
    return finish(result, value->count >= 0);
}

PyObject* PyNumber_Positive(PyObject* object)
{
    if (Py_TYPE(object) == &PyBool_Type)
        return PyLong_FromLong(object == Py_True);
    if (_PyIsHeapInstance(object))
    {
        PyObject* result = _PyCallSpecial(object, "__pos__", NULL);
        if (result != Py_NotImplemented)
            return result;
        Py_DECREF(result);
    }
    if (!PyFloat_Check(object) && !PyLong_Check(object))
        return _PyErrorString(PyExc_TypeError, "bad operand for unary plus");
    return Py_NewRef(object);
}

PyObject* PyLong_FromString(const char* text, char** end, int base)
{
    const char* current = text;
    while (*current == ' ' || *current == '\t' || *current == '\n' || *current == '\r')
        ++current;
    int negative = *current == '-';
    if (*current == '+' || *current == '-')
        ++current;
    if (base != 0 && (base < 2 || base > 36))
        return _PyErrorString(PyExc_ValueError, "invalid integer base");
    if (base == 0)
        base = 10;
    PyObject* value = PyLong_FromLong(0);
    int any = 0;
    while (*current != 0)
    {
        int digit = *current >= '0' && *current <= '9' ? *current - '0' : *current >= 'a' && *current <= 'z' ? *current - 'a' + 10 : *current >= 'A' && *current <= 'Z' ? *current - 'A' + 10 : 36;
        if (digit >= base)
            break;
        any = 1;
        PyObject* product = multiply(integer(value), &small_integers[base + 5]);
        Py_DECREF(value);
        if (product == NULL)
            return NULL;
        value = add(integer(product), &small_integers[digit + 5], 0);
        Py_DECREF(product);
        if (value == NULL)
            return NULL;
        ++current;
    }
    if (end != NULL)
        *end = (char*)current;
    while (*current == ' ' || *current == '\t' || *current == '\n' || *current == '\r')
        ++current;
    if (!any || *current != 0)
    {
        Py_DECREF(value);
        return _PyErrorString(PyExc_ValueError, "invalid literal for int");
    }
    if (negative)
    {
        PyObject* result = PyNumber_Negative(value);
        Py_DECREF(value);
        return result;
    }
    return value;
}

PyObject* _PyLongString(PyObject* object)
{
    _PyLong* value = integer(object);
    Py_ssize_t count = digits(value);
    if (count == 0)
        return PyUnicode_FromString("0");
    if ((size_t)count > (SIZE_MAX - 2) / 10)
        return PyErr_NoMemory();
    uint32_t* copy = (uint32_t*)malloc((size_t)count * sizeof(uint32_t));
    char* text = (char*)malloc((size_t)count * 10 + 2);
    if (copy == NULL || text == NULL)
    {
        free(copy);
        free(text);
        return PyErr_NoMemory();
    }
    memcpy(copy, value->digits, (size_t)count * sizeof(uint32_t));
    Py_ssize_t length = 0;
    while (count != 0)
    {
        uint64_t carry = 0;
        Py_ssize_t i;
        for (i = count; i != 0;)
        {
            --i;
            carry = (carry << DIGIT_BITS) | copy[i];
            copy[i] = (uint32_t)(carry / 10);
            carry %= 10;
        }
        text[length++] = (char)('0' + carry);
        if (copy[count - 1] == 0)
            --count;
    }
    if (value->count < 0)
        text[length++] = '-';
    Py_ssize_t i;
    for (i = 0; i < length / 2; ++i)
    {
        char temporary = text[i];
        text[i] = text[length - i - 1];
        text[length - i - 1] = temporary;
    }
    PyObject* result = PyUnicode_FromStringAndSize(text, length);
    free(copy);
    free(text);
    return result;
}

// A Mersenne modulus keeps integer and binary floating hashes equal across representations
#define HASH_MODULUS 2147483647ULL

Py_hash_t _PyLongHash(PyObject* object)
{
    _PyLong* value = integer(object);
    Py_ssize_t count = digits(value);
    uint64_t hash = 0;
    while (count != 0)
        hash = (hash * DIGIT_BASE + value->digits[--count]) % HASH_MODULUS;
    Py_hash_t result = value->count < 0 ? -(Py_hash_t)hash : (Py_hash_t)hash;
    return result == -1 ? -2 : result;
}

Py_hash_t _PyFloatHash(PyObject* object)
{
    uint64_t bits;
    memcpy(&bits, &((_PyFloat*)object)->value, sizeof(bits));
    int exponent = (int)((bits >> 52) & 2047);
    uint64_t mantissa = bits & 4503599627370495ULL;
    if (exponent == 2047)
        return mantissa != 0 ? (Py_hash_t)((uintptr_t)object >> 3) : (bits >> 63) ? -314159 : 314159;
    if (exponent != 0)
        mantissa |= 4503599627370496ULL;
    exponent = (exponent == 0 ? -1074 : exponent - 1075) % 31;
    if (exponent < 0)
        exponent += 31;
    uint64_t hash = ((mantissa % HASH_MODULUS) << exponent) % HASH_MODULUS;
    Py_hash_t result = (bits >> 63) ? -(Py_hash_t)hash : (Py_hash_t)hash;
    return result == -1 ? -2 : result;
}

PyObject* PyLong_FromDouble(double value)
{
    uint64_t bits;
    memcpy(&bits, &value, sizeof(bits));
    int exponent = (int)((bits >> 52) & 2047);
    uint64_t mantissa = bits & 4503599627370495ULL;
    if (exponent == 2047)
        return _PyErrorString(mantissa != 0 ? PyExc_ValueError : PyExc_OverflowError, "cannot convert nonfinite float to int");
    if (exponent < 1023)
        return PyLong_FromLong(0);
    mantissa |= 4503599627370496ULL;
    exponent -= 1075;
    PyObject* result = PyLong_FromUnsignedLongLong(exponent < 0 ? mantissa >> -exponent : mantissa);
    if (result != NULL && exponent > 0)
    {
        PyObject* distance = PyLong_FromLong(exponent);
        PyObject* shifted = distance == NULL ? NULL : shift(integer(result), distance, 0);
        Py_XDECREF(distance);
        Py_DECREF(result);
        result = shifted;
    }
    if (result != NULL && (bits >> 63))
    {
        PyObject* negative = PyNumber_Negative(result);
        Py_DECREF(result);
        result = negative;
    }
    return result;
}

int _PyLongCompareDouble(PyObject* object, double value, int* comparison)
{
    if (value > 1.7976931348623157e308 || value < -1.7976931348623157e308)
    {
        *comparison = value > 0 ? -1 : 1;
        return 0;
    }
    PyObject* integral = PyLong_FromDouble(value);
    if (integral == NULL)
        return -1;
    *comparison = _PyLongCompare(object, integral);
    Py_DECREF(integral);
    if (*comparison == 0)
    {
        uint64_t bits;
        memcpy(&bits, &value, sizeof(bits));
        int exponent = (int)((bits >> 52) & 2047) - 1023;
        int fractional = exponent < 0 ? value != 0 : exponent < 52 && (bits & ((1ULL << (52 - exponent)) - 1)) != 0;
        if (fractional)
            *comparison = value < 0 ? 1 : -1;
    }
    return 0;
}

PyObject* PyFloat_FromDouble(double value)
{
    _PyFloat* result = (_PyFloat*)_PyAlloc(&PyFloat_Type, sizeof(_PyFloat));
    if (result != NULL)
        result->value = value;
    return (PyObject*)result;
}

double PyFloat_AsDouble(PyObject* object)
{
    if (PyFloat_Check(object))
        return ((_PyFloat*)object)->value;
    return PyLong_AsDouble(object);
}

PyObject* PyNumber_Add(PyObject* a, PyObject* b) { return _PyBinary(0, a, b); }
PyObject* PyNumber_Subtract(PyObject* a, PyObject* b) { return _PyBinary(10, a, b); }
PyObject* PyNumber_Multiply(PyObject* a, PyObject* b) { return _PyBinary(5, a, b); }
PyObject* PyNumber_FloorDivide(PyObject* a, PyObject* b) { return _PyBinary(2, a, b); }
PyObject* PyNumber_Remainder(PyObject* a, PyObject* b) { return _PyBinary(6, a, b); }
PyObject* PyNumber_TrueDivide(PyObject* a, PyObject* b) { return _PyBinary(11, a, b); }
