#include "Runtime.h"

static int native_traverse(PyObject* object, visitproc visit, void* data)
{
    return _PyVisit(((_PyNativeFunction*)object)->self, visit, data);
}

static int native_clear(PyObject* object)
{
    Py_CLEAR(((_PyNativeFunction*)object)->self);
    return 0;
}

static void native_dealloc(PyObject* object)
{
    native_clear(object);
    _PyGCFree(object);
}

static PyObject* native_call(PyObject* object, PyObject* const* args, size_t nargsf, PyObject* names)
{
    _PyNativeFunction* function = (_PyNativeFunction*)object;
    Py_ssize_t count = PyVectorcall_NARGS(nargsf);
    Py_ssize_t keywords = names == NULL ? 0 : PyTuple_Size(names);
    int flags = function->method->ml_flags;
    if (keywords != 0 && (flags & METH_KEYWORDS) == 0)
        return _PyErrorString(PyExc_TypeError, "function takes no keyword arguments");
    if (flags == METH_NOARGS || flags == METH_O)
    {
        if (count != (flags == METH_O ? 1 : 0))
            return _PyErrorString(PyExc_TypeError, "incorrect argument count");
        return function->method->ml_meth(function->self, count == 0 ? NULL : args[0]);
    }
    if ((flags & METH_FASTCALL) != 0)
    {
        if ((flags & METH_KEYWORDS) != 0)
            return ((PyObject* (*)(PyObject*, PyObject* const*, Py_ssize_t, PyObject*))function->method->ml_meth)(function->self, args, count, names);
        return ((PyObject* (*)(PyObject*, PyObject* const*, Py_ssize_t))function->method->ml_meth)(function->self, args, count);
    }
    PyObject* tuple = PyTuple_New(count);
    if (tuple == NULL)
        return NULL;
    Py_ssize_t i;
    for (i = 0; i < count; ++i)
        ((_PySequence*)tuple)->items[i] = Py_NewRef(args[i]);
    PyObject* result;
    if ((flags & METH_KEYWORDS) != 0)
    {
        PyObject* kwargs = keywords == 0 ? NULL : PyDict_New();
        if (keywords != 0 && kwargs == NULL)
        {
            Py_DECREF(tuple);
            return NULL;
        }
        for (i = 0; i < keywords; ++i)
            if (PyDict_SetItem(kwargs, PyTuple_GetItem(names, i), args[count + i]) < 0)
                break;
        result = i == keywords ? ((PyCFunctionWithKeywords)function->method->ml_meth)(function->self, tuple, kwargs) : NULL;
        Py_XDECREF(kwargs);
    }
    else
        result = function->method->ml_meth(function->self, tuple);
    Py_DECREF(tuple);
    return result;
}

PyTypeObject PyCFunction_Type = { { { -1, &PyType_Type }, 0 }, "builtin_function_or_method", sizeof(_PyNativeFunction), 0, native_dealloc, offsetof(_PyNativeFunction, vectorcall), 0, PyVectorcall_Call, 0, Py_TPFLAGS_HAVE_GC | Py_TPFLAGS_HAVE_VECTORCALL, 0, native_traverse, native_clear, 0, 0, 0, 0 };

PyObject* PyCFunction_NewEx(PyMethodDef* method, PyObject* self, PyObject* module)
{
    int flags = method->ml_flags;
    if (flags != METH_NOARGS && flags != METH_O && flags != METH_VARARGS && flags != (METH_VARARGS | METH_KEYWORDS) && flags != METH_FASTCALL && flags != (METH_FASTCALL | METH_KEYWORDS))
        return _PyErrorString(PyExc_ValueError, "unsupported method flags");
    _PyNativeFunction* result = (_PyNativeFunction*)_PyGCAlloc(&PyCFunction_Type, sizeof(_PyNativeFunction));
    if (result != NULL)
    {
        result->method = method;
        result->self = Py_XNewRef(self);
        result->vectorcall = native_call;
    }
    return (PyObject*)result;
}

