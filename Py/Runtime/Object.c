#include "Runtime.h"

#undef Py_NewRef
#undef Py_XNewRef

PyTypeObject PyType_Type = { { { -1, &PyType_Type }, 0 }, "type", sizeof(PyTypeObject), 0, _PyTypeDealloc, 0, 0, _PyTypeCall, 0, Py_TPFLAGS_HAVE_GC | Py_TPFLAGS_BASETYPE, 0, _PyTypeTraverse, _PyTypeClear, 0, 0, 0, 0 };
PyTypeObject PyBaseObject_Type = { { { -1, &PyType_Type }, 0 }, "object", sizeof(PyObject), 0, (destructor)PyObject_Free, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
static PyTypeObject not_implemented_type = { { { -1, &PyType_Type }, 0 }, "NotImplementedType" };
PyObject _Py_NotImplementedStruct = { -1, &not_implemented_type };
static PyTypeObject none_type = { { { -1, &PyType_Type }, 0 }, "NoneType", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
PyObject _Py_NoneStruct = { -1, &none_type };
PyObject _Py_TrueStruct = { -1, &PyBool_Type };
PyObject _Py_FalseStruct = { -1, &PyBool_Type };
PyObject* _PyError;
PyObject* _PyBuiltins;
PyObject* _PyModules;
static int initialized;

static int exception_traverse(PyObject* object, visitproc visit, void* data)
{
    return _PyVisit(((_PyException*)object)->args, visit, data);
}

static int exception_clear(PyObject* object)
{
    Py_CLEAR(((_PyException*)object)->args);
    return 0;
}

static void exception_dealloc(PyObject* object)
{
    exception_clear(object);
    _PyGCFree(object);
}

PyTypeObject _PyException_Type = { { { -1, &PyType_Type }, 0 }, "BaseException", sizeof(_PyException), 0, exception_dealloc, 0, 0, 0, _PyExceptionString, Py_TPFLAGS_HAVE_GC, 0, exception_traverse, exception_clear, 0, 0, 0, 0 };
PyObject* PyExc_BaseException = (PyObject*)&_PyException_Type;
#define EXCEPTION(name, base) static PyTypeObject exception_##name = { { { -1, &PyType_Type }, 0 }, #name, sizeof(_PyException), 0, exception_dealloc, 0, 0, 0, _PyExceptionString, Py_TPFLAGS_HAVE_GC, 0, exception_traverse, exception_clear, 0, base, 0, 0 }; PyObject* PyExc_##name = (PyObject*)&exception_##name
EXCEPTION(Exception, &_PyException_Type);
EXCEPTION(TypeError, &exception_Exception);
EXCEPTION(ValueError, &exception_Exception);
EXCEPTION(OverflowError, &exception_Exception);
EXCEPTION(ZeroDivisionError, &exception_Exception);
EXCEPTION(IndexError, &exception_Exception);
EXCEPTION(KeyError, &exception_Exception);
EXCEPTION(NameError, &exception_Exception);
EXCEPTION(UnboundLocalError, &exception_NameError);
EXCEPTION(RuntimeError, &exception_Exception);
EXCEPTION(SystemError, &exception_Exception);
EXCEPTION(RecursionError, &exception_RuntimeError);
EXCEPTION(MemoryError, &exception_Exception);
EXCEPTION(ImportError, &exception_Exception);
EXCEPTION(AttributeError, &exception_Exception);
EXCEPTION(StopIteration, &exception_Exception);
EXCEPTION(GeneratorExit, &_PyException_Type);
EXCEPTION(NotImplementedError, &exception_RuntimeError);
EXCEPTION(AssertionError, &exception_Exception);
static _PyException memory_error = { { -1, &exception_MemoryError }, NULL };

void Py_IncRef(PyObject* object)
{
    if (object != NULL && object->ob_refcnt >= 0)
        ++object->ob_refcnt;
}

void Py_DecRef(PyObject* object)
{
    if (object != NULL && object->ob_refcnt > 0 && --object->ob_refcnt == 0)
        Py_TYPE(object)->tp_dealloc(object);
}

PyObject* Py_NewRef(PyObject* object)
{
    Py_INCREF(object);
    return object;
}

PyObject* Py_XNewRef(PyObject* object)
{
    Py_XINCREF(object);
    return object;
}

void* PyMem_Malloc(size_t size) { return malloc(size == 0 ? 1 : size); }
void* PyMem_Calloc(size_t count, size_t size) { return count == 0 || size == 0 ? calloc(1, 1) : calloc(count, size); }
void* PyMem_Realloc(void* pointer, size_t size) { return realloc(pointer, size == 0 ? 1 : size); }
void PyMem_Free(void* pointer) { free(pointer); }
void PyObject_Free(void* object) { free(object); }

PyObject* PyObject_Init(PyObject* object, PyTypeObject* type)
{
    if (object == NULL)
        return PyErr_NoMemory();
    object->ob_refcnt = 1;
    object->ob_type = type;
    if ((type->tp_flags & Py_TPFLAGS_HEAPTYPE) != 0)
        Py_INCREF(type);
    return object;
}

PyObject* _PyAlloc(PyTypeObject* type, size_t size)
{
    return PyObject_Init((PyObject*)calloc(1, size), type);
}

PyObject* _PyObject_New(PyTypeObject* type)
{
    return _PyAlloc(type, (size_t)type->tp_basicsize);
}

PyObject* PyErr_NoMemory(void)
{
    PyObject* old = _PyError;
    _PyError = (PyObject*)&memory_error;
    Py_XDECREF(old);
    return NULL;
}

int PyType_IsSubtype(PyTypeObject* type, PyTypeObject* base)
{
    if (type->tp_mro != NULL)
    {
        Py_ssize_t i;
        for (i = 0; i < PyTuple_Size(type->tp_mro); ++i)
            if (PyTuple_GetItem(type->tp_mro, i) == (PyObject*)base)
                return 1;
        return 0;
    }
    while (type != NULL)
    {
        if (type == base)
            return 1;
        type = type->tp_base;
    }
    return 0;
}

PyObject* _PyExceptionString(PyObject* object)
{
    PyObject* args = ((_PyException*)object)->args;
    if (args == NULL || PyTuple_Size(args) == 0)
        return PyUnicode_FromString("");
    return PyObject_Str(PyTuple_Size(args) == 1 ? PyTuple_GetItem(args, 0) : args);
}

void PyErr_SetObject(PyObject* type, PyObject* value)
{
    if (Py_TYPE(type) != &PyType_Type || !PyType_IsSubtype((PyTypeObject*)type, &_PyException_Type))
    {
        PyErr_SetString(PyExc_TypeError, "exceptions must derive from BaseException");
        return;
    }
    if (value != NULL && PyType_IsSubtype(Py_TYPE(value), (PyTypeObject*)type))
    {
        PyErr_SetRaisedException(Py_NewRef(value));
        return;
    }
    PyObject* args;
    if (value != NULL && PyTuple_Check(value))
        args = Py_NewRef(value);
    else
    {
        args = PyTuple_New(value == NULL ? 0 : 1);
        if (args != NULL && value != NULL)
            PyTuple_SetItem(args, 0, Py_NewRef(value));
    }
    if (args == NULL)
        return;
    PyObject* previous = PyErr_GetRaisedException();
    PyObject* exception = _PyTypeCall(type, args, NULL);
    Py_DECREF(args);
    Py_XDECREF(previous);
    if (exception != NULL)
        PyErr_SetRaisedException(exception);
}

void PyErr_SetString(PyObject* type, const char* message)
{
    PyObject* text = PyUnicode_FromString(message);
    if (text == NULL)
        return;
    PyErr_SetObject(type, text);
    Py_DECREF(text);
}

PyObject* PyErr_GetRaisedException(void)
{
    PyObject* result = _PyError;
    _PyError = NULL;
    return result;
}

void PyErr_SetRaisedException(PyObject* exception)
{
    PyObject* previous = _PyError;
    _PyError = exception;
    Py_XDECREF(previous);
}

PyObject* _PyErrorString(PyObject* type, const char* message)
{
    PyErr_SetString(type, message);
    return NULL;
}

PyObject* PyErr_Occurred(void)
{
    return _PyError == NULL ? NULL : (PyObject*)Py_TYPE(_PyError);
}

void PyErr_Clear(void)
{
    Py_CLEAR(_PyError);
}

int PyErr_GivenExceptionMatches(PyObject* error, PyObject* type)
{
    if (error == NULL || type == NULL)
        return 0;
    if (PyTuple_Check(type))
    {
        Py_ssize_t i;
        for (i = 0; i < PyTuple_Size(type); ++i)
            if (PyErr_GivenExceptionMatches(error, PyTuple_GetItem(type, i)))
                return 1;
        return 0;
    }
    if (Py_TYPE(error) != &PyType_Type)
        error = (PyObject*)Py_TYPE(error);
    return Py_TYPE(type) == &PyType_Type && PyType_IsSubtype((PyTypeObject*)error, (PyTypeObject*)type);
}

int PyErr_ExceptionMatches(PyObject* type)
{
    return PyErr_GivenExceptionMatches(_PyError, type);
}

void PyErr_Print(void)
{
    PyObject* error = PyErr_GetRaisedException();
    if (error != NULL)
    {
        PyObject* text = PyObject_Str(error);
#if defined(__CNIDARIA_FILES)
        fprintf(stderr, "%s: %s\n", Py_TYPE(error)->tp_name, text == NULL ? "" : PyUnicode_AsUTF8(text));
#else
        printf("%s: %s\n", Py_TYPE(error)->tp_name, text == NULL ? "" : PyUnicode_AsUTF8(text));
#endif
        Py_XDECREF(text);
        Py_DECREF(error);
        PyErr_Clear();
    }
}

// Only containers carry a collection header. Atomic objects pay for reference counting alone

typedef struct _PyGCHead
{
    struct _PyGCHead* previous;
    struct _PyGCHead* next;
    struct _PyGCHead* work;
    Py_ssize_t references;
    int reachable;
} _PyGCHead;

static _PyGCHead* gc_objects;
static int collecting;
static size_t gc_count;
static size_t gc_limit = 1024;

PyObject* _PyGCAlloc(PyTypeObject* type, size_t size)
{
    if (size > SIZE_MAX - sizeof(_PyGCHead))
        return PyErr_NoMemory();
    if (gc_count >= gc_limit && !collecting)
        PyGC_Collect();
    _PyGCHead* header = (_PyGCHead*)calloc(1, sizeof(_PyGCHead) + size);
    if (header == NULL)
        return PyErr_NoMemory();
    header->next = gc_objects;
    if (gc_objects != NULL)
        gc_objects->previous = header;
    gc_objects = header;
    ++gc_count;
    return PyObject_Init((PyObject*)(header + 1), type);
}

void _PyGCFree(PyObject* object)
{
    _PyGCHead* header = ((_PyGCHead*)object) - 1;
    if (header->previous != NULL)
        header->previous->next = header->next;
    else
        gc_objects = header->next;
    if (header->next != NULL)
        header->next->previous = header->previous;
    --gc_count;
    PyTypeObject* type = Py_TYPE(object);
    free(header);
    if ((type->tp_flags & Py_TPFLAGS_HEAPTYPE) != 0)
        Py_DECREF(type);
}

int _PyVisit(PyObject* object, visitproc visit, void* data)
{
    return object == NULL ? 0 : visit(object, data);
}

static int gc_subtract(PyObject* object, void* data)
{
    if (Py_REFCNT(object) >= 0 && (Py_TYPE(object)->tp_flags & Py_TPFLAGS_HAVE_GC) != 0)
        --(((_PyGCHead*)object) - 1)->references;
    return 0;
}

static int gc_mark(PyObject* object, void* data)
{
    if (Py_REFCNT(object) >= 0 && (Py_TYPE(object)->tp_flags & Py_TPFLAGS_HAVE_GC) != 0)
    {
        _PyGCHead* header = ((_PyGCHead*)object) - 1;
        if (header->reachable == 0)
        {
            _PyGCHead** work = (_PyGCHead**)data;
            header->reachable = 1;
            header->work = *work;
            *work = header;
        }
    }
    return 0;
}

Py_ssize_t PyGC_Collect(void)
{
    if (collecting)
        return 0;
    collecting = 1;
    _PyGCHead* header;
    _PyGCHead* work = NULL;
    Py_ssize_t count = 0;
    for (header = gc_objects; header != NULL; header = header->next)
    {
        header->references = Py_REFCNT(header + 1);
        header->reachable = 0;
    }
    for (header = gc_objects; header != NULL; header = header->next)
    {
        PyObject* object = (PyObject*)(header + 1);
        Py_TYPE(object)->tp_traverse(object, gc_subtract, NULL);
    }
    for (header = gc_objects; header != NULL; header = header->next)
        if (header->references > 0)
            gc_mark((PyObject*)(header + 1), &work);
    while (work != NULL)
    {
        header = work;
        work = work->work;
        PyObject* object = (PyObject*)(header + 1);
        Py_TYPE(object)->tp_traverse(object, gc_mark, &work);
    }
    // Pin the entire unreachable set before clearing edges that may deallocate neighbours
    for (header = gc_objects; header != NULL; header = header->next)
    {
        if (!header->reachable)
        {
            Py_INCREF(header + 1);
            header->work = work;
            work = header;
            ++count;
        }
    }
    for (header = work; header != NULL; header = header->work)
    {
        PyObject* object = (PyObject*)(header + 1);
        Py_TYPE(object)->tp_clear(object);
    }
    while (work != NULL)
    {
        header = work;
        work = header->work;
        Py_DECREF(header + 1);
    }
    // Geometric growth amortizes a full graph traversal, with a floor for small heaps
    gc_limit = gc_count > SIZE_MAX / 2 ? SIZE_MAX : gc_count < 512 ? 1024 : gc_count * 2;
    collecting = 0;
    return count;
}

void Py_Initialize(void)
{
    if (initialized)
        return;
    initialized = 1;
    _PyInitTypes();
    _PyInitNumbers();
    _PyModules = PyDict_New();
    _PyBuiltins = PyDict_New();
    if (_PyModules != NULL && _PyBuiltins != NULL)
        _PyInitBuiltins();
}

int Py_IsInitialized(void) { return initialized; }

int Py_FinalizeEx(void)
{
    Py_CLEAR(_PyModules);
    Py_CLEAR(_PyBuiltins);
    PyErr_Clear();
    PyGC_Collect();
    initialized = 0;
    return 0;
}

void Py_Finalize(void) { Py_FinalizeEx(); }
