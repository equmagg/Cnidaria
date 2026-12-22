#include <errno.h>
#include <stddef.h>
#include <stdarg.h>
#include <stdio.h>

#if defined(__CNIDARIA_FILES)

#include <fcntl.h>
#include <string.h>
#include <sys/types.h>
#include <unistd.h>

int __io_rename(const char* from, const char* to);

#define __FILE_READABLE 1
#define __FILE_WRITABLE 2
#define __FILE_AT_END 4
#define __FILE_FAILED 8
#define __FILE_APPEND 16
#define __FILE_LINE 32
#define __FILE_NONE 64
#define __FILE_TAKEN 128

struct __file
{
    int descriptor;
    int flags;
    int ungot;
    volatile int lock;
    int depth;
    void* owner;
    size_t position;
    size_t pending;
    char buffer[BUFSIZ];
};

// Every stream a program can hold, so opening one never asks the allocator
static FILE __file_table[FOPEN_MAX];
static volatile int __file_ready;

#if defined(__linux__)

void __libc_lock(volatile int* word);
void __libc_unlock(volatile int* word);
int __libc_trylock(volatile int* word);
void* __libc_thread_self(void);

static volatile int __file_table_lock;

#define __FILE_TABLE_LOCK() __libc_lock(&__file_table_lock)
#define __FILE_TABLE_UNLOCK() __libc_unlock(&__file_table_lock)

#else

#define __FILE_TABLE_LOCK() ((void)0)
#define __FILE_TABLE_UNLOCK() ((void)0)

#endif

static void __file_lock(FILE* stream)
{
#if defined(__linux__)
    void* self = __libc_thread_self();
    if (stream->owner == self)
    {
        stream->depth = stream->depth + 1;
        return;
    }
    __libc_lock(&stream->lock);
    stream->owner = self;
    stream->depth = 1;
#else
    (void)stream;
#endif
}

static void __file_unlock(FILE* stream)
{
#if defined(__linux__)
    stream->depth = stream->depth - 1;
    if (stream->depth != 0)
        return;
    stream->owner = (void*)0;
    __libc_unlock(&stream->lock);
#else
    (void)stream;
#endif
}

#if defined(__linux__)

void __libc_stdio_fork_lock(void)
{
    __FILE_TABLE_LOCK();
}

// A lock some other thread held is released in the child, which that thread never reaches
void __libc_stdio_fork_unlock(int child)
{
    int index;
    void* self = __libc_thread_self();
    for (index = 0; child && index < FOPEN_MAX; index++)
    {
        if (__file_table[index].owner != self)
        {
            __file_table[index].lock = 0;
            __file_table[index].owner = (void*)0;
            __file_table[index].depth = 0;
        }
    }
    __FILE_TABLE_UNLOCK();
}

#endif

static void __file_prepare(void)
{
    int index;
    if (__file_ready != 0)
        return;
    __FILE_TABLE_LOCK();
    if (__file_ready != 0)
    {
        __FILE_TABLE_UNLOCK();
        return;
    }

    for (index = 0; index < FOPEN_MAX; index++)
    {
        __file_table[index].descriptor = -1;
        __file_table[index].flags = 0;
        __file_table[index].ungot = -1;
        __file_table[index].position = 0;
        __file_table[index].pending = 0;
    }

    __file_table[0].descriptor = STDIN_FILENO;
    __file_table[0].flags = __FILE_READABLE | __FILE_TAKEN;
    // Nothing flushes a stream when main returns, so what goes to the console leaves at once
    __file_table[1].descriptor = STDOUT_FILENO;
    __file_table[1].flags = __FILE_WRITABLE | __FILE_TAKEN | __FILE_NONE;
    __file_table[2].descriptor = STDERR_FILENO;
    __file_table[2].flags = __FILE_WRITABLE | __FILE_TAKEN | __FILE_NONE;
    __file_ready = 1;
    __FILE_TABLE_UNLOCK();
}

FILE* __stdio_stream(int index)
{
    __file_prepare();
    return &__file_table[index];
}

static FILE* __file_take(void)
{
    int index;
    FILE* stream = (FILE*)0;
    __file_prepare();
    __FILE_TABLE_LOCK();
    for (index = 3; index < FOPEN_MAX; index++)
    {
        if ((__file_table[index].flags & __FILE_TAKEN) == 0)
        {
            __file_table[index].flags = __FILE_TAKEN;
            __file_table[index].ungot = -1;
            __file_table[index].position = 0;
            __file_table[index].pending = 0;
            stream = &__file_table[index];
            break;
        }
    }
    __FILE_TABLE_UNLOCK();
    return stream;
}

static int __file_drain(FILE* stream)
{
    size_t written = 0;

    if ((stream->flags & __FILE_WRITABLE) == 0 || stream->pending == 0)
        return 0;

    while (written < stream->pending)
    {
        ssize_t step = write(stream->descriptor, stream->buffer + written, stream->pending - written);
        if (step <= 0)
        {
            stream->flags = stream->flags | __FILE_FAILED;
            stream->pending = 0;
            return -1;
        }
        written = written + (size_t)step;
    }

    stream->pending = 0;
    return 0;
}

static int __file_put(FILE* stream, int value)
{
    if ((stream->flags & __FILE_WRITABLE) == 0)
    {
        stream->flags = stream->flags | __FILE_FAILED;
        return EOF;
    }

    stream->buffer[stream->pending] = (char)value;
    stream->pending = stream->pending + 1;

    if (stream->pending == (size_t)BUFSIZ ||
        (stream->flags & __FILE_NONE) != 0 ||
        ((stream->flags & __FILE_LINE) != 0 && (char)value == '\n'))
    {
        if (__file_drain(stream) != 0)
            return EOF;
    }

    return (int)(unsigned char)value;
}