static PyObject* call_result(PyObject* result)
{
    if (result == NULL)
    {
        if (PyErr_Occurred() == NULL)
            PyErr_SetString(PyExc_SystemError, "call returned NULL without an exception");
    }
    else if (PyErr_Occurred() != NULL)
    {
        Py_DECREF(result);
        return _PyErrorString(PyExc_SystemError, "call returned a result with an exception set");
    }
    return result;
}

vectorcallfunc PyVectorcall_Function(PyObject* callable)
{
    PyTypeObject* type = Py_TYPE(callable);
    if ((type->tp_flags & Py_TPFLAGS_HAVE_VECTORCALL) == 0)
        return NULL;
    return *(vectorcallfunc*)((char*)callable + type->tp_vectorcall_offset);
}

int PyCallable_Check(PyObject* object)
{
    return object != NULL && (Py_TYPE(object)->tp_call != NULL || PyVectorcall_Function(object) != NULL);
}

PyObject* PyVectorcall_Call(PyObject* callable, PyObject* args, PyObject* kwargs)
{
    if (PyVectorcall_Function(callable) == NULL)
        return _PyErrorString(PyExc_TypeError, "object has no vectorcall function");
    return PyObject_Call(callable, args, kwargs);
}

PyObject* PyObject_Vectorcall(PyObject* callable, PyObject* const* args, size_t nargsf, PyObject* names)
{
    PyTypeObject* type = Py_TYPE(callable);
    vectorcallfunc function = PyVectorcall_Function(callable);
    if (function != NULL)
        return call_result(function(callable, args, nargsf, names));
    if (type->tp_call == NULL)
        return _PyErrorString(PyExc_TypeError, "object is not callable");
    Py_ssize_t count = PyVectorcall_NARGS(nargsf);
    PyObject* tuple = PyTuple_New(count);
    PyObject* kwargs = names == NULL ? NULL : PyDict_New();
    if (tuple == NULL || (names != NULL && kwargs == NULL))
    {
        Py_XDECREF(tuple);
        Py_XDECREF(kwargs);
        return NULL;
    }
    Py_ssize_t i;
    for (i = 0; i < count; ++i)
        ((_PySequence*)tuple)->items[i] = Py_NewRef(args[i]);
    if (names != NULL)
    {
        for (i = 0; i < PyTuple_Size(names); ++i)
        {
            if (PyDict_SetItem(kwargs, PyTuple_GetItem(names, i), args[count + i]) < 0)
            {
                Py_DECREF(tuple);
                Py_DECREF(kwargs);
                return NULL;
            }
        }
    }
    PyObject* result = type->tp_call(callable, tuple, kwargs);
    Py_DECREF(tuple);
    Py_XDECREF(kwargs);
    return call_result(result);
}

PyObject* PyObject_Call(PyObject* callable, PyObject* args, PyObject* kwargs)
{
    if (!PyTuple_Check(args) || (kwargs != NULL && !PyDict_Check(kwargs)))
        return _PyErrorString(PyExc_TypeError, "call requires tuple args and dict kwargs");
    Py_ssize_t count = Py_SIZE(args);
    Py_ssize_t keywords = kwargs == NULL ? 0 : PyDict_Size(kwargs);
    if (keywords == 0)
        return PyObject_Vectorcall(callable, ((_PySequence*)args)->items, (size_t)count, NULL);
    if (count > PTRDIFF_MAX - keywords || (size_t)(count + keywords) > SIZE_MAX / sizeof(PyObject*))
        return PyErr_NoMemory();
    PyObject* names = PyTuple_New(keywords);
    PyObject** values = (PyObject**)malloc((size_t)(count + keywords) * sizeof(PyObject*));
    if (names == NULL || values == NULL)
    {
        Py_XDECREF(names);
        free(values);
        return PyErr_NoMemory();
    }
    memcpy(values, ((_PySequence*)args)->items, (size_t)count * sizeof(PyObject*));
    Py_ssize_t position = 0;
    Py_ssize_t index = 0;
    PyObject* key;
    PyObject* value;
    while (PyDict_Next(kwargs, &position, &key, &value))
    {
        if (!PyUnicode_Check(key))
        {
            Py_DECREF(names);
            free(values);
            return _PyErrorString(PyExc_TypeError, "keywords must be strings");
        }
        ((_PySequence*)names)->items[index] = Py_NewRef(key);
        values[count + index++] = value;
    }
    PyObject* result = PyObject_Vectorcall(callable, values, (size_t)count, names);
    Py_DECREF(names);
    free(values);
    return result;
}

