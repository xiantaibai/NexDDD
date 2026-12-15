using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.Authorization;

/// <summary>要求命令或查询在进入管线及读取任何历史结果前拥有指定业务权限。</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = true)]
public sealed class RequirePermissionAttribute(string permission) : Attribute
{
    public string Permission { get; } = !string.IsNullOrWhiteSpace(permission)
        ? permission : throw new ArgumentException("权限名称不能为空。");
}

/// <summary>根据服务端当前身份和租户授权命名的功能权限。</summary>
public interface IPermissionChecker
{
    ValueTask<bool> AllowsAsync(string permission, CancellationToken ct);
}

/// <summary>对具体请求检查资源、操作方向和动态权限等业务条件。</summary>
public interface IPermissionPolicy<in T>
{
    ValueTask<bool> AllowsAsync(T request, CancellationToken ct);
}

/// <summary>在读取结果或创建业务管线之前逐项检查功能权限及独立资源策略。</summary>
internal static class PermissionGate<T>
{
    private static readonly string[] Required = typeof(T).GetCustomAttributes<RequirePermissionAttribute>(true)
        .Select(x => x.Permission).Distinct(StringComparer.Ordinal).ToArray();

    internal static async ValueTask AuthorizeAsync(IServiceProvider services, T request, CancellationToken ct)
    {
        foreach (var name in Required)
        {
            ct.ThrowIfCancellationRequested();
            if (services.GetService<IPermissionChecker>() is not { } checker || !await checker.AllowsAsync(name, ct))
                throw new UnauthorizedAccessException("未获操作授权。");
        }
        foreach (var policy in services.GetServices<IPermissionPolicy<T>>())
        {
            ct.ThrowIfCancellationRequested();
            if (!await policy.AllowsAsync(request, ct))
                throw new UnauthorizedAccessException("未获资源授权。");
        }
        ct.ThrowIfCancellationRequested();
    }
}