// Text on its way out goes through the stream buffer, never a byte at a time to the system
static size_t __file_write_bytes(FILE* stream, const char* text, size_t count)
{
    size_t done = 0;

    if ((stream->flags & __FILE_WRITABLE) == 0)
    {
        stream->flags = stream->flags | __FILE_FAILED;
        return 0;
    }

    while (done < count)
    {
        size_t room = (size_t)BUFSIZ - stream->pending;
        size_t step = count - done;
        if (step > room)
            step = room;

        memcpy(stream->buffer + stream->pending, text + done, step);
        stream->pending = stream->pending + step;
        done = done + step;

        if (stream->pending == (size_t)BUFSIZ && __file_drain(stream) != 0)
            return done;
    }

    if ((stream->flags & __FILE_NONE) != 0)
    {
        if (__file_drain(stream) != 0)
            return done;
    }
    else if ((stream->flags & __FILE_LINE) != 0 && memchr(text, '\n', count) != (void*)0)
    {
        if (__file_drain(stream) != 0)
            return done;
    }

    return done;
}

static int __file_fill(FILE* stream)
{
    ssize_t step;

    if ((stream->flags & __FILE_READABLE) == 0)
    {
        stream->flags = stream->flags | __FILE_FAILED;
        return -1;
    }
    if (stream->position < stream->pending)
        return 0;

    step = read(stream->descriptor, stream->buffer, (size_t)BUFSIZ);
    if (step < 0)
    {
        stream->flags = stream->flags | __FILE_FAILED;
        return -1;
    }
    if (step == 0)
    {
        stream->flags = stream->flags | __FILE_AT_END;
        return -1;
    }

    stream->position = 0;
    stream->pending = (size_t)step;
    return 0;
}

static int __file_flags_of(const char* mode)
{
    int flags = 0;

    if (mode[0] == 'r')
        flags = __FILE_READABLE;
    else if (mode[0] == 'w')
        flags = __FILE_WRITABLE;
    else if (mode[0] == 'a')
        flags = __FILE_WRITABLE | __FILE_APPEND;
    else
        return 0;

    if (mode[1] == '+' || (mode[1] == 'b' && mode[2] == '+'))
        flags = flags | __FILE_READABLE | __FILE_WRITABLE;

    return flags;
}

static int __file_open_flags(const char* mode)
{
    int flags = __file_flags_of(mode);
    int access;

    if ((flags & __FILE_READABLE) != 0 && (flags & __FILE_WRITABLE) != 0)
        access = O_RDWR;
    else if ((flags & __FILE_WRITABLE) != 0)
        access = O_WRONLY;
    else
        access = O_RDONLY;

    if (mode[0] == 'w')
        access = access | O_CREAT | O_TRUNC;
    else if (mode[0] == 'a')
        access = access | O_CREAT | O_APPEND;

    return access;
}

FILE* fopen(const char* path, const char* mode)
{
    int flags = __file_flags_of(mode);
    int descriptor;
    FILE* stream;

    if (flags == 0)
    {
        errno = EINVAL;
        return (FILE*)0;
    }

    descriptor = open(path, __file_open_flags(mode));
    if (descriptor < 0)
        return (FILE*)0;

    stream = __file_take();
    if (stream == (FILE*)0)
    {
        close(descriptor);
        errno = EMFILE;
        return (FILE*)0;
    }

    stream->descriptor = descriptor;
    stream->flags = flags | __FILE_TAKEN;
    return stream;
}

FILE* fdopen(int descriptor, const char* mode)
{
    int flags = __file_flags_of(mode);
    FILE* stream;

    if (flags == 0)
    {
        errno = EINVAL;
        return (FILE*)0;
    }

    stream = __file_take();
    if (stream == (FILE*)0)
    {
        errno = EMFILE;
        return (FILE*)0;
    }

    stream->descriptor = descriptor;
    stream->flags = flags | __FILE_TAKEN;
    return stream;
}

int fflush(FILE* stream)
{
    int index;
    int result = 0;

    if (stream != (FILE*)0)
    {
        __file_lock(stream);
        result = __file_drain(stream);
        __file_unlock(stream);
        return result;
    }

    __file_prepare();
    for (index = 0; index < FOPEN_MAX; index++)
    {
        if ((__file_table[index].flags & __FILE_TAKEN) == 0)
            continue;
        __file_lock(&__file_table[index]);
        if (__file_drain(&__file_table[index]) != 0)
            result = EOF;
        __file_unlock(&__file_table[index]);
    }
    return result;
}

int fclose(FILE* stream)
{
    int result;

    if (stream == (FILE*)0)
        return EOF;

    __file_lock(stream);
    result = __file_drain(stream);
    if (stream->descriptor > 2 && close(stream->descriptor) != 0)
        result = EOF;

    stream->descriptor = -1;
    stream->ungot = -1;
    stream->position = 0;
    stream->pending = 0;
    __file_unlock(stream);
    stream->flags = 0;
    return result;
}

FILE* freopen(const char* path, const char* mode, FILE* stream)
{
    int descriptor;

    if (stream == (FILE*)0)
        return (FILE*)0;

    __file_lock(stream);
    __file_drain(stream);
    if (stream->descriptor > 2)
        close(stream->descriptor);
    stream->descriptor = -1;
    stream->position = 0;
    stream->pending = 0;
    stream->ungot = -1;

    if (path != (const char*)0)
    {
        stream->descriptor = open(path, __file_open_flags(mode));
        stream->flags = stream->descriptor < 0 ? 0 : __file_flags_of(mode) | __FILE_TAKEN;
    }
    descriptor = stream->descriptor;
    __file_unlock(stream);
    return descriptor < 0 ? (FILE*)0 : stream;
}

int fileno(FILE* stream)
{
    if (stream == (FILE*)0)
    {
        errno = EBADF;
        return -1;
    }
    return stream->descriptor;
}

