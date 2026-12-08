#include "Runtime.h"

typedef struct
{
    PyObject_HEAD
    PyObject* function;
    PyObject* self;
    vectorcallfunc vectorcall;
} bound_method;

static int method_traverse(PyObject* object, visitproc visit, void* data)
{
    bound_method* method = (bound_method*)object;
    int result = _PyVisit(method->function, visit, data);
    if (result == 0) result = _PyVisit(method->self, visit, data);
    return result;
}

static int method_clear(PyObject* object)
{
    Py_CLEAR(((bound_method*)object)->function);
    Py_CLEAR(((bound_method*)object)->self);
    return 0;
}

static void method_dealloc(PyObject* object)
{
    method_clear(object);
    _PyGCFree(object);
}

static PyObject* method_call(PyObject* object, PyObject* const* args, size_t nargsf, PyObject* names)
{
    bound_method* method = (bound_method*)object;
    Py_ssize_t count = PyVectorcall_NARGS(nargsf);
    Py_ssize_t keywords = names == NULL ? 0 : PyTuple_Size(names);
    // The evaluator reserves a writable slot before arguments for bound calls
    if ((nargsf & PY_VECTORCALL_ARGUMENTS_OFFSET) != 0)
    {
        PyObject** values = (PyObject**)args - 1;
        PyObject* saved = values[0];
        values[0] = method->self;
        PyObject* result = PyObject_Vectorcall(method->function, values, (size_t)count + 1, names);
        values[0] = saved;
        return result;
    }
    if (count > PTRDIFF_MAX - keywords - 1 || (size_t)(count + keywords + 1) > SIZE_MAX / sizeof(PyObject*))
        return PyErr_NoMemory();
    PyObject* small[16];
    PyObject** values = count + keywords < 16 ? small : (PyObject**)malloc((size_t)(count + keywords + 1) * sizeof(PyObject*));
    if (values == NULL)
        return PyErr_NoMemory();
    values[0] = method->self;
    memcpy(values + 1, args, (size_t)(count + keywords) * sizeof(PyObject*));
    PyObject* result = PyObject_Vectorcall(method->function, values, (size_t)count + 1, names);
    if (values != small)
        free(values);
    return result;
}

static PyTypeObject method_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "method", .tp_basicsize = sizeof(bound_method),
    .tp_dealloc = method_dealloc, .tp_vectorcall_offset = offsetof(bound_method, vectorcall),
    .tp_call = PyVectorcall_Call, .tp_flags = Py_TPFLAGS_HAVE_GC | Py_TPFLAGS_HAVE_VECTORCALL,
    .tp_traverse = method_traverse, .tp_clear = method_clear
};

PyObject* PyMethod_New(PyObject* function, PyObject* self)
{
    if (self == NULL)
        return _PyErrorString(PyExc_TypeError, "method requires an instance");
    bound_method* method = (bound_method*)_PyGCAlloc(&method_type, sizeof(bound_method));
    if (method != NULL)
    {
        method->function = Py_NewRef(function);
        method->self = Py_NewRef(self);
        method->vectorcall = method_call;
    }
    return (PyObject*)method;
}

PyObject* _PyTypeLookup(PyTypeObject* type, const char* name)
{
    if (type->tp_mro != NULL)
    {
        Py_ssize_t i;
        for (i = 0; i < PyTuple_Size(type->tp_mro); ++i)
        {
            PyTypeObject* base = (PyTypeObject*)PyTuple_GetItem(type->tp_mro, i);
            PyObject* value = base->tp_dict == NULL ? NULL : PyDict_GetItemString(base->tp_dict, name);
            if (value != NULL || PyErr_Occurred() != NULL)
                return value;
        }
        return NULL;
    }
    while (type != NULL)
    {
        PyObject* value = type->tp_dict == NULL ? NULL : PyDict_GetItemString(type->tp_dict, name);
        if (value != NULL || PyErr_Occurred() != NULL)
            return value;
        type = type->tp_base;
    }
    return NULL;
}

PyObject* _PyBindDescriptor(PyObject* value, PyObject* object, PyTypeObject* owner)
{
    if (Py_TYPE(value) == &_PyFunction_Type)
        return object == NULL ? Py_NewRef(value) : PyMethod_New(value, object);
    if (Py_TYPE(value)->tp_descr_get != NULL)
        return Py_TYPE(value)->tp_descr_get(value, object, (PyObject*)owner);
    PyObject* get = _PyTypeLookup(Py_TYPE(value), "__get__");
    if (get != NULL)
    {
        PyObject* method = _PyBindDescriptor(get, value, Py_TYPE(value));
        if (method == NULL)
            return NULL;
        PyObject* args[2] = { object == NULL ? Py_None : object, (PyObject*)owner };
        PyObject* result = PyObject_Vectorcall(method, args, 2, NULL);
        Py_DECREF(method);
        return result;
    }
    return PyErr_Occurred() == NULL ? Py_NewRef(value) : NULL;
}

