using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// A registry holds P sources, not a project: `p check` needs the compiled model, so the factory builds one in a scratch directory.
public class PModelTests
{
    private static string Dir() => Directory.CreateTempSubdirectory("pmodel").FullName;

    [Fact]
    public void Every_p_source_in_behaviour_is_copied_and_listed_in_a_project_file()
    {
        var registry = Dir();
        Directory.CreateDirectory(Path.Combine(registry, "behaviour"));
        File.WriteAllText(Path.Combine(registry, "behaviour/a.p"), "// a");
        File.WriteAllText(Path.Combine(registry, "behaviour/b.p"), "// b");
        File.WriteAllText(Path.Combine(registry, "behaviour/notes.md"), "not a model");
        var scratch = Path.Combine(Dir(), "p-model");

        var prepared = PModel.Prepare(registry, scratch);

        Assert.Equal(scratch, prepared);
        Assert.True(File.Exists(Path.Combine(scratch, "a.p")) && File.Exists(Path.Combine(scratch, "b.p")));
        Assert.False(File.Exists(Path.Combine(scratch, "notes.md")));
        var project = File.ReadAllText(Path.Combine(scratch, PModel.ProjectFile));
        Assert.Contains("<PFile>a.p</PFile>", project);
        Assert.Contains("<PFile>b.p</PFile>", project);
    }

    [Fact]
    public void A_registry_without_p_sources_has_nothing_to_compile()
    {
        Assert.Null(PModel.Prepare(Dir(), Path.Combine(Dir(), "p-model")));
    }

