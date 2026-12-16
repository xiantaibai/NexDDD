using Microsoft.CodeAnalysis;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexDDD.Architecture.Tests;

/// <summary>核对实际传递包图，约束组件边界和面向扩展开发者的职责文档。</summary>
public sealed class ProviderBoundaryTests
{
    private static readonly string Source = Path.GetFullPath("../../../../../src", AppContext.BaseDirectory);

    [Theory]
    [InlineData("Cap", true, false, false)]
    [InlineData("EntityFrameworkCore", false, true, false)]
    [InlineData("Redis", false, false, true)]
    [InlineData("Snowflake", false, false, false)]
    [InlineData("Cap.PostgreSql", true, true, false)]
    public void ComponentDependenciesAreIsolated(string provider, bool cap, bool ef, bool redis)
    {
        var directory = Path.Combine(Source, "Providers", "NexDDD.Provider." + provider);
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "obj", "project.assets.json")));
        var names = assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Select(item => item.Name.Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("NexDDD.Core", names);
        Assert.Equal(cap, names.Contains("DotNetCore.CAP"));
        Assert.Equal(ef, names.Contains("Microsoft.EntityFrameworkCore"));
        Assert.Equal(redis, names.Contains("StackExchange.Redis"));
        var expected = provider == "Cap.PostgreSql"
            ? new[] { "NexDDD.Provider.Cap", "NexDDD.Provider.EntityFrameworkCore" } : [];
        Assert.Equal(expected, names.Where(name => name.StartsWith("NexDDD.Provider.", StringComparison.Ordinal)).Order());
    }

    [Fact]
    public void TypesAndPublicOptionsDescribeResponsibilitiesInChinese()
    {
        foreach (var path in Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Split(Path.DirectorySeparatorChar).Any(x => x is "bin" or "obj") || path.EndsWith(".g.cs")) continue;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
            foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                if (member is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) &&
                    !(member is PropertyDeclarationSyntax property && property.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))
                      && property.Parent is TypeDeclarationSyntax owner && owner.Identifier.ValueText.EndsWith("Options")))
                    continue;
                var text = member.GetLeadingTrivia().ToFullString();
                Assert.True(text.Contains("///") && text.Contains("<summary>") && text.Contains("</summary>") &&
                    text.Any(c => c is >= '一' and <= '龥'), $"请补充中文职责说明 {path} 第 {member.GetLocation().GetLineSpan().StartLinePosition.Line + 1} 行。");
            }
        }
    }
}