PyObject* _PyLookupSpecial(PyObject* object, const char* name)
{
    PyObject* value = _PyTypeLookup(Py_TYPE(object), name);
    return value == NULL ? NULL : _PyBindDescriptor(value, object, Py_TYPE(object));
}

// NotImplemented stands for a type that lacks the method, as it does for one that declines the operands
PyObject* _PyCallSpecial(PyObject* object, const char* name, PyObject* argument)
{
    PyObject* method = _PyLookupSpecial(object, name);
    if (method == NULL)
        return PyErr_Occurred() != NULL ? NULL : Py_NewRef(Py_NotImplemented);
    PyObject* result = argument == NULL ? PyObject_CallNoArgs(method) : PyObject_CallOneArg(method, argument);
    Py_DECREF(method);
    return result;
}

static int data_descriptor(PyObject* value)
{
    return value != NULL && (Py_TYPE(value)->tp_descr_set != NULL ||
        _PyTypeLookup(Py_TYPE(value), "__set__") != NULL || _PyTypeLookup(Py_TYPE(value), "__delete__") != NULL);
}

static PyObject** instance_dict(PyObject* object)
{
    Py_ssize_t offset = Py_TYPE(object)->tp_dictoffset;
    return offset > 0 ? (PyObject**)((char*)object + offset) : NULL;
}

PyObject* PyObject_GenericGetAttr(PyObject* object, PyObject* name)
{
    const char* text = PyUnicode_AsUTF8(name);
    if (text == NULL)
        return NULL;
    PyTypeObject* type = Py_TYPE(object);
    if (strcmp(text, "__class__") == 0)
        return Py_NewRef((PyObject*)type);
    PyObject* value = _PyTypeLookup(type, text);
    if (data_descriptor(value))
        return _PyBindDescriptor(value, object, type);
    PyObject** dict = instance_dict(object);
    if (dict != NULL)
    {
        if (strcmp(text, "__dict__") == 0)
        {
            if (*dict == NULL)
                *dict = PyDict_New();
            return Py_XNewRef(*dict);
        }
        PyObject* item = *dict == NULL ? NULL : PyDict_GetItemWithError(*dict, name);
        if (item != NULL)
            return Py_NewRef(item);
    }
    if (value != NULL)
        return _PyBindDescriptor(value, object, type);
    if (PyType_IsSubtype(type, (PyTypeObject*)PyExc_BaseException))
    {
        PyObject* args = ((_PyException*)object)->args;
        if (strcmp(text, "args") == 0)
            return args == NULL ? PyTuple_New(0) : Py_NewRef(args);
        if (PyType_IsSubtype(type, (PyTypeObject*)PyExc_StopIteration) && strcmp(text, "value") == 0)
            return Py_NewRef(args == NULL || PyTuple_Size(args) == 0 ? Py_None : PyTuple_GetItem(args, 0));
    }
    while (type != NULL)
    {
        PyMethodDef* method = type->tp_methods;
        for (; method != NULL && method->ml_name != NULL; ++method)
            if (strcmp(method->ml_name, text) == 0)
                return PyCFunction_New(method, object);
        type = type->tp_base;
    }
    if (PyErr_Occurred() != NULL)
        return NULL;
    return _PyErrorString(PyExc_AttributeError, text);
}

int PyObject_GenericSetAttr(PyObject* object, PyObject* name, PyObject* value)
{
    const char* text = PyUnicode_AsUTF8(name);
    if (text == NULL)
        return -1;
    PyObject* descriptor = _PyTypeLookup(Py_TYPE(object), text);
    if (data_descriptor(descriptor))
    {
        if (Py_TYPE(descriptor)->tp_descr_set != NULL)
            return Py_TYPE(descriptor)->tp_descr_set(descriptor, object, value);
        PyObject* method = _PyLookupSpecial(descriptor, value == NULL ? "__delete__" : "__set__");
        if (method == NULL)
        {
            if (PyErr_Occurred() == NULL)
                PyErr_SetString(PyExc_AttributeError, "descriptor is read-only");
            return -1;
        }
        PyObject* args[2] = { object, value };
        PyObject* result = PyObject_Vectorcall(method, args, value == NULL ? 1 : 2, NULL);
        Py_DECREF(method);
        if (result == NULL)
            return -1;
        Py_DECREF(result);
        return 0;
    }
    if (PyType_IsSubtype(Py_TYPE(object), (PyTypeObject*)PyExc_BaseException) && strcmp(text, "args") == 0)
    {
        if (value == NULL || !PyTuple_Check(value))
        {
            PyErr_SetString(PyExc_TypeError, "exception args must be a tuple");
            return -1;
        }
        PyObject* old = ((_PyException*)object)->args;
        ((_PyException*)object)->args = Py_NewRef(value);
        Py_XDECREF(old);
        return 0;
    }
    PyObject** dict = instance_dict(object);
    if (dict != NULL && strcmp(text, "__class__") != 0)
    {
        if (strcmp(text, "__dict__") == 0)
        {
            if (value == NULL || !PyDict_Check(value))
            {
                PyErr_SetString(PyExc_TypeError, "__dict__ must be a dictionary");
                return -1;
            }
            PyObject* old = *dict;
            *dict = Py_NewRef(value);
            Py_XDECREF(old);
            return 0;
        }
        if (*dict == NULL && value != NULL)
            *dict = PyDict_New();
        if (*dict != NULL)
        {
            int result = value == NULL ? PyDict_DelItem(*dict, name) : PyDict_SetItem(*dict, name, value);
            if (result == 0 || !PyErr_ExceptionMatches(PyExc_KeyError))
                return result;
        }
    }
    PyErr_SetString(PyExc_AttributeError, text);
    return -1;
}

