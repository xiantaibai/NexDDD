using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexDDD.Architecture.Tests;

/// <summary>核对 Core 手写源码的中文学习注释，覆盖非公开方法、主构造函数和局部函数，防止后续增量遗漏。</summary>
public sealed class CommentCoverageTests
{
    /// <summary>检查 Core 全部手写类型及成员，构建产物不参与源码规则。</summary>
    [Fact]
    public void CoreDeclarationsHaveChineseLearningComments()
    {
        var root = Path.GetFullPath("../../../../../src/NexDDD.Core", AppContext.BaseDirectory);
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj")).ToArray();
        Assert.NotEmpty(files);
        var failures = files.SelectMany(file => Inspect(File.ReadAllText(file))
            .Select(problem => $"{Path.GetRelativePath(root, file)}: {problem}"));
        Assert.Empty(failures);
    }

    /// <summary>用缺失类型、私有方法、构造、显式实现及参数等反例验证检查确实能够拒绝遗漏。</summary>
    /// <param name="source">供语法分析的独立负例片段，不会被编译或执行。</param>
    [Theory]
    [InlineData("class Missing {}")]
    [InlineData("/// <summary>示例类型。</summary>\nclass Sample { private void Missing() {} }")]
    [InlineData("/// <summary>示例类型。</summary>\nclass Sample { public Sample() {} }")]
    [InlineData("/// <summary>示例接口。</summary>\ninterface Sample { void Missing(); }")]
    [InlineData("/// <summary>示例类型。</summary>\nclass Sample { void IWorker.Missing() {} }")]
    [InlineData("/// <summary>检查方法参数的示例类型。</summary>\nclass Sample { /// <summary>处理输入。</summary>\nvoid Run(int missing) {} }")]
    [InlineData("/// <summary>检查返回值的示例类型。</summary>\nclass Sample { /// <summary>计算结果。</summary>\nint Run() => 1; }")]
    [InlineData("/// <summary>English only.</summary>\nclass Sample {}")]
    [InlineData("/// <summary>主构造示例。</summary>\nclass Sample(int missing) {}")]
    [InlineData("/// <summary>检查局部函数的示例类型。</summary>\nclass Sample { /// <summary>执行流程。</summary>\nvoid Run() { void Missing() {} } }")]
    [InlineData("/// <summary>示例类型。</summary>\nclass Sample { int Missing { get; } }")]
    [InlineData("/// <summary>检查继承说明的示例类型。</summary>\nclass Sample { /// <inheritdoc/>\nvoid Missing() {} }")]
    [InlineData("/// <summary>比较示例。</summary>\nclass Sample { public static bool operator ==(Sample a, Sample b) => true; }")]
    [InlineData("/// <summary>泛型示例。</summary>\nclass Sample<T> {}")]
    [InlineData("/// <summary>状态示例。</summary>\nenum Sample { Missing }")]
    [InlineData("/// <summary>检查行注释的示例类型。</summary>\nclass Sample { /// <summary>执行流程。</summary>\nvoid Run() { // English explanation\n} }")]
    public void RejectsMissingOrNonChineseComments(string source) => Assert.NotEmpty(Inspect(source));

    /// <summary>验证主构造、泛型、局部函数与参数和返回值齐全的正常片段可以通过。</summary>
    [Fact]
    public void AcceptsDocumentedPrimaryConstructorAndLocalFunction()
    {
        const string source = """
            /// <summary>保存并读取业务输入。</summary>
            /// <param name="value">初始业务值。</param>
            /// <typeparam name="T">业务值的类型。</typeparam>
            class Sample<T>(T value)
            {
                /// <summary>读取原始输入值。</summary>
                /// <returns>构造时的业务值。</returns>
                T Read()
                {
                    // 通过局部步骤取得当前值。
                    T Pick() => value;
                    return Pick();
                }
            }
            """;
        Assert.Empty(Inspect(source));
    }

