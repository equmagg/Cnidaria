#include "Runtime.h"
#include <math.h>

int PyObject_IsTrue(PyObject* object)
{
    if (object == Py_NotImplemented)
    {
        PyErr_SetString(PyExc_TypeError, "NotImplemented has no truth value");
        return -1;
    }
    if (object == Py_None || object == Py_False)
        return 0;
    if (object == Py_True)
        return 1;
    if (Py_TYPE(object) == &PyLong_Type)
        return ((_PyLong*)object)->count != 0;
    if (PyFloat_Check(object))
        return ((_PyFloat*)object)->value != 0;
    if (PyUnicode_Check(object))
        return ((_PyString*)object)->size != 0;
    if (PyTuple_Check(object) || PyList_Check(object))
        return Py_SIZE(object) != 0;
    if (PyDict_Check(object))
        return ((_PyDictionary*)object)->size != 0;
    PyObject* method = _PyLookupSpecial(object, "__bool__");
    if (method != NULL)
    {
        PyObject* result = PyObject_CallNoArgs(method);
        Py_DECREF(method);
        if (result == NULL)
            return -1;
        int truth = result == Py_True;
        if (Py_TYPE(result) != &PyBool_Type)
        {
            PyErr_SetString(PyExc_TypeError, "__bool__ must return bool");
            truth = -1;
        }
        Py_DECREF(result);
        return truth;
    }
    if (PyErr_Occurred() != NULL)
        return -1;
    if (_PyTypeLookup(Py_TYPE(object), "__len__") != NULL)
    {
        Py_ssize_t length = PyObject_Length(object);
        return length < 0 ? -1 : length != 0;
    }
    return PyErr_Occurred() == NULL ? 1 : -1;
}

Py_ssize_t PyObject_Length(PyObject* object)
{
    if (PyUnicode_Check(object))
        return ((_PyString*)object)->length;
    if (PyTuple_Check(object) || PyList_Check(object))
        return Py_SIZE(object);
    if (PyDict_Check(object))
        return ((_PyDictionary*)object)->size;
    PyObject* method = _PyLookupSpecial(object, "__len__");
    if (method != NULL)
    {
        PyObject* result = PyObject_CallNoArgs(method);
        Py_DECREF(method);
        if (result == NULL)
            return -1;
        Py_ssize_t length = PyLong_AsSsize_t(result);
        Py_DECREF(result);
        if (length < 0 && PyErr_Occurred() == NULL)
            PyErr_SetString(PyExc_ValueError, "__len__ must be nonnegative");
        return length;
    }
    if (PyErr_Occurred() == NULL)
        PyErr_SetString(PyExc_TypeError, "object has no length");
    return -1;
}

Py_hash_t PyObject_Hash(PyObject* object)
{
    if (PyLong_Check(object))
        return _PyLongHash(object);
    if (PyFloat_Check(object))
        return _PyFloatHash(object);
    if (PyUnicode_Check(object))
    {
        _PyString* string = (_PyString*)object;
        if (string->hash == -1)
        {
            uintptr_t hash = 2166136261U;
            Py_ssize_t i;
            for (i = 0; i < string->size; ++i)
                hash = (hash ^ (unsigned char)string->data[i]) * 16777619U;
            string->hash = (Py_hash_t)hash;
            if (string->hash == -1)
                string->hash = -2;
        }
        return string->hash;
    }
    if (PyTuple_Check(object))
    {
        uintptr_t hash = 0x345678U;
        Py_ssize_t i;
        for (i = 0; i < Py_SIZE(object); ++i)
        {
            Py_hash_t item = PyObject_Hash(((_PySequence*)object)->items[i]);
            if (item == -1)
                return -1;
            hash = (hash ^ (uintptr_t)item) * 1000003U;
        }
        return (Py_hash_t)hash == -1 ? -2 : (Py_hash_t)hash;
    }
    if (PyList_Check(object) || PyDict_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "unhashable type");
        return -1;
    }
    PyObject* raw = _PyTypeLookup(Py_TYPE(object), "__hash__");
    if (raw == Py_None || (raw == NULL && _PyTypeLookup(Py_TYPE(object), "__eq__") != NULL))
    {
        PyErr_SetString(PyExc_TypeError, "unhashable type");
        return -1;
    }
    PyObject* method = raw == NULL ? NULL : _PyBindDescriptor(raw, object, Py_TYPE(object));
    if (method != NULL)
    {
        PyObject* result = PyObject_CallNoArgs(method);
        Py_DECREF(method);
        if (result == NULL)
            return -1;
        Py_hash_t hash = PyLong_AsSsize_t(result);
        Py_DECREF(result);
        return hash == -1 && PyErr_Occurred() == NULL ? -2 : hash;
    }
    if (PyErr_Occurred() != NULL)
        return -1;
    Py_hash_t hash = (Py_hash_t)((uintptr_t)object >> 3);
    return hash == -1 ? -2 : hash;
}

