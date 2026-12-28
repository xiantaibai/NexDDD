using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Locking;
using NexDDD.Idempotency;
using NexDDD.Validation;

namespace NexDDD.Core.Tests;

/// <summary>从业务入口观察配置错误，验证提示可用于修复且不暴露内部执行计划。</summary>
public sealed class RegistrationDiagnosticTests
{
    /// <summary>未登记的命令和查询应指向业务契约，保留可等待的异常。</summary>
    /// <returns>核对两个入口错误信息的任务。</returns>
    [Fact]
    public async Task MissingRequestsIdentifyTheBusinessType()
    {
        var services = new ServiceCollection();
        services.AddNexDDD();
        await using var host = services.BuildServiceProvider();
        var bus = host.GetRequiredService<IDispatcher>();
        foreach (var failure in new[]
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.QueryAsync(new Lookup())),
            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new Save()))
        })
        {
            Assert.Contains("NEX1001", failure.Message);
            Assert.DoesNotContain("RequestPlan", failure.Message);
            Assert.Contains("AddHandlersFrom", failure.Message);
        }
    }

    /// <summary>启动校验能识别处理器缺少的直接依赖，给出注册建议且不会创建依赖实例。</summary>
    [Fact]
    public void ValidateDependencyByTypeWithoutResolvingIt()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddHandler<Reader>();
        var duplicate = Assert.Throws<InvalidOperationException>(() => builder.AddHandler<Reader>());
        Assert.Contains("NEX1002", duplicate.Message);
        Assert.Contains(nameof(Reader), duplicate.Message);
        using var host = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD);
        Assert.Contains("NEX1003", error.Message);
        Assert.Contains(nameof(Reader), error.Message);
        Assert.Contains(nameof(IIndex), error.Message);
        Assert.Contains("AddScoped", error.Message);
        services.AddScoped<IIndex>(_ => throw new InvalidOperationException("禁止在启动时创建业务实例。"));
        using var configured = services.BuildServiceProvider();
        configured.ValidateNexDDD();
    }

    /// <summary>指定命名能力时，漏注册必须报告具体契约和名称。</summary>
    [Fact]
    public void NamedProviderErrorsIdentifyTheRegistration()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().RequireProvider<IIndex>("billing");
        using var host = services.BuildServiceProvider();
        var failure = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD);
        Assert.Contains("NEX1101", failure.Message);
        Assert.Contains("billing", failure.Message);
        Assert.Contains("AddProvider", failure.Message);
    }

    /// <summary>不依赖工作单元时，先启用命令锁、再加幂等与输入验证，仍应先拒绝无效输入。</summary>
    /// <returns>检查输入错误发生在任何外部锁访问前的任务。</returns>
    [Fact]
    public async Task BuiltInsFollowSemanticOrderEvenWithoutTransactions()
    {
        var services = new ServiceCollection();
        services.AddScoped<IDistributedLock>(_ => throw new InvalidOperationException("无效命令不应获取锁。"));
        services.AddNexDDD().AddHandler<Writer>().AddCommandLock<Save, Resource>()
            .AddIdempotency().AddValidation();
        using var host = services.BuildServiceProvider();
        host.ValidateNexDDD();
        var bus = host.GetRequiredService<IDispatcher>();
        await Assert.ThrowsAsync<InputValidationException>(() => bus.SendAsync(new Save()));
    }

    /// <summary>表示调用方忘记登记的业务查询。</summary>
    private sealed record Lookup : IQuery<int>;

    /// <summary>测试处理器需要的业务查询依赖。</summary>
    private interface IIndex
    {
        /// <summary>可见记录数量。</summary>
        int Count { get; }
    }

    /// <summary>应在启动时发现其依赖缺失的查询处理器。</summary>
    /// <param name="index">调用方应登记的业务索引。</param>
    private sealed class Reader(IIndex index) : IQueryHandler<Lookup, int>
    {
        /// <summary>读取已登记的索引数量。</summary>
        public Task<int> HandleAsync(Lookup query, CancellationToken ct) => Task.FromResult(index.Count);
    }

    /// <summary>默认缺少必填名称，检查前置验证的执行顺序。</summary>
    /// <param name="Name">待保存的业务名称。</param>
    private sealed record Save([property: System.ComponentModel.DataAnnotations.Required] string? Name = null) : ICommand<int>;

    /// <summary>用名称长度代表成功写入的结果。</summary>
    private sealed class Writer : ICommandHandler<Save, int>
    {
        /// <summary>只有通过校验和锁保护的请求才可执行此操作。</summary>
        public Task<int> HandleAsync(Save command, CancellationToken ct) => Task.FromResult(command.Name!.Length);
    }

    /// <summary>为测试写入提供互斥资源标识。</summary>
    private sealed class Resource : ICommandLockPolicy<Save>
    {
        /// <summary>使用固定资源，便于发现顺序错误导致的锁请求。</summary>
        public LockRule Describe(Save request) => new("save", "item", TimeSpan.FromSeconds(1));
    }
}
