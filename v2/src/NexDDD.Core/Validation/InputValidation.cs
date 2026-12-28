using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;

namespace NexDDD.Validation;

/// <summary>携带业务字段路径、稳定错误码与可由入口翻译的参数。</summary>
/// <param name="Path">出错字段的路径，集合元素包含下标。</param>
/// <param name="Code">稳定的字段验证错误码。</param>
/// <param name="Arguments">用于生成字段提示的业务参数，公开输出前应检查敏感信息。</param>
public sealed record InputError(string Path, string Code, params object?[] Arguments);

/// <summary>收集同一请求中的字段错误，入口负责选择返回协议。</summary>
/// <param name="errors">包含字段路径、稳定错误码及参数的验证错误集合。</param>
public sealed class InputValidationException(IReadOnlyList<InputError> errors) : Exception("输入验证失败。")
{
    /// <summary>本次输入检查发现的字段错误集合，由调用入口选择展示协议。</summary>
    public IReadOnlyList<InputError> Errors { get; } = errors;
}

/// <summary>允许应用或外部扩展按请求类型异步报告输入错误。</summary>
/// <typeparam name="T">需要检查输入约束的请求类型。</typeparam>
public interface IInputValidator<in T>
{
    /// <summary>异步检查输入并返回字段路径、错误码和参数，空错误集合表示验证通过。</summary>
    /// <param name="input">待验证的强类型输入对象。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>字段错误的只读集合，空集合表示检查通过。</returns>
    ValueTask<IReadOnlyList<InputError>> ValidateAsync(T input, CancellationToken ct = default);
}

/// <summary>启用默认注解验证与宿主注册的附加异步验证规则。</summary>
public static class ValidationExtensions
{
    /// <summary>启用默认注解验证器和通用验证管线，重复启用时报告配置错误。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddValidation(this INexDddBuilder builder)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(ValidationBehavior<,>)))
            throw new InvalidOperationException("请勿重复启用验证管线。");

        builder.Services.AddScoped(typeof(IInputValidator<>), typeof(AnnotationValidator<>));
        return builder.AddBehavior(typeof(ValidationBehavior<,>));
    }
}

/// <summary>在执行业务逻辑前汇总所有验证器输出。</summary>
/// <param name="validators">当前输入类型的验证器集合，按注册顺序逐个等待。</param>
/// <typeparam name="T">需要检查输入约束的请求类型。</typeparam>
/// <typeparam name="R">业务处理返回的结果类型。</typeparam>
internal sealed class ValidationBehavior<T, R>(IEnumerable<IInputValidator<T>> validators) : IBehavior<T, R>
{
    /// <summary>顺序等待全部验证器并汇总错误，有错误时阻止业务处理，避免共享作用域服务被并发调用。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>输入验证通过后由后续管线生成的业务结果。</returns>
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        List<InputError>? errors = null;
        foreach (var validator in validators)
        {
            ct.ThrowIfCancellationRequested();
            var reported = await validator.ValidateAsync(request, ct);
            if (reported.Count != 0)
                (errors ??= []).AddRange(reported);
        }
        if (errors is { Count: > 0 })
            throw new InputValidationException(errors);
        return await next(ct);
    }
}

/// <summary>逐层验证嵌套对象和集合元素，当前路径去环以保留共享对象的多个位置。</summary>
/// <typeparam name="T">需要检查输入约束的请求类型。</typeparam>
internal sealed class AnnotationValidator<T> : IInputValidator<T>
{
    /// <summary>递归验证嵌套对象及集合并汇总字段错误，沿当前祖先路径去环以保留共享对象的不同路径。</summary>
    /// <param name="input">待验证的强类型输入对象。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>字段错误的只读集合，空集合表示检查通过。</returns>
    public ValueTask<IReadOnlyList<InputError>> ValidateAsync(T input, CancellationToken ct = default)
    {
        List<InputError>? errors = null;
        // 同一次验证只遍历一条祖先链，最多六十四层。逐个节点复用结果缓冲区。
        List<object>? ancestors = null;
        var results = new List<ValidationResult>();
        Visit(input, "");
        return ValueTask.FromResult<IReadOnlyList<InputError>>(errors is null ? Array.Empty<InputError>() : errors);

        // 跳过标量并沿对象和集合递归，维护带索引的字段路径；深度超过六十四层时报告验证错误。
        void Visit(object? value, string path)
        {
            ct.ThrowIfCancellationRequested();
            if (value is null or string or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or decimal or Guid or Uri or CancellationToken || value.GetType().IsPrimitive || value.GetType().IsEnum)
                return;
            if (ancestors != null)
                foreach (var ancestor in ancestors)
                    if (ReferenceEquals(value, ancestor)) return;
            if (ancestors?.Count >= 64)
                throw new InputValidationException([new InputError(path, "Validation.MaxDepth", 64)]);

            if (value is IEnumerable items)
            {
                (ancestors ??= []).Add(value);
                var index = 0;
                foreach (var item in items)
                    Visit(item, $"{path}[{index++}]");
            }
            else
            {
                results.Clear();
                Validator.TryValidateObject(value, new ValidationContext(value), results, true);
                foreach (var result in results)
                    foreach (var member in result.MemberNames.DefaultIfEmpty(""))
                        (errors ??= []).Add(new InputError(Combine(path, member), "Validation.DataAnnotations", result.ErrorMessage));

                // 叶节点没有递归分支，无需为只包含标量的输入创建祖先集合。
                var children = ValidationProperties.For(value.GetType());
                if (children.Length == 0)
                    return;
                (ancestors ??= []).Add(value);
                foreach (var prop in children)
                    Visit(prop.GetValue(value), Combine(path, prop.Name));
            }
            // 只从当前祖先链移除；共享子对象出现在另一路径时仍须再次验证并报告对应字段位置。
            ancestors.RemoveAt(ancestors.Count - 1);
        }
    }

    /// <summary>连接父路径和成员名称，空路径直接使用另一段，避免产生多余的点号。</summary>
    /// <param name="path">包含集合索引的当前字段路径，根路径为空字符串。</param>
    /// <param name="member">追加到父路径的成员名称，可为空字符串。</param>
    /// <returns>使用点号连接且保留集合下标的完整字段路径。</returns>
    private static string Combine(string path, string member) =>
        path.Length == 0 ? member : member.Length == 0 ? path : $"{path}.{member}";
}

/// <summary>按运行时类型弱引用缓存需要继续遍历的属性，保留反射顺序且不持有输入实例。</summary>
internal static class ValidationProperties
{
    private static readonly ConditionalWeakTable<Type, PropertyInfo[]> Properties = new();

    /// <summary>仅筛选公开可读的非索引属性，实际值仍在每次验证当前对象时读取。</summary>
    /// <param name="type">当前节点的实际类型，允许同一声明类型出现不同派生对象。</param>
    /// <returns>按反射顺序排列的属性元数据，调用者只读使用。</returns>
    internal static PropertyInfo[] For(Type type) => Properties.GetValue(type, static current =>
        current.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0 &&
                property.PropertyType != typeof(string) && !property.PropertyType.IsPrimitive && !property.PropertyType.IsEnum)
            .ToArray());
}