PyObject* PyObject_CallObject(PyObject* callable, PyObject* args)
{
    return args == NULL ? PyObject_CallNoArgs(callable) : PyObject_Call(callable, args, NULL);
}

PyObject* PyObject_CallNoArgs(PyObject* callable) { return PyObject_Vectorcall(callable, NULL, 0, NULL); }
PyObject* PyObject_CallOneArg(PyObject* callable, PyObject* arg) { return PyObject_Vectorcall(callable, &arg, 1, NULL); }

int PyArg_ParseTuple(PyObject* args, const char* format, ...)
{
    Py_ssize_t count = PyTuple_Size(args);
    if (count < 0)
        return 0;
    va_list arguments;
    va_start(arguments, format);
    Py_ssize_t index = 0;
    int optional = 0;
    int success = 1;
    while (*format != 0 && *format != ':' && *format != ';')
    {
        char code = *format++;
        if (code == ' ' || code == ',' || code == '\t')
            continue;
        if (code == '|')
        {
            optional = 1;
            continue;
        }
        if (index >= count)
        {
            if (!optional)
                success = 0;
            break;
        }
        PyObject* value = ((_PySequence*)args)->items[index++];
        switch (code)
        {
            case 'O': *va_arg(arguments, PyObject**) = value; break;
            case 'i':
            {
                long converted = PyLong_AsLong(value);
                if (converted < INT_MIN || converted > INT_MAX)
                    PyErr_SetString(PyExc_OverflowError, "integer does not fit in int");
                *va_arg(arguments, int*) = (int)converted;
                break;
            }
            case 'l': *va_arg(arguments, long*) = PyLong_AsLong(value); break;
            case 'L': *va_arg(arguments, long long*) = PyLong_AsLongLong(value); break;
            case 'n': *va_arg(arguments, Py_ssize_t*) = PyLong_AsSsize_t(value); break;
            case 'd': *va_arg(arguments, double*) = PyFloat_AsDouble(value); break;
            case 'p': *va_arg(arguments, int*) = PyObject_IsTrue(value); break;
            case 's':
            {
                Py_ssize_t length;
                const char* text = PyUnicode_AsUTF8AndSize(value, &length);
                *va_arg(arguments, const char**) = text;
                if (*format == '#')
                {
                    ++format;
                    *va_arg(arguments, Py_ssize_t*) = length;
                }
                else if (text != NULL && memchr(text, 0, (size_t)length) != NULL)
                    PyErr_SetString(PyExc_ValueError, "embedded null character");
                break;
            }
            default:
                PyErr_SetString(PyExc_ValueError, "unsupported argument format");
                break;
        }
        if (PyErr_Occurred() != NULL)
        {
            success = 0;
            break;
        }
    }
    va_end(arguments);
    if (index != count)
        success = 0;
    if (!success && PyErr_Occurred() == NULL)
        PyErr_SetString(PyExc_TypeError, "incorrect argument count");
    return success;
}

