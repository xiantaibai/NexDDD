using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexDDD.Architecture.Tests;

/// <summary>分别检查真实还原图、实现程序集、公开参考程序集和领域源码的编译边界。</summary>
public sealed class CoreBoundaryTests
{
    private static readonly string Root = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
    private static readonly string Configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
    private static readonly string Core = Path.Combine(Root, "src/NexDDD.Core");
    private static readonly string Invalid = Path.Combine(Root, "tests/Fixtures/InvalidCore");
    private const string Di = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private const string Logging = "Microsoft.Extensions.Logging.Abstractions";
    private static readonly string[] RuntimeAssemblies =
        Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll");

    [Fact]
    public void RestoreGraphContainsOnlyApprovedPackages()
    {
        Assert.Empty(UnexpectedDependencies(Core));
    }

    [Fact]
    public void ImplementationAndPublicContractsUseOnlyApprovedAssemblies()
    {
        Assert.Empty(UnexpectedAssemblies(Core, publicApi: false));
        Assert.Empty(UnexpectedAssemblies(Core, publicApi: true));
    }

    [Fact]
    public void DomainCompilesWithOnlyTheBaseClassLibrary()
    {
        Assert.Empty(DomainErrors(Core));
    }

    [Fact]
    public void DomainNamespaceAndSourceDirectoryAgree()
    {
        foreach (var file in Directory.EnumerateFiles(Core, "*.cs", SearchOption.AllDirectories))
        {
            var folder = Path.GetRelativePath(Core, file).Split(Path.DirectorySeparatorChar)[0];
            if (folder is "bin" or "obj")
                continue;

            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
            {
                var name = string.Join(".", declaration.AncestorsAndSelf()
                    .OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(d => d.Name.ToString()));
                var inDomain = name == "NexDDD.Domain" || name.StartsWith("NexDDD.Domain.", StringComparison.Ordinal);
                Assert.True(inDomain == (folder == "Domain"), $"领域命名空间和文件位置不一致 {file}");
            }
        }
    }

    [Fact]
    public void RejectsTransitivePackageEvenIfNotDirectlyReferenced()
    {
        Assert.Contains("FluentValidation", UnexpectedDependencies(Invalid));
    }

    [Fact]
    public void RejectsThirdPartyInterfaceInPublicContract()
    {
        Assert.Contains("FluentValidation", UnexpectedAssemblies(Invalid, publicApi: true));
    }

    [Fact]
    public void RejectsMicrosoftExtensionsInDomain()
    {
        Assert.Contains(DomainErrors(Invalid), error => error.Contains("IServiceCollection"));
    }

    private static IEnumerable<string> UnexpectedDependencies(string project)
    {
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "obj/project.assets.json")));
        var root = assets.RootElement;
        var frameworks = root.GetProperty("project").GetProperty("frameworks");
        Assert.Equal("net10.0", Assert.Single(frameworks.EnumerateObject()).Name);
        var references = frameworks.GetProperty("net10.0").GetProperty("frameworkReferences");
        foreach (var item in references.EnumerateObject())
            if (item.Name != "Microsoft.NETCore.App")
                yield return item.Name;

        foreach (var library in root.GetProperty("libraries").EnumerateObject())
        {
            var name = library.Name.Split('/')[0];
            if (library.Value.GetProperty("type").GetString() != "package" || name is not (Di or Logging))
                yield return name;
        }
    }

    // 编译器生成的参考程序集保留公开签名、接口、约束和特性，剔除方法体。
    private static IEnumerable<string> UnexpectedAssemblies(string project, bool publicApi)
    {
        var output = IntermediateDirectory(project);
        var file = Path.Combine(output, publicApi ? "ref" : "", Path.GetFileName(project) + ".dll");
        using var stream = File.OpenRead(file);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.AssemblyReferences)
        {
            var name = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
            if (name is not (Di or Logging) && !RuntimeAssemblies.Any(path => Path.GetFileNameWithoutExtension(path) == name))
                yield return name;
        }
    }

    // 将领域源文件单独交给 SDK 编译，检查同一程序集内的越界调用和私有方法体。
    private static IEnumerable<string> DomainErrors(string project)
    {
        var domain = Path.Combine(project, "Domain");
        var sources = Directory.GetFiles(domain, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(sources);
        var globals = Directory.GetFiles(IntermediateDirectory(project), "*.GlobalUsings.g.cs").Single();
        var syntax = sources.Append(globals).Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file));
        var compilation = CSharpCompilation.Create("IsolatedDomain", syntax,
            RuntimeAssemblies.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        foreach (var error in compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
            yield return error.ToString();

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
                if (model.GetSymbolInfo(name).Symbol?.ToDisplayString() == "System.IServiceProvider")
                    yield return $"{tree.FilePath} 引用了服务容器。";
        }
    }

    private static string IntermediateDirectory(string project) =>
        Path.Combine(project, "obj", Configuration, "net10.0");
}
