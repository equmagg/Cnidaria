#include "Runtime.h"

typedef struct
{
    PyObject_HEAD
    PyObject* get;
    PyObject* set;
    PyObject* delete;
} descriptor_object;

static int descriptor_traverse(PyObject* object, visitproc visit, void* data)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    int result = _PyVisit(descriptor->get, visit, data);
    if (result == 0) result = _PyVisit(descriptor->set, visit, data);
    if (result == 0) result = _PyVisit(descriptor->delete, visit, data);
    return result;
}

static int descriptor_clear(PyObject* object)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    Py_CLEAR(descriptor->get);
    Py_CLEAR(descriptor->set);
    Py_CLEAR(descriptor->delete);
    return 0;
}

static void descriptor_dealloc(PyObject* object)
{
    descriptor_clear(object);
    _PyGCFree(object);
}

static PyObject* property_get(PyObject* object, PyObject* instance, PyObject* owner)
{
    if (instance == NULL)
        return Py_NewRef(object);
    PyObject* get = ((descriptor_object*)object)->get;
    return get == NULL || get == Py_None ? _PyErrorString(PyExc_AttributeError, "property has no getter") : PyObject_CallOneArg(get, instance);
}

static int property_set(PyObject* object, PyObject* instance, PyObject* value)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    PyObject* function = value == NULL ? descriptor->delete : descriptor->set;
    if (function == NULL || function == Py_None)
    {
        PyErr_SetString(PyExc_AttributeError, value == NULL ? "property has no deleter" : "property has no setter");
        return -1;
    }
    PyObject* args[2] = { instance, value };
    PyObject* result = PyObject_Vectorcall(function, args, value == NULL ? 1 : 2, NULL);
    if (result == NULL)
        return -1;
    Py_DECREF(result);
    return 0;
}

static PyObject* static_get(PyObject* object, PyObject* instance, PyObject* owner)
{
    return Py_NewRef(((descriptor_object*)object)->get);
}

static PyObject* class_get(PyObject* object, PyObject* instance, PyObject* owner)
{
    return PyMethod_New(((descriptor_object*)object)->get, owner == NULL ? (PyObject*)Py_TYPE(instance) : owner);
}

static PyObject* native_get(PyObject* object, PyObject* instance, PyObject* owner)
{
    PyObject* function = ((descriptor_object*)object)->get;
    return instance == NULL ? Py_NewRef(function) : PyMethod_New(function, instance);
}

static PyTypeObject property_type;
static PyTypeObject static_type;
static PyTypeObject class_type;
static PyTypeObject native_descriptor_type;

static PyObject* descriptor_new(PyTypeObject* type, PyObject* get, PyObject* set, PyObject* delete)
{
    descriptor_object* result = (descriptor_object*)_PyGCAlloc(type, sizeof(descriptor_object));
    if (result != NULL)
    {
        result->get = Py_XNewRef(get);
        result->set = Py_XNewRef(set);
        result->delete = Py_XNewRef(delete);
    }
    return (PyObject*)result;
}

static PyObject* property_getter(PyObject* object, PyObject* function)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    return descriptor_new(&property_type, function, descriptor->set, descriptor->delete);
}

static PyObject* property_setter(PyObject* object, PyObject* function)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    return descriptor_new(&property_type, descriptor->get, function, descriptor->delete);
}

static PyObject* property_deleter(PyObject* object, PyObject* function)
{
    descriptor_object* descriptor = (descriptor_object*)object;
    return descriptor_new(&property_type, descriptor->get, descriptor->set, function);
}

static PyMethodDef property_methods[] = {
    { "getter", property_getter, METH_O, NULL },
    { "setter", property_setter, METH_O, NULL },
    { "deleter", property_deleter, METH_O, NULL },
    { NULL, NULL, 0, NULL }
};

static PyTypeObject property_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "property", .tp_basicsize = sizeof(descriptor_object),
    .tp_dealloc = descriptor_dealloc, .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = descriptor_traverse, .tp_clear = descriptor_clear, .tp_methods = property_methods,
    .tp_descr_get = property_get, .tp_descr_set = property_set
};
static PyTypeObject static_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "staticmethod", .tp_basicsize = sizeof(descriptor_object),
    .tp_dealloc = descriptor_dealloc, .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = descriptor_traverse, .tp_clear = descriptor_clear, .tp_descr_get = static_get
};
static PyTypeObject class_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "classmethod", .tp_basicsize = sizeof(descriptor_object),
    .tp_dealloc = descriptor_dealloc, .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = descriptor_traverse, .tp_clear = descriptor_clear, .tp_descr_get = class_get
};
static PyTypeObject native_descriptor_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "method_descriptor", .tp_basicsize = sizeof(descriptor_object),
    .tp_dealloc = descriptor_dealloc, .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = descriptor_traverse, .tp_clear = descriptor_clear, .tp_descr_get = native_get
};