static const char* const compare_names[] = { "__lt__", "__le__", "__eq__", "__ne__", "__gt__", "__ge__" };
static const int compare_reflections[] = { Py_GT, Py_GE, Py_EQ, Py_NE, Py_LT, Py_LE };

// A subclass operand that overrides the reflected method gets the first try
static int reflected_first(PyObject* left, PyObject* right)
{
    return _PyIsHeapInstance(right) && Py_TYPE(right) != Py_TYPE(left) && PyType_IsSubtype(Py_TYPE(right), Py_TYPE(left));
}

static PyObject* compare_special(PyObject* left, PyObject* right, int operation)
{
    if (operation < Py_LT || operation > Py_GE)
        return _PyErrorString(PyExc_ValueError, "invalid comparison");
    int first = reflected_first(left, right);
    int pass;
    for (pass = 0; pass < 2; ++pass)
    {
        int reflected = (pass == 0) == (first != 0);
        PyObject* self = reflected ? right : left;
        if (!_PyIsHeapInstance(self))
            continue;
        PyObject* result = _PyCallSpecial(self, compare_names[reflected ? compare_reflections[operation] : operation], reflected ? left : right);
        if (result != Py_NotImplemented)
            return result;
        Py_DECREF(result);
    }
    if (operation == Py_NE)
    {
        PyObject* equal = compare_special(left, right, Py_EQ);
        int truth = equal == NULL ? -1 : PyObject_IsTrue(equal);
        Py_XDECREF(equal);
        return truth < 0 ? NULL : PyBool_FromLong(!truth);
    }
    if (operation == Py_EQ)
        return PyBool_FromLong(left == right);
    return _PyErrorString(PyExc_TypeError, "objects do not support ordering");
}

int _PyCompare(PyObject* left, PyObject* right, int operation)
{
    int comparison;
    if (_PyIsHeapInstance(left) || _PyIsHeapInstance(right))
    {
        PyObject* result = compare_special(left, right, operation);
        int truth = result == NULL ? -1 : PyObject_IsTrue(result);
        Py_XDECREF(result);
        return truth;
    }
    if (PyLong_Check(left) && PyLong_Check(right))
        comparison = _PyLongCompare(left, right);
    else if ((PyLong_Check(left) || PyFloat_Check(left)) && (PyLong_Check(right) || PyFloat_Check(right)))
    {
        double a = PyFloat_Check(left) ? ((_PyFloat*)left)->value : 0;
        double b = PyFloat_Check(right) ? ((_PyFloat*)right)->value : 0;
        if (a != a || b != b)
            return operation == Py_NE;
        if (PyLong_Check(left))
        {
            if (_PyLongCompareDouble(left, b, &comparison) < 0)
                return -1;
        }
        else if (PyLong_Check(right))
        {
            if (_PyLongCompareDouble(right, a, &comparison) < 0)
                return -1;
            comparison = -comparison;
        }
        else
            comparison = a < b ? -1 : a > b ? 1 : 0;
    }
    else if (PyUnicode_Check(left) && PyUnicode_Check(right))
    {
        _PyString* a = (_PyString*)left;
        _PyString* b = (_PyString*)right;
        Py_ssize_t size = a->size < b->size ? a->size : b->size;
        comparison = memcmp(a->data, b->data, (size_t)size);
        if (comparison == 0)
            comparison = a->size < b->size ? -1 : a->size > b->size ? 1 : 0;
    }
    else if (Py_TYPE(left) == Py_TYPE(right) && (PyTuple_Check(left) || PyList_Check(left)))
    {
        Py_ssize_t a = Py_SIZE(left);
        Py_ssize_t b = Py_SIZE(right);
        Py_ssize_t i;
        for (i = 0; i < a && i < b; ++i)
        {
            PyObject* x = ((_PySequence*)left)->items[i];
            PyObject* y = ((_PySequence*)right)->items[i];
            int equal = PyObject_RichCompareBool(x, y, Py_EQ);
            if (equal < 0)
                return -1;
            if (!equal)
                return PyObject_RichCompareBool(x, y, operation);
        }
        comparison = a < b ? -1 : a > b ? 1 : 0;
    }
    else
    {
        if (operation == Py_EQ || operation == Py_NE)
            return (left == right) == (operation == Py_EQ);
        PyErr_SetString(PyExc_TypeError, "objects do not support ordering");
        return -1;
    }
    switch (operation)
    {
        case Py_LT: return comparison < 0;
        case Py_LE: return comparison <= 0;
        case Py_EQ: return comparison == 0;
        case Py_NE: return comparison != 0;
        case Py_GT: return comparison > 0;
        case Py_GE: return comparison >= 0;
    }
    PyErr_SetString(PyExc_ValueError, "invalid comparison");
    return -1;
}