int setvbuf(FILE* stream, char* buffer, int mode, size_t size)
{
    (void)buffer;
    (void)size;

    if (stream == (FILE*)0)
        return EOF;

    __file_lock(stream);
    __file_drain(stream);
    stream->flags = stream->flags & ~(__FILE_LINE | __FILE_NONE);
    if (mode == _IOLBF)
        stream->flags = stream->flags | __FILE_LINE;
    else if (mode == _IONBF)
        stream->flags = stream->flags | __FILE_NONE;
    __file_unlock(stream);
    return 0;
}

void setbuf(FILE* stream, char* buffer)
{
    setvbuf(stream, buffer, buffer == (char*)0 ? _IONBF : _IOFBF, (size_t)BUFSIZ);
}

int fputc(int value, FILE* stream)
{
    int result;
    if (stream == (FILE*)0)
        return EOF;
    __file_lock(stream);
    result = __file_put(stream, value);
    __file_unlock(stream);
    return result;
}

int putc(int value, FILE* stream)
{
    return fputc(value, stream);
}

int fputs(const char* text, FILE* stream)
{
    size_t length;

    if (stream == (FILE*)0 || text == (const char*)0)
        return EOF;

    length = strlen(text);
    __file_lock(stream);
    length = length - __file_write_bytes(stream, text, length);
    __file_unlock(stream);
    return length == 0 ? 0 : EOF;
}

int fgetc(FILE* stream)
{
    int value;
    if (stream == (FILE*)0)
        return EOF;

    __file_lock(stream);
    if (stream->ungot >= 0)
    {
        value = stream->ungot;
        stream->ungot = -1;
    }
    else if (__file_fill(stream) != 0)
        value = EOF;
    else
        value = (int)(unsigned char)stream->buffer[stream->position++];
    __file_unlock(stream);
    return value;
}

int getc(FILE* stream)
{
    return fgetc(stream);
}

int getchar(void)
{
    return fgetc(stdin);
}

int ungetc(int value, FILE* stream)
{
    if (stream == (FILE*)0 || value == EOF)
        return EOF;
    __file_lock(stream);
    stream->ungot = (int)(unsigned char)value;
    stream->flags = stream->flags & ~__FILE_AT_END;
    __file_unlock(stream);
    return (int)(unsigned char)value;
}

char* fgets(char* text, int size, FILE* stream)
{
    int index = 0;

    if (text == (char*)0 || size <= 0 || stream == (FILE*)0)
        return (char*)0;

    __file_lock(stream);
    while (index < size - 1)
    {
        int value = fgetc(stream);
        if (value == EOF)
            break;
        text[index] = (char)value;
        index = index + 1;
        if (value == '\n')
            break;
    }
    __file_unlock(stream);

    if (index == 0)
        return (char*)0;

    text[index] = 0;
    return text;
}

size_t fread(void* destination, size_t size, size_t count, FILE* stream)
{
    unsigned char* bytes = (unsigned char*)destination;
    size_t wanted;
    size_t done = 0;

    if (stream == (FILE*)0 || size == 0 || count == 0)
        return 0;

    wanted = size * count;
    __file_lock(stream);
    while (done < wanted)
    {
        size_t available;
        size_t step;

        if (stream->ungot >= 0)
        {
            bytes[done] = (unsigned char)stream->ungot;
            stream->ungot = -1;
            done = done + 1;
            continue;
        }

        if (__file_fill(stream) != 0)
            break;

        available = stream->pending - stream->position;
        step = wanted - done;
        if (step > available)
            step = available;

        memcpy(bytes + done, stream->buffer + stream->position, step);
        stream->position = stream->position + step;
        done = done + step;
    }
    __file_unlock(stream);

    return done / size;
}

size_t fwrite(const void* source, size_t size, size_t count, FILE* stream)
{
    size_t wanted;

    if (stream == (FILE*)0 || size == 0 || count == 0)
        return 0;

    wanted = size * count;
    __file_lock(stream);
    wanted = __file_write_bytes(stream, (const char*)source, wanted);
    __file_unlock(stream);
    return wanted / size;
}

int fseek(FILE* stream, long offset, int whence)
{
    off_t placed;

    if (stream == (FILE*)0)
        return -1;

    __file_lock(stream);
    __file_drain(stream);
    if (whence == SEEK_CUR)
        offset = offset - (long)(stream->pending - stream->position);

    stream->position = 0;
    stream->pending = 0;
    stream->ungot = -1;
    stream->flags = stream->flags & ~__FILE_AT_END;

    placed = lseek(stream->descriptor, (off_t)offset, whence);
    __file_unlock(stream);
    return placed < 0 ? -1 : 0;
}

long ftell(FILE* stream)
{
    off_t placed;
    long result = -1;

    if (stream == (FILE*)0)
        return -1;

    __file_lock(stream);
    __file_drain(stream);
    placed = lseek(stream->descriptor, 0, SEEK_CUR);
    if (placed >= 0)
        result = (long)(placed - (off_t)(stream->pending - stream->position));
    __file_unlock(stream);
    return result;
}

void rewind(FILE* stream)
{
    if (stream == (FILE*)0)
        return;
    __file_lock(stream);
    fseek(stream, 0, SEEK_SET);
    stream->flags = stream->flags & ~__FILE_FAILED;
    __file_unlock(stream);
}

int feof(FILE* stream)
{
    return stream != (FILE*)0 && (stream->flags & __FILE_AT_END) != 0;
}

int ferror(FILE* stream)
{
    return stream != (FILE*)0 && (stream->flags & __FILE_FAILED) != 0;
}

void clearerr(FILE* stream)
{
    if (stream == (FILE*)0)
        return;
    __file_lock(stream);
    stream->flags = stream->flags & ~(__FILE_AT_END | __FILE_FAILED);
    __file_unlock(stream);
}

void flockfile(FILE* stream)
{
    __file_lock(stream);
}

void funlockfile(FILE* stream)
{
    __file_unlock(stream);
}

