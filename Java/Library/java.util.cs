using java.lang;
using Cnidaria.Java.Runtime;
using java.util.function;

namespace java.util;

public interface Iterator<E>
{
    bool hasNext();
    E next();

    void forEachRemaining(Consumer<E> action)
    {
        RuntimeSupport.CheckNotNull(action);
        while (hasNext())
            action.accept(next());
    }
    void remove() => throw new UnsupportedOperationException("remove");
}

public interface Comparator<T>
{
    int compare(T first, T second);

    Comparator<T> reversed() => new ReversedComparator<T>(this);

    Comparator<T> thenComparing(Comparator<T> other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new ComparatorSequence<T>(this, other);
    }

    Comparator<T> thenComparing<U>(Function<T, U> key, Comparator<U> keyComparator) => thenComparing(comparing(key, keyComparator));
    Comparator<T> thenComparing<U>(Function<T, U> key) where U : java.lang.Comparable<U> => thenComparing(comparing(key));
    Comparator<T> thenComparingInt(ToIntFunction<T> key) => thenComparing(comparingInt(key));
    Comparator<T> thenComparingLong(ToLongFunction<T> key) => thenComparing(comparingLong(key));
    Comparator<T> thenComparingDouble(ToDoubleFunction<T> key) => thenComparing(comparingDouble(key));

    static Comparator<S> naturalOrder<S>() where S : java.lang.Comparable<S> => new NaturalOrder<S>();
    static Comparator<S> reverseOrder<S>() where S : java.lang.Comparable<S> => new ReversedComparator<S>(new NaturalOrder<S>());
    static Comparator<S> nullsFirst<S>(Comparator<S> comparator) => new NullComparator<S>(comparator, isNullFirst: true);
    static Comparator<S> nullsLast<S>(Comparator<S> comparator) => new NullComparator<S>(comparator, isNullFirst: false);

    static Comparator<S> comparing<S, U>(Function<S, U> key, Comparator<U> keyComparator)
    {
        RuntimeSupport.CheckNotNull(key);
        RuntimeSupport.CheckNotNull(keyComparator);
        return new KeyComparator<S, U>(key, keyComparator);
    }

    static Comparator<S> comparing<S, U>(Function<S, U> key) where U : java.lang.Comparable<U> => comparing(key, new NaturalOrder<U>());

    static Comparator<S> comparingInt<S>(ToIntFunction<S> key)
    {
        RuntimeSupport.CheckNotNull(key);
        return new IntKeyComparator<S>(key);
    }

    static Comparator<S> comparingLong<S>(ToLongFunction<S> key)
    {
        RuntimeSupport.CheckNotNull(key);
        return new LongKeyComparator<S>(key);
    }

    static Comparator<S> comparingDouble<S>(ToDoubleFunction<S> key)
    {
        RuntimeSupport.CheckNotNull(key);
        return new DoubleKeyComparator<S>(key);
    }
}

internal sealed class NaturalOrder<T> : Comparator<T>
{
    public int compare(T first, T second) => RuntimeSupport.Compare(first, second);
}

internal sealed class ReversedComparator<T>(Comparator<T> comparator) : Comparator<T>
{
    public int compare(T first, T second) => comparator.compare(second, first);
    public Comparator<T> reversed() => comparator;
}

internal sealed class ComparatorSequence<T>(Comparator<T> primary, Comparator<T> secondary) : Comparator<T>
{
    public int compare(T first, T second)
    {
        int order = primary.compare(first, second);
        return order != 0 ? order : secondary.compare(first, second);
    }
}

// Without a comparator all other values are equal
internal sealed class NullComparator<T>(Comparator<T> comparator, bool isNullFirst) : Comparator<T>
{
    public int compare(T first, T second)
    {
        if (first is null)
            return second is null ? 0 : isNullFirst ? -1 : 1;
        if (second is null)
            return isNullFirst ? 1 : -1;

        return comparator is null ? 0 : comparator.compare(first, second);
    }
}

internal sealed class KeyComparator<T, U>(Function<T, U> key, Comparator<U> comparator) : Comparator<T>
{
    public int compare(T first, T second) => comparator.compare(key.apply(first), key.apply(second));
}

internal sealed class IntKeyComparator<T>(ToIntFunction<T> key) : Comparator<T>
{
    public int compare(T first, T second) => java.lang.Integer.compare(key.applyAsInt(first), key.applyAsInt(second));
}

internal sealed class LongKeyComparator<T>(ToLongFunction<T> key) : Comparator<T>
{
    public int compare(T first, T second) => java.lang.Long.compare(key.applyAsLong(first), key.applyAsLong(second));
}

internal sealed class DoubleKeyComparator<T>(ToDoubleFunction<T> key) : Comparator<T>
{
    public int compare(T first, T second) => java.lang.Double.compare(key.applyAsDouble(first), key.applyAsDouble(second));
}

public class NoSuchElementException : RuntimeException
{
    public NoSuchElementException()
    {
    }

    public NoSuchElementException(string message) : base(message)
    {
    }

    public NoSuchElementException(string message, global::System.Exception cause) : base(message, cause)
    {
    }

    public NoSuchElementException(global::System.Exception cause) : base(cause)
    {
    }
}
