#ifndef CNIDARIA_PYTHON_RUNTIME_H
#define CNIDARIA_PYTHON_RUNTIME_H

#include "Python.h"
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <limits.h>

typedef struct
{
    PyObject_HEAD
    Py_ssize_t count;
    uint32_t digits[1];
} _PyLong;

typedef struct
{
    PyObject_HEAD
    double value;
} _PyFloat;

typedef struct
{
    PyObject_HEAD
    Py_ssize_t size;
    Py_ssize_t length;
    Py_hash_t hash;
    char data[1];
} _PyString;

typedef struct
{
    PyObject_VAR_HEAD
    Py_ssize_t capacity;
    PyObject** items;
} _PySequence;

typedef struct
{
    PyObject* key;
    PyObject* value;
    Py_hash_t hash;
} _PyEntry;

typedef struct
{
    PyObject_HEAD
    Py_ssize_t size;
    Py_ssize_t used;
    Py_ssize_t capacity;
    _PyEntry* entries;
    Py_ssize_t* indices;
} _PyDictionary;

typedef struct
{
    PyObject_HEAD
    PyObject* dict;
    PyModuleDef* definition;
    void* state;
} _PyModule;

typedef struct
{
    PyObject_HEAD
    PyMethodDef* method;
    PyObject* self;
    vectorcallfunc vectorcall;
} _PyNativeFunction;

// Descriptors are immutable and remain in the linked image for the interpreter lifetime

typedef struct _PyCodeDef _PyCodeDef;
typedef struct _PyConstantDef _PyConstantDef;
struct _PyConstantDef
{
    int kind;
    const char* text;
    Py_ssize_t size;
    uint64_t float_bits;
    const _PyConstantDef* items;
    const _PyCodeDef* code;
};

struct _PyCodeDef
{
    const unsigned char* instructions;
    int instruction_bytes;
    const _PyConstantDef* constants;
    int constant_count;
    const char* const* names;
    int name_count;
    const char* const* locals;
    const unsigned char* local_kinds;
    int local_count;
    int stack_size;
    int argument_count;
    int positional_only;
    int keyword_only;
    int flags;
    const char* name;
    const unsigned char* exceptions;
    int exception_bytes;
};

typedef struct
{
    const char* name;
    const _PyCodeDef* code;
    int is_package;
} _PyModuleDef;

typedef struct
{
    PyObject_HEAD
    const _PyCodeDef* definition;
    PyObject** constants;
    PyObject** names;
} _PyCode;

typedef struct
{
    PyObject_HEAD
    _PyCode* code;
    PyObject* globals;
    PyObject* defaults;
    PyObject* keyword_defaults;
    PyObject* closure;
    vectorcallfunc vectorcall;
} _PyFunction;

typedef struct
{
    PyObject_HEAD
    PyObject* value;
} _PyCell;

typedef struct
{
    PyObject_HEAD
    PyObject* args;
} _PyException;

typedef struct _PyFrame
{
    _PyCode* code;
    PyObject* globals;
    PyObject* namespace;
    PyObject** slots;
    Py_ssize_t depth;
    int ip;
    int last;
    int suspended;
    int delegation_target;
    PyObject* handled;
    struct _PyFrame* previous;
} _PyFrame;

extern _PyFrame* _PyCurrentFrame;
extern PyTypeObject PyGen_Type;
void _PyFrameClear(_PyFrame* frame);
PyObject* _PyEvalFrame(_PyFrame* frame, int throwing);
PyObject* _PyEvalNamespace(_PyFunction* function, PyObject* namespace);
PyObject* _PyGeneratorNew(_PyFrame* frame);
PyObject* _PyIterSend(PyObject* iterator, PyObject* value);
PyObject* _PyStopIterationValue(void);

extern PyTypeObject _PyCode_Type;
extern PyTypeObject _PyFunction_Type;
extern PyTypeObject _PyCell_Type;
extern PyTypeObject _PyException_Type;
extern PyObject* _PyError;
extern PyObject* _PyBuiltins;
extern PyObject* _PyModules;

PyObject* _PyExceptionString(PyObject* object);
PyObject* _PyTypeLookup(PyTypeObject* type, const char* name);
PyObject* _PyLookupSpecial(PyObject* object, const char* name);
PyObject* _PyCallSpecial(PyObject* object, const char* name, PyObject* argument);
#define _PyIsHeapInstance(o) ((Py_TYPE(o)->tp_flags & Py_TPFLAGS_HEAPTYPE) != 0)
PyObject* _PyBindDescriptor(PyObject* value, PyObject* object, PyTypeObject* owner);
PyObject* _PyTypeCall(PyObject* object, PyObject* args, PyObject* kwargs);
void _PyInitTypes(void);
void _PyInitClassBuiltins(void);
void _PyInitDescriptors(void);
int _PyTypeTraverse(PyObject* object, visitproc visit, void* data);
int _PyTypeClear(PyObject* object);
void _PyTypeDealloc(PyObject* object);
PyObject* _PyErrorString(PyObject* type, const char* message);
PyObject* _PyAlloc(PyTypeObject* type, size_t size);
PyObject* _PyGCAlloc(PyTypeObject* type, size_t size);
void _PyGCFree(PyObject* object);
int _PyVisit(PyObject* object, visitproc visit, void* data);
PyObject* _PyBinary(int operation, PyObject* left, PyObject* right);
PyObject* _PyFloatBinary(int operation, PyObject* left, PyObject* right);
PyObject* _PyLongBinary(int operation, PyObject* left, PyObject* right);
int _PyLongCompare(PyObject* left, PyObject* right);
PyObject* _PyLongString(PyObject* object);
Py_hash_t _PyLongHash(PyObject* object);
Py_hash_t _PyFloatHash(PyObject* object);
int _PyLongCompareDouble(PyObject* object, double value, int* comparison);
int _PyCompare(PyObject* left, PyObject* right, int operation);
void _PyInitNumbers(void);
PyObject* _PySequenceNew(PyTypeObject* type, Py_ssize_t size);
PyObject** _PyFrameNew(const _PyCodeDef* definition);
PyObject* _PyEval(_PyCode* code, PyObject* globals, PyObject** locals);
PyObject* _PyFunctionNew(_PyCode* code, PyObject* globals);
PyObject* _PyCodeNew(const _PyCodeDef* definition);
void _PyInitBuiltins(void);
void _PySetModules(const _PyModuleDef* definitions, int count);
PyObject* _PyImportEmbedded(const char* name);
PyObject* _PyImport(const char* name, PyObject* globals, PyObject* fromlist, Py_ssize_t level);

#endif
