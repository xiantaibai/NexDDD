using NexDDD.Auditing;
using NexDDD.Authorization;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>通过构建期登记的强类型委托分发请求，容器间不共享注册状态。</summary>
internal sealed class Dispatcher(IServiceProvider services, DomainEventQueue events) : IDispatcher
{
    private int _depth;
    internal bool ExecutingCommand => _depth > 0;
    internal bool Nested => _depth > 1;

    public Task SendAsync(ICommand command, CancellationToken ct = default) => SendAsync<Unit>(command, ct);

    public Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default) =>
        Operations.RunAsync(services, command.GetType(), true, () => SendCore(command, ct));

    private async Task<T> SendCore<T>(ICommand<T> command, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var outer = _depth++ == 0;
        try
        {
            var result = await Run<T>(command, true, ct);
            if (outer && manager is null)
                await events.DrainAsync(this, ct);
            return result;
        }
        catch (Exception ex)
        {
            // 验证或授权行为也可能在进入内层工作单元行为前失败。
            manager?.Current?.MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            if (--_depth == 0 && manager?.Current is null)
                events.Clear();
        }
    }

    public Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default) =>
        Operations.RunAsync(services, query.GetType(), false, () => Run<T>(query, false, ct));

    private Task<T> Run<T>(object request, bool write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var key = (request.GetType(), write);
        return services.GetRequiredKeyedService<RequestInvoker<T>>(key)(services, request, ct);
    }

    public async Task DispatchAsync(IDomainEvent item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        foreach (var invoke in services.GetKeyedServices<EventInvoker>(item.GetType()))
        {
            ct.ThrowIfCancellationRequested();
            await invoke(services, item, ct);
        }
    }
}

/// <summary>将运行时请求绑定到登记的命令或查询处理器。</summary>
internal delegate Task<T> RequestInvoker<T>(IServiceProvider services, object request, CancellationToken ct);

/// <summary>按实际事件类型调用单一订阅者。</summary>
internal delegate Task EventInvoker(IServiceProvider services, IDomainEvent item, CancellationToken ct);

/// <summary>保留通用、写入、读取行为的相对顺序与适用范围。</summary>
internal sealed record BehaviorRegistration(Type Implementation, bool? Write);

/// <summary>在当前宿主的作用域中构造请求管线，不捕获跨请求服务实例。</summary>
internal static class Pipeline
{
    internal static async Task<TResult> Run<TRequest, TResult>(IServiceProvider services, TRequest request, bool write,
        Func<CancellationToken, Task<TResult>> handler, CancellationToken ct)
    {
        await PermissionGate<TRequest>.AuthorizeAsync(services, request, ct);
        var next = handler;
        foreach (var step in services.GetServices<BehaviorRegistration>().Reverse())
        {
            if (step.Write.HasValue && step.Write != write)
                continue;

            var type = step.Implementation;
            if (type.IsGenericTypeDefinition)
                type = type.MakeGenericType(typeof(TRequest), typeof(TResult));
            if (!typeof(IBehavior<TRequest, TResult>).IsAssignableFrom(type))
                continue;

            var behavior = (IBehavior<TRequest, TResult>)services.GetRequiredService(type);
            var inner = next;
            next = token =>
            {
                token.ThrowIfCancellationRequested();
                return behavior.InvokeAsync(request, inner, token);
            };
        }
        return await next(ct);
    }
}