static PyObject* builtin_property(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count > 4)
        return _PyErrorString(PyExc_TypeError, "property takes at most four arguments");
    return descriptor_new(&property_type, count > 0 ? args[0] : NULL, count > 1 ? args[1] : NULL, count > 2 ? args[2] : NULL);
}

static PyObject* builtin_staticmethod(PyObject* self, PyObject* function)
{
    return descriptor_new(&static_type, function, NULL, NULL);
}

static PyObject* builtin_classmethod(PyObject* self, PyObject* function)
{
    return descriptor_new(&class_type, function, NULL, NULL);
}

typedef struct
{
    PyObject_HEAD
    PyTypeObject* start;
    PyTypeObject* owner;
    PyObject* instance;
} super_object;

static int super_traverse(PyObject* object, visitproc visit, void* data)
{
    super_object* super = (super_object*)object;
    int result = _PyVisit((PyObject*)super->start, visit, data);
    if (result == 0) result = _PyVisit((PyObject*)super->owner, visit, data);
    if (result == 0) result = _PyVisit(super->instance, visit, data);
    return result;
}

static int super_clear(PyObject* object)
{
    super_object* super = (super_object*)object;
    Py_CLEAR(super->start);
    Py_CLEAR(super->owner);
    Py_CLEAR(super->instance);
    return 0;
}

static void super_dealloc(PyObject* object)
{
    super_clear(object);
    _PyGCFree(object);
}

static PyObject* super_getattr(PyObject* object, PyObject* name)
{
    super_object* super = (super_object*)object;
    const char* text = PyUnicode_AsUTF8(name);
    if (text == NULL)
        return NULL;
    if (strcmp(text, "__thisclass__") == 0) return Py_NewRef((PyObject*)super->start);
    if (strcmp(text, "__self__") == 0) return Py_NewRef(super->instance == NULL ? Py_None : super->instance);
    if (strcmp(text, "__self_class__") == 0) return Py_NewRef(super->owner == NULL ? Py_None : (PyObject*)super->owner);
    if (super->owner != NULL)
    {
        PyObject* mro = super->owner->tp_mro;
        Py_ssize_t i;
        for (i = 0; i < PyTuple_Size(mro); ++i)
            if (PyTuple_GetItem(mro, i) == (PyObject*)super->start)
                break;
        for (++i; i < PyTuple_Size(mro); ++i)
        {
            PyTypeObject* base = (PyTypeObject*)PyTuple_GetItem(mro, i);
            PyObject* value = base->tp_dict == NULL ? NULL : PyDict_GetItemWithError(base->tp_dict, name);
            if (value != NULL)
                return _PyBindDescriptor(value, super->instance == (PyObject*)super->owner ? NULL : super->instance, super->owner);
            if (PyErr_Occurred() != NULL)
                return NULL;
        }
    }
    return _PyErrorString(PyExc_AttributeError, text);
}

static PyTypeObject super_type = {
    .ob_base = { { -1, &PyType_Type }, 0 }, .tp_name = "super", .tp_basicsize = sizeof(super_object),
    .tp_dealloc = super_dealloc, .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = super_traverse, .tp_clear = super_clear, .tp_getattro = super_getattr
};

static PyObject* builtin_super(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    PyObject* start = count == 0 ? NULL : args[0];
    PyObject* instance = count < 2 ? NULL : args[1];
    if (count > 2)
        return _PyErrorString(PyExc_TypeError, "super takes at most two arguments");
    if (count == 0)
    {
        _PyFrame* frame = _PyCurrentFrame;
        if (frame == NULL || frame->code->definition->argument_count == 0)
            return _PyErrorString(PyExc_RuntimeError, "super has no arguments");
        instance = frame->slots[0];
        if (instance != NULL && Py_TYPE(instance) == &_PyCell_Type)
            instance = ((_PyCell*)instance)->value;
        int i;
        for (i = 0; i < frame->code->definition->local_count; ++i)
            if (strcmp(frame->code->definition->locals[i], "__class__") == 0 && frame->slots[i] != NULL)
                start = ((_PyCell*)frame->slots[i])->value;
        if (start == NULL || instance == NULL)
            return _PyErrorString(PyExc_RuntimeError, "super has no class cell or first argument");
    }
    if (!PyType_Check(start))
        return _PyErrorString(PyExc_TypeError, "super first argument must be a type");
    PyTypeObject* owner = instance == NULL || instance == Py_None ? NULL :
        PyType_Check(instance) && PyType_IsSubtype((PyTypeObject*)instance, (PyTypeObject*)start) ? (PyTypeObject*)instance : Py_TYPE(instance);
    if (owner != NULL && !PyType_IsSubtype(owner, (PyTypeObject*)start))
        return _PyErrorString(PyExc_TypeError, "super object must be an instance or subtype");
    super_object* result = (super_object*)_PyGCAlloc(&super_type, sizeof(super_object));
    if (result != NULL)
    {
        result->start = (PyTypeObject*)Py_NewRef(start);
        result->owner = (PyTypeObject*)Py_XNewRef((PyObject*)owner);
        result->instance = Py_XNewRef(instance);
    }
    return (PyObject*)result;
}