int ftrylockfile(FILE* stream)
{
#if defined(__linux__)
    void* self = __libc_thread_self();
    if (stream->owner != self)
    {
        if (__libc_trylock(&stream->lock) != 0)
            return -1;
        stream->owner = self;
        stream->depth = 0;
    }
    stream->depth = stream->depth + 1;
#else
    (void)stream;
#endif
    return 0;
}

void __stdio_shutdown(void)
{
    fflush((FILE*)0);
}

int remove(const char* path)
{
    return unlink(path);
}

int rename(const char* from, const char* to)
{
    return __io_rename(from, to);
}

void perror(const char* text)
{
    const char* message = strerror(errno);
    __file_lock(stderr);
    if (text != (const char*)0 && text[0] != 0)
    {
        fputs(text, stderr);
        fputs(": ", stderr);
    }
    fputs(message, stderr);
    fputc('\n', stderr);
    fflush(stderr);
    __file_unlock(stderr);
}

#else

void __printf(const char* text);

// The host decodes every chunk on its own, so a code point that a chunk or call would split waits here
static char __printf_carry[3];
static int __printf_carry_length;

static int __printf_unfinished_length(const char* text, int length)
{
    int back = 0;
    int lead;
    int needed;
    while (back < 3 && back < length && ((unsigned char)text[length - 1 - back] & 0xc0) == 0x80)
        back = back + 1;
    if (back == length)
        return 0;
    lead = (unsigned char)text[length - 1 - back];
    needed = lead >= 0xf5 || lead < 0xc2 ? 1 : lead >= 0xf0 ? 4 : lead >= 0xe0 ? 3 : 2;
    return back + 1 < needed ? back + 1 : 0;
}

#endif

#define __PRINTF_LEN_NONE 0
#define __PRINTF_LEN_HH 1
#define __PRINTF_LEN_H 2
#define __PRINTF_LEN_L 3
#define __PRINTF_LEN_LL 4
#define __PRINTF_LEN_J 5
#define __PRINTF_LEN_Z 6
#define __PRINTF_LEN_T 7
#define __PRINTF_LEN_CAPITAL_L 8
#define __PRINTF_PRECISION_LIMIT 18
#define __PRINTF_CHUNK 240

// Output goes either into the caller's buffer or through a staging chunk on the caller's stack,
// so nothing the format produces is ever allocated
typedef struct __printf_sink
{
    char* buffer;
    size_t limit;
    size_t produced;
    void* stream;
    int outward;
    int pending;
    char chunk[__PRINTF_CHUNK + 1];
} __printf_sink;

static void __printf_flush(__printf_sink* sink)
{
#if defined(__CNIDARIA_FILES)
    if (sink->pending == 0)
        return;
    __file_write_bytes((FILE*)sink->stream, sink->chunk, (size_t)sink->pending);
    sink->pending = 0;
#else
    int held = __printf_unfinished_length(sink->chunk, sink->pending);
    int ready = sink->pending - held;
    int index;
    char first;
    if (ready == 0)
        return;
    first = sink->chunk[ready];
    sink->chunk[ready] = 0;
    __printf(sink->chunk);
    sink->chunk[ready] = first;
    for (index = 0; index < held; index++)
        sink->chunk[index] = sink->chunk[ready + index];
    sink->pending = held;
#endif
}

static void __printf_open_stream(__printf_sink* sink, void* stream)
{
    sink->buffer = (char*)0;
    sink->limit = 0;
    sink->produced = 0;
    sink->stream = stream;
    sink->outward = 1;
    sink->pending = 0;
#if !defined(__CNIDARIA_FILES)
    while (sink->pending < __printf_carry_length)
    {
        sink->chunk[sink->pending] = __printf_carry[sink->pending];
        sink->pending = sink->pending + 1;
    }
    __printf_carry_length = 0;
#endif
}

static void __printf_open_buffer(__printf_sink* sink, char* buffer, size_t limit)
{
    sink->buffer = buffer;
    sink->limit = limit;
    sink->produced = 0;
    sink->stream = (void*)0;
    sink->outward = 0;
    sink->pending = 0;
}

static int __printf_close(__printf_sink* sink)
{
    if (sink->outward != 0)
    {
        __printf_flush(sink);
#if !defined(__CNIDARIA_FILES)
        while (__printf_carry_length < sink->pending)
        {
            __printf_carry[__printf_carry_length] = sink->chunk[__printf_carry_length];
            __printf_carry_length = __printf_carry_length + 1;
        }
#endif
    }
    else if (sink->buffer != (char*)0 && sink->limit != 0)
        sink->buffer[sink->produced < sink->limit - 1 ? sink->produced : sink->limit - 1] = 0;

    return (int)sink->produced;
}

static int __printf_putchar(__printf_sink* sink, int ch)
{
    if (sink->outward != 0)
    {
        sink->chunk[sink->pending] = (char)ch;
        sink->pending = sink->pending + 1;
        if (sink->pending == __PRINTF_CHUNK)
            __printf_flush(sink);
    }
    else if (sink->buffer != (char*)0 && sink->limit != 0 && sink->produced < sink->limit - 1)
    {
        sink->buffer[sink->produced] = (char)ch;
    }

    sink->produced = sink->produced + 1;
    return 1;
}

static int __printf_repeat(__printf_sink* sink, int ch, int count)
{
    int written = 0;
    while (count > 0)
    {
        __printf_putchar(sink, ch);
        written = written + 1;
        count = count - 1;
    }
    return written;
}

static int __printf_write(__printf_sink* sink, const char* text, int length)
{
    int index = 0;
    while (index < length)
    {
        __printf_putchar(sink, text[index]);
        index = index + 1;
    }
    return length;
}

static int __printf_strlen(const char* text, int precision)
{
    int length = 0;
    if (text == (const char*)0)
        text = "(null)";
    while (text[length] != 0 && (precision < 0 || length < precision))
        length = length + 1;
    return length;
}