int PyObject_RichCompareBool(PyObject* left, PyObject* right, int operation)
{
    if (left == right && (operation == Py_EQ || operation == Py_NE))
        return operation == Py_EQ;
    return _PyCompare(left, right, operation);
}

PyObject* PyObject_RichCompare(PyObject* left, PyObject* right, int operation)
{
    if (_PyIsHeapInstance(left) || _PyIsHeapInstance(right))
        return compare_special(left, right, operation);
    int result = _PyCompare(left, right, operation);
    return result < 0 ? NULL : PyBool_FromLong(result);
}

static PyObject* concatenate(PyObject* left, PyObject* right)
{
    if (PyUnicode_Check(left) && PyUnicode_Check(right))
    {
        _PyString* a = (_PyString*)left;
        _PyString* b = (_PyString*)right;
        if (a->size > PTRDIFF_MAX - b->size)
            return PyErr_NoMemory();
        PyObject* result = PyUnicode_FromStringAndSize(NULL, a->size + b->size);
        if (result != NULL)
        {
            _PyString* string = (_PyString*)result;
            memcpy(string->data, a->data, (size_t)a->size);
            memcpy(string->data + a->size, b->data, (size_t)b->size);
            string->length = a->length + b->length;
        }
        return result;
    }
    if (Py_TYPE(left) == Py_TYPE(right) && (PyTuple_Check(left) || PyList_Check(left)))
    {
        Py_ssize_t a = Py_SIZE(left);
        Py_ssize_t b = Py_SIZE(right);
        if (a > PTRDIFF_MAX - b)
            return PyErr_NoMemory();
        PyObject* result = _PySequenceNew(Py_TYPE(left), a + b);
        if (result == NULL)
            return NULL;
        Py_ssize_t i;
        for (i = 0; i < a + b; ++i)
            ((_PySequence*)result)->items[i] = Py_NewRef(i < a ? ((_PySequence*)left)->items[i] : ((_PySequence*)right)->items[i - a]);
        return result;
    }
    return _PyErrorString(PyExc_TypeError, "incompatible operands for addition");
}

static const char* const binary_names[] = { "add", "and", "floordiv", "lshift", "matmul", "mul", "mod", "or", "pow", "rshift", "sub", "truediv", "xor" };

static PyObject* binary_special(int operation, int inplace, PyObject* left, PyObject* right)
{
    char name[16];
    PyObject* result;
    if (inplace && _PyIsHeapInstance(left))
    {
        snprintf(name, sizeof(name), "__i%s__", binary_names[operation]);
        result = _PyCallSpecial(left, name, right);
        if (result != Py_NotImplemented)
            return result;
        Py_DECREF(result);
    }
    int first = reflected_first(left, right);
    int pass;
    for (pass = 0; pass < 2; ++pass)
    {
        int reflected = (pass == 0) == (first != 0);
        PyObject* self = reflected ? right : left;
        if (!_PyIsHeapInstance(self) || (reflected && Py_TYPE(left) == Py_TYPE(right)))
            continue;
        snprintf(name, sizeof(name), reflected ? "__r%s__" : "__%s__", binary_names[operation]);
        result = _PyCallSpecial(self, name, reflected ? left : right);
        if (result != Py_NotImplemented)
            return result;
        Py_DECREF(result);
    }
    return Py_NewRef(Py_NotImplemented);
}

