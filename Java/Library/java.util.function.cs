using Cnidaria.Java.Runtime;

namespace java.util.function;

public interface Supplier<T>
{
    T get();
}

public interface Consumer<T>
{
    void accept(T value);

    Consumer<T> andThen(Consumer<T> after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ConsumerSequence<T>(this, after);
    }
}

internal sealed class ConsumerSequence<T>(Consumer<T> first, Consumer<T> second) : Consumer<T>
{
    public void accept(T value)
    {
        first.accept(value);
        second.accept(value);
    }
}

public interface BiConsumer<T, U>
{
    void accept(T first, U second);

    BiConsumer<T, U> andThen(BiConsumer<T, U> after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new BiConsumerSequence<T, U>(this, after);
    }
}

internal sealed class BiConsumerSequence<T, U>(BiConsumer<T, U> before, BiConsumer<T, U> after) : BiConsumer<T, U>
{
    public void accept(T first, U second)
    {
        before.accept(first, second);
        after.accept(first, second);
    }
}

public interface Function<T, R>
{
    R apply(T value);

    Function<V, R> compose<V>(Function<V, T> before)
    {
        RuntimeSupport.CheckNotNull(before);
        return new ComposedFunction<V, T, R>(before, this);
    }

    Function<T, V> andThen<V>(Function<R, V> after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ComposedFunction<T, R, V>(this, after);
    }

    static Function<S, S> identity<S>() => new Identity<S>();
}

internal sealed class ComposedFunction<T, U, R>(Function<T, U> first, Function<U, R> second) : Function<T, R>
{
    public R apply(T value) => second.apply(first.apply(value));
}

public interface BiFunction<T, U, R>
{
    R apply(T first, U second);

    BiFunction<T, U, V> andThen<V>(Function<R, V> after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ComposedBiFunction<T, U, R, V>(this, after);
    }
}

internal sealed class ComposedBiFunction<T, U, V, R>(BiFunction<T, U, V> function, Function<V, R> after) : BiFunction<T, U, R>
{
    public R apply(T first, U second) => after.apply(function.apply(first, second));
}

public interface UnaryOperator<T> : Function<T, T>
{
    static new UnaryOperator<S> identity<S>() => new Identity<S>();
}

internal sealed class Identity<T> : UnaryOperator<T>
{
    public T apply(T value) => value;
}

public interface BinaryOperator<T> : BiFunction<T, T, T>
{
    static BinaryOperator<S> minBy<S>(Comparator<S> comparator)
    {
        RuntimeSupport.CheckNotNull(comparator);
        return new Selection<S>(comparator, isMaximum: false);
    }

    static BinaryOperator<S> maxBy<S>(Comparator<S> comparator)
    {
        RuntimeSupport.CheckNotNull(comparator);
        return new Selection<S>(comparator, isMaximum: true);
    }
}

internal sealed class Selection<T>(Comparator<T> comparator, bool isMaximum) : BinaryOperator<T>
{
    public T apply(T first, T second)
    {
        int order = comparator.compare(first, second);
        return (isMaximum ? order >= 0 : order <= 0) ? first : second;
    }
}

public interface Predicate<T>
{
    bool test(T value);

    Predicate<T> and(Predicate<T> other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new PredicateConjunction<T>(this, other);
    }

    Predicate<T> or(Predicate<T> other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new PredicateDisjunction<T>(this, other);
    }

    Predicate<T> negate() => new PredicateNegation<T>(this);

    static Predicate<S> not<S>(Predicate<S> target)
    {
        RuntimeSupport.CheckNotNull(target);
        return target.negate();
    }

    static Predicate<S> isEqual<S>(object target) => new EqualityPredicate<S>(target);
}

internal sealed class PredicateConjunction<T>(Predicate<T> left, Predicate<T> right) : Predicate<T>
{
    public bool test(T value) => left.test(value) && right.test(value);
}

internal sealed class PredicateDisjunction<T>(Predicate<T> left, Predicate<T> right) : Predicate<T>
{
    public bool test(T value) => left.test(value) || right.test(value);
}

internal sealed class PredicateNegation<T>(Predicate<T> operand) : Predicate<T>
{
    public bool test(T value) => !operand.test(value);
}

internal sealed class EqualityPredicate<T>(object target) : Predicate<T>
{
    public bool test(T value) => RuntimeSupport.AreEqual(target, (object)value);
}

public interface BiPredicate<T, U>
{
    bool test(T first, U second);

