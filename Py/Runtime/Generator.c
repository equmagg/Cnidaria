#include "Runtime.h"

typedef struct
{
    PyObject_HEAD
    _PyFrame frame;
    int state;
} generator_object;

// State 0 has not started, 1 is suspended, 2 is running, 3 is exhausted

static int generator_traverse(PyObject* object, visitproc visit, void* data)
{
    _PyFrame* frame = &((generator_object*)object)->frame;
    int result = _PyVisit((PyObject*)frame->code, visit, data);
    if (result == 0) result = _PyVisit(frame->globals, visit, data);
    if (result == 0) result = _PyVisit(frame->namespace, visit, data);
    if (result == 0) result = _PyVisit(frame->handled, visit, data);
    if (frame->slots != NULL)
    {
        Py_ssize_t count = frame->code->definition->local_count + frame->depth;
        Py_ssize_t i;
        for (i = 0; result == 0 && i < count; ++i)
            result = _PyVisit(frame->slots[i], visit, data);
    }
    return result;
}

static int generator_clear(PyObject* object)
{
    generator_object* generator = (generator_object*)object;
    generator->state = 3;
    _PyFrameClear(&generator->frame);
    Py_CLEAR(generator->frame.code);
    Py_CLEAR(generator->frame.globals);
    Py_CLEAR(generator->frame.namespace);
    return 0;
}

PyObject* _PyStopIterationValue(void)
{
    PyObject* error = PyErr_GetRaisedException();
    PyObject* args = error == NULL ? NULL : ((_PyException*)error)->args;
    PyObject* value = args == NULL || PyTuple_Size(args) == 0 ? Py_None : PyTuple_GetItem(args, 0);
    Py_INCREF(value);
    Py_XDECREF(error);
    return value;
}

PyObject* _PyIterSend(PyObject* iterator, PyObject* value)
{
    if (value == Py_None)
    {
        if (Py_TYPE(iterator)->tp_iternext != NULL)
            return Py_TYPE(iterator)->tp_iternext(iterator);
        return PyIter_Next(iterator);
    }
    PyObject* method = PyObject_GetAttrString(iterator, "send");
    if (method == NULL)
        return NULL;
    PyObject* result = PyObject_CallOneArg(method, value);
    Py_DECREF(method);
    return result;
}

PySendResult PyIter_Send(PyObject* iterator, PyObject* value, PyObject** result)
{
    *result = _PyIterSend(iterator, value);
    if (*result != NULL)
        return PYGEN_NEXT;
    if (PyErr_Occurred() != NULL && !PyErr_ExceptionMatches(PyExc_StopIteration))
        return PYGEN_ERROR;
    *result = _PyStopIterationValue();
    return PYGEN_RETURN;
}

static PyObject* generator_resume(generator_object* generator, PyObject* value, int throwing)
{
    if (generator->state == 2)
        return _PyErrorString(PyExc_ValueError, "generator already executing");
    if (generator->state == 3)
    {
        if (!throwing)
            PyErr_SetObject(PyExc_StopIteration, NULL);
        return NULL;
    }
    if (generator->state == 0 && !throwing && value != Py_None)
        return _PyErrorString(PyExc_TypeError, "cannot send non-None value to a just-started generator");
    _PyFrame* frame = &generator->frame;
    generator->state = 2;
    PyObject** stack = frame->slots + frame->code->definition->local_count;
    if (throwing && frame->suspended == 2)
    {
        PyObject* exception = PyErr_GetRaisedException();
        PyObject* delegate = stack[frame->depth - 1];
        int closing = PyErr_GivenExceptionMatches(exception, PyExc_GeneratorExit);
        PyObject* method = PyObject_GetAttrString(delegate, closing ? "close" : "throw");
        if (method == NULL && PyErr_ExceptionMatches(PyExc_AttributeError))
            PyErr_Clear();
        if (method != NULL)
        {
            PyObject* result = closing ? PyObject_CallNoArgs(method) : PyObject_CallOneArg(method, exception);
            Py_DECREF(method);
            if (!closing && result != NULL)
            {
                Py_DECREF(exception);
                generator->state = 1;
                return result;
            }
            Py_XDECREF(result);
            if (!closing && PyErr_ExceptionMatches(PyExc_StopIteration))
            {
                stack[frame->depth++] = _PyStopIterationValue();
                frame->ip = frame->delegation_target;
                throwing = 0;
            }
        }
        if (throwing && PyErr_Occurred() == NULL)
            PyErr_SetRaisedException(exception);
        else
            Py_DECREF(exception);
    }
    else if (!throwing)
        stack[frame->depth++] = Py_NewRef(value);
    PyObject* result = _PyEvalFrame(frame, throwing);
    if (frame->suspended != 0 && result != NULL)
    {
        generator->state = 1;
        return result;
    }
    generator_clear((PyObject*)generator);
    if (result != NULL)
    {
        // Wrap the return value so a tuple remains one StopIteration argument
        PyObject* args = PyTuple_New(1);
        if (args != NULL)
        {
            PyTuple_SetItem(args, 0, result);
            PyErr_SetObject(PyExc_StopIteration, args);
            Py_DECREF(args);
        }
        else
            Py_DECREF(result);
    }
    else if (PyErr_ExceptionMatches(PyExc_StopIteration))
        PyErr_SetString(PyExc_RuntimeError, "generator raised StopIteration");
    return NULL;
}

