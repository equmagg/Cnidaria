#ifndef CNIDARIA_PYTHON_H
#define CNIDARIA_PYTHON_H

#include <stddef.h>
#include <stdint.h>
#include <stdarg.h>

typedef ptrdiff_t Py_ssize_t;
typedef Py_ssize_t Py_hash_t;
typedef struct _object PyObject;
typedef struct _typeobject PyTypeObject;
typedef struct PyMethodDef PyMethodDef;

struct _object
{
    Py_ssize_t ob_refcnt;
    PyTypeObject* ob_type;
};

typedef struct
{
    PyObject ob_base;
    Py_ssize_t ob_size;
} PyVarObject;

#define PyObject_HEAD PyObject ob_base;
#define PyObject_VAR_HEAD PyVarObject ob_base;
#define PyObject_HEAD_INIT(type) { 1, type },
#define PyVarObject_HEAD_INIT(type, size) { { 1, type }, size },
#define Py_TYPE(o) (((PyObject*)(o))->ob_type)
#define Py_REFCNT(o) (((PyObject*)(o))->ob_refcnt)
#define Py_SIZE(o) (((PyVarObject*)(o))->ob_size)
#define Py_SET_TYPE(o, type) (Py_TYPE(o) = (type))
#define Py_SET_SIZE(o, size) (Py_SIZE(o) = (size))

typedef void (*destructor)(PyObject*);
typedef PyObject* (*unaryfunc)(PyObject*);
typedef PyObject* (*binaryfunc)(PyObject*, PyObject*);
typedef PyObject* (*ternaryfunc)(PyObject*, PyObject*, PyObject*);
typedef Py_ssize_t (*lenfunc)(PyObject*);
typedef int (*inquiry)(PyObject*);
typedef PyObject* (*getattrofunc)(PyObject*, PyObject*);
typedef int (*setattrofunc)(PyObject*, PyObject*, PyObject*);
typedef PyObject* (*descrgetfunc)(PyObject*, PyObject*, PyObject*);
typedef int (*descrsetfunc)(PyObject*, PyObject*, PyObject*);
typedef PyObject* (*newfunc)(PyTypeObject*, PyObject*, PyObject*);
typedef int (*initproc)(PyObject*, PyObject*, PyObject*);
typedef PyObject* (*allocfunc)(PyTypeObject*, Py_ssize_t);
typedef int (*visitproc)(PyObject*, void*);
typedef int (*traverseproc)(PyObject*, visitproc, void*);
typedef PyObject* (*PyCFunction)(PyObject*, PyObject*);
typedef PyObject* (*PyCFunctionWithKeywords)(PyObject*, PyObject*, PyObject*);
typedef PyObject* (*vectorcallfunc)(PyObject*, PyObject* const*, size_t, PyObject*);

struct _typeobject
{
    PyObject_VAR_HEAD
    const char* tp_name;
    Py_ssize_t tp_basicsize;
    Py_ssize_t tp_itemsize;
    destructor tp_dealloc;
    Py_ssize_t tp_vectorcall_offset;
    unaryfunc tp_repr;
    ternaryfunc tp_call;
    unaryfunc tp_str;
    unsigned long tp_flags;
    const char* tp_doc;
    traverseproc tp_traverse;
    inquiry tp_clear;
    PyMethodDef* tp_methods;
    PyTypeObject* tp_base;
    unaryfunc tp_iter;
    unaryfunc tp_iternext;
    PyObject* tp_dict;
    PyObject* tp_bases;
    PyObject* tp_mro;
    Py_ssize_t tp_dictoffset;
    newfunc tp_new;
    initproc tp_init;
    getattrofunc tp_getattro;
    setattrofunc tp_setattro;
    descrgetfunc tp_descr_get;
    descrsetfunc tp_descr_set;
    allocfunc tp_alloc;
    destructor tp_free;
    destructor tp_finalize;
};