static int __printf_pad_write(__printf_sink* sink, const char* text, int length, int left, int zero, int width, char sign, const char* prefix, int prefix_len)
{
    int total = length + prefix_len;
    int written = 0;
    if (sign != 0)
        total = total + 1;
    if (!left && !zero && width > total)
        written = written + __printf_repeat(sink, ' ', width - total);
    if (sign != 0)
        written = written + __printf_putchar(sink, sign);
    if (prefix_len != 0)
        written = written + __printf_write(sink, prefix, prefix_len);
    if (!left && zero && width > total)
        written = written + __printf_repeat(sink, '0', width - total);
    written = written + __printf_write(sink, text, length);
    if (left && width > total)
        written = written + __printf_repeat(sink, ' ', width - total);
    return written;
}

static int __printf_emit_string(__printf_sink* sink, const char* text, int left, int width, int precision)
{
    int length;
    if (text == (const char*)0)
        text = "(null)";
    length = __printf_strlen(text, precision);
    return __printf_pad_write(sink, text, length, left, 0, width, 0, "", 0);
}

static int __printf_emit_char(__printf_sink* sink, int ch, int left, int width)
{
    char text[1];
    text[0] = (char)ch;
    return __printf_pad_write(sink, text, 1, left, 0, width, 0, "", 0);
}

static char* __printf_utoa(unsigned long long value, unsigned int base, int upper, char* end, int* length)
{
    char* p = end;
    int count = 0;
    do
    {
        unsigned int digit = (unsigned int)(value % (unsigned long long)base);
        p = p - 1;
        if (digit < 10)
            *p = (char)('0' + digit);
        else if (upper)
            *p = (char)('A' + digit - 10);
        else
            *p = (char)('a' + digit - 10);
        value = value / (unsigned long long)base;
        count = count + 1;
    } while (value != 0);
    *length = count;
    return p;
}

static unsigned long long __printf_read_unsigned(va_list* ap, int length)
{
    if (length == __PRINTF_LEN_LL || length == __PRINTF_LEN_J)
        return va_arg(*ap, unsigned long long);
    if (length == __PRINTF_LEN_L)
        return (unsigned long long)va_arg(*ap, unsigned long);
    if (length == __PRINTF_LEN_Z)
        return (unsigned long long)va_arg(*ap, size_t);
    if (length == __PRINTF_LEN_T)
        return (unsigned long long)va_arg(*ap, ptrdiff_t);
    if (length == __PRINTF_LEN_H)
        return (unsigned long long)(unsigned short)va_arg(*ap, unsigned int);
    if (length == __PRINTF_LEN_HH)
        return (unsigned long long)(unsigned char)va_arg(*ap, unsigned int);
    return (unsigned long long)va_arg(*ap, unsigned int);
}

static unsigned long long __printf_read_signed(va_list* ap, int length, int* negative)
{
    long long value;
    if (length == __PRINTF_LEN_LL || length == __PRINTF_LEN_J)
        value = va_arg(*ap, long long);
    else if (length == __PRINTF_LEN_L)
        value = (long long)va_arg(*ap, long);
    else if (length == __PRINTF_LEN_Z || length == __PRINTF_LEN_T)
        value = (long long)va_arg(*ap, ptrdiff_t);
    else if (length == __PRINTF_LEN_H)
        value = (long long)(short)va_arg(*ap, int);
    else if (length == __PRINTF_LEN_HH)
        value = (long long)(signed char)va_arg(*ap, int);
    else
        value = (long long)va_arg(*ap, int);

    if (value < 0)
    {
        *negative = 1;
        return 0ull - (unsigned long long)value;
    }

    *negative = 0;
    return (unsigned long long)value;
}

static int __printf_emit_integer(__printf_sink* sink, unsigned long long value, int negative, int is_signed, unsigned int base, int upper, int alt, int zero, int left, int plus, int space, int width, int precision, int pointer_form)
{
    char buffer[65];
    char prefix[2];
    char sign = 0;
    char* digits = buffer + 65;
    int digit_len = 0;
    int zeroes = 0;
    int prefix_len = 0;
    int total;
    int written = 0;

    if (!(precision == 0 && value == 0 && !pointer_form))
        digits = __printf_utoa(value, base, upper, buffer + 65, &digit_len);

    if (is_signed)
    {
        if (negative)
            sign = '-';
        else if (plus)
            sign = '+';
        else if (space)
            sign = ' ';
    }

    if (pointer_form || (alt && base == 16 && value != 0))
    {
        prefix[0] = '0';
        if (upper)
            prefix[1] = 'X';
        else
            prefix[1] = 'x';
        prefix_len = 2;
    }
    else if (alt && base == 8 && (digit_len == 0 || *digits != '0'))
    {
        prefix[0] = '0';
        prefix_len = 1;
    }

    if (precision > digit_len)
        zeroes = precision - digit_len;
    if (precision >= 0)
        zero = 0;

    total = digit_len + zeroes + prefix_len;
    if (sign != 0)
        total = total + 1;

    if (!left && !zero && width > total)
        written = written + __printf_repeat(sink, ' ', width - total);
    if (sign != 0)
        written = written + __printf_putchar(sink, sign);
    if (prefix_len != 0)
        written = written + __printf_write(sink, prefix, prefix_len);
    if (!left && zero && width > total)
        written = written + __printf_repeat(sink, '0', width - total);
    written = written + __printf_repeat(sink, '0', zeroes);
    written = written + __printf_write(sink, digits, digit_len);
    if (left && width > total)
        written = written + __printf_repeat(sink, ' ', width - total);
    return written;
}

static int __printf_trim_float(char* buffer, int length)
{
    int dot = -1;
    int index = 0;
    while (index < length)
    {
        if (buffer[index] == '.')
            dot = index;
        index = index + 1;
    }
    if (dot < 0)
        return length;
    while (length > dot + 1 && buffer[length - 1] == '0')
        length = length - 1;
    if (length > dot && buffer[length - 1] == '.')
        length = length - 1;
    return length;
}

