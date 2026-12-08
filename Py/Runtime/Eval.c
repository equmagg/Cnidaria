#include "Runtime.h"
#include "Opcode.h"

static int exception_number(const unsigned char** position)
{
    const unsigned char* current = *position;
    int value = *current & 63;
    while ((*current++ & 64) != 0)
        value = (value << 6) | (*current & 63);
    *position = current;
    return value;
}

static int call_depth;
_PyFrame* _PyCurrentFrame;

void _PyFrameClear(_PyFrame* frame)
{
    if (frame->slots != NULL)
    {
        PyObject** slots = frame->slots;
        frame->slots = NULL;
        Py_ssize_t count = frame->code->definition->local_count + frame->depth;
        Py_ssize_t i;
        for (i = 0; i < count; ++i)
            Py_XDECREF(slots[i]);
        free(slots);
    }
    frame->depth = 0;
    Py_CLEAR(frame->handled);
}

PyObject* _PyEval(_PyCode* code, PyObject* globals, PyObject** locals)
{
    _PyFrame frame = { 0 };
    frame.code = code;
    frame.globals = globals;
    frame.namespace = globals;
    frame.slots = locals == NULL ? _PyFrameNew(code->definition) : locals;
    if (frame.slots == NULL)
        return NULL;
    PyObject* result = _PyEvalFrame(&frame, 0);
    _PyFrameClear(&frame);
    return result;
}

PyObject* _PyEvalNamespace(_PyFunction* function, PyObject* namespace)
{
    _PyFrame frame = { 0 };
    frame.code = function->code;
    frame.globals = function->globals;
    frame.namespace = namespace;
    frame.slots = _PyFrameNew(frame.code->definition);
    if (frame.slots == NULL)
        return NULL;
    int i;
    int free_index = 0;
    for (i = 0; i < frame.code->definition->local_count; ++i)
        if ((frame.code->definition->local_kinds[i] & 128) != 0)
            frame.slots[i] = Py_NewRef(PyTuple_GetItem(function->closure, free_index++));
    PyObject* result = _PyEvalFrame(&frame, 0);
    _PyFrameClear(&frame);
    return result;
}

