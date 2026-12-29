using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Auditing;
using NexDDD.Authorization;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Validation;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine($"{Environment.Version} / {Environment.ProcessorCount} / ServerGC={GCSettings.IsServerGC}");
if (args.Length > 0 && args[0] is "serve" or "http" or "paired")
{
    await HttpStudy.RunAsync(args);
    return;
}
if (args is ["events"] or ["cost"])
{
    EventStudy.Run(args[0] == "cost");
    return;
}

var change = new Change(42);
var matched = args is ["matched"];
var read = new ReadStock(42);
var cases = new List<(string Name, Func<Task<int>> Call)>();
var resources = new Stack<IDisposable>();
foreach (var validate in new[] { false, true })
foreach (var nex in new[] { true, false })
{
    var services = new ServiceCollection();
    if (nex)
    {
        var builder = services.AddNexDDD().AddHandler<Calculator>();
        if (validate) builder.AddValidation();
    }
    else
    {
        services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssemblyContaining<Calculator>();
            if (matched) cfg.Lifetime = ServiceLifetime.Scoped;
        });
        if (matched)
        {
            // 保留原来的默认配置对照，另测两边都使用作用域分发器和处理器的情形。
            services.RemoveAll<IRequestHandler<Change, int>>().AddScoped<IRequestHandler<Change, int>, Calculator>();
            services.RemoveAll<IRequestHandler<ReadStock, int>>().AddScoped<IRequestHandler<ReadStock, int>, Calculator>();
        }
        if (validate)
        {
            // 两边共用同一种注解验证器。此处不调用 NexDDD 的分发器。
            services.AddNexDDD().AddValidation();
            services.AddScoped<IPipelineBehavior<Change,int>, CheckChange>();
        }
    }
    var host = services.BuildServiceProvider();
    resources.Push(host);
    if (nex) host.ValidateNexDDD();
    var shared = host.CreateScope();
    resources.Push(shared);
    var name = nex ? "Nex" : "MediatR";
    var dispatcher = nex ? shared.ServiceProvider.GetRequiredService<IDispatcher>() : null;
    var mediator = nex ? null : shared.ServiceProvider.GetRequiredService<IMediator>();
    if (validate)
    {
        try
        {
            var bad = new Change(0);
            _ = nex ? await dispatcher!.SendAsync(bad) : await mediator!.Send(bad);
            throw new InvalidOperationException("零数量未拦截");
        }
        catch (InputValidationException e) when (e.Errors is [{ Path: "Amount" }]) {}
    }
    else
    {
        cases.Add((name + "-shared-command", nex ? () => dispatcher!.SendAsync(change) : () => mediator!.Send(change)));
        cases.Add((name + "-shared-query", nex ? () => dispatcher!.QueryAsync(read) : () => mediator!.Send(read)));
    }
    // 这里的处理器只做同步计算，作用域保持到结果已完成，无跨请求并行使用。
    cases.Add((name + (validate ? "-validated-command" : "-fresh-command"), () =>
    {
        using var scope = host.CreateScope();
        var sp = scope.ServiceProvider;
        var value = nex ? sp.GetRequiredService<IDispatcher>().SendAsync(change) : sp.GetRequiredService<IMediator>().Send(change);
        if (!value.IsCompletedSuccessfully) throw new InvalidOperationException("作用域内调用意外挂起或失败。");
        return value;
    }));
    if (!validate) cases.Add((name + "-fresh-query", () =>
    {
        using var scope = host.CreateScope();
        var sp = scope.ServiceProvider;
        var value = nex ? sp.GetRequiredService<IDispatcher>().QueryAsync(read) : sp.GetRequiredService<IMediator>().Send(read);
        if (!value.IsCompletedSuccessfully) throw new InvalidOperationException("作用域内查询意外挂起或失败。");
        return value;
    }));
}