struct PyMethodDef
{
    const char* ml_name;
    PyCFunction ml_meth;
    int ml_flags;
    const char* ml_doc;
};

#define METH_VARARGS 0x0001
#define METH_KEYWORDS 0x0002
#define METH_NOARGS 0x0004
#define METH_O 0x0008
#define METH_FASTCALL 0x0080
#define Py_TPFLAGS_DEFAULT 0UL
#define Py_TPFLAGS_HEAPTYPE (1UL << 9)
#define Py_TPFLAGS_HAVE_GC (1UL << 14)
#define Py_TPFLAGS_BASETYPE (1UL << 10)
#define Py_TPFLAGS_HAVE_VECTORCALL (1UL << 11)
#define PY_VECTORCALL_ARGUMENTS_OFFSET ((size_t)1 << (sizeof(size_t) * 8 - 1))
#define PyVectorcall_NARGS(n) ((Py_ssize_t)((n) & ~PY_VECTORCALL_ARGUMENTS_OFFSET))
#define Py_LT 0
#define Py_LE 1
#define Py_EQ 2
#define Py_NE 3
#define Py_GT 4
#define Py_GE 5

extern PyTypeObject PyType_Type;
extern PyTypeObject PyBaseObject_Type;
extern PyTypeObject PyLong_Type;
extern PyTypeObject PyBool_Type;
extern PyTypeObject PyFloat_Type;
extern PyTypeObject PyUnicode_Type;
extern PyTypeObject PyTuple_Type;
extern PyTypeObject PyList_Type;
extern PyTypeObject PyDict_Type;
extern PyTypeObject PyModule_Type;
extern PyTypeObject PyCFunction_Type;
extern PyTypeObject PyGen_Type;
#define PyGen_Check(o) (Py_TYPE(o) == &PyGen_Type)
#define PyType_Check(o) PyType_IsSubtype(Py_TYPE(o), &PyType_Type)
#define PyObject_TypeCheck(o, type) PyType_IsSubtype(Py_TYPE(o), type)
extern PyObject _Py_NotImplementedStruct;
#define Py_NotImplemented (&_Py_NotImplementedStruct)
extern PyObject _Py_NoneStruct;
extern PyObject _Py_TrueStruct;
extern PyObject _Py_FalseStruct;
#define Py_None (&_Py_NoneStruct)
#define Py_True (&_Py_TrueStruct)
#define Py_False (&_Py_FalseStruct)
#define Py_Is(x, y) ((PyObject*)(x) == (PyObject*)(y))
#define Py_IsNone(x) Py_Is(x, Py_None)
#define Py_IsTrue(x) Py_Is(x, Py_True)
#define Py_IsFalse(x) Py_Is(x, Py_False)
#define PyLong_Check(x) (Py_TYPE(x) == &PyLong_Type || Py_TYPE(x) == &PyBool_Type)
#define PyFloat_Check(x) (Py_TYPE(x) == &PyFloat_Type)
#define PyUnicode_Check(x) (Py_TYPE(x) == &PyUnicode_Type)
#define PyTuple_Check(x) (Py_TYPE(x) == &PyTuple_Type)
#define PyList_Check(x) (Py_TYPE(x) == &PyList_Type)
#define PyDict_Check(x) (Py_TYPE(x) == &PyDict_Type)

void Py_IncRef(PyObject* object);
void Py_DecRef(PyObject* object);
PyObject* Py_NewRef(PyObject* object);
PyObject* Py_XNewRef(PyObject* object);
static inline void _Py_IncRef(PyObject* object)
{
    if (object->ob_refcnt >= 0)
        ++object->ob_refcnt;
}

static inline void _Py_DecRef(PyObject* object)
{
    if (object->ob_refcnt > 0 && --object->ob_refcnt == 0)
        object->ob_type->tp_dealloc(object);
}

static inline void _Py_XIncRef(PyObject* object)
{
    if (object != NULL)
        _Py_IncRef(object);
}

static inline void _Py_XDecRef(PyObject* object)
{
    if (object != NULL)
        _Py_DecRef(object);
}

