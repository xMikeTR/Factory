using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// UI mutants cover the page's own child files, not only the page file, so a split page is mutated where its elements are.
public sealed class UiPageFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ui-page-files").FullName;

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private void Put(string rel, string text)
    {
        var full = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void The_page_comes_first_then_the_local_files_it_imports_followed_through_and_each_once()
    {
        Put("src/Page.tsx", "import { A } from './parts/A';\nimport B from \"./B\";\nimport { x } from 'react';\nimport './shared/style';\n");
        Put("src/parts/A.tsx", "import { B } from '../B';\nexport const A = 1;\n");
        Put("src/B.tsx", "import { C } from './parts';\nexport const B = 1;\n");
        Put("src/parts/index.ts", "export const C = 1;\n");
        Put("src/shared/style.ts", "export {};\n");

        Assert.Equal(["src/Page.tsx", "src/parts/A.tsx", "src/B.tsx", "src/parts/index.ts", "src/shared/style.ts"], UiPageFiles.Of(_root, "src/Page.tsx"));
    }

    [Fact]
    public void An_import_that_leaves_the_checkout_or_names_a_package_is_not_followed_and_a_missing_page_is_just_itself()
    {
        Put("src/Page.tsx", "import a from '../../outside';\nimport b from 'lodash';\n");

        Assert.Equal(["src/Page.tsx"], UiPageFiles.Of(_root, "src/Page.tsx"));
        Assert.Equal(["src/Nope.tsx"], UiPageFiles.Of(_root, "src/Nope.tsx"));
    }

    [Fact]
    public void A_mutant_is_applied_in_the_file_that_holds_its_element_and_a_miss_says_how_many_files_were_looked_in()
    {
        const string page = "import { Child } from './Child';\nexport const Page = () => <Child />;\n";
        const string child = "export const Child = () => <button data-ui-id=\"save\" tone=\"neutral\">Save</button>;\n";
        var m = Mutant("save");

        var (file, text, skipped) = UiPageFiles.Apply([("src/Page.tsx", page), ("src/Child.tsx", child)], m);

        Assert.Equal("src/Child.tsx", file);
        Assert.Null(skipped);
        Assert.Contains("tone=\"critical\"", text);

        var (none, _, why) = UiPageFiles.Apply([("src/Page.tsx", page), ("src/Child.tsx", child)], Mutant("absent"));
        Assert.Null(none);
        Assert.Contains("not found in the page or in the 1 local file(s)", why);
        Assert.Contains("placement not found in the page", UiPageFiles.Apply([("src/Page.tsx", page)], Mutant("absent")).Skipped);
    }

    private static UiMutant Mutant(string placement) =>
        new("m1", placement, "token", Microsoft.FSharp.Core.FSharpOption<string>.Some("tone"), Microsoft.FSharp.Core.FSharpOption<string>.Some("neutral"), Microsoft.FSharp.Core.FSharpOption<string>.Some("critical"));
}