    BiPredicate<T, U> and(BiPredicate<T, U> other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new BiPredicateConjunction<T, U>(this, other);
    }

    BiPredicate<T, U> or(BiPredicate<T, U> other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new BiPredicateDisjunction<T, U>(this, other);
    }

    BiPredicate<T, U> negate() => new BiPredicateNegation<T, U>(this);
}

internal sealed class BiPredicateConjunction<T, U>(BiPredicate<T, U> left, BiPredicate<T, U> right) : BiPredicate<T, U>
{
    public bool test(T first, U second) => left.test(first, second) && right.test(first, second);
}

internal sealed class BiPredicateDisjunction<T, U>(BiPredicate<T, U> left, BiPredicate<T, U> right) : BiPredicate<T, U>
{
    public bool test(T first, U second) => left.test(first, second) || right.test(first, second);
}

internal sealed class BiPredicateNegation<T, U>(BiPredicate<T, U> operand) : BiPredicate<T, U>
{
    public bool test(T first, U second) => !operand.test(first, second);
}

public interface BooleanSupplier
{
    bool getAsBoolean();
}

public interface IntSupplier
{
    int getAsInt();
}

public interface IntConsumer
{
    void accept(int value);

    IntConsumer andThen(IntConsumer after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new IntConsumerSequence(this, after);
    }
}

internal sealed class IntConsumerSequence(IntConsumer first, IntConsumer second) : IntConsumer
{
    public void accept(int value)
    {
        first.accept(value);
        second.accept(value);
    }
}

public interface ObjIntConsumer<T>
{
    void accept(T first, int second);
}

public interface IntFunction<R>
{
    R apply(int value);
}

public interface ToIntFunction<T>
{
    int applyAsInt(T value);
}

public interface ToIntBiFunction<T, U>
{
    int applyAsInt(T first, U second);
}

public interface IntToLongFunction
{
    long applyAsLong(int value);
}

public interface IntToDoubleFunction
{
    double applyAsDouble(int value);
}

public interface IntUnaryOperator
{
    int applyAsInt(int value);

    IntUnaryOperator compose(IntUnaryOperator before)
    {
        RuntimeSupport.CheckNotNull(before);
        return new ComposedIntOperator(before, this);
    }

    IntUnaryOperator andThen(IntUnaryOperator after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ComposedIntOperator(this, after);
    }

    static IntUnaryOperator identity() => new IntIdentity();
}

internal sealed class ComposedIntOperator(IntUnaryOperator first, IntUnaryOperator second) : IntUnaryOperator
{
    public int applyAsInt(int value) => second.applyAsInt(first.applyAsInt(value));
}

internal sealed class IntIdentity : IntUnaryOperator
{
    public int applyAsInt(int value) => value;
}

public interface IntBinaryOperator
{
    int applyAsInt(int left, int right);
}

public interface IntPredicate
{
    bool test(int value);

    IntPredicate and(IntPredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new IntPredicateConjunction(this, other);
    }

    IntPredicate or(IntPredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new IntPredicateDisjunction(this, other);
    }

    IntPredicate negate() => new IntPredicateNegation(this);
}

internal sealed class IntPredicateConjunction(IntPredicate left, IntPredicate right) : IntPredicate
{
    public bool test(int value) => left.test(value) && right.test(value);
}

internal sealed class IntPredicateDisjunction(IntPredicate left, IntPredicate right) : IntPredicate
{
    public bool test(int value) => left.test(value) || right.test(value);
}

internal sealed class IntPredicateNegation(IntPredicate operand) : IntPredicate
{
    public bool test(int value) => !operand.test(value);
}

public interface LongSupplier
{
    long getAsLong();
}

public interface LongConsumer
{
    void accept(long value);

    LongConsumer andThen(LongConsumer after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new LongConsumerSequence(this, after);
    }
}

internal sealed class LongConsumerSequence(LongConsumer first, LongConsumer second) : LongConsumer
{
    public void accept(long value)
    {
        first.accept(value);
        second.accept(value);
    }
}

public interface ObjLongConsumer<T>
{
    void accept(T first, long second);
}

public interface LongFunction<R>
{
    R apply(long value);
}

public interface ToLongFunction<T>
{
    long applyAsLong(T value);
}

public interface ToLongBiFunction<T, U>
{
    long applyAsLong(T first, U second);
}

public interface LongToIntFunction
{
    int applyAsInt(long value);
}

public interface LongToDoubleFunction
{
    double applyAsDouble(long value);
}