static PyObject* instance_getattr(PyObject* object, PyObject* name)
{
    PyObject* raw = _PyTypeLookup(Py_TYPE(object), "__getattribute__");
    PyObject* method = raw == NULL || raw == PyDict_GetItemString(PyBaseObject_Type.tp_dict, "__getattribute__") ? NULL : _PyBindDescriptor(raw, object, Py_TYPE(object));
    PyObject* result;
    if (method != NULL)
    {
        result = PyObject_CallOneArg(method, name);
        Py_DECREF(method);
    }
    else
        result = PyErr_Occurred() == NULL ? PyObject_GenericGetAttr(object, name) : NULL;
    if (result == NULL && PyErr_ExceptionMatches(PyExc_AttributeError))
    {
        PyObject* error = PyErr_GetRaisedException();
        method = _PyLookupSpecial(object, "__getattr__");
        if (method != NULL)
        {
            result = PyObject_CallOneArg(method, name);
            Py_DECREF(method);
            Py_DECREF(error);
        }
        else if (PyErr_Occurred() == NULL)
            PyErr_SetRaisedException(error);
        else
            Py_DECREF(error);
    }
    return result;
}

static int instance_setattr(PyObject* object, PyObject* name, PyObject* value)
{
    const char* text = value == NULL ? "__delattr__" : "__setattr__";
    PyObject* raw = _PyTypeLookup(Py_TYPE(object), text);
    PyObject* method = raw == NULL || raw == PyDict_GetItemString(PyBaseObject_Type.tp_dict, text) ? NULL : _PyBindDescriptor(raw, object, Py_TYPE(object));
    if (method == NULL)
        return PyErr_Occurred() == NULL ? PyObject_GenericSetAttr(object, name, value) : -1;
    PyObject* args[2] = { name, value };
    PyObject* result = PyObject_Vectorcall(method, args, value == NULL ? 1 : 2, NULL);
    Py_DECREF(method);
    if (result == NULL)
        return -1;
    Py_DECREF(result);
    return 0;
}

static int instance_traverse(PyObject* object, visitproc visit, void* data)
{
    int result = _PyVisit((PyObject*)Py_TYPE(object), visit, data);
    PyObject** dict = instance_dict(object);
    if (result == 0 && dict != NULL) result = _PyVisit(*dict, visit, data);
    if (result == 0 && PyType_IsSubtype(Py_TYPE(object), (PyTypeObject*)PyExc_BaseException))
        result = _PyVisit(((_PyException*)object)->args, visit, data);
    return result;
}

static int instance_clear(PyObject* object)
{
    PyObject** dict = instance_dict(object);
    if (dict != NULL) Py_CLEAR(*dict);
    if (PyType_IsSubtype(Py_TYPE(object), (PyTypeObject*)PyExc_BaseException))
        Py_CLEAR(((_PyException*)object)->args);
    return 0;
}

static void instance_dealloc(PyObject* object)
{
    instance_clear(object);
    _PyGCFree(object);
}

static PyTypeObject* native_base(PyTypeObject* type)
{
    while ((type->tp_flags & Py_TPFLAGS_HEAPTYPE) != 0)
        type = type->tp_base;
    return type;
}

static PyObject* text_result(PyObject* result)
{
    if (result == NULL || PyUnicode_Check(result))
        return result;
    Py_DECREF(result);
    return _PyErrorString(PyExc_TypeError, "__str__ and __repr__ must return a string");
}

static PyObject* instance_repr(PyObject* object)
{
    PyObject* result = _PyCallSpecial(object, "__repr__", NULL);
    if (result != Py_NotImplemented)
        return text_result(result);
    Py_DECREF(result);
    PyTypeObject* base = native_base(Py_TYPE(object));
    if (base->tp_repr != NULL)
        return base->tp_repr(object);
    char buffer[128];
    snprintf(buffer, sizeof(buffer), "<%s object>", Py_TYPE(object)->tp_name);
    return PyUnicode_FromString(buffer);
}

static PyObject* instance_str(PyObject* object)
{
    PyObject* result = _PyCallSpecial(object, "__str__", NULL);
    if (result != Py_NotImplemented)
        return text_result(result);
    Py_DECREF(result);
    PyTypeObject* base = native_base(Py_TYPE(object));
    return base->tp_str != NULL ? base->tp_str(object) : instance_repr(object);
}

