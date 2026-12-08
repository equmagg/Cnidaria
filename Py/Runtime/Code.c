#include "Runtime.h"

static int code_traverse(PyObject* object, visitproc visit, void* data)
{
    _PyCode* code = (_PyCode*)object;
    int i;
    for (i = 0; code->constants != NULL && i < code->definition->constant_count; ++i)
    {
        int result = _PyVisit(code->constants[i], visit, data);
        if (result != 0)
            return result;
    }
    return 0;
}

static int code_clear(PyObject* object)
{
    _PyCode* code = (_PyCode*)object;
    int i;
    for (i = 0; code->constants != NULL && i < code->definition->constant_count; ++i)
        Py_CLEAR(code->constants[i]);
    return 0;
}

static void code_dealloc(PyObject* object)
{
    _PyCode* code = (_PyCode*)object;
    code_clear(object);
    int i;
    for (i = 0; code->names != NULL && i < code->definition->name_count; ++i)
        Py_XDECREF(code->names[i]);
    free(code->constants);
    free(code->names);
    _PyGCFree(object);
}

PyTypeObject _PyCode_Type = { { { -1, &PyType_Type }, 0 }, "code", sizeof(_PyCode), 0, code_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, code_traverse, code_clear, 0, 0, 0, 0 };

static PyObject* constant_new(const _PyConstantDef* constant)
{
    switch (constant->kind)
    {
        case 0: return Py_NewRef(Py_None);
        case 1: return PyBool_FromLong((long)constant->size);
        case 2: return PyLong_FromString(constant->text, NULL, 10);
        case 3:
        {
            double value;
            memcpy(&value, &constant->float_bits, sizeof(double));
            return PyFloat_FromDouble(value);
        }
        case 5: return PyUnicode_FromStringAndSize(constant->text, constant->size);
        case 7:
        {
            PyObject* result = PyTuple_New(constant->size);
            if (result == NULL)
                return NULL;
            Py_ssize_t i;
            for (i = 0; i < constant->size; ++i)
            {
                PyObject* item = constant_new(&constant->items[i]);
                if (item == NULL)
                {
                    Py_DECREF(result);
                    return NULL;
                }
                ((_PySequence*)result)->items[i] = item;
            }
            return result;
        }
        case 9: return _PyCodeNew(constant->code);
    }
    return _PyErrorString(PyExc_NotImplementedError, "unsupported constant kind");
}

PyObject* _PyCodeNew(const _PyCodeDef* definition)
{
    _PyCode* code = (_PyCode*)_PyGCAlloc(&_PyCode_Type, sizeof(_PyCode));
    if (code == NULL)
        return NULL;
    code->definition = definition;
    code->constants = (PyObject**)calloc((size_t)definition->constant_count + 1, sizeof(PyObject*));
    code->names = (PyObject**)calloc((size_t)definition->name_count + 1, sizeof(PyObject*));
    if (code->constants == NULL || code->names == NULL)
    {
        Py_DECREF(code);
        return PyErr_NoMemory();
    }
    int i;
    for (i = 0; i < definition->constant_count; ++i)
    {
        code->constants[i] = constant_new(&definition->constants[i]);
        if (code->constants[i] == NULL)
        {
            Py_DECREF(code);
            return NULL;
        }
    }
    for (i = 0; i < definition->name_count; ++i)
    {
        code->names[i] = PyUnicode_FromString(definition->names[i]);
        if (code->names[i] == NULL)
        {
            Py_DECREF(code);
            return NULL;
        }
    }
    return (PyObject*)code;
}

static int function_traverse(PyObject* object, visitproc visit, void* data)
{
    _PyFunction* function = (_PyFunction*)object;
    int result = _PyVisit((PyObject*)function->code, visit, data);
    if (result == 0) result = _PyVisit(function->globals, visit, data);
    if (result == 0) result = _PyVisit(function->defaults, visit, data);
    if (result == 0) result = _PyVisit(function->keyword_defaults, visit, data);
    if (result == 0) result = _PyVisit(function->closure, visit, data);
    return result;
}

static int function_clear(PyObject* object)
{
    _PyFunction* function = (_PyFunction*)object;
    Py_CLEAR(function->code);
    Py_CLEAR(function->globals);
    Py_CLEAR(function->defaults);
    Py_CLEAR(function->keyword_defaults);
    Py_CLEAR(function->closure);
    return 0;
}

static void function_dealloc(PyObject* object)
{
    function_clear(object);
    _PyGCFree(object);
}

PyObject** _PyFrameNew(const _PyCodeDef* definition)
{
    size_t slots = (size_t)definition->local_count + (size_t)definition->stack_size + 1;
    if (slots > SIZE_MAX / sizeof(PyObject*))
    {
        PyErr_NoMemory();
        return NULL;
    }
    PyObject** result = (PyObject**)calloc(slots, sizeof(PyObject*));
    if (result == NULL)
        PyErr_NoMemory();
    return result;
}

