using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.DomainEvents;

/// <summary>对照直接发布、上下文基本操作及队列批次成本，避免把命令耗时算进事件分发。</summary>
internal static class EventStudy
{
    /// <summary>依次预热并交替测量同步调用。每一轮核对实际交付数量，失败时不输出该轮结果。</summary>
    /// <param name="cost">为真时隔离执行上下文和队列开销，否则对比两个框架的直接发布。</param>
    internal static void Run(bool cost)
    {
        var jobs = new List<(string Name, int Calls, Func<Task> Invoke)>();
        var resources = new Stack<IDisposable>();
        using var process = Process.GetCurrentProcess();
        try
        {
            if (cost) AddCosts(jobs);
            else AddPublishers(jobs, resources);
            Console.WriteLine("round,case,count,seconds,ops_s,wall_ns,cpu_ns,bytes_op");
            for (var round = 0; round <= 8; round++)
            {
                if (round > 1) jobs.Reverse();
                foreach (var job in jobs)
                {
                    Sink.Calls = 0;
                    long count = 0;
                    var cpu = process.TotalProcessorTime;
                    var bytes = GC.GetAllocatedBytesForCurrentThread();
                    var start = Stopwatch.GetTimestamp();
                    do
                    {
                        for (var i = 0; i < 512; i++)
                        {
                            var task = job.Invoke();
                            if (!task.IsCompletedSuccessfully)
                                throw new InvalidOperationException("用例未同步成功完成。", task.Exception);
                        }
                        count += 512;
                    } while (Stopwatch.GetElapsedTime(start).TotalSeconds < (round == 0 ? 0.45 : 0.65));
                    var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    var elapsed = process.TotalProcessorTime - cpu;
                    if (Sink.Calls != count * job.Calls) throw new InvalidOperationException("订阅者调用次数不符。");
                    if (round != 0)
                        Console.WriteLine($"{round},{job.Name},{count},{seconds:F6},{count/seconds:F0},{seconds*1e9/count:F2},{elapsed.TotalNanoseconds/count:F2},{(double)allocated/count:F2}");
                }
            }
        }
        finally
        {
            while (resources.TryPop(out var item)) item.Dispose();
        }
    }