    [Fact]
    public void Preparing_again_starts_from_a_clean_directory()
    {
        var registry = Dir();
        Directory.CreateDirectory(Path.Combine(registry, "behaviour"));
        File.WriteAllText(Path.Combine(registry, "behaviour/a.p"), "// a");
        var scratch = Path.Combine(Dir(), "p-model");
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "stale.p"), "// old");

        PModel.Prepare(registry, scratch);

        Assert.False(File.Exists(Path.Combine(scratch, "stale.p")));
    }

    static void Put(string root, string rel, string text)
    {
        var f = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
    }

    const string Tc = "event e; machine M { start state S {} } test tcX [main = M]: { M };";

    [Fact]
    public void Nested_p_files_are_copied_with_their_paths_and_one_project_covers_them()
    {
        var registry = Dir();
        Put(registry, "behaviour/top.p", "// top");
        Put(registry, "behaviour/generated/orders/PSrc/Orders.p", "// o");
        Put(registry, "behaviour/generated/orders/PGenerated/Skip.p", "// built output");
        var scratch = Path.Combine(Dir(), "p-model");

        PModel.Prepare(registry, scratch);

        Assert.True(File.Exists(Path.Combine(scratch, "generated/orders/PSrc/Orders.p")));
        Assert.False(File.Exists(Path.Combine(scratch, "generated/orders/PGenerated/Skip.p")));
        var project = Assert.Single(PModel.Projects(scratch));
        Assert.Equal(["generated/orders/PSrc/Orders.p", "top.p"], project.Files);
        Assert.Equal(PModel.ProjectFile, project.Name);
    }

    [Fact]
    public void Two_project_folders_are_each_compiled_and_checked_in_their_own_folder()
    {
        var registry = Dir();
        Put(registry, "behaviour/generated/a/A.pproj", "<Project><ProjectName>A</ProjectName><InputFiles><PFile>./PSrc/</PFile></InputFiles></Project>");
        Put(registry, "behaviour/generated/a/PSrc/A.p", Tc.Replace("tcX", "tcA"));
        Put(registry, "behaviour/generated/b/B.pproj", "<Project><ProjectName>B</ProjectName><InputFiles><PFile>./B.p</PFile></InputFiles></Project>");
        Put(registry, "behaviour/generated/b/B.p", Tc.Replace("tcX", "tcB"));
        var scratch = Path.Combine(Dir(), "p-model");

        PModel.Prepare(registry, scratch);
        var projects = PModel.Projects(scratch);

        Assert.False(File.Exists(Path.Combine(scratch, PModel.ProjectFile)));
        Assert.Equal(["generated/a/A.pproj", "generated/b/B.pproj"], projects.Select(p => p.Name));
        Assert.Equal(["generated/a/PSrc/A.p"], projects[0].Files);
        var compile = PModel.CompileSteps(scratch, projects);
        Assert.Equal([Path.Combine(scratch, "generated/a"), Path.Combine(scratch, "generated/b")], compile.Select(s => s.WorkDir));
        Assert.All(compile, s => Assert.Equal("p compile", s.Command));
        Assert.Contains("generated/a/A.pproj", compile[0].Name);

        var check = Assert.Single(PModel.CheckSteps(scratch, projects, "p check -tc tcB -s 10", "D-1 [p]"));
        Assert.Equal(Path.Combine(scratch, "generated/b"), check.WorkDir);
        Assert.Contains("generated/b/B.pproj", check.Name);
        // a test case no project declares runs in every project, so it cannot pass by being missed
        Assert.Equal(2, PModel.CheckSteps(scratch, projects, "p check -tc tcNone", "D-1 [p]").Count);
    }

    [Fact]
    public void Two_project_files_in_one_folder_each_name_theirs_to_p_compile()
    {
        var registry = Dir();
        Put(registry, "behaviour/X.pproj", "<Project><InputFiles><PFile>./m.p</PFile></InputFiles></Project>");
        Put(registry, "behaviour/Y.pproj", "<Project><InputFiles><PFile>./m.p</PFile></InputFiles></Project>");
        Put(registry, "behaviour/m.p", Tc);
        var scratch = Path.Combine(Dir(), "p-model");
        PModel.Prepare(registry, scratch);

        var compile = PModel.CompileSteps(scratch, PModel.Projects(scratch));

        Assert.Equal(["p compile --pproj \"X.pproj\"", "p compile --pproj \"Y.pproj\""], compile.Select(s => s.Command));
    }

    [Fact]
    public void A_top_level_only_layout_still_gets_one_generated_project_at_the_root()
    {
        var registry = Dir();
        Put(registry, "behaviour/a.p", Tc);
        var scratch = Path.Combine(Dir(), "p-model");
        PModel.Prepare(registry, scratch);

        var projects = PModel.Projects(scratch);

        var compile = Assert.Single(PModel.CompileSteps(scratch, projects));
        Assert.Equal((scratch, "P compile", "p compile"), (compile.WorkDir, compile.Name, compile.Command));
        var check = Assert.Single(PModel.CheckSteps(scratch, projects, "p check -tc tcX", "D-1 [p]"));
        Assert.Equal((scratch, "D-1 [p]"), (check.WorkDir, check.Name));
    }

    [Fact]
    public void The_real_p_compiler_builds_a_nested_project_in_its_folder()
    {
        if (Environment.GetEnvironmentVariable("FACTORY_TEST_P") != "1") return;
        var registry = Dir();
        Put(registry, "behaviour/g/a/A.pproj", "<Project><ProjectName>A</ProjectName><InputFiles><PFile>./PSrc/</PFile></InputFiles><OutputDir>./PGenerated</OutputDir></Project>");
        Put(registry, "behaviour/g/a/PSrc/A.p", "event eInc; machine C { start state Init { on eInc do { } } } machine D { start state Init { entry { var c: machine; c = new C(); send c, eInc; } } } test tcA [main = D]: { D, C };");
        var scratch = Path.Combine(Dir(), "p-model");
        PModel.Prepare(registry, scratch);
        var projects = PModel.Projects(scratch);

        foreach (var step in PModel.CompileSteps(scratch, projects).Concat(PModel.CheckSteps(scratch, projects, "p check -tc tcA", "chk")))
        {
            var psi = new System.Diagnostics.ProcessStartInfo("bash", ["-c", step.Command]) { WorkingDirectory = step.WorkDir, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, step.Command + "\n" + output);
        }
    }
}
