using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;

/// <summary>运行本机 Basic.Api，客户端和服务端分别计时以区分服务端开销。</summary>
internal static class HttpStudy
{
    /// <summary>仅使用本机回环地址和内存商品，任一响应错误都会使整轮失败。</summary>
    /// <param name="args">选择独立服务端或负载客户端。</param>
    /// <returns>完成所有采样并释放本机进程和端口的任务。</returns>
    public static async Task RunAsync(string[] args)
    {
        if (args[0] == "serve")
        {
            var paired = args.Length > 1;
            await using var app = BasicApi.Create(["--urls", "http://127.0.0.1:0"], services =>
            {
                services.AddLogging(log => log.ClearProviders());
                if (!paired) return;
                services.AddNexDDD().AddHandler<Calculator>();
                services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<Calculator>());
                services.AddScoped<IPipelineBehavior<Change,int>, CheckChange>();
            });
            if (paired)
            {
                // 两个分支使用相同的中间件、模型绑定、输入验证器、处理器和返回格式。
                app.MapPost("/compute", async (bool nex, Change input, HttpContext context, CancellationToken ct) =>
                {
                    var sp = context.RequestServices;
                    var number = nex ? await sp.GetRequiredService<IDispatcher>().SendAsync(input, ct)
                                     : await sp.GetRequiredService<IMediator>().Send(input, ct);
                    return Results.Ok(number);
                });
            }
            await app.StartAsync();
            Console.WriteLine(app.Urls.Single());
            using var process = Process.GetCurrentProcess();
            while (Console.ReadLine() == "sample")
            {
                process.Refresh();
                Console.WriteLine($"{process.TotalProcessorTime.Ticks},{GC.GetTotalAllocatedBytes(false)},{process.WorkingSet64},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalAllocatedBytes(true)}");
            }
            await app.StopAsync();
            return;
        }

        Console.WriteLine("method,parallel,round,count,seconds,rps,p50_ms,p95_ms,p99_ms,cpu_us,cpu_cores,cpu_pct,alloc_bytes,ws_start_mib,ws_end_mib,gen0,gen1,gen2,precise_bytes,approx_start,approx_end,precise_start,precise_end");
        var compare = args[0] == "paired";
        foreach (var operation in compare ? new[] { "CMP" } : new[] { "GET", "POST" })
        foreach (var width in compare ? new[] { 32 } : new[] { 1, 32 })
        {
            // 每个负载组合创建新进程，避免上一组写入的商品继续占用内存。
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            };
            if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            info.ArgumentList.Add("serve");
            if (compare) info.ArgumentList.Add("paired");
            using var server = Process.Start(info) ?? throw new InvalidOperationException("未启动测试服务。");
            try
            {
                var url = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                if (url is null || !url.StartsWith("http://127.0.0.1:")) throw new InvalidOperationException("未绑定回环端口。");
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(10) };
                var product = new { name = "水表", items = new[] { new { amount = 3 } } };
                using var created = await client.PostAsJsonAsync("/products", product);
                created.EnsureSuccessStatusCode();
                var id = await created.Content.ReadFromJsonAsync<Guid>();
                var path = "/products/" + id;
                if (await client.GetFromJsonAsync<string>(path) != "水表") throw new InvalidOperationException("创建和查询商品失败。");

                // 快照由服务端读取，客户端只汇总数据。
                async Task<long[]> Sample()
                {
                    await server.StandardInput.WriteLineAsync("sample");
                    var line = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    return line!.Split(',').Select(long.Parse).ToArray();
                }

                if (compare)
                    foreach (var mode in new[] { "true", "false" })
                    {
                        using var invalid = await client.PostAsJsonAsync("/compute?nex=" + mode, new Change(0));
                        if (invalid.StatusCode != HttpStatusCode.BadRequest ||
                            !(await invalid.Content.ReadAsStringAsync()).Contains("Input.Invalid"))
                            throw new InvalidOperationException("未执行相同的输入验证。");
                    }
                for (int step = 0; step < (compare ? 16 : 4); step++)
                {
                    // 第一对预热，后续七对交替先后顺序。
                    var round = compare ? step / 2 : step;
                    var method = compare ? (step % 4 is 0 or 3 ? "Nex" : "MediatR") : operation;
                    var compute = method == "Nex" ? "/compute?nex=true" : "/compute?nex=false";
                    var input = new Change(42);
                    var before = await Sample();
                    var start = Stopwatch.GetTimestamp();
                    var workers = Enumerable.Range(0, width).Select(async _ =>
                    {
                        var times = new List<double>();
                        do
                        {
                            var t = Stopwatch.GetTimestamp();
                            if (compare)
                            {
                                using var response = await client.PostAsJsonAsync(compute, input);
                                if (response.StatusCode != HttpStatusCode.OK || await response.Content.ReadFromJsonAsync<int>() != 43)
                                    throw new InvalidOperationException("接口结果错误。");
                            }
                            else if (method == "GET")
                            {
                                if (await client.GetFromJsonAsync<string>(path) != "水表")
                                    throw new InvalidOperationException("读回结果错误。");
                            }
                            else
                            {
                                using var response = await client.PostAsJsonAsync("/products", product);
                                if (response.StatusCode != HttpStatusCode.OK || await response.Content.ReadFromJsonAsync<Guid>() == Guid.Empty)
                                    throw new InvalidOperationException("商品标识无效。");
                            }
                            times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                        } while (Stopwatch.GetElapsedTime(start).TotalSeconds < 2.5);
                        return times;
                    }).ToArray();
                    var groups = await Task.WhenAll(workers);
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    var after = await Sample();
                    if (round == 0) continue;
                    var samples = groups.SelectMany(g => g).Order().ToArray();
                    var count = samples.Length;
                    var cpu = TimeSpan.FromTicks(after[0] - before[0]).TotalSeconds;
                    var cores = cpu / elapsed;
                    // 按最近秩计算包含响应解析的请求延迟分位数。
                    double P(double p) => samples[(int)Math.Ceiling(p * count) - 1];
                    Console.WriteLine($"{method},{width},{round},{count},{elapsed:F5},{count/elapsed:F2},{P(.50):F4},{P(.95):F4},{P(.99):F4},{cpu*1E6/count:F3},{cores:F3},{cores/Environment.ProcessorCount*100:F2},{(after[1]-before[1])/(double)count:F1},{before[2]/1048576d:F1},{after[2]/1048576d:F1},{after[3]-before[3]},{after[4]-before[4]},{after[5]-before[5]},{(after[6]-before[6])/(double)count:F1},{before[1]},{after[1]},{before[6]},{after[6]}");
                }
            }
            finally
            {
                server.StandardInput.Close();
                await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                if (server.ExitCode != 0) throw new InvalidOperationException("服务端异常退出。");
            }
        }
    }
}
