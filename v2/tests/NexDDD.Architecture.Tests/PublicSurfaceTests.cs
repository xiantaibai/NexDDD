using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace NexDDD.Architecture.Tests;

/// <summary>从实际产物读取所有运行库可见契约，对照经评审的文本，发现签名、枚举值和默认参数的漂移。</summary>
public sealed class PublicSurfaceTests
{
    private static readonly SymbolDisplayFormat Format = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints |
            SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers |
            SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters |
            SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeConstantValue |
            SymbolDisplayMemberOptions.IncludeRef,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
            SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut |
            SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>逐项核对已批准的公开面，差异写入构建目录供审查，测试不能自动更新基线。</summary>
    [Fact]
    public void PublishedSignaturesMatchReviewedSurface()
    {
        var root = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var packages = File.ReadAllLines(Path.Combine(root, "eng", "candidate-packages.txt"))
            .Where(n => n != "NexDDD.Templates").ToArray();
        var references = packages.Select(name => MetadataReference.CreateFromFile(Path.Combine(root, "src",
            name.StartsWith("NexDDD.Provider.", StringComparison.Ordinal) ? "Providers" : "",
            name, "bin", config, "net10.0", name + ".dll"))).ToArray();
        var runtime = Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll")
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) ||
                Path.GetFileName(p) == "netstandard.dll")
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Surface", references: references.Concat(runtime));
        var actual = references.SelectMany(reference =>
        {
            var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!;
            return Describe(assembly.GlobalNamespace).Select(line => assembly.Name + " | " + line);
        }).Order(StringComparer.Ordinal).ToArray();
        var path = Path.Combine(root, "tests", "NexDDD.Architecture.Tests", "PublicSurface.txt");
        var expected = File.Exists(path) ? File.ReadAllLines(path) : [];
        if (actual.SequenceEqual(expected)) return;
        var review = Path.Combine(Path.GetDirectoryName(path)!, "obj", "PublicSurface.actual.txt");
        File.WriteAllLines(review, actual);
        Assert.Fail($"公开契约发生变化，请审查 {review}。缺失 {string.Join("、", expected.Except(actual).Take(3))}。新增 {string.Join("、", actual.Except(expected).Take(3))}。");
    }

    /// <summary>核对契约提取确实保留接口新增成员、约束、参数默认值及枚举数值。</summary>
    [Fact]
    public void SurfaceRecordsSourceAndBinaryCompatibilityRisks()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            public interface IWork<T> where T : class
            {
                void Execute(int attempts = 3);
                string? Result { get; }
            }
            public enum Outcome : byte { Rejected = 7 }
            """);
        var library = CSharpCompilation.Create("Contract", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var lines = Describe(library.Assembly.GlobalNamespace).ToArray();
        Assert.Contains(lines, line => line.Contains("attempts = 3", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("where T : class", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Rejected = 7", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("string? IWork<T>.Result", StringComparison.Ordinal));
    }

    /// <summary>列出可供包外使用或派生的类型、基类、接口与成员，包含接口增加成员等源兼容性变化。</summary>
    /// <param name="scope">程序集命名空间或已可见的嵌套类型所属范围。</param>
    /// <returns>不含实现体和成员顺序的稳定表示。</returns>
    private static IEnumerable<string> Describe(INamespaceOrTypeSymbol scope)
    {
        foreach (var symbol in scope.GetMembers())
        {
            if (symbol is INamespaceSymbol ns)
            {
                foreach (var line in Describe(ns)) yield return line;
                continue;
            }
            if (symbol.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected
                or Accessibility.ProtectedOrInternal)) continue;
            if (symbol is INamedTypeSymbol type)
            {
                var bases = type.Interfaces.Select(i => i.ToDisplayString(Format)).Order(StringComparer.Ordinal);
                var kind = type.EnumUnderlyingType is { } underlying ? "Enum(" + underlying.ToDisplayString(Format) + ")" : type.TypeKind.ToString();
                yield return $"{type.DeclaredAccessibility} {kind} {type.IsAbstract} {type.IsSealed} {type.ToDisplayString(Format)} : {type.BaseType?.ToDisplayString(Format)} {string.Join(",", bases)}".TrimEnd();
                foreach (var line in Describe(type)) yield return line;
            }
            else if (symbol is not IMethodSymbol { AssociatedSymbol: not null })
                yield return symbol.ToDisplayString(Format);
        }
    }
}
