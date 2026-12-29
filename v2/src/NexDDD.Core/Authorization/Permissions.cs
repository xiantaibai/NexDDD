using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.Authorization;

/// <summary>要求命令或查询在进入管线及读取任何历史结果前拥有指定业务权限。</summary>
/// <param name="permission">待检查的稳定业务权限名称。</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = true)]
public sealed class RequirePermissionAttribute(string permission) : Attribute
{
    /// <summary>调用当前请求前必须通过的业务权限名称，不能为空。</summary>
    public string Permission { get; } = !string.IsNullOrWhiteSpace(permission)
        ? permission : throw new ArgumentException("权限名称不能为空。");
}

/// <summary>根据服务端当前身份和租户授权命名的功能权限。</summary>
public interface IPermissionChecker
{
    /// <summary>检查当前身份在目标租户中是否拥有命名权限，拒绝时返回假。</summary>
    /// <param name="permission">待检查的稳定业务权限名称。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前身份在目标范围拥有该权限时为真。</returns>
    ValueTask<bool> AllowsAsync(string permission, CancellationToken ct);
}

/// <summary>对具体请求检查资源、操作方向和动态权限等业务条件。</summary>
/// <typeparam name="T">需要检查业务及资源授权的请求类型。</typeparam>
public interface IPermissionPolicy<in T>
{
    /// <summary>根据当前请求的资源和业务条件判定访问资格，供调度器在执行及结果重放前检查。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>请求满足当前资源及业务授权条件时为真。</returns>
    ValueTask<bool> AllowsAsync(T request, CancellationToken ct);
}

/// <summary>在读取结果或创建业务管线之前逐项检查功能权限及独立资源策略。</summary>
/// <typeparam name="T">需要检查业务及资源授权的请求类型。</typeparam>
internal static class PermissionGate<T>
{
    private static readonly string[] Required = typeof(T).GetCustomAttributes<RequirePermissionAttribute>(true)
        .Select(x => x.Permission).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>先检查权限特性，再逐个检查资源策略；缺少必需检查器或任一拒绝均抛出未授权异常。</summary>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的轻量任务。</returns>
    internal static ValueTask AuthorizeAsync(IServiceProvider services, T request, CancellationToken ct)
    {
        if (Required.Length != 0)
            return CheckAsync(services, request, ct, null);

        // 从本次作用域取得实际策略，只有确定为空的数组才能走同步路径，不能按容器推断授权结果。
        var policies = services.GetRequiredService(typeof(IEnumerable<IPermissionPolicy<T>>));
        if (policies is not IPermissionPolicy<T>[] { Length: 0 })
            return CheckAsync(services, request, ct, (IEnumerable<IPermissionPolicy<T>>)policies);
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <summary>按声明顺序等待授权，权限被拒绝时不再解析资源策略。</summary>
    /// <param name="services">提供命名权限检查器及资源策略的当前作用域。</param>
    /// <param name="request">本次操作的请求实例。</param>
    /// <param name="ct">传给每一步的取消信号。</param>
    /// <param name="policies">没有命名权限时已解析的策略，空值表示须等待权限检查完成后再解析。</param>
    /// <returns>所有检查通过时完成，拒绝或取消时向调用方传播异常。</returns>
    private static async ValueTask CheckAsync(IServiceProvider services, T request, CancellationToken ct,
        IEnumerable<IPermissionPolicy<T>>? policies)
    {
        foreach (var name in Required)
        {
            ct.ThrowIfCancellationRequested();
            if (services.GetService<IPermissionChecker>() is not { } checker || !await checker.AllowsAsync(name, ct))
                throw new UnauthorizedAccessException("未获操作授权。");
        }
        foreach (var policy in policies ?? services.GetServices<IPermissionPolicy<T>>())
        {
            ct.ThrowIfCancellationRequested();
            if (!await policy.AllowsAsync(request, ct))
                throw new UnauthorizedAccessException("未获资源授权。");
        }
        ct.ThrowIfCancellationRequested();
    }
}
