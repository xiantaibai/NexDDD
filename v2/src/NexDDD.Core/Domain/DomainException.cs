namespace NexDDD.Domain;

/// <summary>绑定稳定的业务错误码与默认说明，避免混淆错误码和显示文本。</summary>
public sealed record ErrorDefinition
{
    /// <summary>校验并绑定稳定业务错误码与默认说明，两者都必须为非空文本。</summary>
    /// <param name="code">稳定且非空的业务错误码。</param>
    /// <param name="defaultMessage">非空的默认业务错误说明。</param>
    public ErrorDefinition(string code, string defaultMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultMessage);
        Code = code;
        DefaultMessage = defaultMessage;
    }

    /// <summary>供程序判断的稳定业务错误码，不依赖显示语言。</summary>
    public string Code { get; }
    /// <summary>入口尚未本地化时可使用的默认业务说明。</summary>
    public string DefaultMessage { get; }
}

/// <summary>报告领域规则冲突，将参数交给入口按需本地化和脱敏。</summary>
public class DomainException : Exception
{
    /// <summary>使用错误定义创建领域异常，并复制错误参数，避免调用方后续修改原数组影响异常内容。</summary>
    /// <param name="error">本次违反的业务规则对应的错误定义。</param>
    /// <param name="arguments">供入口按需本地化及脱敏的业务参数。</param>
    public DomainException(ErrorDefinition error, params object?[] arguments)
        : base((error ?? throw new ArgumentNullException(nameof(error))).DefaultMessage)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Error = error;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    /// <summary>本次违反的领域规则对应的错误定义。</summary>
    public ErrorDefinition Error { get; }
    /// <summary>构造时复制的只读业务参数，入口输出前应按公开范围脱敏。</summary>
    public IReadOnlyList<object?> Arguments { get; }
}