PyObject* _PyBinary(int operation, PyObject* left, PyObject* right)
{
    int inplace = operation >= 13 && operation <= 25;
    if (inplace)
    {
        if (operation == 13 && PyList_Check(left))
        {
            if (!PyList_Check(right) && !PyTuple_Check(right))
                return _PyErrorString(PyExc_TypeError, "expected a sequence");
            Py_ssize_t size = Py_SIZE(right);
            Py_ssize_t i;
            for (i = 0; i < size; ++i)
                if (PyList_Append(left, ((_PySequence*)right)->items[i]) < 0)
                    return NULL;
            return Py_NewRef(left);
        }
        operation -= 13;
    }
    if (operation == 26)
        return PyObject_GetItem(left, right);
    if (_PyIsHeapInstance(left) || _PyIsHeapInstance(right))
    {
        PyObject* result = binary_special(operation, inplace, left, right);
        if (result != Py_NotImplemented)
            return result;
        Py_DECREF(result);
        return _PyErrorString(PyExc_TypeError, "unsupported operand types for binary operation");
    }
    if (PyLong_Check(left) && PyLong_Check(right) && operation != 11)
        return _PyLongBinary(operation, left, right);
    if ((PyLong_Check(left) || PyFloat_Check(left)) && (PyLong_Check(right) || PyFloat_Check(right)))
    {
        return _PyFloatBinary(operation, left, right);
    }
    if (operation == 0)
        return concatenate(left, right);
    return _PyErrorString(PyExc_TypeError, "unsupported binary operation");
}

PyObject* PyObject_GetItem(PyObject* object, PyObject* key)
{
    if (PyDict_Check(object))
    {
        PyObject* value = PyDict_GetItemWithError(object, key);
        if (value != NULL)
            return Py_NewRef(value);
        if (PyErr_Occurred() == NULL)
            PyErr_SetString(PyExc_KeyError, "key not found");
        return NULL;
    }
    if (!PyTuple_Check(object) && !PyList_Check(object) && !PyUnicode_Check(object))
    {
        PyObject* method = _PyLookupSpecial(object, "__getitem__");
        if (method == NULL)
            return PyErr_Occurred() == NULL ? _PyErrorString(PyExc_TypeError, "object is not subscriptable") : NULL;
        PyObject* result = PyObject_CallOneArg(method, key);
        Py_DECREF(method);
        return result;
    }
    Py_ssize_t index = PyLong_AsSsize_t(key);
    if (PyErr_Occurred() != NULL)
        return NULL;
    Py_ssize_t length = PyObject_Length(object);
    if (length < 0)
        return NULL;
    if (index < 0)
        index += length;
    if (index < 0 || index >= length)
        return _PyErrorString(PyExc_IndexError, "index out of range");
    if (PyTuple_Check(object) || PyList_Check(object))
        return Py_NewRef(((_PySequence*)object)->items[index]);
    if (PyUnicode_Check(object))
    {
        _PyString* string = (_PyString*)object;
        Py_ssize_t offset = 0;
        while (index != 0)
        {
            ++offset;
            if (((unsigned char)string->data[offset] & 0xC0) != 0x80)
                --index;
        }
        Py_ssize_t end = offset + 1;
        while (end < string->size && ((unsigned char)string->data[end] & 0xC0) == 0x80)
            ++end;
        return PyUnicode_FromStringAndSize(string->data + offset, end - offset);
    }
    return _PyErrorString(PyExc_TypeError, "object is not subscriptable");
}