    /// <summary>解析语法节点与文档结构，检查中文摘要、参数及返回值，并检查手写行注释语言。</summary>
    /// <param name="source">需要检查的源码文本，字符串字面量中的内容不作为代码注释。</param>
    /// <returns>包含行号及缺失项的诊断集合，空集合表示检查通过。</returns>
    private static IReadOnlyList<string> Inspect(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source,
            new CSharpParseOptions(documentationMode: DocumentationMode.Diagnose)).GetRoot();
        var failures = new List<string>();
        foreach (var node in root.DescendantNodes().Where(node => node is BaseTypeDeclarationSyntax
                     or DelegateDeclarationSyntax or BaseMethodDeclarationSyntax
                     or PropertyDeclarationSyntax or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax))
        {
            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (node is LocalFunctionStatementSyntax)
            {
                if (!node.GetLeadingTrivia().Any(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                        && HasChinese(trivia.ToString())))
                    failures.Add($"第 {line} 行局部函数缺少中文行注释。");
                continue;
            }
            var doc = node.GetLeadingTrivia().Select(trivia => trivia.GetStructure())
                .OfType<DocumentationCommentTriviaSyntax>().SingleOrDefault();
            if (doc is null || !HasElement(doc, "summary"))
            {
                failures.Add($"第 {line} 行 {node.Kind()} 缺少中文职责或行为摘要。");
                continue;
            }
            if (doc.ContainsDiagnostics)
                failures.Add($"第 {line} 行文档 XML 结构无效。");
            var parameters = node switch
            {
                BaseMethodDeclarationSyntax method => method.ParameterList,
                TypeDeclarationSyntax type => type.ParameterList,
                DelegateDeclarationSyntax declaration => declaration.ParameterList,
                _ => null
            };
            if (parameters is not null)
                foreach (var parameter in parameters.Parameters)
                    if (!HasElement(doc, "param", parameter.Identifier.ValueText))
                        failures.Add($"第 {line} 行参数 {parameter.Identifier.ValueText} 缺少中文说明。");
            var generics = node switch
            {
                TypeDeclarationSyntax type => type.TypeParameterList,
                MethodDeclarationSyntax method => method.TypeParameterList,
                DelegateDeclarationSyntax declaration => declaration.TypeParameterList,
                _ => null
            };
            if (generics is not null)
                foreach (var parameter in generics.Parameters)
                    if (!HasElement(doc, "typeparam", parameter.Identifier.ValueText))
                        failures.Add($"第 {line} 行泛型参数 {parameter.Identifier.ValueText} 缺少中文说明。");
            var result = node switch
            {
                MethodDeclarationSyntax method => method.ReturnType,
                DelegateDeclarationSyntax declaration => declaration.ReturnType,
                OperatorDeclarationSyntax operation => operation.ReturnType,
                ConversionOperatorDeclarationSyntax conversion => conversion.Type,
                _ => null
            };
            if (result is not null && result.ToString() != "void" && !HasElement(doc, "returns"))
                failures.Add($"第 {line} 行缺少中文返回值说明。");
        }
        foreach (var trivia in root.DescendantTrivia().Where(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                     || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)))
            if (!HasChinese(trivia.ToString()))
                failures.Add($"第 {trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1} 行注释缺少中文解释。");
        return failures;
    }

    /// <summary>按元素名和可选参数名称查找带有中文正文的 XML 文档节点。</summary>
    /// <param name="doc">当前声明的结构化文档注释。</param>
    /// <param name="element">需要查找的摘要、参数、泛型参数或返回值元素名称。</param>
    /// <param name="name">参数或泛型参数名称，其他元素为空。</param>
    /// <returns>是否存在符合条件且含中文正文的元素。</returns>
    private static bool HasElement(DocumentationCommentTriviaSyntax doc, string element, string? name = null) =>
        doc.Content.OfType<XmlElementSyntax>().Any(item => item.StartTag.Name.LocalName.ValueText == element
            && (name is null || item.StartTag.Attributes.OfType<XmlNameAttributeSyntax>()
                .Any(attribute => attribute.Identifier.Identifier.ValueText == name))
            && HasChinese(string.Concat(item.Content.OfType<XmlTextSyntax>().Select(text => text.ToString()))));

    /// <summary>识别中文汉字，允许解释句中保留英文类型名和技术词。</summary>
    /// <param name="text">待检查的文档正文或行注释。</param>
    /// <returns>文本是否至少包含一个中文汉字。</returns>
    private static bool HasChinese(string text) => text.Any(character => character is >= '\u3400' and <= '\u9fff');
}