static PyObject* function_call(PyObject* object, PyObject* const* args, size_t nargsf, PyObject* names)
{
    _PyFunction* function = (_PyFunction*)object;
    const _PyCodeDef* definition = function->code->definition;
    Py_ssize_t count = PyVectorcall_NARGS(nargsf);
    Py_ssize_t keywords = names == NULL ? 0 : PyTuple_Size(names);
    PyObject** locals = _PyFrameNew(definition);
    if (locals == NULL)
        return NULL;
    int arguments = definition->argument_count;
    int keyword_only = definition->keyword_only;
    int varargs = arguments + keyword_only;
    int varkw = varargs + ((definition->flags & 4) != 0);
    Py_ssize_t i;
    for (i = 0; i < count && i < arguments; ++i)
        locals[i] = Py_NewRef(args[i]);
    if ((definition->flags & 4) != 0)
    {
        Py_ssize_t extra = count > arguments ? count - arguments : 0;
        locals[varargs] = PyTuple_New(extra);
        if (locals[varargs] == NULL)
            goto failure;
        for (i = 0; i < extra; ++i)
            ((_PySequence*)locals[varargs])->items[i] = Py_NewRef(args[arguments + i]);
    }
    else if (count > arguments)
    {
        PyErr_SetString(PyExc_TypeError, "too many positional arguments");
        goto failure;
    }
    if ((definition->flags & 8) != 0)
    {
        locals[varkw] = PyDict_New();
        if (locals[varkw] == NULL)
            goto failure;
    }
    for (i = 0; i < keywords; ++i)
    {
        PyObject* name = PyTuple_GetItem(names, i);
        const char* text = PyUnicode_AsUTF8(name);
        if (text == NULL)
            goto failure;
        int slot;
        for (slot = definition->positional_only; slot < arguments + keyword_only; ++slot)
            if (strcmp(definition->locals[slot], text) == 0)
                break;
        if (slot < arguments + keyword_only)
        {
            if (locals[slot] != NULL)
            {
                PyErr_SetString(PyExc_TypeError, "multiple values for argument");
                goto failure;
            }
            locals[slot] = Py_NewRef(args[count + i]);
        }
        else if ((definition->flags & 8) != 0)
        {
            if (PyDict_SetItem(locals[varkw], name, args[count + i]) < 0)
                goto failure;
        }
        else
        {
            PyErr_SetString(PyExc_TypeError, "unexpected keyword argument");
            goto failure;
        }
    }
    int defaults = function->defaults == NULL ? 0 : (int)Py_SIZE(function->defaults);
    for (i = 0; i < arguments + keyword_only; ++i)
    {
        if (locals[i] != NULL)
            continue;
        PyObject* value = NULL;
        if (i < arguments && i >= arguments - defaults)
            value = ((_PySequence*)function->defaults)->items[i - (arguments - defaults)];
        else if (i >= arguments && function->keyword_defaults != NULL)
            value = PyDict_GetItemString(function->keyword_defaults, definition->locals[i]);
        if (value == NULL)
        {
            if (PyErr_Occurred() == NULL)
                PyErr_SetString(PyExc_TypeError, "missing required argument");
            goto failure;
        }
        locals[i] = Py_NewRef(value);
    }
    int free_index = 0;
    for (i = 0; i < definition->local_count; ++i)
    {
        if ((definition->local_kinds[i] & 128) != 0)
        {
            if (function->closure == NULL || free_index >= Py_SIZE(function->closure))
            {
                PyErr_SetString(PyExc_RuntimeError, "missing function closure");
                goto failure;
            }
            locals[i] = Py_NewRef(((_PySequence*)function->closure)->items[free_index++]);
        }
    }
    return _PyEval(function->code, function->globals, locals);
failure:
    for (i = 0; i < definition->local_count; ++i)
        Py_XDECREF(locals[i]);
    free(locals);
    return NULL;
}

PyTypeObject _PyFunction_Type = { { { -1, &PyType_Type }, 0 }, "function", sizeof(_PyFunction), 0, function_dealloc, offsetof(_PyFunction, vectorcall), 0, PyVectorcall_Call, 0, Py_TPFLAGS_HAVE_GC | Py_TPFLAGS_HAVE_VECTORCALL, 0, function_traverse, function_clear, 0, 0, 0, 0 };

PyObject* _PyFunctionNew(_PyCode* code, PyObject* globals)
{
    _PyFunction* function = (_PyFunction*)_PyGCAlloc(&_PyFunction_Type, sizeof(_PyFunction));
    if (function != NULL)
    {
        function->code = (_PyCode*)Py_NewRef((PyObject*)code);
        function->globals = Py_NewRef(globals);
        function->vectorcall = function_call;
    }
    return (PyObject*)function;
}

static int cell_traverse(PyObject* object, visitproc visit, void* data) { return _PyVisit(((_PyCell*)object)->value, visit, data); }
static int cell_clear(PyObject* object) { Py_CLEAR(((_PyCell*)object)->value); return 0; }
static void cell_dealloc(PyObject* object) { cell_clear(object); _PyGCFree(object); }
PyTypeObject _PyCell_Type = { { { -1, &PyType_Type }, 0 }, "cell", sizeof(_PyCell), 0, cell_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, cell_traverse, cell_clear, 0, 0, 0, 0 };