PyObject* Py_BuildValue(const char* format, ...)
{
    PyObject* list = PyList_New(0);
    if (list == NULL)
        return NULL;
    va_list arguments;
    va_start(arguments, format);
    int tuple = *format == '(';
    if (tuple)
        ++format;
    while (*format != 0 && *format != ')')
    {
        char code = *format++;
        PyObject* value = NULL;
        if (code == ' ' || code == ',')
            continue;
        switch (code)
        {
            case 'i': value = PyLong_FromLong(va_arg(arguments, int)); break;
            case 'l': value = PyLong_FromLong(va_arg(arguments, long)); break;
            case 'L': value = PyLong_FromLongLong(va_arg(arguments, long long)); break;
            case 'n': value = PyLong_FromLongLong(va_arg(arguments, Py_ssize_t)); break;
            case 'd': value = PyFloat_FromDouble(va_arg(arguments, double)); break;
            case 'O': value = Py_XNewRef(va_arg(arguments, PyObject*)); break;
            case 'N': value = va_arg(arguments, PyObject*); break;
            case 's':
            {
                const char* text = va_arg(arguments, const char*);
                if (*format == '#')
                {
                    ++format;
                    Py_ssize_t size = va_arg(arguments, Py_ssize_t);
                    value = text == NULL ? Py_NewRef(Py_None) : PyUnicode_FromStringAndSize(text, size);
                }
                else
                    value = text == NULL ? Py_NewRef(Py_None) : PyUnicode_FromString(text);
                break;
            }
            default: PyErr_SetString(PyExc_ValueError, "unsupported value format"); break;
        }
        if (value == NULL || PyList_Append(list, value) < 0)
        {
            Py_XDECREF(value);
            Py_DECREF(list);
            va_end(arguments);
            return NULL;
        }
        Py_DECREF(value);
    }
    va_end(arguments);
    PyObject* result;
    Py_ssize_t size = Py_SIZE(list);
    if (!tuple && size < 2)
        result = Py_NewRef(size == 0 ? Py_None : ((_PySequence*)list)->items[0]);
    else
    {
        result = PyTuple_New(size);
        if (result != NULL)
        {
            Py_ssize_t i;
            for (i = 0; i < size; ++i)
                ((_PySequence*)result)->items[i] = Py_NewRef(((_PySequence*)list)->items[i]);
        }
    }
    Py_DECREF(list);
    return result;
}

static int module_traverse(PyObject* object, visitproc visit, void* data)
{
    _PyModule* module = (_PyModule*)object;
    int result = _PyVisit(module->dict, visit, data);
    if (result != 0)
        return result;
    if (module->definition != NULL && module->definition->m_traverse != NULL &&
        (module->definition->m_size <= 0 || module->state != NULL))
        return module->definition->m_traverse(object, visit, data);
    return 0;
}

static int module_clear(PyObject* object)
{
    _PyModule* module = (_PyModule*)object;
    if (module->definition != NULL && module->definition->m_clear != NULL &&
        (module->definition->m_size <= 0 || module->state != NULL))
    {
        int result = module->definition->m_clear(object);
        if (result != 0)
            return result;
    }
    Py_CLEAR(module->dict);
    return 0;
}

static void module_dealloc(PyObject* object)
{
    _PyModule* module = (_PyModule*)object;
    if (module->definition != NULL && module->definition->m_free != NULL)
        module->definition->m_free(object);
    module_clear(object);
    PyMem_Free(module->state);
    _PyGCFree(object);
}

PyTypeObject PyModule_Type = { { { -1, &PyType_Type }, 0 }, "module", sizeof(_PyModule), 0, module_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, module_traverse, module_clear, 0, 0, 0, 0 };

PyObject* PyModule_New(const char* name)
{
    _PyModule* module = (_PyModule*)_PyGCAlloc(&PyModule_Type, sizeof(_PyModule));
    if (module == NULL)
        return NULL;
    module->dict = PyDict_New();
    PyObject* text = PyUnicode_FromString(name);
    int result = module->dict == NULL || text == NULL ? -1 : PyDict_SetItemString(module->dict, "__name__", text);
    Py_XDECREF(text);
    if (result < 0)
    {
        Py_DECREF(module);
        return NULL;
    }
    return (PyObject*)module;
}

PyObject* PyModule_GetDict(PyObject* module)
{
    if (Py_TYPE(module) != &PyModule_Type)
        return _PyErrorString(PyExc_TypeError, "expected module");
    return ((_PyModule*)module)->dict;
}

int PyModule_AddObjectRef(PyObject* module, const char* name, PyObject* value)
{
    PyObject* dict = PyModule_GetDict(module);
    return dict == NULL ? -1 : PyDict_SetItemString(dict, name, value);
}

