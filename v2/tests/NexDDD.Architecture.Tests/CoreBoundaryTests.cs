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
        ManagedRuntimeAssemblies();

    /// <summary>检查事务只通过生命周期协调参与者，命令保护不依赖消息消费者的内部实现。</summary>
    /// <param name="module">参与检查的核心源码目录。</param>
    /// <param name="dependency">不应由该模块引用的实现命名空间。</param>
    [Theory]
    [InlineData("UnitOfWork", "NexDDD.Idempotency")]
    [InlineData("UnitOfWork", "NexDDD.Locking")]
    [InlineData("Idempotency", "NexDDD.Integration")]
    [InlineData("Locking", "NexDDD.Integration")]
    [InlineData("Dispatching", "NexDDD.Integration")]
    public void CommandModulesAvoidImplementationDependencies(string module, string dependency)
    {
        var files = Directory.GetFiles(Path.Combine(Core, module), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var names = tree.GetRoot().DescendantNodes().OfType<NameSyntax>().Select(name => name.ToString());
            Assert.DoesNotContain(dependency, names);
        }
    }

    /// <summary>限定模块目录、公开接口和品牌拼写。兼容清单只保留已经发布给调用方的历史名称。</summary>
    [Fact]
    public void CoreNamesFollowModuleBoundaries()
    {
        foreach (var file in Directory.EnumerateFiles(Core, "*.cs", SearchOption.AllDirectories))
        {
            var folder = Path.GetRelativePath(Core, file).Split(Path.DirectorySeparatorChar)[0];
            if (folder is "bin" or "obj") continue;
            var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetCompilationUnitRoot();
            var module = Assert.Single(syntax.Members.OfType<BaseNamespaceDeclarationSyntax>());
            Assert.Equal("NexDDD." + folder, module.Name.ToString());
            foreach (var declaration in module.Members.OfType<BaseTypeDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                if (declaration is InterfaceDeclarationSyntax) Assert.Matches("^I[A-Z]", name);
                if (name is not ("INexDddBuilder" or "INexDddConfigurationCheck" or "NexDddServiceCollectionExtensions"))
                    Assert.DoesNotContain("NexDdd", name);
                foreach (var method in declaration.DescendantNodes().OfType<MethodDeclarationSyntax>())
                    Assert.DoesNotContain("NexDdd", method.Identifier.ValueText);
            }
        }
    }

    /// <summary>核心执行实现与用户可见契约各自独立，避免处理器解析与配置代码挤回分发入口。</summary>
    /// <param name="path">相对于核心模块的执行文件路径。</param>
    /// <param name="type">此文件应负责的唯一顶层执行类型。</param>
    [Theory]
    [InlineData("Dispatching/Dispatcher.cs", "Dispatcher")]
    [InlineData("Context/OperationContext.cs", "OperationContext")]
    [InlineData("Integration/Consumption.cs", "IntegrationConsumer")]
    public void ExecutionFilesHaveOnePrimaryResponsibility(string path, string type)
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Core, path))).GetCompilationUnitRoot();
        var module = Assert.Single(root.Members.OfType<BaseNamespaceDeclarationSyntax>());
        Assert.Equal(type, Assert.Single(module.Members.OfType<BaseTypeDeclarationSyntax>()).Identifier.ValueText);
    }

    /// <summary>静态检查项目引用，并从实际还原图核对传递引用。单独运行的旧回调仅用于跨进程迁移演练。</summary>
    [Fact]
    public void RestoredProjectsStayWithinVersionTwo()
    {
        foreach (var area in new[] { "src", "samples", "tests" })
        {
            var projects = Directory.EnumerateFiles(Path.Combine(Root, area), "*.csproj", SearchOption.AllDirectories)
                .Where(path => !Path.GetRelativePath(Root, path).Split(Path.DirectorySeparatorChar)
                    .Any(segment => segment is "bin" or "obj"));
            foreach (var project in projects)
            {
                var legacy = Path.Combine(Root, "tests", "Fixtures", "LegacyCallback", "LegacyCallback.csproj");
                if (project == legacy) continue;
                var directory = Path.GetDirectoryName(project)!;
                var references = System.Xml.Linq.XDocument.Load(project).Descendants("ProjectReference");
                foreach (var reference in references)
                    CheckReference(reference.Attribute("Include")!.Value);
                var file = Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");
                if (!File.Exists(file)) continue;
                using var json = JsonDocument.Parse(File.ReadAllBytes(file));
                foreach (var entry in json.RootElement.GetProperty("libraries").EnumerateObject())
                {
                    if (entry.Value.GetProperty("type").GetString() != "project") continue;
                    CheckReference(entry.Value.GetProperty("path").GetString()!);
                }

                // 快速验证允许部分测试项目尚未还原，显式引用仍须全部检查，且不能经旧回调间接引入旧版。
                void CheckReference(string source)
                {
                    var path = Path.GetFullPath(source.Replace('\\', '/'), directory);
                    var relative = Path.GetRelativePath(Root, path);
                    Assert.False(path == legacy || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal), $"{project} 跨版本引用 {relative}");
                }
            }
        }
    }

    /// <summary>检查 Core 的直接和传递还原图，拒绝允许清单之外的依赖。</summary>
    [Fact]
    public void RestoreGraphContainsOnlyApprovedPackages()
    {
        Assert.Empty(UnexpectedDependencies(Core));
    }

    /// <summary>分别检查实现程序集和公开参考程序集引用，防止公开签名或实现引入未允许组件。</summary>
    [Fact]
    public void ImplementationAndPublicContractsUseOnlyApprovedAssemblies()
    {
        Assert.Empty(UnexpectedAssemblies(Core, publicApi: false));
        Assert.Empty(UnexpectedAssemblies(Core, publicApi: true));
    }

    /// <summary>仅用运行时基础类库编译领域源码，验证其未调用其他核心模块或外部组件。</summary>
    [Fact]
    public void DomainCompilesWithOnlyTheBaseClassLibrary()
    {
        Assert.Empty(DomainErrors(Core));
    }

    /// <summary>核对领域命名空间与源码目录一致，使后续独立编译检查覆盖全部领域声明。</summary>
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

    /// <summary>使用真实传递依赖负例，验证只检查直接包引用无法绕过依赖边界。</summary>
    [Fact]
    public void RejectsTransitivePackageEvenIfNotDirectlyReferenced()
    {
        Assert.Contains("FluentValidation", UnexpectedDependencies(Invalid));
    }

    /// <summary>通过公开接口包含第三方类型的负例，验证公开参考程序集检查能够拦截越界。</summary>
    [Fact]
    public void RejectsThirdPartyInterfaceInPublicContract()
    {
        Assert.Contains("FluentValidation", UnexpectedAssemblies(Invalid, publicApi: true));
    }

    /// <summary>验证领域即使位于 Core 内，也不能引用其他核心模块允许使用的官方扩展抽象。</summary>
    [Fact]
    public void RejectsMicrosoftExtensionsInDomain()
    {
        Assert.Contains(DomainErrors(Invalid), error => error.Contains("IServiceCollection"));
    }

    /// <summary>读取实际还原资产，检查目标框架、框架引用及直接与传递包图。</summary>
    /// <param name="project">需要核对的项目目录。</param>
    /// <returns>全部未获允许的依赖名称，正常项目应为空集合。</returns>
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

    /// <summary>检查实现或参考程序集的引用，参考程序集用于核对公开签名、接口、约束及特性。</summary>
    /// <param name="project">需要检查的项目目录。</param>
    /// <param name="publicApi">是否检查不包含方法体的公开参考程序集。</param>
    /// <returns>引用中不属于基础类库或明确允许抽象的程序集名称。</returns>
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

    /// <summary>独立编译领域源文件，并检查同一程序集内的越界调用及非公开方法体。</summary>
    /// <param name="project">包含领域源码及生成全局引用的项目目录。</param>
    /// <returns>编译错误及领域越界引用诊断。</returns>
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

    /// <summary>只收集带程序集元数据的运行时文件，避免 Windows 原生运行库被误当作 C# 编译引用。</summary>
    /// <returns>可用于领域独立编译的基础类库程序集路径。</returns>
    private static string[] ManagedRuntimeAssemblies()
    {
        var assemblies = new List<string>();
        foreach (var file in Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"))
        {
            using var stream = File.OpenRead(file);
            using var pe = new PEReader(stream);
            if (pe.HasMetadata && pe.GetMetadataReader().IsAssembly)
                assemblies.Add(file);
        }
        return assemblies.ToArray();
    }

    /// <summary>根据当前测试配置定位目标项目的中间程序集及生成文件。</summary>
    /// <param name="project">目标项目目录。</param>
    /// <returns>与当前测试的构建配置和目标框架一致的中间目录。</returns>
    private static string IntermediateDirectory(string project) =>
        Path.Combine(project, "obj", Configuration, "net10.0");
}
