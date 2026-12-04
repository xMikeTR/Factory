namespace Factory.S2.Setup;

public static class SetupProfile
{
    public static Task<int> RunAsync(string[] rest, SetupContext ctx, TextReader stdin, TextWriter o, TextWriter err) =>
        throw new ArgumentException("setup profile is not available yet");
}
