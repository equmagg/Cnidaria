#include "Runtime.h"

static PyObject* builtin_print(PyObject* self, PyObject* const* args, Py_ssize_t count, PyObject* names)
{
    const char* separator = " ";
    const char* end = "\n";
    Py_ssize_t i;
    Py_ssize_t keywords = names == NULL ? 0 : PyTuple_Size(names);
    for (i = 0; i < keywords; ++i)
    {
        const char* name = PyUnicode_AsUTF8(PyTuple_GetItem(names, i));
        if (name == NULL)
            return NULL;
        if (strcmp(name, "sep") == 0)
        {
            if (args[count + i] != Py_None)
                separator = PyUnicode_AsUTF8(args[count + i]);
        }
        else if (strcmp(name, "end") == 0)
        {
            if (args[count + i] != Py_None)
                end = PyUnicode_AsUTF8(args[count + i]);
        }
        else
            return _PyErrorString(PyExc_TypeError, "unexpected print keyword");
    }
    if (separator == NULL || end == NULL)
        return NULL;
    for (i = 0; i < count; ++i)
    {
        PyObject* text = PyObject_Str(args[i]);
        if (text == NULL)
            return NULL;
        if (i != 0)
            printf("%s", separator);
        _PyString* string = (_PyString*)text;
        Py_ssize_t offset = 0;
        while (offset < string->size)
        {
            int written = printf("%s", string->data + offset);
            if (written < 0)
            {
                Py_DECREF(text);
                return _PyErrorString(PyExc_RuntimeError, "output failed");
            }
            offset += written;
            if (offset < string->size)
            {
                putchar(0);
                ++offset;
            }
        }
        Py_DECREF(text);
    }
    printf("%s", end);
    Py_RETURN_NONE;
}

static PyObject* builtin_len(PyObject* self, PyObject* object)
{
    Py_ssize_t length = PyObject_Length(object);
    return length < 0 ? NULL : PyLong_FromLongLong(length);
}

static PyObject* builtin_bool(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count > 1)
        return _PyErrorString(PyExc_TypeError, "bool takes at most one argument");
    int truth = count == 0 ? 0 : PyObject_IsTrue(args[0]);
    return truth < 0 ? NULL : PyBool_FromLong(truth);
}

static PyObject* builtin_int(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count == 0)
        return PyLong_FromLong(0);
    if (count > 2)
        return _PyErrorString(PyExc_TypeError, "int takes at most two arguments");
    if (PyUnicode_Check(args[0]))
    {
        long base = count == 2 ? PyLong_AsLong(args[1]) : 10;
        if (PyErr_Occurred() != NULL)
            return NULL;
        return PyLong_FromString(PyUnicode_AsUTF8(args[0]), NULL, (int)base);
    }
    if (count != 1)
        return _PyErrorString(PyExc_TypeError, "explicit base requires string");
    if (PyFloat_Check(args[0]))
        return PyLong_FromDouble(((_PyFloat*)args[0])->value);
    if (Py_TYPE(args[0]) == &PyLong_Type)
        return Py_NewRef(args[0]);
    if (Py_TYPE(args[0]) == &PyBool_Type)
        return PyLong_FromLong(args[0] == Py_True);
    return _PyErrorString(PyExc_TypeError, "cannot convert to int");
}

static PyObject* builtin_float(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count > 1)
        return _PyErrorString(PyExc_TypeError, "float takes at most one argument");
    double value = count == 0 ? 0 : PyFloat_AsDouble(args[0]);
    return PyErr_Occurred() == NULL ? PyFloat_FromDouble(value) : NULL;
}

static PyObject* builtin_str(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count > 1)
        return _PyErrorString(PyExc_TypeError, "str takes at most one argument");
    return count == 0 ? PyUnicode_FromString("") : PyObject_Str(args[0]);
}

static PyObject* builtin_repr(PyObject* self, PyObject* object) { return PyObject_Repr(object); }
static PyObject* builtin_iter(PyObject* self, PyObject* object) { return PyObject_GetIter(object); }

static PyObject* builtin_next(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count < 1 || count > 2)
        return _PyErrorString(PyExc_TypeError, "next takes one or two arguments");
    PyObject* result = _PyIterSend(args[0], Py_None);
    if (result != NULL || (PyErr_Occurred() != NULL && !PyErr_ExceptionMatches(PyExc_StopIteration)))
        return result;
    if (count == 2)
    {
        PyErr_Clear();
        return Py_NewRef(args[1]);
    }
    if (PyErr_Occurred() == NULL)
        PyErr_SetObject(PyExc_StopIteration, NULL);
    return NULL;
}

