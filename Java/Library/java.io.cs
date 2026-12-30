namespace java.io;

public interface Serializable
{
}

public sealed class PrintStream
{
    internal PrintStream()
    {
    }

    public void print(string value) => global::System.Console.Write(value ?? "null");
    public void print(object value) => print(java.lang.String.valueOf(value));
    public void print(char[] value) => print(java.lang.String.valueOf(value));
    public void print(bool value) => print(java.lang.String.valueOf(value));
    public void print(char value) => print(java.lang.String.valueOf(value));
    public void print(int value) => print(java.lang.String.valueOf(value));
    public void print(uint value) => print(java.lang.String.valueOf(value));
    public void print(long value) => print(java.lang.String.valueOf(value));
    public void print(ulong value) => print(java.lang.String.valueOf(value));
    public void print(float value) => print(java.lang.String.valueOf(value));
    public void print(double value) => print(java.lang.String.valueOf(value));

    public void println() => global::System.Console.WriteLine();
    public void println(string value) => global::System.Console.WriteLine(value ?? "null");
    public void println(object value) => println(java.lang.String.valueOf(value));
    public void println(char[] value) => println(java.lang.String.valueOf(value));
    public void println(bool value) => println(java.lang.String.valueOf(value));
    public void println(char value) => println(java.lang.String.valueOf(value));
    public void println(int value) => println(java.lang.String.valueOf(value));
    public void println(uint value) => println(java.lang.String.valueOf(value));
    public void println(long value) => println(java.lang.String.valueOf(value));
    public void println(ulong value) => println(java.lang.String.valueOf(value));
    public void println(float value) => println(java.lang.String.valueOf(value));
    public void println(double value) => println(java.lang.String.valueOf(value));

    // The console is not buffered
    public void flush()
    {
    }
}
