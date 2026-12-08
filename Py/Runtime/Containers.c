#include "Runtime.h"

static int sequence_traverse(PyObject* object, visitproc visit, void* data)
{
    _PySequence* sequence = (_PySequence*)object;
    Py_ssize_t i;
    for (i = 0; i < Py_SIZE(sequence); ++i)
    {
        int result = _PyVisit(sequence->items[i], visit, data);
        if (result != 0)
            return result;
    }
    return 0;
}

static int sequence_clear(PyObject* object)
{
    _PySequence* sequence = (_PySequence*)object;
    PyObject** items = sequence->items;
    Py_ssize_t size = Py_SIZE(sequence);
    sequence->items = NULL;
    Py_SET_SIZE(sequence, 0);
    sequence->capacity = 0;
    while (size != 0)
        Py_XDECREF(items[--size]);
    free(items);
    return 0;
}

static void sequence_dealloc(PyObject* object)
{
    sequence_clear(object);
    _PyGCFree(object);
}

PyTypeObject PyUnicode_Type = { { { -1, &PyType_Type }, 0 }, "str", sizeof(_PyString), 0, (destructor)PyObject_Free, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
PyTypeObject PyTuple_Type = { { { -1, &PyType_Type }, 0 }, "tuple", sizeof(_PySequence), 0, sequence_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, sequence_traverse, sequence_clear, 0, 0, 0, 0 };
PyTypeObject PyList_Type = { { { -1, &PyType_Type }, 0 }, "list", sizeof(_PySequence), 0, sequence_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, sequence_traverse, sequence_clear, 0, 0, 0, 0 };

PyObject* PyUnicode_FromStringAndSize(const char* text, Py_ssize_t size)
{
    if (size < 0)
        return _PyErrorString(PyExc_ValueError, "negative string size");
    if ((size_t)size > SIZE_MAX - sizeof(_PyString))
        return PyErr_NoMemory();
    _PyString* result = (_PyString*)_PyAlloc(&PyUnicode_Type, sizeof(_PyString) + (size_t)size);
    if (result == NULL)
        return NULL;
    result->size = size;
    result->hash = -1;
    if (text != NULL)
        memcpy(result->data, text, (size_t)size);
    Py_ssize_t i;
    for (i = 0; i < size; ++i)
        if (((unsigned char)result->data[i] & 0xC0) != 0x80)
            ++result->length;
    return (PyObject*)result;
}

PyObject* PyUnicode_FromString(const char* text)
{
    return PyUnicode_FromStringAndSize(text, (Py_ssize_t)strlen(text));
}

const char* PyUnicode_AsUTF8AndSize(PyObject* object, Py_ssize_t* size)
{
    if (!PyUnicode_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected str");
        return NULL;
    }
    if (size != NULL)
        *size = ((_PyString*)object)->size;
    return ((_PyString*)object)->data;
}

const char* PyUnicode_AsUTF8(PyObject* object) { return PyUnicode_AsUTF8AndSize(object, NULL); }

Py_ssize_t PyUnicode_GetLength(PyObject* object)
{
    if (!PyUnicode_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected str");
        return -1;
    }
    return ((_PyString*)object)->length;
}

PyObject* _PySequenceNew(PyTypeObject* type, Py_ssize_t size)
{
    if (size < 0 || (size_t)size > SIZE_MAX / sizeof(PyObject*))
        return _PyErrorString(PyExc_ValueError, "invalid sequence size");
    _PySequence* result = (_PySequence*)_PyGCAlloc(type, sizeof(_PySequence));
    if (result == NULL)
        return NULL;
    if (size != 0)
    {
        result->items = (PyObject**)calloc((size_t)size, sizeof(PyObject*));
        if (result->items == NULL)
        {
            Py_DECREF(result);
            return PyErr_NoMemory();
        }
    }
    Py_SET_SIZE(result, size);
    result->capacity = size;
    return (PyObject*)result;
}

PyObject* PyTuple_New(Py_ssize_t size) { return _PySequenceNew(&PyTuple_Type, size); }
PyObject* PyList_New(Py_ssize_t size) { return _PySequenceNew(&PyList_Type, size); }

static Py_ssize_t sequence_size(PyObject* object, PyTypeObject* type)
{
    if (Py_TYPE(object) != type)
    {
        PyErr_SetString(PyExc_TypeError, "unexpected sequence type");
        return -1;
    }
    return Py_SIZE(object);
}

Py_ssize_t PyTuple_Size(PyObject* object) { return sequence_size(object, &PyTuple_Type); }
Py_ssize_t PyList_Size(PyObject* object) { return sequence_size(object, &PyList_Type); }

static PyObject* sequence_get(PyObject* object, Py_ssize_t index, PyTypeObject* type)
{
    Py_ssize_t size = sequence_size(object, type);
    if (size < 0)
        return NULL;
    if (index < 0 || index >= size)
        return _PyErrorString(PyExc_IndexError, "sequence index out of range");
    return ((_PySequence*)object)->items[index];
}

PyObject* PyTuple_GetItem(PyObject* object, Py_ssize_t index) { return sequence_get(object, index, &PyTuple_Type); }
PyObject* PyList_GetItem(PyObject* object, Py_ssize_t index) { return sequence_get(object, index, &PyList_Type); }

static int sequence_set(PyObject* object, Py_ssize_t index, PyObject* value, PyTypeObject* type)
{
    Py_ssize_t size = sequence_size(object, type);
    if (size < 0 || index < 0 || index >= size || (type == &PyTuple_Type && Py_REFCNT(object) != 1))
    {
        Py_XDECREF(value);
        if (size >= 0)
            PyErr_SetString(PyExc_IndexError, "invalid sequence assignment");
        return -1;
    }
    PyObject* old = ((_PySequence*)object)->items[index];
    ((_PySequence*)object)->items[index] = value;
    Py_XDECREF(old);
    return 0;
}

int PyTuple_SetItem(PyObject* object, Py_ssize_t index, PyObject* value) { return sequence_set(object, index, value, &PyTuple_Type); }
int PyList_SetItem(PyObject* object, Py_ssize_t index, PyObject* value) { return sequence_set(object, index, value, &PyList_Type); }

int PyList_Append(PyObject* object, PyObject* value)
{
    if (!PyList_Check(object) || value == NULL)
    {
        PyErr_SetString(PyExc_TypeError, "expected list and non-null item");
        return -1;
    }
    _PySequence* list = (_PySequence*)object;
    Py_ssize_t size = Py_SIZE(list);
    if (size == list->capacity)
    {
        if (size > (PTRDIFF_MAX - 8) / 2 || (size_t)(size * 2 + 8) > SIZE_MAX / sizeof(PyObject*))
        {
            PyErr_NoMemory();
            return -1;
        }
        Py_ssize_t capacity = size + size / 2 + 8;
        PyObject** items = (PyObject**)realloc(list->items, (size_t)capacity * sizeof(PyObject*));
        if (items == NULL)
        {
            PyErr_NoMemory();
            return -1;
        }
        list->items = items;
        list->capacity = capacity;
    }
    list->items[size] = Py_NewRef(value);
    Py_SET_SIZE(list, size + 1);
    return 0;
}

static int dictionary_traverse(PyObject* object, visitproc visit, void* data)
{
    _PyDictionary* dict = (_PyDictionary*)object;
    Py_ssize_t i;
    for (i = 0; i < dict->used; ++i)
    {
        int result = _PyVisit(dict->entries[i].key, visit, data);
        if (result == 0)
            result = _PyVisit(dict->entries[i].value, visit, data);
        if (result != 0)
            return result;
    }
    return 0;
}

static int dictionary_clear(PyObject* object)
{
    _PyDictionary* dict = (_PyDictionary*)object;
    _PyEntry* entries = dict->entries;
    Py_ssize_t used = dict->used;
    free(dict->indices);
    dict->entries = NULL;
    dict->indices = NULL;
    dict->used = 0;
    dict->size = 0;
    dict->capacity = 0;
    Py_ssize_t i;
    for (i = 0; i < used; ++i)
    {
        Py_XDECREF(entries[i].key);
        Py_XDECREF(entries[i].value);
    }
    free(entries);
    return 0;
}

static void dictionary_dealloc(PyObject* object)
{
    dictionary_clear(object);
    _PyGCFree(object);
}

PyTypeObject PyDict_Type = { { { -1, &PyType_Type }, 0 }, "dict", sizeof(_PyDictionary), 0, dictionary_dealloc, 0, 0, 0, 0, Py_TPFLAGS_HAVE_GC, 0, dictionary_traverse, dictionary_clear, 0, 0, 0, 0 };

PyObject* PyDict_New(void) { return _PyGCAlloc(&PyDict_Type, sizeof(_PyDictionary)); }

Py_ssize_t PyDict_Size(PyObject* object)
{
    if (!PyDict_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected dict");
        return -1;
    }
    return ((_PyDictionary*)object)->size;
}

// Entries keep insertion order while the index table provides open-addressed lookup

static Py_ssize_t dictionary_slot(_PyDictionary* dict, PyObject* key, Py_hash_t hash)
{
    size_t mask = (size_t)dict->capacity - 1;
    size_t index = (size_t)hash & mask;
    size_t perturb = (size_t)hash;
    Py_ssize_t deleted = -1;
    for (;;)
    {
        Py_ssize_t entry = dict->indices[index];
        if (entry == -1)
            return deleted >= 0 ? deleted : (Py_ssize_t)index;
        if (entry == -2)
        {
            if (deleted < 0)
                deleted = (Py_ssize_t)index;
        }
        else if (dict->entries[entry].hash == hash)
        {
            int equal = PyObject_RichCompareBool(dict->entries[entry].key, key, Py_EQ);
            if (equal < 0)
                return -1;
            if (equal)
                return (Py_ssize_t)index;
        }
        perturb >>= 5;
        index = (index * 5 + perturb + 1) & mask;
    }
}

static int dictionary_grow(_PyDictionary* dict)
{
    if (dict->capacity > PTRDIFF_MAX / 2 || (size_t)dict->capacity > SIZE_MAX / (2 * sizeof(_PyEntry)))
    {
        PyErr_NoMemory();
        return -1;
    }
    Py_ssize_t capacity = dict->capacity == 0 ? 8 : dict->capacity * 2;
    _PyEntry* entries = (_PyEntry*)calloc((size_t)capacity, sizeof(_PyEntry));
    Py_ssize_t* indices = (Py_ssize_t*)malloc((size_t)capacity * sizeof(Py_ssize_t));
    if (entries == NULL || indices == NULL)
    {
        free(entries);
        free(indices);
        PyErr_NoMemory();
        return -1;
    }
    memset(indices, 255, (size_t)capacity * sizeof(Py_ssize_t));
    Py_ssize_t i;
    Py_ssize_t used = 0;
    for (i = 0; i < dict->used; ++i)
    {
        if (dict->entries[i].key == NULL)
            continue;
        entries[used] = dict->entries[i];
        size_t mask = (size_t)capacity - 1;
        size_t index = (size_t)entries[used].hash & mask;
        size_t perturb = (size_t)entries[used].hash;
        while (indices[index] != -1)
        {
            perturb >>= 5;
            index = (index * 5 + perturb + 1) & mask;
        }
        indices[index] = used++;
    }
    free(dict->entries);
    free(dict->indices);
    dict->entries = entries;
    dict->indices = indices;
    dict->capacity = capacity;
    dict->used = used;
    return 0;
}

PyObject* PyDict_GetItemWithError(PyObject* object, PyObject* key)
{
    if (!PyDict_Check(object))
        return _PyErrorString(PyExc_TypeError, "expected dict");
    Py_hash_t hash = PyObject_Hash(key);
    if (hash == -1)
        return NULL;
    _PyDictionary* dict = (_PyDictionary*)object;
    if (dict->size == 0)
        return NULL;
    Py_ssize_t slot = dictionary_slot(dict, key, hash);
    if (slot < 0 || dict->indices[slot] < 0)
        return NULL;
    return dict->entries[dict->indices[slot]].value;
}

int PyDict_SetItem(PyObject* object, PyObject* key, PyObject* value)
{
    if (!PyDict_Check(object) || key == NULL || value == NULL)
    {
        PyErr_SetString(PyExc_TypeError, "invalid dict assignment");
        return -1;
    }
    Py_hash_t hash = PyObject_Hash(key);
    if (hash == -1)
        return -1;
    _PyDictionary* dict = (_PyDictionary*)object;
    if (dict->used >= dict->capacity / 2 && dictionary_grow(dict) < 0)
        return -1;
    Py_ssize_t slot = dictionary_slot(dict, key, hash);
    if (slot < 0)
        return -1;
    Py_ssize_t index = dict->indices[slot];
    if (index >= 0)
    {
        PyObject* old = dict->entries[index].value;
        dict->entries[index].value = Py_NewRef(value);
        Py_DECREF(old);
    }
    else
    {
        index = dict->used++;
        dict->indices[slot] = index;
        dict->entries[index].key = Py_NewRef(key);
        dict->entries[index].value = Py_NewRef(value);
        dict->entries[index].hash = hash;
        ++dict->size;
    }
    return 0;
}

int PyDict_DelItem(PyObject* object, PyObject* key)
{
    if (!PyDict_Check(object))
    {
        PyErr_SetString(PyExc_TypeError, "expected dict");
        return -1;
    }
    _PyDictionary* dict = (_PyDictionary*)object;
    Py_hash_t hash = PyObject_Hash(key);
    if (hash == -1)
        return -1;
    Py_ssize_t slot = dict->size == 0 ? -1 : dictionary_slot(dict, key, hash);
    if (slot < 0 || dict->indices[slot] < 0)
    {
        if (PyErr_Occurred() == NULL)
            PyErr_SetString(PyExc_KeyError, "key not found");
        return -1;
    }
    _PyEntry* entry = &dict->entries[dict->indices[slot]];
    dict->indices[slot] = -2;
    --dict->size;
    Py_CLEAR(entry->key);
    Py_CLEAR(entry->value);
    return 0;
}

PyObject* PyDict_GetItemString(PyObject* object, const char* text)
{
    PyObject* key = PyUnicode_FromString(text);
    if (key == NULL)
        return NULL;
    PyObject* result = PyDict_GetItemWithError(object, key);
    Py_DECREF(key);
    return result;
}

int PyDict_SetItemString(PyObject* object, const char* text, PyObject* value)
{
    PyObject* key = PyUnicode_FromString(text);
    if (key == NULL)
        return -1;
    int result = PyDict_SetItem(object, key, value);
    Py_DECREF(key);
    return result;
}

int PyDict_Next(PyObject* object, Py_ssize_t* position, PyObject** key, PyObject** value)
{
    if (!PyDict_Check(object))
        return 0;
    _PyDictionary* dict = (_PyDictionary*)object;
    while (*position >= 0 && *position < dict->used)
    {
        _PyEntry* entry = &dict->entries[(*position)++];
        if (entry->key != NULL)
        {
            if (key != NULL)
                *key = entry->key;
            if (value != NULL)
                *value = entry->value;
            return 1;
        }
    }
    return 0;
}