PyObject* _PyEvalFrame(_PyFrame* frame, int throwing)
{
    _PyCode* code = frame->code;
    PyObject* globals = frame->globals;
    PyObject** locals = frame->slots;
    const _PyCodeDef* definition = code->definition;
    PyObject** stack = locals + definition->local_count;
    PyObject** sp = stack + frame->depth;
    const unsigned char* instructions = definition->instructions;
    int ip = frame->ip;
    int last = frame->last;
    int raised_at = -1;
    PyObject* result = NULL;
    PyObject* handled = frame->handled;
    frame->handled = NULL;
    frame->previous = _PyCurrentFrame;
    _PyCurrentFrame = frame;
    frame->suspended = 0;
    PyObject* value;
    PyObject* left;
    PyObject* right;
    if (++call_depth > 1000)
    {
        PyErr_SetString(PyExc_RecursionError, "maximum recursion depth exceeded");
        goto done;
    }
    // Every occupied stack slot owns a reference. Helpers receive borrowed arguments
#define PUSH(v) do { PyObject* _py_value = (v); if (_py_value == NULL) goto error; *sp++ = _py_value; } while (0)
#define POP() (*--sp)
    if (throwing)
        goto error;
    for (;;)
    {
        unsigned int operand = 0;
        unsigned char opcode;
        do
        {
            last = ip / 2;
            opcode = instructions[ip];
            operand = (operand << 8) | instructions[ip + 1];
            ip += 2;
        } while (opcode == PY_ExtendedArgument);
        ip += _PyOpcodeCaches[opcode] * 2;
        switch (opcode)
        {
            case PY_Resume: case PY_Nop: case PY_NotTaken: case PY_CopyFreeVariables: break;
            case PY_PushNull: *sp++ = NULL; break;
            case PY_PopTop: case PY_PopIterator: case PY_EndFor: Py_XDECREF(POP()); break;
            case PY_ReturnValue: result = POP(); goto done;
            case PY_ReturnGenerator:
                frame->ip = ip;
                frame->depth = sp - stack;
                frame->handled = handled;
                handled = NULL;
                result = _PyGeneratorNew(frame);
                handled = frame->handled;
                frame->handled = NULL;
                goto done;
            case PY_YieldValue:
                result = POP();
                frame->suspended = (int)operand + 1;
                goto done;
            case PY_GetYieldFromIterator:
                value = POP();
                left = PyObject_GetIter(value);
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_Send:
                value = POP();
                left = _PyIterSend(sp[-1], value);
                Py_DECREF(value);
                frame->delegation_target = ip + (int)operand * 2;
                if (left == NULL)
                {
                    if (PyErr_Occurred() != NULL && !PyErr_ExceptionMatches(PyExc_StopIteration))
                        goto error;
                    left = _PyStopIterationValue();
                    ip = frame->delegation_target;
                }
                PUSH(left);
                break;
            case PY_EndSend:
                value = POP();
                Py_DECREF(POP());
                *sp++ = value;
                break;
            case PY_LoadConstant: PUSH(Py_NewRef(code->constants[operand])); break;
            case PY_LoadSmallInteger: PUSH(PyLong_FromLongLong(operand)); break;
            case PY_LoadName: case PY_LoadGlobal:
            {
                unsigned int index = opcode == PY_LoadGlobal ? operand >> 1 : operand;
                value = opcode == PY_LoadName ? PyDict_GetItemWithError(frame->namespace, code->names[index]) : NULL;
                if (value == NULL && PyErr_Occurred() == NULL)
                    value = PyDict_GetItemWithError(globals, code->names[index]);
                if (value == NULL && PyErr_Occurred() == NULL)
                    value = PyDict_GetItemWithError(_PyBuiltins, code->names[index]);
                if (value == NULL)
                {
                    if (PyErr_Occurred() == NULL)
                        PyErr_SetString(PyExc_NameError, definition->names[index]);
                    goto error;
                }
                PUSH(Py_NewRef(value));
                if (opcode == PY_LoadGlobal && (operand & 1) != 0)
                    *sp++ = NULL;
                break;
            }
            case PY_StoreName: case PY_StoreGlobal:
                value = POP();
                if (PyDict_SetItem(opcode == PY_StoreName ? frame->namespace : globals, code->names[operand], value) < 0)
                {
                    Py_DECREF(value);
                    goto error;
                }
                Py_DECREF(value);
                break;
            case PY_DeleteName: case PY_DeleteGlobal:
                if (PyDict_DelItem(opcode == PY_DeleteName ? frame->namespace : globals, code->names[operand]) < 0)
                    goto error;
                break;
            case PY_LoadFast: case PY_LoadFastBorrow: case PY_LoadFastCheck:
                if (locals[operand] == NULL)
                {
                    PyErr_SetString(PyExc_UnboundLocalError, definition->locals[operand]);
                    goto error;
                }
                PUSH(Py_NewRef(locals[operand]));
                break;
            case PY_LoadFastAndClear:
                *sp++ = locals[operand];
                locals[operand] = NULL;
                break;
            case PY_StoreFast:
                value = locals[operand];
                locals[operand] = POP();
                Py_XDECREF(value);
                break;
            case PY_DeleteFast:
                if (locals[operand] == NULL)
                {
                    PyErr_SetString(PyExc_UnboundLocalError, definition->locals[operand]);
                    goto error;
                }
                Py_CLEAR(locals[operand]);
                break;
            case PY_MakeCell:
            {
                _PyCell* cell = (_PyCell*)_PyGCAlloc(&_PyCell_Type, sizeof(_PyCell));
                if (cell == NULL)
                    goto error;
                cell->value = locals[operand];
                locals[operand] = (PyObject*)cell;
                break;
            }
            case PY_LoadBuildClass: PUSH(Py_NewRef(PyDict_GetItemString(_PyBuiltins, "__build_class__"))); break;
            case PY_LoadLocals: PUSH(Py_NewRef(frame->namespace)); break;
            case PY_LoadFromDictionaryOrDereference:
                left = POP();
                value = PyDict_GetItemString(left, definition->locals[operand]);
                Py_XINCREF(value);
                Py_DECREF(left);
                if (value != NULL)
                {
                    *sp++ = value;
                    break;
                }
                if (PyErr_Occurred() != NULL)
                    goto error;
            case PY_LoadDereference:
                value = ((_PyCell*)locals[operand])->value;
                if (value == NULL)
                {
                    PyErr_SetString(PyExc_UnboundLocalError, definition->locals[operand]);
                    goto error;
                }
                PUSH(Py_NewRef(value));
                break;
            case PY_StoreDereference:
                value = ((_PyCell*)locals[operand])->value;
                ((_PyCell*)locals[operand])->value = POP();
                Py_XDECREF(value);
                break;
            case PY_DeleteDereference: Py_CLEAR(((_PyCell*)locals[operand])->value); break;
            case PY_Copy:
                value = sp[-(Py_ssize_t)operand];
                *sp++ = Py_XNewRef(value);
                break;
            case PY_Swap:
                value = sp[-1];
                sp[-1] = sp[-(Py_ssize_t)operand];
                sp[-(Py_ssize_t)operand] = value;
                break;
            case PY_ToBoolean: case PY_UnaryNot:
                value = POP();
                int truth = PyObject_IsTrue(value);
                Py_DECREF(value);
                if (truth < 0)
                    goto error;
                PUSH(PyBool_FromLong(truth != (opcode == PY_UnaryNot)));
                break;
            case PY_UnaryNegative: case PY_UnaryInvert:
                value = POP();
                if (_PyIsHeapInstance(value))
                {
                    left = _PyCallSpecial(value, opcode == PY_UnaryNegative ? "__neg__" : "__invert__", NULL);
                    if (left == Py_NotImplemented)
                    {
                        Py_DECREF(left);
                        left = _PyErrorString(PyExc_TypeError, "bad operand type for unary operator");
                    }
                }
                else
                    left = opcode == PY_UnaryNegative ? PyNumber_Negative(value) : _PyBinary(12, value, PyLong_FromLong(-1));
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_BinaryOperation:
                right = POP();
                left = POP();
                value = _PyBinary((int)operand, left, right);
                Py_DECREF(left);
                Py_DECREF(right);
                PUSH(value);
                break;
            case PY_CompareOperation: case PY_IsOperation:
            {
                right = POP();
                left = POP();
                int comparison = opcode == PY_IsOperation ? ((left == right) != (operand & 1)) : _PyCompare(left, right, (int)(operand >> 5));
                Py_DECREF(left);
                Py_DECREF(right);
                if (comparison < 0)
                    goto error;
                PUSH(PyBool_FromLong(comparison));
                break;
            }
            case PY_ContainsOperation:
            {
                right = POP();
                left = POP();
                int found = 0;
                value = _PyIsHeapInstance(right) ? _PyCallSpecial(right, "__contains__", left) : NULL;
                if (value == Py_NotImplemented)
                    Py_CLEAR(value);
                if (value != NULL)
                {
                    found = PyObject_IsTrue(value);
                    Py_DECREF(value);
                }
                else if (PyErr_Occurred() != NULL)
                    found = -1;
                else if (PyDict_Check(right))
                    found = PyDict_GetItemWithError(right, left) != NULL;
                else
                {
                    PyObject* iterator = PyObject_GetIter(right);
                    if (iterator != NULL)
                    {
                        while ((value = PyIter_Next(iterator)) != NULL)
                        {
                            found = PyObject_RichCompareBool(left, value, Py_EQ);
                            Py_DECREF(value);
                            if (found != 0)
                                break;
                        }
                        Py_DECREF(iterator);
                    }
                }
                Py_DECREF(left);
                Py_DECREF(right);
                if (PyErr_Occurred() != NULL)
                    goto error;
                PUSH(PyBool_FromLong(found != (operand & 1)));
                break;
            }
            case PY_JumpForward: ip += (int)operand * 2; break;
            case PY_JumpBackward: case PY_JumpBackwardNoInterrupt: ip -= (int)operand * 2; break;
            case PY_PopJumpIfFalse: case PY_PopJumpIfTrue: case PY_PopJumpIfNone: case PY_PopJumpIfNotNone:
            {
                value = POP();
                int condition = opcode == PY_PopJumpIfNone || opcode == PY_PopJumpIfNotNone ? value == Py_None : PyObject_IsTrue(value);
                Py_XDECREF(value);
                if (condition < 0)
                    goto error;
                if (condition == (opcode == PY_PopJumpIfTrue || opcode == PY_PopJumpIfNone))
                    ip += (int)operand * 2;
                break;
            }
            case PY_BuildList: case PY_BuildTuple:
                value = _PySequenceNew(opcode == PY_BuildList ? &PyList_Type : &PyTuple_Type, operand);
                if (value == NULL)
                    goto error;
                sp -= operand;
                memcpy(((_PySequence*)value)->items, sp, (size_t)operand * sizeof(PyObject*));
                PUSH(value);
                break;
            case PY_BuildMap:
            {
                value = PyDict_New();
                if (value == NULL)
                    goto error;
                PyObject** first = sp - operand * 2;
                PyObject** current;
                for (current = first; current < sp; current += 2)
                    if (PyDict_SetItem(value, current[0], current[1]) < 0)
                        break;
                if (PyErr_Occurred() != NULL)
                {
                    Py_DECREF(value);
                    goto error;
                }
                while (sp != first)
                    Py_DECREF(POP());
                PUSH(value);
                break;
            }
            case PY_ListAppend:
                value = POP();
                if (PyList_Append(sp[-(Py_ssize_t)operand], value) < 0)
                {
                    Py_DECREF(value);
                    goto error;
                }
                Py_DECREF(value);
                break;
            case PY_ListExtend:
            {
                value = POP();
                PyObject* iterator = PyObject_GetIter(value);
                Py_DECREF(value);
                if (iterator == NULL)
                    goto error;
                while ((value = PyIter_Next(iterator)) != NULL)
                {
                    int added = PyList_Append(sp[-(Py_ssize_t)operand], value);
                    Py_DECREF(value);
                    if (added < 0)
                        break;
                }
                Py_DECREF(iterator);
                if (PyErr_Occurred() != NULL)
                    goto error;
                break;
            }
            case PY_MapAdd:
                value = POP();
                left = POP();
                if (PyDict_SetItem(sp[-(Py_ssize_t)operand], left, value) < 0)
                {
                    Py_DECREF(left);
                    Py_DECREF(value);
                    goto error;
                }
                Py_DECREF(left);
                Py_DECREF(value);
                break;
            case PY_StoreSubscript:
            {
                right = POP();
                left = POP();
                value = POP();
                int assigned = PyObject_SetItem(left, right, value);
                Py_DECREF(left);
                Py_DECREF(right);
                Py_DECREF(value);
                if (assigned < 0)
                    goto error;
                break;
            }
            case PY_DeleteSubscript:
            {
                right = POP();
                left = POP();
                int deleted = PyObject_SetItem(left, right, NULL);
                Py_DECREF(left);
                Py_DECREF(right);
                if (deleted < 0)
                    goto error;
                break;
            }
            case PY_GetIterator:
                value = POP();
                left = PyObject_GetIter(value);
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_ForIterator:
                value = PyIter_Next(sp[-1]);
                if (value == NULL)
                {
                    if (PyErr_Occurred() != NULL)
                        goto error;
                    ip += ((int)operand + 1) * 2;
                }
                else
                    *sp++ = value;
                break;
            case PY_MakeFunction:
                value = POP();
                left = _PyFunctionNew((_PyCode*)value, globals);
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_SetFunctionAttribute:
            {
                _PyFunction* function = (_PyFunction*)POP();
                value = POP();
                PyObject** attribute = operand == 1 ? &function->defaults : operand == 2 ? &function->keyword_defaults : operand == 8 ? &function->closure : NULL;
                if (attribute == NULL)
                {
                    Py_DECREF(function);
                    Py_DECREF(value);
                    PyErr_SetString(PyExc_NotImplementedError, "unsupported function attribute");
                    goto error;
                }
                Py_XDECREF(*attribute);
                *attribute = value;
                PUSH((PyObject*)function);
                break;
            }
            case PY_Call: case PY_CallKeyword:
            {
                PyObject* names = opcode == PY_CallKeyword ? sp[-1] : NULL;
                int keywords = names == NULL ? 0 : (int)Py_SIZE(names);
                PyObject** first = sp - operand - 2 - (names != NULL);
                int self = first[1] != NULL;
                value = PyObject_Vectorcall(first[0], first + (self ? 1 : 2), (size_t)(operand - keywords + self) | PY_VECTORCALL_ARGUMENTS_OFFSET, names);
                while (sp != first)
                    Py_XDECREF(POP());
                PUSH(value);
                break;
            }
            case PY_LoadAttribute:
                value = POP();
                left = PyObject_GetAttrString(value, definition->names[operand >> 1]);
                Py_DECREF(value);
                PUSH(left);
                if (operand & 1)
                    *sp++ = NULL;
                break;
            case PY_StoreAttribute: case PY_DeleteAttribute:
            {
                left = POP();
                value = opcode == PY_StoreAttribute ? POP() : NULL;
                int assigned = PyObject_SetAttrString(left, definition->names[operand], value);
                Py_DECREF(left);
                Py_XDECREF(value);
                if (assigned < 0)
                    goto error;
                break;
            }
            case PY_ImportName:
                right = POP();
                left = POP();
                value = _PyImport(definition->names[operand], globals, right, PyLong_AsSsize_t(left));
                Py_DECREF(left);
                Py_DECREF(right);
                PUSH(value);
                break;
            case PY_ImportFrom: PUSH(PyObject_GetAttrString(sp[-1], definition->names[operand])); break;
            case PY_UnpackSequence:
            {
                value = POP();
                PyObject* iterator = PyObject_GetIter(value);
                Py_DECREF(value);
                if (iterator == NULL)
                    goto error;
                unsigned int i;
                for (i = 0; i < operand; ++i)
                {
                    value = PyIter_Next(iterator);
                    if (value == NULL)
                        break;
                    *sp++ = value;
                }
                value = i == operand ? PyIter_Next(iterator) : NULL;
                Py_DECREF(iterator);
                if (i != operand || value != NULL || PyErr_Occurred() != NULL)
                {
                    Py_XDECREF(value);
                    if (PyErr_Occurred() == NULL)
                        PyErr_SetString(PyExc_ValueError, "wrong number of values to unpack");
                    goto error;
                }
                for (i = 0; i < operand / 2; ++i)
                {
                    value = sp[-(Py_ssize_t)operand + i];
                    sp[-(Py_ssize_t)operand + i] = sp[-1 - (Py_ssize_t)i];
                    sp[-1 - (Py_ssize_t)i] = value;
                }
                break;
            }
            case PY_UnpackExtended:
            {
                Py_ssize_t before = (Py_ssize_t)(operand & 0xff);
                Py_ssize_t after = (Py_ssize_t)(operand >> 8);
                value = POP();
                left = PySequence_List(value);
                Py_DECREF(value);
                if (left == NULL)
                    goto error;
                PyObject** items = ((_PySequence*)left)->items;
                Py_ssize_t count = Py_SIZE(left);
                right = count < before + after ? NULL : PyList_New(0);
                Py_ssize_t i;
                for (i = before; right != NULL && i < count - after; ++i)
                    if (PyList_Append(right, items[i]) < 0)
                        Py_CLEAR(right);
                if (right == NULL)
                {
                    if (PyErr_Occurred() == NULL)
                        PyErr_SetString(PyExc_ValueError, "not enough values to unpack");
                    Py_DECREF(left);
                    goto error;
                }
                for (i = after - 1; i >= 0; --i)
                    *sp++ = Py_NewRef(items[count - after + i]);
                *sp++ = right;
                for (i = before - 1; i >= 0; --i)
                    *sp++ = Py_NewRef(items[i]);
                Py_DECREF(left);
                break;
            }
            case PY_LoadSuperAttribute:
            {
                PyObject* arguments[2];
                arguments[1] = POP();
                arguments[0] = POP();
                left = POP();
                // Without the explicit-arguments bit, super() finds its class cell and receiver in this frame
                value = PyObject_Vectorcall(left, arguments, (operand & 2) != 0 ? 2 : 0, NULL);
                Py_DECREF(left);
                Py_DECREF(arguments[0]);
                Py_DECREF(arguments[1]);
                if (value == NULL)
                    goto error;
                left = PyObject_GetAttrString(value, definition->names[operand >> 2]);
                Py_DECREF(value);
                PUSH(left);
                if (operand & 1)
                    *sp++ = NULL;
                break;
            }
            case PY_LoadCommonConstant:
            {
                static const char* const common[] = { "AssertionError", "NotImplementedError", "tuple", "all", "any" };
                if (operand >= sizeof(common) / sizeof(common[0]))
                {
                    PyErr_SetString(PyExc_SystemError, "unknown common constant");
                    goto error;
                }
                value = PyDict_GetItemString(_PyBuiltins, common[operand]);
                if (value == NULL)
                {
                    if (PyErr_Occurred() == NULL)
                        PyErr_SetString(PyExc_NameError, common[operand]);
                    goto error;
                }
                PUSH(Py_NewRef(value));
                break;
            }
            case PY_LoadFromDictionaryOrGlobals:
                left = POP();
                value = PyDict_GetItemWithError(left, code->names[operand]);
                if (value == NULL && PyErr_Occurred() == NULL)
                    value = PyDict_GetItemWithError(globals, code->names[operand]);
                if (value == NULL && PyErr_Occurred() == NULL)
                    value = PyDict_GetItemWithError(_PyBuiltins, code->names[operand]);
                Py_XINCREF(value);
                Py_DECREF(left);
                if (value == NULL)
                {
                    if (PyErr_Occurred() == NULL)
                        PyErr_SetString(PyExc_NameError, definition->names[operand]);
                    goto error;
                }
                *sp++ = value;
                break;
            case PY_CallIntrinsic1:
                value = POP();
                if (operand == 3 && PyErr_GivenExceptionMatches(value, PyExc_StopIteration))
                {
                    PyErr_SetString(PyExc_RuntimeError, "generator raised StopIteration");
                    left = PyErr_GetRaisedException();
                }
                else
                    left = operand == 3 ? Py_NewRef(value) : operand == 5 ? PyNumber_Positive(value) : operand == 6 ? PySequence_Tuple(value) :
                        _PyErrorString(PyExc_NotImplementedError, "unsupported intrinsic function");
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_CallFunctionEx:
            {
                PyObject* keywords = POP();
                PyObject* positional = POP();
                PyObject* self = POP();
                PyObject* callable = POP();
                PyObject* arguments = PySequence_Tuple(positional);
                if (arguments != NULL && self != NULL)
                {
                    Py_ssize_t count = PyTuple_Size(arguments);
                    PyObject* bound = PyTuple_New(count + 1);
                    Py_ssize_t i;
                    if (bound != NULL)
                    {
                        PyTuple_SetItem(bound, 0, Py_NewRef(self));
                        for (i = 0; i < count; ++i)
                            PyTuple_SetItem(bound, i + 1, Py_NewRef(PyTuple_GetItem(arguments, i)));
                    }
                    Py_DECREF(arguments);
                    arguments = bound;
                }
                value = arguments == NULL ? NULL : PyObject_Call(callable, arguments, keywords);
                Py_XDECREF(arguments);
                Py_DECREF(callable);
                Py_XDECREF(self);
                Py_DECREF(positional);
                Py_XDECREF(keywords);
                PUSH(value);
                break;
            }
            case PY_DictionaryUpdate: case PY_DictionaryMerge:
            {
                value = POP();
                left = sp[-(Py_ssize_t)operand];
                int failed = !PyDict_Check(value);
                if (failed)
                    PyErr_SetString(PyExc_TypeError, "argument after ** must be a mapping");
                Py_ssize_t position = 0;
                PyObject* key;
                PyObject* item;
                while (!failed && PyDict_Next(value, &position, &key, &item))
                {
                    if (opcode == PY_DictionaryMerge && PyDict_GetItemWithError(left, key) != NULL)
                    {
                        PyErr_SetString(PyExc_TypeError, "got multiple values for keyword argument");
                        failed = 1;
                    }
                    else
                        failed = PyErr_Occurred() != NULL || PyDict_SetItem(left, key, item) < 0;
                }
                Py_DECREF(value);
                if (failed)
                    goto error;
                break;
            }
            case PY_FormatSimple: case PY_ConvertValue:
                value = POP();
                left = opcode == PY_ConvertValue && operand == 2 ? PyObject_Repr(value) : PyObject_Str(value);
                Py_DECREF(value);
                PUSH(left);
                break;
            case PY_BuildString:
            {
                PyObject** first = sp - operand;
                value = PyUnicode_FromString("");
                PyObject** current;
                for (current = first; current < sp && value != NULL; ++current)
                {
                    left = PyNumber_Add(value, *current);
                    Py_DECREF(value);
                    value = left;
                }
                while (sp != first)
                    Py_DECREF(POP());
                PUSH(value);
                break;
            }
            case PY_PushExceptionInfo:
                value = POP();
                PUSH(handled == NULL ? Py_NewRef(Py_None) : handled);
                handled = Py_NewRef(value);
                PUSH(value);
                break;
            case PY_PopExcept:
                Py_XDECREF(handled);
                handled = POP();
                if (handled == Py_None)
                    Py_CLEAR(handled);
                break;
            case PY_CheckExceptionMatch:
            {
                value = POP();
                int matches = PyErr_GivenExceptionMatches(sp[-1], value);
                Py_DECREF(value);
                PUSH(PyBool_FromLong(matches));
                break;
            }
            case PY_RaiseVariableArguments:
                if (operand == 0)
                {
                    if (handled == NULL)
                        PyErr_SetString(PyExc_RuntimeError, "no active exception to reraise");
                    else
                        _PyError = Py_NewRef(handled);
                }
                else
                {
                    if (operand == 2)
                        Py_DECREF(POP());
                    value = POP();
                    if (Py_TYPE(value) == &PyType_Type)
                    {
                        PyErr_SetObject(value, NULL);
                        Py_DECREF(value);
                    }
                    else if (PyType_IsSubtype(Py_TYPE(value), (PyTypeObject*)PyExc_BaseException))
                        PyErr_SetRaisedException(value);
                    else
                    {
                        Py_DECREF(value);
                        PyErr_SetString(PyExc_TypeError, "exceptions must derive from BaseException");
                    }
                }
                goto error;
            case PY_Reraise:
                _PyError = POP();
                if (operand != 0)
                    raised_at = (int)PyLong_AsLong(sp[-(Py_ssize_t)operand]);
                goto error;
            default:
                PyErr_SetString(PyExc_NotImplementedError, "unsupported bytecode instruction");
                goto error;
        }
        continue;
error:
        if (_PyError == NULL)
            PyErr_SetString(PyExc_RuntimeError, "operation failed without an exception");
        // The handler is found from the failing instruction, while a reraise passes on the offset it was given
        const unsigned char* table = definition->exceptions;
        const unsigned char* end = table + definition->exception_bytes;
        int found = 0;
        while (table < end)
        {
            int start = exception_number(&table);
            int length = exception_number(&table);
            int target = exception_number(&table);
            int depth = exception_number(&table);
            if (last >= start && last < start + length)
            {
                while (sp > stack + (depth >> 1))
                    Py_XDECREF(POP());
                if (depth & 1)
                {
                    value = PyLong_FromLong(raised_at >= 0 ? raised_at : last);
                    if (value == NULL)
                        goto done;
                    *sp++ = value;
                }
                *sp++ = _PyError;
                _PyError = NULL;
                ip = target * 2;
                found = 1;
                break;
            }
        }
        raised_at = -1;
        if (!found)
            goto done;
    }
done:
    frame->ip = ip;
    frame->last = last;
    frame->depth = sp - stack;
    frame->handled = handled;
    _PyCurrentFrame = frame->previous;
    frame->previous = NULL;
    --call_depth;
    return result;
#undef PUSH
#undef POP
}