static inline PyObject* _Py_NewRef(PyObject* object)
{
    _Py_IncRef(object);
    return object;
}

static inline PyObject* _Py_XNewRef(PyObject* object)
{
    _Py_XIncRef(object);
    return object;
}

#define Py_INCREF(o) _Py_IncRef((PyObject*)(o))
#define Py_DECREF(o) _Py_DecRef((PyObject*)(o))
#define Py_XINCREF(o) _Py_XIncRef((PyObject*)(o))
#define Py_XDECREF(o) _Py_XDecRef((PyObject*)(o))
#define Py_NewRef(o) _Py_NewRef((PyObject*)(o))
#define Py_XNewRef(o) _Py_XNewRef((PyObject*)(o))
#define Py_VISIT(o) do { PyObject* _py_visit = (PyObject*)(o); if (_py_visit != NULL) { int _py_result = visit(_py_visit, arg); if (_py_result != 0) return _py_result; } } while (0)
#define Py_CLEAR(o) do { PyObject* _py_old = (PyObject*)(o); (o) = NULL; Py_XDECREF(_py_old); } while (0)
#define Py_RETURN_NONE return Py_NewRef(Py_None)
#define Py_RETURN_TRUE return Py_NewRef(Py_True)
#define Py_RETURN_FALSE return Py_NewRef(Py_False)

extern PyObject* PyExc_BaseException;
extern PyObject* PyExc_Exception;
extern PyObject* PyExc_TypeError;
extern PyObject* PyExc_ValueError;
extern PyObject* PyExc_OverflowError;
extern PyObject* PyExc_ZeroDivisionError;
extern PyObject* PyExc_IndexError;
extern PyObject* PyExc_KeyError;
extern PyObject* PyExc_NameError;
extern PyObject* PyExc_UnboundLocalError;
extern PyObject* PyExc_RuntimeError;
extern PyObject* PyExc_SystemError;
extern PyObject* PyExc_RecursionError;
extern PyObject* PyExc_MemoryError;
extern PyObject* PyExc_ImportError;
extern PyObject* PyExc_AttributeError;
extern PyObject* PyExc_StopIteration;
extern PyObject* PyExc_GeneratorExit;
extern PyObject* PyExc_NotImplementedError;
extern PyObject* PyExc_AssertionError;
int PyType_IsSubtype(PyTypeObject* type, PyTypeObject* base);
void PyErr_SetObject(PyObject* type, PyObject* value);
PyObject* PyErr_GetRaisedException(void);
void PyErr_SetRaisedException(PyObject* exception);
int PyErr_GivenExceptionMatches(PyObject* error, PyObject* type);
void PyErr_SetString(PyObject* type, const char* message);
PyObject* PyErr_Occurred(void);
void PyErr_Clear(void);
int PyErr_ExceptionMatches(PyObject* type);
PyObject* PyErr_NoMemory(void);
void PyErr_Print(void);