static PyObject* materialize(PyObject* const* args, Py_ssize_t count, int tuple)
{
    if (count > 1)
        return _PyErrorString(PyExc_TypeError, "expected at most one argument");
    PyObject* result = PyList_New(0);
    if (result == NULL || count == 0)
    {
        if (result != NULL && tuple)
            Py_SET_TYPE(result, &PyTuple_Type);
        return result;
    }
    PyObject* iterator = PyObject_GetIter(args[0]);
    if (iterator == NULL)
    {
        Py_DECREF(result);
        return NULL;
    }
    PyObject* value;
    while ((value = PyIter_Next(iterator)) != NULL)
    {
        int added = PyList_Append(result, value);
        Py_DECREF(value);
        if (added < 0)
            break;
    }
    Py_DECREF(iterator);
    if (PyErr_Occurred() != NULL)
        Py_CLEAR(result);
    else if (tuple)
        Py_SET_TYPE(result, &PyTuple_Type);
    return result;
}

static PyObject* builtin_list(PyObject* self, PyObject* const* args, Py_ssize_t count) { return materialize(args, count, 0); }
static PyObject* builtin_tuple(PyObject* self, PyObject* const* args, Py_ssize_t count) { return materialize(args, count, 1); }
PyObject* PySequence_List(PyObject* iterable) { return materialize(&iterable, 1, 0); }
PyObject* PySequence_Tuple(PyObject* iterable) { return materialize(&iterable, 1, 1); }

static PyObject* builtin_sum(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count < 1 || count > 2)
        return _PyErrorString(PyExc_TypeError, "sum takes one or two arguments");
    PyObject* iterator = PyObject_GetIter(args[0]);
    if (iterator == NULL)
        return NULL;
    PyObject* result = count == 2 ? Py_NewRef(args[1]) : PyLong_FromLong(0);
    PyObject* value;
    while (result != NULL && (value = PyIter_Next(iterator)) != NULL)
    {
        PyObject* next = PyNumber_Add(result, value);
        Py_DECREF(result);
        Py_DECREF(value);
        result = next;
    }
    Py_DECREF(iterator);
    if (PyErr_Occurred() != NULL)
        Py_CLEAR(result);
    return result;
}

static PyObject* builtin_abs(PyObject* self, PyObject* object)
{
    PyObject* zero = PyLong_FromLong(0);
    int negative = PyObject_RichCompareBool(object, zero, Py_LT);
    if (negative < 0)
        return NULL;
    return negative ? PyNumber_Negative(object) : Py_NewRef(object);
}

typedef struct
{
    PyObject_HEAD
    PyObject* start;
    PyObject* stop;
    PyObject* step;
} range_object;

static int range_traverse(PyObject* object, visitproc visit, void* data)
{
    range_object* range = (range_object*)object;
    int result = _PyVisit(range->start, visit, data);
    if (result == 0)
        result = _PyVisit(range->stop, visit, data);
    if (result == 0)
        result = _PyVisit(range->step, visit, data);
    return result;
}

static int range_clear(PyObject* object)
{
    range_object* range = (range_object*)object;
    Py_CLEAR(range->start);
    Py_CLEAR(range->stop);
    Py_CLEAR(range->step);
    return 0;
}

static void range_dealloc(PyObject* object)
{
    range_clear(object);
    _PyGCFree(object);
}

static PyObject* range_next(PyObject* object)
{
    range_object* range = (range_object*)object;
    if (range->start == NULL)
        return NULL;
    int negative = ((_PyLong*)range->step)->count < 0;
    int comparison = _PyLongCompare(range->start, range->stop);
    if (negative ? comparison <= 0 : comparison >= 0)
    {
        Py_CLEAR(range->start);
        return NULL;
    }
    PyObject* next = PyNumber_Add(range->start, range->step);
    if (next == NULL)
        return NULL;
    PyObject* result = range->start;
    range->start = next;
    return result;
}

static PyTypeObject range_iterator_type = { { { -1, &PyType_Type }, 0 }, "range_iterator", sizeof(range_object), 0, range_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, range_traverse, range_clear, 0, 0, Py_NewRef, range_next };