static PyObject* instance_call(PyObject* object, PyObject* args, PyObject* kwargs)
{
    PyObject* method = _PyLookupSpecial(object, "__call__");
    if (method == NULL)
        return PyErr_Occurred() == NULL ? _PyErrorString(PyExc_TypeError, "object is not callable") : NULL;
    PyObject* result = PyObject_Call(method, args, kwargs);
    Py_DECREF(method);
    return result;
}

static PyObject* instance_iter(PyObject* object)
{
    PyObject* method = _PyLookupSpecial(object, "__iter__");
    if (method == NULL)
        return PyErr_Occurred() == NULL ? _PyErrorString(PyExc_TypeError, "object is not iterable") : NULL;
    PyObject* result = PyObject_CallNoArgs(method);
    Py_DECREF(method);
    if (result != NULL && Py_TYPE(result)->tp_iternext == NULL)
    {
        Py_DECREF(result);
        return _PyErrorString(PyExc_TypeError, "__iter__ returned a non-iterator");
    }
    return result;
}

static PyObject* instance_next(PyObject* object)
{
    PyObject* method = _PyLookupSpecial(object, "__next__");
    if (method == NULL)
        return PyErr_Occurred() == NULL ? _PyErrorString(PyExc_TypeError, "object is not an iterator") : NULL;
    PyObject* result = PyObject_CallNoArgs(method);
    Py_DECREF(method);
    return result;
}

int _PyTypeTraverse(PyObject* object, visitproc visit, void* data)
{
    PyTypeObject* type = (PyTypeObject*)object;
    int result = _PyVisit(type->tp_dict, visit, data);
    if (result == 0) result = _PyVisit(type->tp_bases, visit, data);
    if (result == 0) result = _PyVisit(type->tp_mro, visit, data);
    if (result == 0 && (Py_TYPE(object)->tp_flags & Py_TPFLAGS_HEAPTYPE) != 0)
        result = _PyVisit((PyObject*)Py_TYPE(object), visit, data);
    return result;
}

int _PyTypeClear(PyObject* object)
{
    PyTypeObject* type = (PyTypeObject*)object;
    Py_CLEAR(type->tp_dict);
    Py_CLEAR(type->tp_mro);
    // Bases keep instance layouts valid while other unreachable objects are cleared
    return 0;
}

void _PyTypeDealloc(PyObject* object)
{
    PyTypeObject* type = (PyTypeObject*)object;
    _PyTypeClear(object);
    Py_CLEAR(type->tp_bases);
    free((void*)type->tp_name);
    _PyGCFree(object);
}

PyObject* PyType_GenericAlloc(PyTypeObject* type, Py_ssize_t count)
{
    if (count < 0 || type->tp_basicsize < (Py_ssize_t)sizeof(PyObject) || type->tp_itemsize < 0 ||
        (type->tp_itemsize != 0 && (size_t)count > (SIZE_MAX - (size_t)type->tp_basicsize) / (size_t)type->tp_itemsize))
        return PyErr_NoMemory();
    size_t size = (size_t)type->tp_basicsize + (size_t)count * (size_t)type->tp_itemsize;
    return (type->tp_flags & Py_TPFLAGS_HAVE_GC) != 0 ? _PyGCAlloc(type, size) : _PyAlloc(type, size);
}

PyObject* PyType_GenericNew(PyTypeObject* type, PyObject* args, PyObject* kwargs)
{
    return type->tp_alloc == NULL ? PyType_GenericAlloc(type, 0) : type->tp_alloc(type, 0);
}

static PyObject* type_getattr(PyObject* object, PyObject* name)
{
    const char* text = PyUnicode_AsUTF8(name);
    if (text == NULL)
        return NULL;
    PyTypeObject* type = (PyTypeObject*)object;
    if (strcmp(text, "__class__") == 0) return Py_NewRef((PyObject*)Py_TYPE(object));
    if (strcmp(text, "__name__") == 0) return PyUnicode_FromString(type->tp_name);
    if (strcmp(text, "__base__") == 0) return Py_NewRef(type->tp_base == NULL ? Py_None : (PyObject*)type->tp_base);
    if (strcmp(text, "__bases__") == 0) return type->tp_bases == NULL ? PyTuple_New(0) : Py_NewRef(type->tp_bases);
    if (strcmp(text, "__mro__") == 0) return Py_XNewRef(type->tp_mro);
    if (strcmp(text, "__dict__") == 0) return Py_XNewRef(type->tp_dict);
    PyObject* meta = _PyTypeLookup(Py_TYPE(object), text);
    if (data_descriptor(meta))
        return _PyBindDescriptor(meta, object, Py_TYPE(object));
    PyObject* value = _PyTypeLookup(type, text);
    if (value != NULL)
        return _PyBindDescriptor(value, NULL, type);
    if (meta != NULL)
        return _PyBindDescriptor(meta, object, Py_TYPE(object));
    return PyErr_Occurred() == NULL ? _PyErrorString(PyExc_AttributeError, text) : NULL;
}