static PyObject* object_new(PyObject* self, PyObject* const* args, Py_ssize_t count)
{
    if (count < 1 || !PyType_Check(args[0]))
        return _PyErrorString(PyExc_TypeError, "object.__new__ requires a type");
    return PyType_GenericNew((PyTypeObject*)args[0], NULL, NULL);
}

static PyObject* object_getattribute(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    if (!PyArg_ParseTuple(args, "OO", &object, &name))
        return NULL;
    return PyObject_GenericGetAttr(object, name);
}

static PyObject* object_setattr(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    PyObject* value;
    if (!PyArg_ParseTuple(args, "OOO", &object, &name, &value) || PyObject_GenericSetAttr(object, name, value) < 0)
        return NULL;
    Py_RETURN_NONE;
}

static PyObject* object_delattr(PyObject* self, PyObject* args)
{
    PyObject* object;
    PyObject* name;
    if (!PyArg_ParseTuple(args, "OO", &object, &name) || PyObject_GenericSetAttr(object, name, NULL) < 0)
        return NULL;
    Py_RETURN_NONE;
}

static PyObject* exception_init(PyObject* self, PyObject* args)
{
    Py_ssize_t count = PyTuple_Size(args);
    if (count < 1 || !PyType_IsSubtype(Py_TYPE(PyTuple_GetItem(args, 0)), (PyTypeObject*)PyExc_BaseException))
        return _PyErrorString(PyExc_TypeError, "BaseException.__init__ requires an exception");
    PyObject* values = PyTuple_New(count - 1);
    if (values == NULL)
        return NULL;
    Py_ssize_t i;
    for (i = 1; i < count; ++i)
        PyTuple_SetItem(values, i - 1, Py_NewRef(PyTuple_GetItem(args, i)));
    _PyException* exception = (_PyException*)PyTuple_GetItem(args, 0);
    PyObject* old = exception->args;
    exception->args = values;
    Py_XDECREF(old);
    Py_RETURN_NONE;
}

static PyMethodDef descriptor_builtins[] = {
    { "property", (PyCFunction)builtin_property, METH_FASTCALL, NULL },
    { "staticmethod", builtin_staticmethod, METH_O, NULL },
    { "classmethod", builtin_classmethod, METH_O, NULL },
    { "super", (PyCFunction)builtin_super, METH_FASTCALL, NULL },
    { NULL, NULL, 0, NULL }
};

static PyMethodDef object_methods[] = {
    { "__new__", (PyCFunction)object_new, METH_FASTCALL, NULL },
    { "__getattribute__", object_getattribute, METH_VARARGS, NULL },
    { "__setattr__", object_setattr, METH_VARARGS, NULL },
    { "__delattr__", object_delattr, METH_VARARGS, NULL },
    { NULL, NULL, 0, NULL }
};

static PyMethodDef exception_init_method = { "__init__", exception_init, METH_VARARGS, NULL };

void _PyInitDescriptors(void)
{
    if (PyType_Ready(&_PyException_Type) < 0)
        return;
    PyObject* init = PyCFunction_New(&exception_init_method, NULL);
    PyObject* init_descriptor = init == NULL ? NULL : descriptor_new(&native_descriptor_type, init, NULL, NULL);
    Py_XDECREF(init);
    if (init_descriptor == NULL || PyDict_SetItemString(_PyException_Type.tp_dict, "__init__", init_descriptor) < 0)
    {
        Py_XDECREF(init_descriptor);
        return;
    }
    Py_DECREF(init_descriptor);
    PyMethodDef* method;
    for (method = descriptor_builtins; method->ml_name != NULL && PyErr_Occurred() == NULL; ++method)
    {
        PyObject* function = PyCFunction_New(method, NULL);
        if (function == NULL)
            return;
        PyDict_SetItemString(_PyBuiltins, method->ml_name, function);
        Py_DECREF(function);
    }
    for (method = object_methods; method->ml_name != NULL && PyErr_Occurred() == NULL; ++method)
    {
        PyObject* function = PyCFunction_New(method, NULL);
        if (function == NULL)
            return;
        PyObject* descriptor = descriptor_new(method == object_methods ? &static_type : &native_descriptor_type, function, NULL, NULL);
        Py_DECREF(function);
        if (descriptor == NULL)
            return;
        PyDict_SetItemString(PyBaseObject_Type.tp_dict, method->ml_name, descriptor);
        Py_DECREF(descriptor);
    }
}