static const _PyModuleDef* embedded_modules;
static int embedded_count;

void _PySetModules(const _PyModuleDef* definitions, int count)
{
    embedded_modules = definitions;
    embedded_count = count;
}

PyObject* _PyImportEmbedded(const char* name)
{
    int i;
    for (i = 0; i < embedded_count; ++i)
    {
        if (strcmp(embedded_modules[i].name, name) != 0)
            continue;
        PyObject* module = PyModule_New(name);
        PyObject* code = _PyCodeNew(embedded_modules[i].code);
        if (module == NULL || code == NULL)
        {
            Py_XDECREF(module);
            Py_XDECREF(code);
            return NULL;
        }
        PyObject* globals = PyModule_GetDict(module);
        const char* dot = strrchr(name, '.');
        Py_ssize_t length = embedded_modules[i].is_package ? (Py_ssize_t)strlen(name) : dot == NULL ? 0 : dot - name;
        PyObject* package = PyUnicode_FromStringAndSize(name, length);
        int assigned = package == NULL ? -1 : PyDict_SetItemString(globals, "__package__", package);
        Py_XDECREF(package);
        if (assigned < 0)
        {
            Py_DECREF(module);
            Py_DECREF(code);
            return NULL;
        }
        if (PyDict_SetItemString(_PyModules, name, module) < 0)
        {
            Py_DECREF(module);
            Py_DECREF(code);
            return NULL;
        }
        PyObject* result = _PyEval((_PyCode*)code, globals, NULL);
        Py_DECREF(code);
        if (result == NULL)
        {
            PyObject* error = _PyError;
            _PyError = NULL;
            PyObject* key = PyUnicode_FromString(name);
            if (key != NULL)
            {
                PyDict_DelItem(_PyModules, key);
                Py_DECREF(key);
            }
            PyErr_Clear();
            _PyError = error;
            Py_DECREF(module);
            return NULL;
        }
        Py_DECREF(result);
        return module;
    }
    return _PyErrorString(PyExc_ImportError, name);
}
