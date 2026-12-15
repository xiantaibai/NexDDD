namespace NexDDD.Domain;

/// <summary>绑定稳定的业务错误码与默认说明，避免混淆错误码和显示文本。</summary>
public sealed record ErrorDefinition
{
    public ErrorDefinition(string code, string defaultMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultMessage);
        Code = code;
        DefaultMessage = defaultMessage;
    }

    public string Code { get; }
    public string DefaultMessage { get; }
}

/// <summary>报告领域规则冲突，将参数交给入口按需本地化和脱敏。</summary>
public class DomainException : Exception
{
    public DomainException(ErrorDefinition error, params object?[] arguments)
        : base((error ?? throw new ArgumentNullException(nameof(error))).DefaultMessage)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Error = error;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    public ErrorDefinition Error { get; }
    public IReadOnlyList<object?> Arguments { get; }
}