static double __printf_pow10(int precision)
{
    double value = 1.0;
    while (precision > 0)
    {
        value = value * 10.0;
        precision = precision - 1;
    }
    return value;
}

static int __printf_fixed_abs(double value, int precision, int alt, char* buffer)
{
    double scale;
    double place = 1.0;
    int length = 0;
    int digit;
    int index;

    if (precision < 0)
        precision = 6;
    if (precision > __PRINTF_PRECISION_LIMIT)
        precision = __PRINTF_PRECISION_LIMIT;

    scale = __printf_pow10(precision);
    value = value + 0.5 / scale;

    while (place <= value / 10.0 && place < 1000000000000000000.0)
        place = place * 10.0;

    while (place >= 1.0)
    {
        digit = (int)(value / place);
        if (digit > 9)
            digit = 9;
        buffer[length] = (char)('0' + digit);
        length = length + 1;
        value = value - (double)digit * place;
        place = place / 10.0;
    }

    if (length == 0)
    {
        buffer[length] = '0';
        length = length + 1;
    }

    if (precision > 0 || alt)
    {
        buffer[length] = '.';
        length = length + 1;
    }

    index = 0;
    while (index < precision)
    {
        value = value * 10.0;
        digit = (int)value;
        if (digit > 9)
            digit = 9;
        buffer[length] = (char)('0' + digit);
        length = length + 1;
        value = value - (double)digit;
        index = index + 1;
    }
    return length;
}

static int __printf_decimal_exp(double value)
{
    int exponent = 0;
    if (value == 0.0)
        return 0;
    while (value >= 10.0 && exponent < 308)
    {
        value = value / 10.0;
        exponent = exponent + 1;
    }
    while (value < 1.0 && exponent > -308)
    {
        value = value * 10.0;
        exponent = exponent - 1;
    }
    return exponent;
}

static int __printf_append_dec_exp(int exponent, int upper, char* buffer, int length)
{
    char temp[8];
    int temp_len = 0;
    int value;
    if (upper)
        buffer[length] = 'E';
    else
        buffer[length] = 'e';
    length = length + 1;
    if (exponent < 0)
    {
        buffer[length] = '-';
        value = 0 - exponent;
    }
    else
    {
        buffer[length] = '+';
        value = exponent;
    }
    length = length + 1;
    do
    {
        temp[temp_len] = (char)('0' + (value % 10));
        temp_len = temp_len + 1;
        value = value / 10;
    } while (value != 0);
    while (temp_len < 2)
    {
        temp[temp_len] = '0';
        temp_len = temp_len + 1;
    }
    while (temp_len > 0)
    {
        temp_len = temp_len - 1;
        buffer[length] = temp[temp_len];
        length = length + 1;
    }
    return length;
}

static int __printf_exp_abs(double value, int precision, int alt, int upper, char* buffer)
{
    int exponent = __printf_decimal_exp(value);
    int length;
    while (value >= 10.0)
        value = value / 10.0;
    while (value != 0.0 && value < 1.0)
        value = value * 10.0;
    length = __printf_fixed_abs(value, precision, alt, buffer);
    return __printf_append_dec_exp(exponent, upper, buffer, length);
}

static int __printf_float_abs(double value, int spec, int precision, int alt, int upper, char* buffer)
{
    int exponent;
    int length;
    if (precision < 0)
        precision = 6;
    if (precision > __PRINTF_PRECISION_LIMIT)
        precision = __PRINTF_PRECISION_LIMIT;

    if (spec == 'e' || spec == 'E')
        return __printf_exp_abs(value, precision, alt, upper, buffer);

    if (spec == 'g' || spec == 'G')
    {
        if (precision == 0)
            precision = 1;
        exponent = __printf_decimal_exp(value);
        if (exponent < -4 || exponent >= precision)
        {
            length = __printf_exp_abs(value, precision - 1, alt, upper, buffer);
            if (!alt)
                length = __printf_trim_float(buffer, length);
            return length;
        }
        precision = precision - exponent - 1;
        if (precision < 0)
            precision = 0;
        length = __printf_fixed_abs(value, precision, alt, buffer);
        if (!alt)
            length = __printf_trim_float(buffer, length);
        return length;
    }

    return __printf_fixed_abs(value, precision, alt, buffer);
}

static int __printf_emit_float(__printf_sink* sink, double value, int spec, int upper, int alt, int zero, int left, int plus, int space, int width, int precision)
{
    char buffer[96];
    char sign = 0;
    int length;

    if (value != value)
    {
        if (upper)
            return __printf_pad_write(sink, "NAN", 3, left, 0, width, 0, "", 0);
        return __printf_pad_write(sink, "nan", 3, left, 0, width, 0, "", 0);
    }

    if (value < 0.0 || (value == 0.0 && 1.0 / value < 0.0))
    {
        sign = '-';
        value = 0.0 - value;
    }
    else if (plus)
        sign = '+';
    else if (space)
        sign = ' ';

    if (value != 0.0 && value / 2.0 == value)
    {
        if (upper)
            return __printf_pad_write(sink, "INF", 3, left, 0, width, sign, "", 0);
        return __printf_pad_write(sink, "inf", 3, left, 0, width, sign, "", 0);
    }

    if (spec == 'a' || spec == 'A')
    {
        int hex_precision = precision;
        if (hex_precision < 0)
            hex_precision = 6;
        length = __printf_exp_abs(value, hex_precision, alt, upper, buffer);
    }
    else
    {
        length = __printf_float_abs(value, spec, precision, alt, upper, buffer);
    }
    return __printf_pad_write(sink, buffer, length, left, zero, width, sign, "", 0);
}

