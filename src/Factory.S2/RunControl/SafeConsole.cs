using System.Text;

namespace Factory.S2;

/// A run must be able to end when its terminal is gone (SIGHUP): writing to a dead terminal throws IOException, and one thrown inside a
/// signal handler or a late progress line would crash the process before the end is recorded. `Install` wraps stdout and stderr so a
/// failed write is dropped. Used by `factory-s2 run` only; every other command keeps the plain console.
public static class SafeConsole
{
    public static void Install()
    {
        Console.SetOut(TextWriter.Synchronized(new Quiet(Console.Out)));
        Console.SetError(TextWriter.Synchronized(new Quiet(Console.Error)));
    }

    private sealed class Quiet(TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value) { try { inner.Write(value); } catch (IOException) { } }
        public override void Write(string? value) { try { inner.Write(value); } catch (IOException) { } }
        public override void Write(char[] buffer, int index, int count) { try { inner.Write(buffer, index, count); } catch (IOException) { } }
        public override void WriteLine(string? value) { try { inner.WriteLine(value); } catch (IOException) { } }
        public override void Flush() { try { inner.Flush(); } catch (IOException) { } }
    }
}