public interface LongUnaryOperator
{
    long applyAsLong(long value);

    LongUnaryOperator compose(LongUnaryOperator before)
    {
        RuntimeSupport.CheckNotNull(before);
        return new ComposedLongOperator(before, this);
    }

    LongUnaryOperator andThen(LongUnaryOperator after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ComposedLongOperator(this, after);
    }

    static LongUnaryOperator identity() => new LongIdentity();
}

internal sealed class ComposedLongOperator(LongUnaryOperator first, LongUnaryOperator second) : LongUnaryOperator
{
    public long applyAsLong(long value) => second.applyAsLong(first.applyAsLong(value));
}

internal sealed class LongIdentity : LongUnaryOperator
{
    public long applyAsLong(long value) => value;
}

public interface LongBinaryOperator
{
    long applyAsLong(long left, long right);
}

public interface LongPredicate
{
    bool test(long value);

    LongPredicate and(LongPredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new LongPredicateConjunction(this, other);
    }

    LongPredicate or(LongPredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new LongPredicateDisjunction(this, other);
    }

    LongPredicate negate() => new LongPredicateNegation(this);
}

internal sealed class LongPredicateConjunction(LongPredicate left, LongPredicate right) : LongPredicate
{
    public bool test(long value) => left.test(value) && right.test(value);
}

internal sealed class LongPredicateDisjunction(LongPredicate left, LongPredicate right) : LongPredicate
{
    public bool test(long value) => left.test(value) || right.test(value);
}

internal sealed class LongPredicateNegation(LongPredicate operand) : LongPredicate
{
    public bool test(long value) => !operand.test(value);
}

public interface DoubleSupplier
{
    double getAsDouble();
}

public interface DoubleConsumer
{
    void accept(double value);

    DoubleConsumer andThen(DoubleConsumer after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new DoubleConsumerSequence(this, after);
    }
}

internal sealed class DoubleConsumerSequence(DoubleConsumer first, DoubleConsumer second) : DoubleConsumer
{
    public void accept(double value)
    {
        first.accept(value);
        second.accept(value);
    }
}

public interface ObjDoubleConsumer<T>
{
    void accept(T first, double second);
}

public interface DoubleFunction<R>
{
    R apply(double value);
}

public interface ToDoubleFunction<T>
{
    double applyAsDouble(T value);
}

public interface ToDoubleBiFunction<T, U>
{
    double applyAsDouble(T first, U second);
}

public interface DoubleToIntFunction
{
    int applyAsInt(double value);
}

public interface DoubleToLongFunction
{
    long applyAsLong(double value);
}

public interface DoubleUnaryOperator
{
    double applyAsDouble(double value);

    DoubleUnaryOperator compose(DoubleUnaryOperator before)
    {
        RuntimeSupport.CheckNotNull(before);
        return new ComposedDoubleOperator(before, this);
    }

    DoubleUnaryOperator andThen(DoubleUnaryOperator after)
    {
        RuntimeSupport.CheckNotNull(after);
        return new ComposedDoubleOperator(this, after);
    }

    static DoubleUnaryOperator identity() => new DoubleIdentity();
}

internal sealed class ComposedDoubleOperator(DoubleUnaryOperator first, DoubleUnaryOperator second) : DoubleUnaryOperator
{
    public double applyAsDouble(double value) => second.applyAsDouble(first.applyAsDouble(value));
}

internal sealed class DoubleIdentity : DoubleUnaryOperator
{
    public double applyAsDouble(double value) => value;
}

public interface DoubleBinaryOperator
{
    double applyAsDouble(double left, double right);
}

public interface DoublePredicate
{
    bool test(double value);

    DoublePredicate and(DoublePredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new DoublePredicateConjunction(this, other);
    }

    DoublePredicate or(DoublePredicate other)
    {
        RuntimeSupport.CheckNotNull(other);
        return new DoublePredicateDisjunction(this, other);
    }

    DoublePredicate negate() => new DoublePredicateNegation(this);
}

internal sealed class DoublePredicateConjunction(DoublePredicate left, DoublePredicate right) : DoublePredicate
{
    public bool test(double value) => left.test(value) && right.test(value);
}

internal sealed class DoublePredicateDisjunction(DoublePredicate left, DoublePredicate right) : DoublePredicate
{
    public bool test(double value) => left.test(value) || right.test(value);
}

internal sealed class DoublePredicateNegation(DoublePredicate operand) : DoublePredicate
{
    public bool test(double value) => !operand.test(value);
}
