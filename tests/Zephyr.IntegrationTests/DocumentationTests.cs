using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed partial class DocumentationTests : CliFixture
{
    [Theory]
    [InlineData("README.md", false)]
    [InlineData("eng/PackageReadme.md", false)]
    [InlineData("src/Editors/VSCode/README.md", false)]
    [InlineData("docs/language.md", true)]
    public async Task VerifyPublishedCodeSnippets(string file, bool members)
    {
        MatchCollection snippets = CodeBlock().Matches(File.ReadAllText(Path.Combine(Root, file)));
        Assert.NotEmpty(snippets);
        foreach (Match snippet in snippets)
        {
            string content = snippet.Groups[1].Value;
            if (members)
            {
                content = "using System; using Zephyr; using static Zephyr.Contract; static class Sample {\n" + content + "\n}";
            }

            string path = FilePath("Demo.zcs");
            File.WriteAllText(path, content);
            await Run(0, "verify", path, "--all");
            await Run(0, "verify", path, "--all", "--il");
        }
    }

    [GeneratedRegex("```csharp\\r?\\n([\\s\\S]*?)```")]
    private static partial Regex CodeBlock();
}