    /// <summary>为每组数量分别建立宿主。两个框架都使用同一事件、相同的作用域生命周期及顺序订阅者。</summary>
    /// <param name="jobs">追加直接分发用例，不创建命令和事务。</param>
    /// <param name="resources">按后进先出的顺序先释放作用域，再释放相应宿主。</param>
    private static void AddPublishers(List<(string, int, Func<Task>)> jobs, Stack<IDisposable> resources)
    {
        var item = new Fact(42);
        foreach (var count in new[] { 0, 1, 4 })
        foreach (var nex in new[] { true, false })
        {
            var services = new ServiceCollection();
            if (nex)
            {
                var builder = services.AddNexDDD();
                if (count >= 1) builder.AddHandler<First>();
                if (count == 4) builder.AddHandler<Second>().AddHandler<Third>().AddHandler<Fourth>();
            }
            else
            {
                services.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<First>());
                services.RemoveAll<INotificationHandler<Fact>>();
                if (count >= 1) services.AddScoped<INotificationHandler<Fact>, First>();
                if (count == 4)
                {
                    services.AddScoped<INotificationHandler<Fact>, Second>();
                    services.AddScoped<INotificationHandler<Fact>, Third>();
                    services.AddScoped<INotificationHandler<Fact>, Fourth>();
                }
            }
            var host = services.BuildServiceProvider(true);
            resources.Push(host);
            if (nex) host.ValidateNexDDD();
            var scope = host.CreateScope();
            resources.Push(scope);
            if (nex)
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();
                jobs.Add(($"Nex-{count}", count, () => dispatcher.DispatchAsync(item)));
            }
            else
            {
                var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
                jobs.Add(($"MediatR-{count}", count, () => publisher.Publish(item)));
            }
        }
    }

    /// <summary>用嵌套的成本对照估算令牌、原子操作和异步上下文写入成本，另测内存中保存回调后的队列开销。</summary>
    /// <param name="jobs">接收同步场景。保存回调不访问数据库，不代表实际数据库吞吐量。</param>
    private static void AddCosts(List<(string, int, Func<Task>)> jobs)
    {
        var flow = new AsyncLocal<object>();
        object? owner = null;
        jobs.Add(("boundary", 0, () => Enter(false, false)));
        jobs.Add(("token-cas", 0, () => Enter(true, false)));
        jobs.Add(("token-cas-flow", 0, () => Enter(true, true)));
        // 保留与真实分发入口相同的异步恢复边界，每次操作后由运行时恢复原来的逻辑上下文。
        async Task Enter(bool acquire, bool publish)
        {
            if (acquire)
            {
                var token = new object();
                if (Interlocked.CompareExchange(ref owner, token, null) != null) throw new InvalidOperationException("执行权冲突。");
                if (publish) flow.Value = token;
                if (Interlocked.CompareExchange(ref owner, null, token) != token) throw new InvalidOperationException("执行权丢失。");
            }
            await Task.CompletedTask;
        }

        var sink = new First();
        var item = new Fact(42);
        foreach (var count in new[] { 1, 64 })
        {
            var sources = Enumerable.Range(0, count).Select(i => new Source(i)).ToArray();
            var queue = new DomainEventQueue();
            // 模拟保存前及订阅者返回后重复发现同一批跟踪对象，保持一条真实的队列事件。
            void Discover()
            {
                foreach (var source in sources) queue.Track(source);
            }
            Action discover = Discover;
            jobs.Add(($"sources-{count}", 1, () =>
            {
                queue.Enqueue(item);
                return queue.DrainAfterSaveAsync(sink, discover, static _ => Task.CompletedTask, default);
            }));
        }
        foreach (var count in new[] { 1, 16 })
        {
            var queue = new DomainEventQueue();
            jobs.Add(($"after-save-{count}", count, () =>
            {
                for (var i = 0; i < count; i++) queue.Enqueue(item);
                return queue.DrainAfterSaveAsync(sink, static () => { }, static _ => Task.CompletedTask, default);
            }));
        }
    }

    /// <summary>模拟同一工作单元内重复发现的聚合，来源本身不生成额外事件。</summary>
    /// <param name="id">供每个跟踪对象使用的独立标识。</param>
    private sealed class Source(long id) : AggregateRoot(id);

    /// <summary>让两个发布入口接收同一事件实例，排除构造事件的成本。</summary>
    /// <param name="Amount">接收方核对的固定值。</param>
    private sealed record Fact(int Amount) : IDomainEvent, INotification;

    /// <summary>通过相同的同步业务操作核对每批的交付总数，各用例和轮次串行执行。</summary>
    private abstract class Sink : IDomainEventHandler<Fact>, INotificationHandler<Fact>, IDomainEventDispatcher
    {
        /// <summary>当前测量轮次成功处理的事件总数，按订阅者分别计数。</summary>
        internal static long Calls;

        /// <summary>在分发时核对载荷，取消或内容异常时终止本轮。</summary>
        /// <param name="item">待验证的同一事件。</param>
        /// <param name="ct">由分发入口传递的取消信号。</param>
        /// <returns>成功时返回已完成的任务。</returns>
        public Task HandleAsync(Fact item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Amount != 42) throw new InvalidOperationException("事件值异常。");
            Calls++;
            return Task.CompletedTask;
        }

        /// <summary>将通知转入相同业务逻辑，保留取消和载荷异常。</summary>
        /// <param name="notification">待核对的同一事件实例。</param>
        /// <param name="ct">分发入口的取消信号。</param>
        /// <returns>业务处理完成的任务。</returns>
        public Task Handle(Fact notification, CancellationToken ct) => HandleAsync(notification, ct);

        /// <summary>队列单独计时时直接核对载荷，避免引入容器解析或分发器开销。</summary>
        /// <param name="item">队列交出的事件，类型不符时失败。</param>
        /// <param name="ct">队列传递的取消信号。</param>
        /// <returns>业务处理完成的任务。</returns>
        public Task DispatchAsync(IDomainEvent item, CancellationToken ct) => HandleAsync((Fact)item, ct);
    }

    /// <summary>为单订阅者和多订阅者用例提供第一份独立注册。</summary>
    private sealed class First : Sink;
    /// <summary>在多订阅者用例中承担第二次业务处理。</summary>
    private sealed class Second : Sink;
    /// <summary>在多订阅者用例中承担第三次业务处理。</summary>
    private sealed class Third : Sink;
    /// <summary>在多订阅者用例中承担最后一次业务处理。</summary>
    private sealed class Fourth : Sink;
}