int PyModule_AddObject(PyObject* module, const char* name, PyObject* value)
{
    int result = PyModule_AddObjectRef(module, name, value);
    if (result == 0)
        Py_DECREF(value);
    return result;
}

int PyModule_AddIntConstant(PyObject* module, const char* name, long value)
{
    PyObject* object = PyLong_FromLong(value);
    if (object == NULL)
        return -1;
    int result = PyModule_AddObjectRef(module, name, object);
    Py_DECREF(object);
    return result;
}

void* PyModule_GetState(PyObject* module)
{
    if (Py_TYPE(module) != &PyModule_Type)
    {
        PyErr_SetString(PyExc_TypeError, "expected module");
        return NULL;
    }
    return ((_PyModule*)module)->state;
}

PyModuleDef* PyModule_GetDef(PyObject* module)
{
    if (Py_TYPE(module) != &PyModule_Type)
    {
        PyErr_SetString(PyExc_TypeError, "expected module");
        return NULL;
    }
    return ((_PyModule*)module)->definition;
}

const char* PyModule_GetName(PyObject* module)
{
    PyObject* dict = PyModule_GetDict(module);
    if (dict == NULL)
        return NULL;
    PyObject* name = PyDict_GetItemString(dict, "__name__");
    if (name == NULL || !PyUnicode_Check(name))
    {
        PyErr_SetString(PyExc_SystemError, "module has no string name");
        return NULL;
    }
    return PyUnicode_AsUTF8(name);
}

int PyModule_AddFunctions(PyObject* module, PyMethodDef* methods)
{
    while (methods->ml_name != NULL)
    {
        PyObject* function = PyCFunction_New(methods, module);
        int result = function == NULL ? -1 : PyModule_AddObjectRef(module, methods->ml_name, function);
        Py_XDECREF(function);
        if (result < 0)
            return -1;
        ++methods;
    }
    return 0;
}

int PyModule_AddStringConstant(PyObject* module, const char* name, const char* value)
{
    PyObject* text = PyUnicode_FromString(value);
    if (text == NULL)
        return -1;
    int result = PyModule_AddObjectRef(module, name, text);
    Py_DECREF(text);
    return result;
}

PyObject* PyModule_Create(PyModuleDef* definition)
{
    if (definition->m_slots != NULL)
        return _PyErrorString(PyExc_SystemError, "PyModule_Create is incompatible with module slots");
    _PyModule* module = (_PyModule*)PyModule_New(definition->m_name);
    if (module == NULL)
        return NULL;
    module->definition = definition;
    if (definition->m_size > 0)
    {
        module->state = PyMem_Calloc(1, (size_t)definition->m_size);
        if (module->state == NULL)
        {
            Py_DECREF(module);
            return PyErr_NoMemory();
        }
    }
    if ((definition->m_methods != NULL && PyModule_AddFunctions((PyObject*)module, definition->m_methods) < 0) ||
        (definition->m_doc != NULL && PyModule_AddStringConstant((PyObject*)module, "__doc__", definition->m_doc) < 0))
    {
        Py_DECREF(module);
        return NULL;
    }
    return (PyObject*)module;
}

typedef struct init_entry
{
    struct init_entry* next;
    char* name;
    PyObject* (*init)(void);
} init_entry;

static init_entry* init_table;

int PyImport_AppendInittab(const char* name, PyObject* (*init)(void))
{
    if (Py_IsInitialized())
        return -1;
    init_entry* entry;
    for (entry = init_table; entry != NULL; entry = entry->next)
        if (strcmp(entry->name, name) == 0)
        {
            entry->init = init;
            return 0;
        }
    entry = (init_entry*)malloc(sizeof(init_entry));
    if (entry == NULL)
        return -1;
    size_t size = strlen(name) + 1;
    entry->name = (char*)malloc(size);
    if (entry->name == NULL)
    {
        free(entry);
        return -1;
    }
    memcpy(entry->name, name, size);
    entry->init = init;
    entry->next = init_table;
    init_table = entry;
    return 0;
}