int PyObject_SetItem(PyObject* object, PyObject* key, PyObject* value)
{
    if (PyDict_Check(object))
        return value == NULL ? PyDict_DelItem(object, key) : PyDict_SetItem(object, key, value);
    if (PyList_Check(object))
    {
        Py_ssize_t index = PyLong_AsSsize_t(key);
        if (PyErr_Occurred() != NULL)
            return -1;
        Py_ssize_t size = Py_SIZE(object);
        if (index < 0)
            index += size;
        if (index < 0 || index >= size)
        {
            PyErr_SetString(PyExc_IndexError, "list index out of range");
            return -1;
        }
        if (value != NULL)
            return PyList_SetItem(object, index, Py_NewRef(value));
        _PySequence* list = (_PySequence*)object;
        PyObject* old = list->items[index];
        memmove(list->items + index, list->items + index + 1, (size_t)(size - index - 1) * sizeof(PyObject*));
        Py_SET_SIZE(object, size - 1);
        Py_DECREF(old);
        return 0;
    }
    PyObject* method = _PyLookupSpecial(object, value == NULL ? "__delitem__" : "__setitem__");
    if (method != NULL)
    {
        PyObject* args[2] = { key, value };
        PyObject* result = PyObject_Vectorcall(method, args, value == NULL ? 1 : 2, NULL);
        Py_DECREF(method);
        if (result == NULL)
            return -1;
        Py_DECREF(result);
        return 0;
    }
    if (PyErr_Occurred() == NULL)
        PyErr_SetString(PyExc_TypeError, "object does not support item assignment");
    return -1;
}

static PyObject* repr_stack[128];
static int repr_depth;

PyObject* PyObject_Str(PyObject* object)
{
    if (PyUnicode_Check(object))
        return Py_NewRef(object);
    if (object == Py_None)
        return PyUnicode_FromString("None");
    if (object == Py_True || object == Py_False)
        return PyUnicode_FromString(object == Py_True ? "True" : "False");
    if (Py_TYPE(object)->tp_str != NULL)
        return Py_TYPE(object)->tp_str(object);
    if (PyFloat_Check(object))
    {
        char buffer[64];
        double value = ((_PyFloat*)object)->value;
        snprintf(buffer, sizeof(buffer), "%.17g", value);
        if (isfinite(value) && strchr(buffer, '.') == NULL && strchr(buffer, 'e') == NULL && strchr(buffer, 'E') == NULL)
            strcat(buffer, ".0");
        return PyUnicode_FromString(buffer);
    }
    return PyObject_Repr(object);
}