int CnidariaPython_Initialize(void);
PyObject* CnidariaPython_Import(const char* name);
void Py_Initialize(void);
int Py_IsInitialized(void);
int Py_FinalizeEx(void);
void Py_Finalize(void);
void* PyMem_Malloc(size_t size);
void* PyMem_Calloc(size_t count, size_t size);
void* PyMem_Realloc(void* pointer, size_t size);
void PyMem_Free(void* pointer);
PyObject* PyObject_Init(PyObject* object, PyTypeObject* type);
PyObject* _PyObject_New(PyTypeObject* type);
#define PyObject_New(type, typeobj) ((type*)_PyObject_New(typeobj))
void PyObject_Free(void* object);
int PyType_Ready(PyTypeObject* type);
PyObject* PyType_GenericAlloc(PyTypeObject* type, Py_ssize_t count);
PyObject* PyType_GenericNew(PyTypeObject* type, PyObject* args, PyObject* kwargs);
PyObject* PyObject_GenericGetAttr(PyObject* object, PyObject* name);
int PyObject_GenericSetAttr(PyObject* object, PyObject* name, PyObject* value);
PyObject* PyObject_GetAttr(PyObject* object, PyObject* name);
int PyObject_SetAttr(PyObject* object, PyObject* name, PyObject* value);
int PyObject_IsInstance(PyObject* object, PyObject* type);
int PyObject_IsSubclass(PyObject* object, PyObject* type);
PyObject* PyMethod_New(PyObject* function, PyObject* self);
typedef enum { PYGEN_ERROR = -1, PYGEN_RETURN = 0, PYGEN_NEXT = 1 } PySendResult;
PySendResult PyIter_Send(PyObject* iterator, PyObject* value, PyObject** result);
int PyObject_IsTrue(PyObject* object);
PyObject* PyObject_Str(PyObject* object);
PyObject* PyObject_Repr(PyObject* object);
Py_ssize_t PyObject_Length(PyObject* object);
Py_hash_t PyObject_Hash(PyObject* object);
PyObject* PyObject_RichCompare(PyObject* left, PyObject* right, int operation);
int PyObject_RichCompareBool(PyObject* left, PyObject* right, int operation);
PyObject* PyObject_GetItem(PyObject* object, PyObject* key);
int PyObject_SetItem(PyObject* object, PyObject* key, PyObject* value);
PyObject* PyObject_GetAttrString(PyObject* object, const char* name);
int PyObject_SetAttrString(PyObject* object, const char* name, PyObject* value);
PyObject* PyObject_GetIter(PyObject* object);
PyObject* PyIter_Next(PyObject* iterator);
PyObject* PySequence_List(PyObject* iterable);
PyObject* PySequence_Tuple(PyObject* iterable);
vectorcallfunc PyVectorcall_Function(PyObject* callable);
int PyCallable_Check(PyObject* object);
PyObject* PyVectorcall_Call(PyObject* callable, PyObject* args, PyObject* kwargs);
PyObject* PyObject_Vectorcall(PyObject* callable, PyObject* const* args, size_t nargsf, PyObject* names);
PyObject* PyObject_Call(PyObject* callable, PyObject* args, PyObject* kwargs);
PyObject* PyObject_CallObject(PyObject* callable, PyObject* args);
PyObject* PyObject_CallNoArgs(PyObject* callable);
PyObject* PyObject_CallOneArg(PyObject* callable, PyObject* arg);

PyObject* PyBool_FromLong(long value);
PyObject* PyLong_FromLong(long value);
PyObject* PyLong_FromDouble(double value);
PyObject* PyLong_FromLongLong(long long value);
PyObject* PyLong_FromUnsignedLongLong(unsigned long long value);
PyObject* PyLong_FromString(const char* text, char** end, int base);
long PyLong_AsLong(PyObject* object);
long long PyLong_AsLongLong(PyObject* object);
Py_ssize_t PyLong_AsSsize_t(PyObject* object);
double PyLong_AsDouble(PyObject* object);
PyObject* PyFloat_FromDouble(double value);
double PyFloat_AsDouble(PyObject* object);
PyObject* PyNumber_Add(PyObject* left, PyObject* right);
PyObject* PyNumber_Subtract(PyObject* left, PyObject* right);
PyObject* PyNumber_Multiply(PyObject* left, PyObject* right);
PyObject* PyNumber_FloorDivide(PyObject* left, PyObject* right);
PyObject* PyNumber_Remainder(PyObject* left, PyObject* right);
PyObject* PyNumber_TrueDivide(PyObject* left, PyObject* right);
PyObject* PyNumber_Negative(PyObject* object);
PyObject* PyNumber_Positive(PyObject* object);