static int type_setattr(PyObject* object, PyObject* name, PyObject* value)
{
    PyTypeObject* type = (PyTypeObject*)object;
    const char* text = PyUnicode_AsUTF8(name);
    if (text == NULL)
        return -1;
    if ((type->tp_flags & Py_TPFLAGS_HEAPTYPE) == 0 || strcmp(text, "__bases__") == 0 ||
        strcmp(text, "__mro__") == 0 || strcmp(text, "__dict__") == 0)
    {
        PyErr_SetString(PyExc_TypeError, "type attribute is read-only");
        return -1;
    }
    int result = value == NULL ? PyDict_DelItem(type->tp_dict, name) : PyDict_SetItem(type->tp_dict, name, value);
    if (result < 0 && PyErr_ExceptionMatches(PyExc_KeyError))
        PyErr_SetString(PyExc_AttributeError, text);
    return result;
}

static PyObject* type_mro(PyTypeObject* type, PyObject* bases)
{
    Py_ssize_t count = PyTuple_Size(bases);
    PyObject* result = PyList_New(0);
    Py_ssize_t* positions = (Py_ssize_t*)calloc((size_t)count + 1, sizeof(Py_ssize_t));
    if (result == NULL || positions == NULL)
    {
        Py_XDECREF(result);
        free(positions);
        return PyErr_NoMemory();
    }
    if (PyList_Append(result, (PyObject*)type) < 0)
        goto failure;
    // C3 merges each base's MRO and the direct bases without reversing local precedence
    for (;;)
    {
        PyObject* candidate = NULL;
        int remaining = 0;
        Py_ssize_t i;
        for (i = 0; i <= count; ++i)
        {
            PyObject* sequence = i == count ? bases : ((PyTypeObject*)PyTuple_GetItem(bases, i))->tp_mro;
            if (positions[i] >= PyTuple_Size(sequence))
                continue;
            remaining = 1;
            candidate = PyTuple_GetItem(sequence, positions[i]);
            Py_ssize_t j;
            for (j = 0; j <= count; ++j)
            {
                PyObject* other = j == count ? bases : ((PyTypeObject*)PyTuple_GetItem(bases, j))->tp_mro;
                Py_ssize_t k;
                for (k = positions[j] + 1; k < PyTuple_Size(other); ++k)
                    if (PyTuple_GetItem(other, k) == candidate)
                        break;
                if (k < PyTuple_Size(other))
                    break;
            }
            if (j > count)
                break;
            candidate = NULL;
        }
        if (!remaining)
            break;
        if (candidate == NULL)
        {
            PyErr_SetString(PyExc_TypeError, "cannot create a consistent method resolution order");
            goto failure;
        }
        if (PyList_Append(result, candidate) < 0)
            goto failure;
        for (i = 0; i <= count; ++i)
        {
            PyObject* sequence = i == count ? bases : ((PyTypeObject*)PyTuple_GetItem(bases, i))->tp_mro;
            if (positions[i] < PyTuple_Size(sequence) && PyTuple_GetItem(sequence, positions[i]) == candidate)
                ++positions[i];
        }
    }
    free(positions);
    Py_SET_TYPE(result, &PyTuple_Type);
    return result;
failure:
    free(positions);
    Py_DECREF(result);
    return NULL;
}

int PyType_Ready(PyTypeObject* type)
{
    if (type->tp_mro != NULL)
        return 0;
    if (Py_TYPE(type) == NULL)
        Py_SET_TYPE(type, &PyType_Type);
    if (type->tp_base == NULL && type != &PyBaseObject_Type)
        type->tp_base = &PyBaseObject_Type;
    PyTypeObject* base = type->tp_base;
    if (base != NULL)
    {
        if (PyType_Ready(base) < 0)
            return -1;
        if (type->tp_basicsize == 0) type->tp_basicsize = base->tp_basicsize;
        if (type->tp_dealloc == NULL) type->tp_dealloc = base->tp_dealloc;
        if (type->tp_new == NULL) type->tp_new = base->tp_new;
        if (type->tp_init == NULL) type->tp_init = base->tp_init;
        if (type->tp_getattro == NULL) type->tp_getattro = base->tp_getattro;
        if (type->tp_setattro == NULL) type->tp_setattro = base->tp_setattro;
    }
    if (type->tp_alloc == NULL) type->tp_alloc = PyType_GenericAlloc;
    if (type->tp_dict == NULL) type->tp_dict = PyDict_New();
    if (type->tp_bases == NULL)
    {
        type->tp_bases = PyTuple_New(base == NULL ? 0 : 1);
        if (type->tp_bases != NULL && base != NULL)
            PyTuple_SetItem(type->tp_bases, 0, Py_NewRef((PyObject*)base));
    }
    if (type->tp_dict == NULL || type->tp_bases == NULL)
        return -1;
    type->tp_mro = type_mro(type, type->tp_bases);
    return type->tp_mro == NULL ? -1 : 0;
}

