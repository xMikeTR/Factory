using Factory.Harness;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

public class PythonLookupTests
{
    private static Func<string, string?> Path(params (string Name, string Full)[] found) => n => found.FirstOrDefault(f => f.Name == n).Full;

    [Fact]
    public void Python3_wins_then_python_then_the_py_launcher()
    {
        Assert.Equal("python3", PythonLookup.Find(Path(("python3", "/usr/bin/python3"), ("python", "/usr/bin/python")))!.Name);
        Assert.Equal("python", PythonLookup.Find(Path(("python", @"C:\Python312\python.exe"), ("py", @"C:\Windows\py.exe")))!.Name);
        var py = PythonLookup.Find(Path(("py", @"C:\Windows\py.exe")))!;
        Assert.Equal("py -3", py.Name);
        Assert.Equal(["-3", "-m", "designc"], py.With(["-m", "designc"]));
    }

    [Fact]
    public void The_Microsoft_Store_stub_is_skipped_so_the_next_candidate_is_used()
    {
        var stub = @"C:\Users\someone\AppData\Local\Microsoft\WindowsApps\python.exe";
        Assert.True(PythonLookup.IsStoreStub(stub));
        Assert.Equal("py -3", PythonLookup.Find(Path(("python3", stub), ("python", stub), ("py", @"C:\Windows\py.exe")))!.Name);
        Assert.Null(PythonLookup.Find(Path(("python3", stub), ("python", stub))));
    }

    [Fact]
    public void Nothing_found_is_null_and_the_message_says_what_to_install()
    {
        Assert.Null(PythonLookup.Find(_ => null));
        Assert.Contains("pip install pyyaml", PythonLookup.Missing);
    }
}