// 分别加入一个实际执行的资源策略、审计接收器和领域事件，观察相对空管线的增量。
foreach (var path in matched ? Array.Empty<string>() : new[] { "policy", "audit", "event" })
{
    var services = new ServiceCollection();
    var builder = services.AddNexDDD().AddHandler<Calculator>();
    if (path == "policy") services.AddScoped<IPermissionPolicy<Change>, Probe>();
    if (path == "audit") services.AddScoped<IOperationAuditStore, Probe>();
    if (path == "event") builder.AddHandler<Probe>();
    var host = services.BuildServiceProvider();
    resources.Push(host);
    var scope = host.CreateScope();
    resources.Push(scope);
    var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
    var queue = scope.ServiceProvider.GetRequiredService<DomainEventQueue>();
    cases.Add(("Nex-" + path, () =>
    {
        if (path == "event") queue.Enqueue(new Changed(change.Amount));
        return dispatcher.SendAsync(change);
    }));
}
if (args is ["core"]) cases.RemoveAll(item => item.Name.StartsWith("MediatR", StringComparison.Ordinal));
else if (!matched && args.Length != 0) throw new ArgumentException("模式须为 core、matched、events、cost、http、paired 或留空。");
Console.WriteLine("round,case,count,seconds,ops_s,wall_us,cpu_us,bytes_op,gen0,gen1,gen2,ws_mib");
using var process = Process.GetCurrentProcess();
foreach (var item in cases) Measure(item.Name, item.Call, 0, 0.45);
for (var round = 1; round <= 5; round++)
{
    if (round > 1) cases.Reverse();
    foreach (var item in cases) Measure(item.Name, item.Call, round, 0.65);
}
while (resources.TryPop(out var resource)) resource.Dispose();

// 分批读取时钟降低采样开销，每次都核对输出，预热轮不写入统计表。
void Measure(string name, Func<Task<int>> invoke, int round, double seconds)
{
    var gen0 = GC.CollectionCount(0);
    var gen1 = GC.CollectionCount(1);
    var gen2 = GC.CollectionCount(2);
    var beforeCpu = process.TotalProcessorTime;
    var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
    long count = 0;
    var start = Stopwatch.GetTimestamp();
    do
    {
        for (int i = 0; i < 512; i++)
            if (invoke().GetAwaiter().GetResult() != 43) throw new InvalidOperationException("业务结果错误。");
        count += 512;
    } while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds);
    var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
    var bytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
    var cpu = (process.TotalProcessorTime - beforeCpu).TotalMicroseconds;
    process.Refresh();
    if (round != 0) Console.WriteLine($"{round},{name},{count},{elapsed:F6},{count/elapsed:F1},{elapsed*1E6/count:F5},{cpu/count:F5},{(double)bytes/count:F2},{GC.CollectionCount(0)-gen0},{GC.CollectionCount(1)-gen1},{GC.CollectionCount(2)-gen2},{process.WorkingSet64/1048576d:F1}");
}

/// <summary>在单事件测量中携带与命令相同的数量。</summary>
/// <param name="Amount">由订阅者核对的合成输入。</param>
internal sealed record Changed(int Amount) : IDomainEvent;

/// <summary>在互相独立的三个基准场景中分别校验授权、审计结果和事件内容。</summary>
internal sealed class Probe : IPermissionPolicy<Change>, IOperationAuditStore, IDomainEventHandler<Changed>
{
    /// <summary>只允许测量约定的数量通过资源授权。</summary>
    /// <param name="request">待检查的命令。</param>
    /// <param name="ct">调用方的取消信号。</param>
    /// <returns>输入为预期值且没有取消时允许继续。</returns>
    public ValueTask<bool> AllowsAsync(Change request, CancellationToken ct) =>
        ValueTask.FromResult(!ct.IsCancellationRequested && request.Amount == 42);