PyObject* PyObject_Repr(PyObject* object)
{
    if (Py_TYPE(object)->tp_repr != NULL)
        return Py_TYPE(object)->tp_repr(object);
    if (PyUnicode_Check(object))
    {
        _PyString* string = (_PyString*)object;
        if (string->size > (PTRDIFF_MAX - 2) / 4)
            return PyErr_NoMemory();
        char* buffer = (char*)malloc((size_t)string->size * 4 + 2);
        if (buffer == NULL)
            return PyErr_NoMemory();
        Py_ssize_t length = 0;
        buffer[length++] = '\'';
        Py_ssize_t i;
        for (i = 0; i < string->size; ++i)
        {
            unsigned char character = (unsigned char)string->data[i];
            if (character == '\'' || character == '\\' || character == '\n' || character == '\r' || character == '\t')
            {
                buffer[length++] = '\\';
                buffer[length++] = character == '\n' ? 'n' : character == '\r' ? 'r' : character == '\t' ? 't' : (char)character;
            }
            else if (character < 32 || character == 127)
            {
                const char* hex = "0123456789abcdef";
                buffer[length++] = '\\';
                buffer[length++] = 'x';
                buffer[length++] = hex[character >> 4];
                buffer[length++] = hex[character & 15];
            }
            else
                buffer[length++] = (char)character;
        }
        buffer[length++] = '\'';
        PyObject* result = PyUnicode_FromStringAndSize(buffer, length);
        free(buffer);
        return result;
    }
    if (PyTuple_Check(object) || PyList_Check(object) || PyDict_Check(object))
    {
        int i;
        for (i = 0; i < repr_depth; ++i)
            if (repr_stack[i] == object)
                return PyUnicode_FromString(PyList_Check(object) ? "[...]" : PyDict_Check(object) ? "{...}" : "(...)");
        if (repr_depth == 128)
            return _PyErrorString(PyExc_RecursionError, "recursive representation");
        repr_stack[repr_depth++] = object;
        PyObject* result = PyUnicode_FromString(PyList_Check(object) ? "[" : PyDict_Check(object) ? "{" : "(");
        Py_ssize_t size = PyObject_Length(object);
        Py_ssize_t position = 0;
        Py_ssize_t index;
        for (index = 0; index < size && result != NULL; ++index)
        {
            PyObject* item;
            PyObject* key;
            if (PyDict_Check(object))
            {
                PyDict_Next(object, &position, &key, &item);
                PyObject* key_repr = PyObject_Repr(key);
                PyObject* separator = PyUnicode_FromString(": ");
                PyObject* next = key_repr == NULL || separator == NULL ? NULL : concatenate(key_repr, separator);
                Py_XDECREF(key_repr);
                Py_XDECREF(separator);
                PyObject* prefix = next == NULL ? NULL : concatenate(result, next);
                Py_XDECREF(next);
                Py_DECREF(result);
                result = prefix;
            }
            else
                item = ((_PySequence*)object)->items[index];
            PyObject* text = PyObject_Repr(item);
            PyObject* next = result == NULL || text == NULL ? NULL : concatenate(result, text);
            Py_XDECREF(result);
            Py_XDECREF(text);
            result = next;
            if (result != NULL && (index + 1 < size || (PyTuple_Check(object) && size == 1)))
            {
                text = PyUnicode_FromString(index + 1 < size ? ", " : ",");
                next = text == NULL ? NULL : concatenate(result, text);
                Py_DECREF(result);
                Py_XDECREF(text);
                result = next;
            }
        }
        --repr_depth;
        PyObject* end = PyUnicode_FromString(PyList_Check(object) ? "]" : PyDict_Check(object) ? "}" : ")");
        PyObject* final = result == NULL || end == NULL ? NULL : concatenate(result, end);
        Py_XDECREF(result);
        Py_XDECREF(end);
        return final;
    }
    if (object == Py_None || object == Py_True || object == Py_False || PyFloat_Check(object))
        return PyObject_Str(object);
    char buffer[128];
    snprintf(buffer, sizeof(buffer), "<%s object>", Py_TYPE(object)->tp_name);
    return PyUnicode_FromString(buffer);
}

typedef struct
{
    PyObject_HEAD
    PyObject* source;
    Py_ssize_t index;
} sequence_iterator;

static int iterator_traverse(PyObject* object, visitproc visit, void* data)
{
    return _PyVisit(((sequence_iterator*)object)->source, visit, data);
}

static int iterator_clear(PyObject* object)
{
    Py_CLEAR(((sequence_iterator*)object)->source);
    return 0;
}

static void iterator_dealloc(PyObject* object)
{
    iterator_clear(object);
    _PyGCFree(object);
}

static PyTypeObject iterator_type = { { { -1, &PyType_Type }, 0 }, "iterator", sizeof(sequence_iterator), 0, iterator_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, iterator_traverse, iterator_clear, 0, 0, 0, 0 };

PyObject* PyObject_GetIter(PyObject* object)
{
    if (Py_TYPE(object)->tp_iter != NULL)
        return Py_TYPE(object)->tp_iter(object);
    if (Py_TYPE(object) == &iterator_type)
        return Py_NewRef(object);
    if (PyObject_Length(object) < 0)
        return NULL;
    sequence_iterator* result = (sequence_iterator*)_PyGCAlloc(&iterator_type, sizeof(sequence_iterator));
    if (result != NULL)
        result->source = Py_NewRef(object);
    return (PyObject*)result;
}