static void __printf_store_count(va_list* ap, int length, int count)
{
    if (length == __PRINTF_LEN_HH)
    {
        signed char* target = va_arg(*ap, signed char*);
        if (target != (signed char*)0)
            *target = (signed char)count;
    }
    else if (length == __PRINTF_LEN_H)
    {
        short* target = va_arg(*ap, short*);
        if (target != (short*)0)
            *target = (short)count;
    }
    else if (length == __PRINTF_LEN_L)
    {
        long* target = va_arg(*ap, long*);
        if (target != (long*)0)
            *target = (long)count;
    }
    else if (length == __PRINTF_LEN_Z || length == __PRINTF_LEN_T)
    {
        ptrdiff_t* target = va_arg(*ap, ptrdiff_t*);
        if (target != (ptrdiff_t*)0)
            *target = (ptrdiff_t)count;
    }
    else if (length == __PRINTF_LEN_LL || length == __PRINTF_LEN_J)
    {
        long long* target = va_arg(*ap, long long*);
        if (target != (long long*)0)
            *target = (long long)count;
    }
    else
    {
        int* target = va_arg(*ap, int*);
        if (target != (int*)0)
            *target = count;
    }
}

static int __printf_bad_format(__printf_sink* sink, const char* format, int start, int end)
{
    int count = 0;
    while (start < end && format[start] != 0)
    {
        count = count + __printf_putchar(sink, format[start]);
        start = start + 1;
    }
    return count;
}

static int __printf_format(__printf_sink* sink, const char* format, va_list* ap)
{
    int index = 0;
    int count = 0;

    while (format[index] != 0)
    {
        int start;
        int left = 0;
        int plus = 0;
        int space = 0;
        int alt = 0;
        int zero = 0;
        int width = 0;
        int precision = -1;
        int length = __PRINTF_LEN_NONE;
        int spec;

        if (format[index] != '%')
        {
            count = count + __printf_putchar(sink, format[index]);
            index = index + 1;
            continue;
        }

        start = index;
        index = index + 1;

        while (format[index] == '-' || format[index] == '+' || format[index] == ' ' || format[index] == '#' || format[index] == '0')
        {
            if (format[index] == '-')
                left = 1;
            else if (format[index] == '+')
                plus = 1;
            else if (format[index] == ' ')
                space = 1;
            else if (format[index] == '#')
                alt = 1;
            else
                zero = 1;
            index = index + 1;
        }

        if (format[index] == '*')
        {
            width = va_arg(*ap, int);
            if (width < 0)
            {
                left = 1;
                width = 0 - width;
            }
            index = index + 1;
        }
        else
        {
            while (format[index] >= '0' && format[index] <= '9')
            {
                width = width * 10 + format[index] - '0';
                index = index + 1;
            }
        }

        if (format[index] == '.')
        {
            index = index + 1;
            precision = 0;
            if (format[index] == '*')
            {
                precision = va_arg(*ap, int);
                if (precision < 0)
                    precision = -1;
                index = index + 1;
            }
            else
            {
                while (format[index] >= '0' && format[index] <= '9')
                {
                    precision = precision * 10 + format[index] - '0';
                    index = index + 1;
                }
            }
        }

        if (format[index] == 'h')
        {
            index = index + 1;
            if (format[index] == 'h')
            {
                length = __PRINTF_LEN_HH;
                index = index + 1;
            }
            else
                length = __PRINTF_LEN_H;
        }
        else if (format[index] == 'l')
        {
            index = index + 1;
            if (format[index] == 'l')
            {
                length = __PRINTF_LEN_LL;
                index = index + 1;
            }
            else
                length = __PRINTF_LEN_L;
        }
        else if (format[index] == 'j')
        {
            length = __PRINTF_LEN_J;
            index = index + 1;
        }
        else if (format[index] == 'z')
        {
            length = __PRINTF_LEN_Z;
            index = index + 1;
        }
        else if (format[index] == 't')
        {
            length = __PRINTF_LEN_T;
            index = index + 1;
        }
        else if (format[index] == 'L')
        {
            length = __PRINTF_LEN_CAPITAL_L;
            index = index + 1;
        }

        spec = format[index];
        if (spec == 0)
        {
            count = count + __printf_bad_format(sink, format, start, index);
            break;
        }

        if (left)
            zero = 0;

        if (spec == '%')
            count = count + __printf_emit_char(sink, '%', left, width);
        else if (spec == 'c')
            count = count + __printf_emit_char(sink, va_arg(*ap, int), left, width);
        else if (spec == 's')
            count = count + __printf_emit_string(sink, va_arg(*ap, char*), left, width, precision);
        else if (spec == 'd' || spec == 'i')
        {
            int negative = 0;
            unsigned long long value = __printf_read_signed(ap, length, &negative);
            count = count + __printf_emit_integer(sink, value, negative, 1, 10, 0, 0, zero, left, plus, space, width, precision, 0);
        }
        else if (spec == 'u' || spec == 'o' || spec == 'x' || spec == 'X')
        {
            unsigned long long value = __printf_read_unsigned(ap, length);
            unsigned int base = 10;
            int upper = 0;
            if (spec == 'o')
                base = 8;
            else if (spec == 'x' || spec == 'X')
                base = 16;
            if (spec == 'X')
                upper = 1;
            count = count + __printf_emit_integer(sink, value, 0, 0, base, upper, alt, zero, left, 0, 0, width, precision, 0);
        }
        else if (spec == 'p')
        {
            void* ptr = va_arg(*ap, void*);
            count = count + __printf_emit_integer(sink, (unsigned long long)(size_t)ptr, 0, 0, 16, 0, 0, zero, left, 0, 0, width, precision, 1);
        }
        else if (spec == 'f' || spec == 'F' || spec == 'e' || spec == 'E' || spec == 'g' || spec == 'G' || spec == 'a' || spec == 'A')
        {
            int upper = 0;
            if (spec == 'F' || spec == 'E' || spec == 'G' || spec == 'A')
                upper = 1;
            count = count + __printf_emit_float(sink, va_arg(*ap, double), spec, upper, alt, zero, left, plus, space, width, precision);
        }
        else if (spec == 'n')
            __printf_store_count(ap, length, count);
        else
            count = count + __printf_bad_format(sink, format, start, index + 1);

        index = index + 1;
    }

    return count;
}