    /// <summary>核对成功操作的审计分类，避免将存储延迟带入测量。</summary>
    /// <param name="entry">分发器生成的操作快照。</param>
    /// <param name="ct">审计独立于请求的取消信号。</param>
    /// <returns>分类正确时同步完成，否则报告异常。</returns>
    public Task RecordAsync(OperationAudit entry, CancellationToken ct) =>
        entry.Outcome == OperationOutcome.Returned ? Task.CompletedTask : throw new InvalidOperationException("审计结果错误。");

    /// <summary>校验提交到本地队列的事件，无需数据库或消息服务。</summary>
    /// <param name="item">本次通知。</param>
    /// <param name="ct">订阅者开始处理前检查的取消信号。</param>
    /// <returns>正确接收时同步完成，否则报告失败。</returns>
    public Task HandleAsync(Changed item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return item.Amount == 42 ? Task.CompletedTask : throw new InvalidOperationException("错误的领域事件。");
    }
}

/// <summary>用一个数量参数对比两条写入分发路径，输入范围由同一份注解定义。</summary>
/// <param name="Amount">有效数量为一到一千。</param>
internal sealed record Change([property: Range(1, 1000)] int Amount) : ICommand<int>, IRequest<int>;

/// <summary>用相同的标量输入对比两条查询分发路径。</summary>
/// <param name="Amount">用于校验处理器返回结果的数量。</param>
internal sealed record ReadStock(int Amount) : IQuery<int>, IRequest<int>;

/// <summary>两个框架共用的计算处理器，避免引入数据库和网络耗时。</summary>
internal sealed class Calculator : ICommandHandler<Change,int>, IQueryHandler<ReadStock,int>,
    IRequestHandler<Change,int>, IRequestHandler<ReadStock,int>
{
    /// <summary>为写入请求计算相同的确定性结果。</summary>
    /// <param name="command">带数量的命令。</param>
    /// <param name="ct">开始计算前检查取消。</param>
    /// <returns>输入数量加一。</returns>
    public Task<int> HandleAsync(Change command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(command.Amount + 1);
    }

    /// <summary>为读取请求计算相同的确定性结果。</summary>
    /// <param name="query">带数量的查询。</param>
    /// <param name="ct">开始计算前检查取消。</param>
    /// <returns>输入数量加一。</returns>
    public Task<int> HandleAsync(ReadStock query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(query.Amount + 1);
    }

    /// <summary>把 MediatR 写请求交给同一计算逻辑，取消时传播异常。</summary>
    /// <param name="request">带数量的命令。</param>
    /// <param name="ct">计算前的取消信号。</param>
    /// <returns>命令的计算结果。</returns>
    public Task<int> Handle(Change request, CancellationToken ct) => HandleAsync(request, ct);

    /// <summary>把 MediatR 查询交给同一计算逻辑，取消时传播异常。</summary>
    /// <param name="request">带数量的查询。</param>
    /// <param name="ct">计算前的取消信号。</param>
    /// <returns>查询的计算结果。</returns>
    public Task<int> Handle(ReadStock request, CancellationToken ct) => HandleAsync(request, ct);
}

/// <summary>在 MediatR 管线中执行与框架输入管线相同的验证器及错误汇总步骤。</summary>
/// <param name="validators">通过业务注册取得的注解验证器。</param>
internal sealed class CheckChange(IEnumerable<IInputValidator<Change>> validators) : IPipelineBehavior<Change,int>
{
    /// <summary>验证失败时抛出与框架一致的字段错误，验证通过后才继续。</summary>
    /// <param name="request">本次待检查的命令。</param>
    /// <param name="next">验证成功后调用的下一步。</param>
    /// <param name="ct">在处理每个验证器前检查的取消信号。</param>
    /// <returns>后续管线返回的结果。</returns>
    public async Task<int> Handle(Change request, RequestHandlerDelegate<int> next, CancellationToken ct)
    {
        var errors = new List<InputError>();
        foreach (var validator in validators)
        {
            ct.ThrowIfCancellationRequested();
            errors.AddRange(await validator.ValidateAsync(request, ct));
        }
        if (errors.Count != 0) throw new InputValidationException(errors);
        return await next();
    }
}
