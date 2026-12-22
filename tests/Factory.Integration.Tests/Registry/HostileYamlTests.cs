using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// YamlDotNet < 18.1.2 exhausted the stack (uncatchable, the process dies) on a recursive anchor/alias graph
/// (GHSA-r5w3-c3gf-w53h). Registry and handover files can be written by an agent, so a hostile document must
/// become a problem line, never a crash. These go through the real reader, the same path a run takes.
public class HostileYamlTests
{
    private static string Registry(string work, string requirement = "id: REQ-1\nelements:\n  - Fares/Form\n")
    {
        var root = Path.Combine(Path.GetTempPath(), "s2-hostile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "work"));
        Directory.CreateDirectory(Path.Combine(root, "requirements"));
        File.WriteAllText(Path.Combine(root, "work", "W-1.yaml"), work);
        File.WriteAllText(Path.Combine(root, "requirements", "REQ-1.yaml"), requirement);
        return root;
    }

    public static TheoryData<string> Documents => new()
    {
        "id: W-1\nloop: &a [*a]\n",                                     // a sequence holding itself
        "id: W-1\nloop: &a { k: *a }\n",                                // a mapping holding itself
        "id: W-1\nloop: &a { k: [*a, *a] }\n",                          // a cycle through a sequence
        "&a { id: W-1, elements: [*a] }\n",                             // the document root inside itself
        "id: W-1\nloop: &a { <<: *a }\n",                               // a merge key into itself
        "id: W-1\nm:\n  ? &a [*a]\n  : 1\n",                              // a sequence holding itself, used as a mapping key
        "id: W-1\nm:\n  ? &a { k: *a }\n  : 1\n",                       // a mapping holding itself, used as a mapping key
        "id: W-1\nm: &a\n  ? *a\n  : 1\n",                              // a mapping that is its own key
        "id: W-1\n" + new string('[', 5000) + new string(']', 5000) + "\n", // very deep nesting
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task A_recursive_or_deep_work_file_is_a_problem_not_a_crash(string yaml)
    {
        var reg = await WorkRegistryReader.ReadAsync(Registry(yaml), CancellationToken.None);
        Assert.Empty(reg.Items);
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task A_recursive_or_deep_requirement_file_is_a_problem_not_a_crash(string yaml)
    {
        var reg = await WorkRegistryReader.ReadAsync(Registry("id: W-1\nrequirement: REQ-1\nelements: [Fares/Form]\nwrites: [a/**]\ndepends_on: []\ndone_when:\n  - gate: dotnet test\n", yaml), CancellationToken.None);
        Assert.Empty(reg.Items);
    }
}