static PyObject* class_new(PyTypeObject* meta, PyObject* name, PyObject* bases, PyObject* namespace)
{
    if (!PyUnicode_Check(name) || !PyTuple_Check(bases) || !PyDict_Check(namespace))
        return _PyErrorString(PyExc_TypeError, "type requires a name, tuple of bases and dictionary");
    PyObject* actual_bases = PyTuple_Size(bases) == 0 ? PyTuple_New(1) : Py_NewRef(bases);
    if (actual_bases == NULL)
        return NULL;
    if (PyTuple_Size(bases) == 0)
        PyTuple_SetItem(actual_bases, 0, Py_NewRef((PyObject*)&PyBaseObject_Type));
    Py_ssize_t i;
    PyTypeObject* layout = &PyBaseObject_Type;
    for (i = 0; i < PyTuple_Size(actual_bases); ++i)
    {
        PyObject* object = PyTuple_GetItem(actual_bases, i);
        if (!PyType_Check(object))
        {
            PyErr_SetString(PyExc_TypeError, "bases must be types");
            goto failure;
        }
        PyTypeObject* base = (PyTypeObject*)object;
        if (base != &PyBaseObject_Type && (base->tp_flags & (Py_TPFLAGS_BASETYPE | Py_TPFLAGS_HEAPTYPE)) == 0 &&
            !PyType_IsSubtype(base, (PyTypeObject*)PyExc_BaseException))
        {
            PyErr_SetString(PyExc_TypeError, "base type cannot be subclassed");
            goto failure;
        }
        Py_ssize_t j;
        for (j = 0; j < i; ++j)
            if (PyTuple_GetItem(actual_bases, j) == object)
            {
                PyErr_SetString(PyExc_TypeError, "duplicate base class");
                goto failure;
            }
        if (PyType_Ready(base) < 0)
            goto failure;
        if (base->tp_basicsize > layout->tp_basicsize)
            layout = base;
    }
    if (PyDict_GetItemString(namespace, "__slots__") != NULL)
    {
        PyErr_SetString(PyExc_NotImplementedError, "class slots are not supported");
        goto failure;
    }
    PyTypeObject* type = (PyTypeObject*)_PyGCAlloc(meta, sizeof(PyTypeObject));
    if (type == NULL)
        goto failure;
    type->tp_flags = Py_TPFLAGS_HEAPTYPE | Py_TPFLAGS_BASETYPE | Py_TPFLAGS_HAVE_GC;
    const char* text = PyUnicode_AsUTF8(name);
    size_t length = strlen(text) + 1;
    char* copy = (char*)malloc(length);
    if (copy == NULL)
    {
        PyErr_NoMemory();
        Py_DECREF(type);
        goto failure;
    }
    memcpy(copy, text, length);
    type->tp_name = copy;
    type->tp_bases = actual_bases;
    actual_bases = NULL;
    type->tp_base = layout;
    type->tp_basicsize = layout->tp_basicsize;
    type->tp_dictoffset = layout->tp_dictoffset;
    if (type->tp_dictoffset == 0)
    {
        type->tp_dictoffset = type->tp_basicsize;
        type->tp_basicsize += sizeof(PyObject*);
    }
    type->tp_dealloc = instance_dealloc;
    type->tp_traverse = instance_traverse;
    type->tp_clear = instance_clear;
    type->tp_getattro = instance_getattr;
    type->tp_setattro = instance_setattr;
    type->tp_call = instance_call;
    type->tp_repr = instance_repr;
    type->tp_str = instance_str;
    type->tp_iter = instance_iter;
    type->tp_iternext = instance_next;
    type->tp_alloc = PyType_GenericAlloc;
    type->tp_new = PyType_GenericNew;
    type->tp_dict = PyDict_New();
    if (type->tp_dict == NULL)
    {
        Py_DECREF(type);
        goto failure;
    }
    Py_ssize_t position = 0;
    PyObject* key;
    PyObject* value;
    while (PyDict_Next(namespace, &position, &key, &value))
        if (PyDict_SetItem(type->tp_dict, key, value) < 0)
        {
            Py_DECREF(type);
            goto failure;
        }
    type->tp_mro = type_mro(type, type->tp_bases);
    if (type->tp_mro == NULL)
    {
        Py_DECREF(type);
        goto failure;
    }
    PyObject* cell = PyDict_GetItemString(namespace, "__classcell__");
    if (cell != NULL)
    {
        if (Py_TYPE(cell) != &_PyCell_Type)
        {
            PyErr_SetString(PyExc_TypeError, "__classcell__ must be a cell");
            Py_DECREF(type);
            goto failure;
        }
        PyObject* old = ((_PyCell*)cell)->value;
        ((_PyCell*)cell)->value = Py_NewRef((PyObject*)type);
        Py_XDECREF(old);
        PyObject* cell_name = PyUnicode_FromString("__classcell__");
        if (cell_name == NULL || PyDict_DelItem(type->tp_dict, cell_name) < 0)
        {
            Py_XDECREF(cell_name);
            Py_DECREF(type);
            goto failure;
        }
        Py_DECREF(cell_name);
    }
    position = 0;
    while (PyDict_Next(namespace, &position, &key, &value))
    {
        PyObject* set_name = _PyLookupSpecial(value, "__set_name__");
        if (set_name == NULL)
        {
            if (PyErr_Occurred() == NULL)
                continue;
            Py_DECREF(type);
            goto failure;
        }
        PyObject* args[2] = { (PyObject*)type, key };
        PyObject* result = PyObject_Vectorcall(set_name, args, 2, NULL);
        Py_DECREF(set_name);
        if (result == NULL)
        {
            Py_DECREF(type);
            goto failure;
        }
        Py_DECREF(result);
    }
    return (PyObject*)type;
failure:
    Py_XDECREF(actual_bases);
    return NULL;
}