static PyObject* range_iter(PyObject* object)
{
    range_object* range = (range_object*)object;
    range_object* result = (range_object*)_PyGCAlloc(&range_iterator_type, sizeof(range_object));
    if (result != NULL)
    {
        result->start = Py_NewRef(range->start);
        result->stop = Py_NewRef(range->stop);
        result->step = Py_NewRef(range->step);
    }
    return (PyObject*)result;
}

static PyTypeObject range_type = { { { -1, &PyType_Type }, 0 }, "range", sizeof(range_object), 0, range_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, range_traverse, range_clear, 0, 0, range_iter, 0 };

static PyObject* builtin_range(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count < 1 || count > 3)
        return _PyErrorString(PyExc_TypeError, "range takes one to three arguments");
    Py_ssize_t i;
    for (i = 0; i < count; ++i)
        if (!PyLong_Check(args[i]))
            return _PyErrorString(PyExc_TypeError, "range arguments must be integers");
    range_object* range = (range_object*)_PyGCAlloc(&range_type, sizeof(range_object));
    if (range == NULL)
        return NULL;
    range->start = count == 1 ? PyLong_FromLong(0) : PyNumber_Add(args[0], PyLong_FromLong(0));
    range->stop = PyNumber_Add(args[count == 1 ? 0 : 1], PyLong_FromLong(0));
    range->step = count < 3 ? PyLong_FromLong(1) : PyNumber_Add(args[2], PyLong_FromLong(0));
    if (range->start == NULL || range->stop == NULL || range->step == NULL)
    {
        Py_DECREF(range);
        return NULL;
    }
    if (!PyObject_IsTrue(range->step))
    {
        Py_DECREF(range);
        return _PyErrorString(PyExc_ValueError, "range step must not be zero");
    }
    return (PyObject*)range;
}

static PyMethodDef builtins[] = {
    { "print", (PyCFunction)builtin_print, METH_FASTCALL | METH_KEYWORDS, NULL },
    { "len", builtin_len, METH_O, NULL },
    { "bool", (PyCFunction)builtin_bool, METH_FASTCALL, NULL },
    { "int", (PyCFunction)builtin_int, METH_FASTCALL, NULL },
    { "float", (PyCFunction)builtin_float, METH_FASTCALL, NULL },
    { "str", (PyCFunction)builtin_str, METH_FASTCALL, NULL },
    { "repr", builtin_repr, METH_O, NULL },
    { "iter", builtin_iter, METH_O, NULL },
    { "next", (PyCFunction)builtin_next, METH_FASTCALL, NULL },
    { "list", (PyCFunction)builtin_list, METH_FASTCALL, NULL },
    { "tuple", (PyCFunction)builtin_tuple, METH_FASTCALL, NULL },
    { "sum", (PyCFunction)builtin_sum, METH_FASTCALL, NULL },
    { "abs", builtin_abs, METH_O, NULL },
    { "range", (PyCFunction)builtin_range, METH_FASTCALL, NULL },
    { NULL, NULL, 0, NULL }
};

void _PyInitBuiltins(void)
{
    _PyInitClassBuiltins();
    if (PyErr_Occurred() != NULL)
        return;
    PyMethodDef* method = builtins;
    while (method->ml_name != NULL)
    {
        PyObject* function = PyCFunction_New(method, NULL);
        int result = function == NULL ? -1 : PyDict_SetItemString(_PyBuiltins, method->ml_name, function);
        Py_XDECREF(function);
        if (result < 0)
            return;
        ++method;
    }
    PyObject* exceptions[] = { PyExc_BaseException, PyExc_Exception, PyExc_TypeError, PyExc_ValueError, PyExc_OverflowError, PyExc_ZeroDivisionError, PyExc_IndexError, PyExc_KeyError, PyExc_NameError, PyExc_UnboundLocalError, PyExc_RuntimeError, PyExc_SystemError, PyExc_RecursionError, PyExc_MemoryError, PyExc_ImportError, PyExc_AttributeError, PyExc_StopIteration, PyExc_GeneratorExit, PyExc_NotImplementedError, PyExc_AssertionError };
    size_t i;
    for (i = 0; i < sizeof(exceptions) / sizeof(PyObject*); ++i)
        if (PyDict_SetItemString(_PyBuiltins, ((PyTypeObject*)exceptions[i])->tp_name, exceptions[i]) < 0)
            return;
}