static PyObject* generator_send(PyObject* object, PyObject* value)
{
    return generator_resume((generator_object*)object, value, 0);
}

static PyObject* generator_next(PyObject* object)
{
    return generator_send(object, Py_None);
}

static PyObject* generator_throw(PyObject* object, PyObject* const* args, Py_ssize_t count)
{
    if (count < 1 || count > 3)
        return _PyErrorString(PyExc_TypeError, "throw takes one to three arguments");
    if (((generator_object*)object)->state == 2)
        return _PyErrorString(PyExc_ValueError, "generator already executing");
    if (count == 3 && args[2] != Py_None)
        return _PyErrorString(PyExc_TypeError, "expected a traceback or None");
    if (PyType_Check(args[0]))
        PyErr_SetObject(args[0], count >= 2 && args[1] != Py_None ? args[1] : NULL);
    else if (PyType_IsSubtype(Py_TYPE(args[0]), (PyTypeObject*)PyExc_BaseException))
    {
        if (count >= 2 && args[1] != Py_None)
            return _PyErrorString(PyExc_TypeError, "instance exception may not have a separate value");
        PyErr_SetRaisedException(Py_NewRef(args[0]));
    }
    else
        return _PyErrorString(PyExc_TypeError, "exceptions must derive from BaseException");
    return generator_resume((generator_object*)object, NULL, 1);
}

static PyObject* generator_close(PyObject* object, PyObject* ignored)
{
    generator_object* generator = (generator_object*)object;
    if (generator->state == 2)
        return _PyErrorString(PyExc_ValueError, "generator already executing");
    if (generator->state == 0 || generator->state == 3)
    {
        generator_clear(object);
        Py_RETURN_NONE;
    }
    PyErr_SetObject(PyExc_GeneratorExit, NULL);
    PyObject* result = generator_resume(generator, NULL, 1);
    if (result != NULL)
    {
        Py_DECREF(result);
        return _PyErrorString(PyExc_RuntimeError, "generator ignored GeneratorExit");
    }
    if (PyErr_ExceptionMatches(PyExc_StopIteration))
        return _PyStopIterationValue();
    if (PyErr_ExceptionMatches(PyExc_GeneratorExit))
        PyErr_Clear();
    if (PyErr_Occurred() != NULL)
        return NULL;
    Py_RETURN_NONE;
}

static void generator_finalize(PyObject* object)
{
    PyObject* error = PyErr_GetRaisedException();
    PyObject* result = generator_close(object, NULL);
    Py_XDECREF(result);
    PyErr_Clear();
    PyErr_SetRaisedException(error);
}

static void generator_dealloc(PyObject* object)
{
    object->ob_refcnt = 1;
    generator_finalize(object);
    if (--object->ob_refcnt != 0)
        return;
    generator_clear(object);
    _PyGCFree(object);
}

static PyMethodDef generator_methods[] = {
    { "send", generator_send, METH_O, NULL },
    { "throw", (PyCFunction)generator_throw, METH_FASTCALL, NULL },
    { "close", generator_close, METH_NOARGS, NULL },
    { "__next__", (PyCFunction)generator_next, METH_NOARGS, NULL },
    { NULL, NULL, 0, NULL }
};

PyTypeObject PyGen_Type = {
    .ob_base = { { -1, &PyType_Type }, 0 },
    .tp_name = "generator",
    .tp_basicsize = sizeof(generator_object),
    .tp_dealloc = generator_dealloc,
    .tp_flags = Py_TPFLAGS_HAVE_GC,
    .tp_traverse = generator_traverse,
    .tp_clear = generator_clear,
    .tp_methods = generator_methods,
    .tp_iter = Py_NewRef,
    .tp_iternext = generator_next,
    .tp_finalize = generator_finalize
};

PyObject* _PyGeneratorNew(_PyFrame* frame)
{
    generator_object* generator = (generator_object*)_PyGCAlloc(&PyGen_Type, sizeof(generator_object));
    if (generator == NULL)
        return NULL;
    generator->frame = *frame;
    generator->frame.previous = NULL;
    Py_INCREF(frame->code);
    Py_INCREF(frame->globals);
    Py_INCREF(frame->namespace);
    frame->slots = NULL;
    frame->handled = NULL;
    return (PyObject*)generator;
}