PyObject* _PyTypeCall(PyObject* object, PyObject* args, PyObject* kwargs)
{
    PyTypeObject* type = (PyTypeObject*)object;
    if (type == &PyType_Type)
    {
        if (kwargs != NULL && PyDict_Size(kwargs) != 0)
            return _PyErrorString(PyExc_TypeError, "type takes no keyword arguments");
        if (PyTuple_Size(args) == 1)
            return Py_NewRef((PyObject*)Py_TYPE(PyTuple_GetItem(args, 0)));
        if (PyTuple_Size(args) == 3)
            return class_new(type, PyTuple_GetItem(args, 0), PyTuple_GetItem(args, 1), PyTuple_GetItem(args, 2));
        return _PyErrorString(PyExc_TypeError, "type takes one or three arguments");
    }
    if ((type->tp_flags & Py_TPFLAGS_HEAPTYPE) == 0 && PyType_IsSubtype(type, (PyTypeObject*)PyExc_BaseException))
    {
        if (kwargs != NULL && PyDict_Size(kwargs) != 0)
            return _PyErrorString(PyExc_TypeError, "exception takes no keyword arguments");
        _PyException* exception = (_PyException*)_PyGCAlloc(type, sizeof(_PyException));
        if (exception != NULL)
            exception->args = Py_NewRef(args);
        return (PyObject*)exception;
    }
    PyObject* constructor = _PyTypeLookup(type, "__new__");
    PyObject* instance;
    if (constructor != NULL)
    {
        PyObject* method = _PyBindDescriptor(constructor, NULL, type);
        PyObject* bound = method == NULL ? NULL : PyMethod_New(method, object);
        Py_XDECREF(method);
        instance = bound == NULL ? NULL : PyObject_Call(bound, args, kwargs);
        Py_XDECREF(bound);
    }
    else
        instance = type->tp_new == NULL ? PyType_GenericNew(type, args, kwargs) : type->tp_new(type, args, kwargs);
    if (instance == NULL || !PyType_IsSubtype(Py_TYPE(instance), type))
        return instance;
    if (PyType_IsSubtype(type, (PyTypeObject*)PyExc_BaseException))
        ((_PyException*)instance)->args = Py_NewRef(args);
    PyObject* init = _PyLookupSpecial(instance, "__init__");
    if (init != NULL)
    {
        PyObject* result = PyObject_Call(init, args, kwargs);
        Py_DECREF(init);
        if (result != Py_None)
        {
            if (result != NULL)
                PyErr_SetString(PyExc_TypeError, "__init__ must return None");
            Py_XDECREF(result);
            Py_DECREF(instance);
            return NULL;
        }
        Py_DECREF(result);
    }
    else if (PyErr_Occurred() != NULL || (type->tp_init != NULL && type->tp_init(instance, args, kwargs) < 0))
    {
        Py_DECREF(instance);
        return NULL;
    }
    else if (type->tp_init == NULL && constructor == NULL && !PyType_IsSubtype(type, (PyTypeObject*)PyExc_BaseException) &&
        (PyTuple_Size(args) != 0 || (kwargs != NULL && PyDict_Size(kwargs) != 0)))
    {
        Py_DECREF(instance);
        return _PyErrorString(PyExc_TypeError, "class takes no arguments");
    }
    return instance;
}

int PyObject_IsSubclass(PyObject* object, PyObject* type)
{
    if (PyTuple_Check(type))
    {
        Py_ssize_t i;
        for (i = 0; i < PyTuple_Size(type); ++i)
        {
            int result = PyObject_IsSubclass(object, PyTuple_GetItem(type, i));
            if (result != 0)
                return result;
        }
        return 0;
    }
    if (!PyType_Check(object) || !PyType_Check(type))
    {
        PyErr_SetString(PyExc_TypeError, "issubclass requires types");
        return -1;
    }
    return PyType_IsSubtype((PyTypeObject*)object, (PyTypeObject*)type);
}

int PyObject_IsInstance(PyObject* object, PyObject* type)
{
    return PyObject_IsSubclass((PyObject*)Py_TYPE(object), type);
}