#if defined(__CNIDARIA_FILES)

int vfprintf(FILE* stream, const char* format, va_list arguments)
{
    __printf_sink sink;
    va_list ap;
    int count;

    if (stream == (FILE*)0)
        return -1;

    va_copy(ap, arguments);
    __file_lock(stream);
    __printf_open_stream(&sink, stream);
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    __file_unlock(stream);
    return count;
}

int fprintf(FILE* stream, const char* format, ...)
{
    va_list ap;
    int count;

    va_start(ap, format);
    count = vfprintf(stream, format, ap);
    va_end(ap);
    return count;
}

#endif

static void* __printf_console(void)
{
#if defined(__CNIDARIA_FILES)
    return (void*)stdout;
#else
    return (void*)0;
#endif
}

#if defined(__CNIDARIA_FILES)
#define __PRINTF_CONSOLE_LOCK() __file_lock(stdout)
#define __PRINTF_CONSOLE_UNLOCK() __file_unlock(stdout)
#else
#define __PRINTF_CONSOLE_LOCK() ((void)0)
#define __PRINTF_CONSOLE_UNLOCK() ((void)0)
#endif

int vprintf(const char* format, va_list arguments)
{
    __printf_sink sink;
    va_list ap;
    int count;

    va_copy(ap, arguments);
    __PRINTF_CONSOLE_LOCK();
    __printf_open_stream(&sink, __printf_console());
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    __PRINTF_CONSOLE_UNLOCK();
    return count;
}

int printf(const char* format, ...)
{
    __printf_sink sink;
    va_list ap;
    int count;

    va_start(ap, format);
    __PRINTF_CONSOLE_LOCK();
    __printf_open_stream(&sink, __printf_console());
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    __PRINTF_CONSOLE_UNLOCK();
    return count;
}

int vsnprintf(char* buffer, size_t size, const char* format, va_list arguments)
{
    __printf_sink sink;
    va_list ap;
    int count;

    va_copy(ap, arguments);
    __printf_open_buffer(&sink, buffer, size);
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    return count;
}

int snprintf(char* buffer, size_t size, const char* format, ...)
{
    __printf_sink sink;
    va_list ap;
    int count;

    va_start(ap, format);
    __printf_open_buffer(&sink, buffer, size);
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    return count;
}

int vsprintf(char* buffer, const char* format, va_list arguments)
{
    return vsnprintf(buffer, (size_t)-1, format, arguments);
}

int sprintf(char* buffer, const char* format, ...)
{
    __printf_sink sink;
    va_list ap;
    int count;

    va_start(ap, format);
    __printf_open_buffer(&sink, buffer, (size_t)-1);
    count = __printf_format(&sink, format, &ap);
    va_end(ap);
    __printf_close(&sink);
    return count;
}

int putchar(int character)
{
    __printf_sink sink;

    __PRINTF_CONSOLE_LOCK();
    __printf_open_stream(&sink, __printf_console());
    __printf_putchar(&sink, (int)(unsigned char)character);
    __printf_close(&sink);
    __PRINTF_CONSOLE_UNLOCK();
    return (int)(unsigned char)character;
}

int puts(const char* text)
{
    __printf_sink sink;
    int index = 0;

    __PRINTF_CONSOLE_LOCK();
    __printf_open_stream(&sink, __printf_console());
    while (text[index] != 0)
    {
        __printf_putchar(&sink, (int)(unsigned char)text[index]);
        index = index + 1;
    }
    __printf_putchar(&sink, '\n');
    __printf_close(&sink);
    __PRINTF_CONSOLE_UNLOCK();
    return index + 1;
}


// for testing purposes only:
#if defined(__linux__) && defined(__x86_64__)
void shutdown(void)
{
    __asm__ volatile(
        "mov eax, 169\n"
        "syscall"
        :
    : [magic1] "{rdi}"(0xfee1deadu), [magic2] "{rsi}"(0x28121969u), [cmd] "{rdx}"(0x4321fedcu), [arg] "{r10}"((void*)0)
        : "rax", "rcx", "r11", "memory");
}
#elif defined(__linux__) && defined(__i386__)
void shutdown(void)
{
    __asm__ volatile(
        "push ebx\n"
        "mov eax, 88\n"
        ".byte 0xcd, 0x80\n"
        "pop ebx"
        :
    : [magic1] "{ebx}"(0xfee1deadu), [magic2] "{ecx}"(0x28121969u), [cmd] "{edx}"(0x4321fedcu), [arg] "{esi}"((void*)0)
        : "eax", "memory");
}
#elif defined(__linux__) && defined(__aarch64__)
void shutdown(void)
{
    __asm__ volatile(
        "mov x8, #142\n"
        "svc #0"
        :
    : [magic1] "{x0}"(0xfee1deadu), [magic2] "{x1}"(0x28121969u), [cmd] "{x2}"(0x4321fedcu), [arg] "{x3}"((void*)0)
        : "x8", "memory");
}
#elif defined(__linux__) && defined(__arm__)
void shutdown(void)
{
    __asm__ volatile(
        "mov r7, #88\n"
        "svc #0"
        :
    : [magic1] "{r0}"(0xfee1deadu), [magic2] "{r1}"(0x28121969u), [cmd] "{r2}"(0x4321fedcu), [arg] "{r3}"((void*)0)
        : "r7", "memory");
}
#elif defined(__linux__) && defined(__riscv)
void shutdown(void)
{
    __asm__ volatile(
        "addi a7, zero, 142\n"
        "ecall"
        :
    : [magic1] "{a0}"(0xfee1deadu), [magic2] "{a1}"(0x28121969u), [cmd] "{a2}"(0x4321fedcu), [arg] "{a3}"((void*)0)
        : "a7", "memory");
}
#elif defined(__linux__)
void shutdown(void);
#endif