PyObject* PyUnicode_FromString(const char* text);
PyObject* PyUnicode_FromStringAndSize(const char* text, Py_ssize_t size);
const char* PyUnicode_AsUTF8(PyObject* object);
const char* PyUnicode_AsUTF8AndSize(PyObject* object, Py_ssize_t* size);
Py_ssize_t PyUnicode_GetLength(PyObject* object);
PyObject* PyTuple_New(Py_ssize_t size);
Py_ssize_t PyTuple_Size(PyObject* object);
PyObject* PyTuple_GetItem(PyObject* object, Py_ssize_t index);
int PyTuple_SetItem(PyObject* object, Py_ssize_t index, PyObject* value);
PyObject* PyList_New(Py_ssize_t size);
Py_ssize_t PyList_Size(PyObject* object);
PyObject* PyList_GetItem(PyObject* object, Py_ssize_t index);
int PyList_SetItem(PyObject* object, Py_ssize_t index, PyObject* value);
int PyList_Append(PyObject* object, PyObject* value);
#define PyTuple_GET_SIZE(o) PyTuple_Size((PyObject*)(o))
#define PyTuple_GET_ITEM(o, i) PyTuple_GetItem((PyObject*)(o), i)
#define PyTuple_SET_ITEM(o, i, v) PyTuple_SetItem((PyObject*)(o), i, (PyObject*)(v))
#define PyList_GET_SIZE(o) PyList_Size((PyObject*)(o))
#define PyList_GET_ITEM(o, i) PyList_GetItem((PyObject*)(o), i)
#define PyList_SET_ITEM(o, i, v) PyList_SetItem((PyObject*)(o), i, (PyObject*)(v))
PyObject* PyDict_New(void);
Py_ssize_t PyDict_Size(PyObject* object);
PyObject* PyDict_GetItemWithError(PyObject* object, PyObject* key);
PyObject* PyDict_GetItemString(PyObject* object, const char* key);
int PyDict_SetItem(PyObject* object, PyObject* key, PyObject* value);
int PyDict_SetItemString(PyObject* object, const char* key, PyObject* value);
int PyDict_DelItem(PyObject* object, PyObject* key);
int PyDict_Next(PyObject* object, Py_ssize_t* position, PyObject** key, PyObject** value);

PyObject* PyCFunction_NewEx(PyMethodDef* method, PyObject* self, PyObject* module);
#define PyCFunction_New(method, self) PyCFunction_NewEx(method, self, NULL)
int PyArg_ParseTuple(PyObject* args, const char* format, ...);
PyObject* Py_BuildValue(const char* format, ...);

typedef struct
{
    PyObject_HEAD
    PyObject* (*m_init)(void);
    Py_ssize_t m_index;
    PyObject* m_copy;
} PyModuleDef_Base;

typedef struct PyModuleDef
{
    PyModuleDef_Base m_base;
    const char* m_name;
    const char* m_doc;
    Py_ssize_t m_size;
    PyMethodDef* m_methods;
    void* m_slots;
    traverseproc m_traverse;
    inquiry m_clear;
    void (*m_free)(void*);
} PyModuleDef;

#define PyModuleDef_HEAD_INIT { { 1, NULL }, NULL, 0, NULL }
#define PyMODINIT_FUNC PyObject*
PyObject* PyModule_Create(PyModuleDef* definition);
PyObject* PyModule_New(const char* name);
PyObject* PyModule_GetDict(PyObject* module);
void* PyModule_GetState(PyObject* module);
PyModuleDef* PyModule_GetDef(PyObject* module);
const char* PyModule_GetName(PyObject* module);
int PyModule_AddFunctions(PyObject* module, PyMethodDef* methods);
int PyModule_AddStringConstant(PyObject* module, const char* name, const char* value);
int PyModule_AddObject(PyObject* module, const char* name, PyObject* value);
int PyModule_AddObjectRef(PyObject* module, const char* name, PyObject* value);
int PyModule_AddIntConstant(PyObject* module, const char* name, long value);
int PyImport_AppendInittab(const char* name, PyObject* (*init)(void));
PyObject* PyImport_ImportModule(const char* name);
Py_ssize_t PyGC_Collect(void);

#endif