static PyObject* builtin_build_class(PyObject* self, PyObject* const* args, Py_ssize_t count, PyObject* names)
{
    if (count < 2 || Py_TYPE(args[0]) != &_PyFunction_Type || !PyUnicode_Check(args[1]))
        return _PyErrorString(PyExc_TypeError, "__build_class__ requires a function and class name");
    if (names != NULL && PyTuple_Size(names) != 0)
        return _PyErrorString(PyExc_NotImplementedError, "class keywords and metaclasses are not supported");
    PyObject* namespace = PyDict_New();
    PyObject* bases = PyTuple_New(count - 2);
    if (namespace == NULL || bases == NULL)
    {
        Py_XDECREF(namespace);
        Py_XDECREF(bases);
        return NULL;
    }
    Py_ssize_t i;
    for (i = 2; i < count; ++i)
        PyTuple_SetItem(bases, i - 2, Py_NewRef(args[i]));
    PyObject* body = _PyEvalNamespace((_PyFunction*)args[0], namespace);
    PyObject* result = body == NULL ? NULL : class_new(&PyType_Type, args[1], bases, namespace);
    Py_XDECREF(body);
    Py_DECREF(bases);
    Py_DECREF(namespace);
    return result;
}

static PyObject* builtin_isinstance(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* type;
    if (!PyArg_ParseTuple(args, "OO", &object, &type))
        return NULL;
    int result = PyObject_IsInstance(object, type);
    return result < 0 ? NULL : PyBool_FromLong(result);
}

static PyObject* builtin_issubclass(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* type;
    if (!PyArg_ParseTuple(args, "OO", &object, &type))
        return NULL;
    int result = PyObject_IsSubclass(object, type);
    return result < 0 ? NULL : PyBool_FromLong(result);
}

static PyObject* builtin_getattr(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count < 2 || count > 3)
        return _PyErrorString(PyExc_TypeError, "getattr takes two or three arguments");
    PyObject* result = PyObject_GetAttr(args[0], args[1]);
    if (result == NULL && count == 3 && PyErr_ExceptionMatches(PyExc_AttributeError))
    {
        PyErr_Clear();
        return Py_NewRef(args[2]);
    }
    return result;
}

static PyObject* builtin_setattr(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    PyObject* value;
    if (!PyArg_ParseTuple(args, "OOO", &object, &name, &value) || PyObject_SetAttr(object, name, value) < 0)
        return NULL;
    Py_RETURN_NONE;
}

static PyObject* builtin_delattr(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    if (!PyArg_ParseTuple(args, "OO", &object, &name) || PyObject_SetAttr(object, name, NULL) < 0)
        return NULL;
    Py_RETURN_NONE;
}

static PyObject* builtin_hasattr(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    if (!PyArg_ParseTuple(args, "OO", &object, &name))
        return NULL;
    PyObject* result = PyObject_GetAttr(object, name);
    if (result == NULL)
    {
        if (!PyErr_ExceptionMatches(PyExc_AttributeError))
            return NULL;
        PyErr_Clear();
        Py_RETURN_FALSE;
    }
    Py_DECREF(result);
    Py_RETURN_TRUE;
}

static PyMethodDef class_builtins[] = {
    { "__build_class__", (PyCFunction)builtin_build_class, METH_FASTCALL | METH_KEYWORDS, NULL },
    { "isinstance", builtin_isinstance, METH_VARARGS, NULL },
    { "issubclass", builtin_issubclass, METH_VARARGS, NULL },
    { "getattr", (PyCFunction)builtin_getattr, METH_FASTCALL, NULL },
    { "setattr", builtin_setattr, METH_VARARGS, NULL },
    { "delattr", builtin_delattr, METH_VARARGS, NULL },
    { "hasattr", builtin_hasattr, METH_VARARGS, NULL },
    { NULL, NULL, 0, NULL }
};

void _PyInitTypes(void)
{
    PyBaseObject_Type.tp_flags = Py_TPFLAGS_BASETYPE;
    PyBaseObject_Type.tp_new = PyType_GenericNew;
    PyBaseObject_Type.tp_getattro = PyObject_GenericGetAttr;
    PyBaseObject_Type.tp_setattro = PyObject_GenericSetAttr;
    PyType_Type.tp_getattro = type_getattr;
    PyType_Type.tp_setattro = type_setattr;
}

void _PyInitClassBuiltins(void)
{
    PyType_Ready(&PyBaseObject_Type);
    PyType_Ready(&PyType_Type);
    PyDict_SetItemString(_PyBuiltins, "object", (PyObject*)&PyBaseObject_Type);
    PyDict_SetItemString(_PyBuiltins, "type", (PyObject*)&PyType_Type);
    PyDict_SetItemString(_PyBuiltins, "NotImplemented", Py_NotImplemented);
    _PyInitDescriptors();
    PyMethodDef* method;
    for (method = class_builtins; method->ml_name != NULL && PyErr_Occurred() == NULL; ++method)
    {
        PyObject* function = PyCFunction_New(method, NULL);
        if (function == NULL)
            return;
        PyDict_SetItemString(_PyBuiltins, method->ml_name, function);
        Py_DECREF(function);
    }
}
