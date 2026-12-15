using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;

namespace NexDDD.Validation;

/// <summary>携带业务字段路径、稳定错误码与可由入口翻译的参数。</summary>
public sealed record InputError(string Path, string Code, params object?[] Arguments);

/// <summary>收集同一请求中的字段错误，入口负责选择返回协议。</summary>
public sealed class InputValidationException(IReadOnlyList<InputError> errors) : Exception("输入验证失败。")
{
    public IReadOnlyList<InputError> Errors { get; } = errors;
}

/// <summary>允许应用或外部扩展按请求类型异步报告输入错误。</summary>
public interface IInputValidator<in T>
{
    ValueTask<IReadOnlyList<InputError>> ValidateAsync(T input, CancellationToken ct = default);
}

/// <summary>启用默认注解验证与宿主注册的附加异步验证规则。</summary>
public static class ValidationExtensions
{
    public static INexDddBuilder AddValidation(this INexDddBuilder builder)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(ValidationBehavior<,>)))
            throw new InvalidOperationException("请勿重复启用验证管线。");

        builder.Services.AddScoped(typeof(IInputValidator<>), typeof(AnnotationValidator<>));
        return builder.AddBehavior(typeof(ValidationBehavior<,>));
    }
}

/// <summary>在执行业务逻辑前汇总所有验证器输出。</summary>
internal sealed class ValidationBehavior<T, R>(IEnumerable<IInputValidator<T>> validators) : IBehavior<T, R>
{
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        var errors = new List<InputError>();
        foreach (var validator in validators)
        {
            ct.ThrowIfCancellationRequested();
            errors.AddRange(await validator.ValidateAsync(request, ct));
        }
        if (errors.Count != 0)
            throw new InputValidationException(errors);
        return await next(ct);
    }
}

/// <summary>逐层验证嵌套对象和集合元素，当前路径去环以保留共享对象的多个位置。</summary>
internal sealed class AnnotationValidator<T> : IInputValidator<T>
{
    public ValueTask<IReadOnlyList<InputError>> ValidateAsync(T input, CancellationToken ct = default)
    {
        var errors = new List<InputError>();
        var ancestors = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Visit(input, "");
        return ValueTask.FromResult<IReadOnlyList<InputError>>(errors);

        void Visit(object? value, string path)
        {
            ct.ThrowIfCancellationRequested();
            if (value is null or string or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or decimal or Guid or Uri or CancellationToken || value.GetType().IsPrimitive || value.GetType().IsEnum)
                return;
            if (!ancestors.Add(value))
                return;

            if (ancestors.Count > 64)
                throw new InputValidationException([new InputError(path, "Validation.MaxDepth", 64)]);

            if (value is IEnumerable items)
            {
                var index = 0;
                foreach (var item in items)
                    Visit(item, $"{path}[{index++}]");
            }
            else
            {
                var results = new List<ValidationResult>();
                Validator.TryValidateObject(value, new ValidationContext(value), results, true);
                foreach (var result in results)
                    foreach (var member in result.MemberNames.DefaultIfEmpty(""))
                        errors.Add(new InputError(Combine(path, member), "Validation.DataAnnotations", result.ErrorMessage));

                foreach (var prop in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.GetMethod is not { IsPublic: true } || prop.GetIndexParameters().Length != 0 ||
                        prop.PropertyType == typeof(string) || prop.PropertyType.IsPrimitive || prop.PropertyType.IsEnum)
                        continue;
                    Visit(prop.GetValue(value), Combine(path, prop.Name));
                }
            }
            ancestors.Remove(value);
        }
    }

    private static string Combine(string path, string member) =>
        path.Length == 0 ? member : member.Length == 0 ? path : $"{path}.{member}";
}