PyObject* PyIter_Next(PyObject* object)
{
    if (Py_TYPE(object)->tp_iternext != NULL)
    {
        PyObject* result = Py_TYPE(object)->tp_iternext(object);
        if (result == NULL && PyErr_ExceptionMatches(PyExc_StopIteration))
            PyErr_Clear();
        return result;
    }
    if (Py_TYPE(object) != &iterator_type)
        return _PyErrorString(PyExc_TypeError, "expected iterator");
    sequence_iterator* iterator = (sequence_iterator*)object;
    PyObject* source = iterator->source;
    if (source == NULL)
        return NULL;
    if (PyDict_Check(source))
    {
        PyObject* key;
        if (PyDict_Next(source, &iterator->index, &key, NULL))
            return Py_NewRef(key);
    }
    else if (iterator->index < PyObject_Length(source))
    {
        PyObject* key = PyLong_FromLongLong(iterator->index++);
        PyObject* result = key == NULL ? NULL : PyObject_GetItem(source, key);
        Py_XDECREF(key);
        return result;
    }
    Py_CLEAR(iterator->source);
    return NULL;
}

static PyObject* list_append(PyObject* self, PyObject* value)
{
    if (PyList_Append(self, value) < 0)
        return NULL;
    Py_RETURN_NONE;
}

static PyMethodDef list_methods[] = { { "append", list_append, METH_O, NULL }, { NULL, NULL, 0, NULL } };

PyObject* PyObject_GetAttr(PyObject* object, PyObject* name)
{
    if (!PyUnicode_Check(name))
        return _PyErrorString(PyExc_TypeError, "attribute name must be a string");
    if (Py_TYPE(object)->tp_getattro != NULL)
        return Py_TYPE(object)->tp_getattro(object, name);
    return PyObject_GetAttrString(object, PyUnicode_AsUTF8(name));
}

int PyObject_SetAttr(PyObject* object, PyObject* name, PyObject* value)
{
    if (!PyUnicode_Check(name))
    {
        PyErr_SetString(PyExc_TypeError, "attribute name must be a string");
        return -1;
    }
    if (Py_TYPE(object)->tp_setattro != NULL)
        return Py_TYPE(object)->tp_setattro(object, name, value);
    return PyObject_SetAttrString(object, PyUnicode_AsUTF8(name), value);
}

PyObject* PyObject_GetAttrString(PyObject* object, const char* name)
{
    if (Py_TYPE(object)->tp_getattro != NULL)
    {
        PyObject* key = PyUnicode_FromString(name);
        PyObject* result = key == NULL ? NULL : Py_TYPE(object)->tp_getattro(object, key);
        Py_XDECREF(key);
        return result;
    }
    if (Py_TYPE(object) == &PyModule_Type)
    {
        PyObject* value = PyDict_GetItemString(((_PyModule*)object)->dict, name);
        if (value != NULL)
            return Py_NewRef(value);
        if (PyErr_Occurred() != NULL)
            return NULL;
    }
    if (PyType_IsSubtype(Py_TYPE(object), (PyTypeObject*)PyExc_StopIteration) && strcmp(name, "value") == 0)
    {
        PyObject* args = ((_PyException*)object)->args;
        return Py_NewRef(args == NULL || PyTuple_Size(args) == 0 ? Py_None : PyTuple_GetItem(args, 0));
    }
    if (PyType_IsSubtype(Py_TYPE(object), (PyTypeObject*)PyExc_BaseException) && strcmp(name, "args") == 0)
    {
        PyObject* args = ((_PyException*)object)->args;
        return args == NULL ? PyTuple_New(0) : Py_NewRef(args);
    }
    PyMethodDef* methods = PyList_Check(object) ? list_methods : Py_TYPE(object)->tp_methods;
    if (methods != NULL)
    {
        while (methods->ml_name != NULL)
        {
            if (strcmp(methods->ml_name, name) == 0)
                return PyCFunction_New(methods, object);
            ++methods;
        }
    }
    return _PyErrorString(PyExc_AttributeError, name);
}

int PyObject_SetAttrString(PyObject* object, const char* name, PyObject* value)
{
    if (Py_TYPE(object)->tp_setattro != NULL)
    {
        PyObject* key = PyUnicode_FromString(name);
        int result = key == NULL ? -1 : Py_TYPE(object)->tp_setattro(object, key, value);
        Py_XDECREF(key);
        return result;
    }
    if (Py_TYPE(object) == &PyModule_Type)
        return PyDict_SetItemString(((_PyModule*)object)->dict, name, value);
    PyErr_SetString(PyExc_AttributeError, name);
    return -1;
}