PyObject* PyImport_ImportModule(const char* name)
{
    if (!Py_IsInitialized())
        return _PyErrorString(PyExc_RuntimeError, "interpreter is not initialized");
    PyObject* module = PyDict_GetItemString(_PyModules, name);
    if (module != NULL)
        return Py_NewRef(module);
    if (PyErr_Occurred() != NULL)
        return NULL;
    PyObject* parent = NULL;
    const char* dot = strrchr(name, '.');
    if (dot != NULL)
    {
        PyObject* prefix = PyUnicode_FromStringAndSize(name, dot - name);
        if (prefix == NULL)
            return NULL;
        parent = PyImport_ImportModule(PyUnicode_AsUTF8(prefix));
        Py_DECREF(prefix);
        if (parent == NULL)
            return NULL;
    }
    init_entry* entry;
    for (entry = init_table; entry != NULL; entry = entry->next)
        if (strcmp(entry->name, name) == 0)
            break;
    module = entry == NULL ? _PyImportEmbedded(name) : entry->init();
    if (module != NULL && (PyDict_SetItemString(_PyModules, name, module) < 0 ||
        (parent != NULL && PyObject_SetAttrString(parent, dot + 1, module) < 0)))
        Py_CLEAR(module);
    Py_XDECREF(parent);
    return module;
}

PyObject* _PyImport(const char* name, PyObject* globals, PyObject* fromlist, Py_ssize_t level)
{
    if (level < 0)
        return _PyErrorString(PyExc_ValueError, "import level must be nonnegative");
    const char* package = "";
    Py_ssize_t size = 0;
    if (level != 0)
    {
        PyObject* value = PyDict_GetItemString(globals, "__package__");
        if (value == NULL || !PyUnicode_Check(value))
            return _PyErrorString(PyExc_ImportError, "relative import has no known parent package");
        package = PyUnicode_AsUTF8AndSize(value, &size);
        while (--level != 0 && size != 0)
        {
            while (size != 0 && package[size - 1] != '.')
                --size;
            if (size != 0)
                --size;
        }
        if (size == 0)
            return _PyErrorString(PyExc_ImportError, "relative import beyond top-level package");
    }
    size_t suffix = strlen(name);
    if ((size_t)size > SIZE_MAX - suffix - 2)
        return PyErr_NoMemory();
    char* full = (char*)malloc((size_t)size + suffix + 2);
    if (full == NULL)
        return PyErr_NoMemory();
    memcpy(full, package, (size_t)size);
    if (size != 0 && suffix != 0)
        full[size++] = '.';
    memcpy(full + size, name, suffix + 1);
    PyObject* module = PyImport_ImportModule(full);
    int from = PyObject_IsTrue(fromlist);
    if (module != NULL && from > 0)
    {
        PyObject* iterator = PyObject_GetIter(fromlist);
        PyObject* item;
        while (iterator != NULL && (item = PyIter_Next(iterator)) != NULL)
        {
            const char* child = PyUnicode_AsUTF8(item);
            if (child != NULL && strcmp(child, "*") != 0 && PyDict_GetItemString(PyModule_GetDict(module), child) == NULL)
            {
                size_t length = strlen(full);
                size_t child_length = strlen(child);
                char* qualified = (char*)malloc(length + child_length + 2);
                if (qualified == NULL)
                    PyErr_NoMemory();
                else
                {
                    memcpy(qualified, full, length);
                    qualified[length] = '.';
                    memcpy(qualified + length + 1, child, child_length + 1);
                    PyObject* imported = PyImport_ImportModule(qualified);
                    Py_XDECREF(imported);
                    free(qualified);
                }
            }
            Py_DECREF(item);
            if (PyErr_Occurred() != NULL)
                break;
        }
        Py_XDECREF(iterator);
    }
    else if (module != NULL && from == 0)
    {
        char* first = strchr(full, '.');
        if (first != NULL)
        {
            *first = 0;
            Py_DECREF(module);
            module = PyImport_ImportModule(full);
        }
    }
    free(full);
    if (PyErr_Occurred() != NULL)
        Py_CLEAR(module);
    return module;
}
