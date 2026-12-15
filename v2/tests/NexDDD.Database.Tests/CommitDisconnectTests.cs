using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>在隔离数据库的真实 TCP 连接上中断提交确认，并通过独立连接对账。</summary>
public sealed partial class TradingTests
{
    [DatabaseFact]
    public async Task T06DroppedCommitReplyPreservesOriginalReceiptAndNeverPostsTwice()
    {
        await using var direct = Build();
        foreach (var unavailable in new[] { false, true })
        {
            await using var link = new CommitLink();
            var services = new ServiceCollection();
            services.AddTrading(options =>
            {
                TestDatabase.ConfigureConnection(options, TestDatabase.Connection(loopbackPort: link.Port) + ";Pooling=false");
                options.AddInterceptors(link);
            });
            if (unavailable)
                services.AddScoped<ICompletedResult<PostPayment, Receipt>, UnavailableReceipt>();
            await using var host = services.BuildServiceProvider(true);
            var id = unavailable ? 14 : 13;
            var command = new PostPayment(id, "P", "M", $"link-{id}", 100);
            if (unavailable)
            {
                var result = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, command));
                Assert.Equal(ClaimStatus.Uncertain, result.Status);
            }
            else
                Assert.Equal(300, (await Send(host, command)).Balance);
            Assert.True(link.Dropped);
            await AssertState(direct, id, 300, 1);
            Assert.Equal(300, (await Send(direct, command)).Balance);
            await AssertState(direct, id, 300, 1);
        }
    }

    /// <summary>只转发本机测试端口，不解析或记录内容。在业务提交的首个响应到达时断开一次。</summary>
    private sealed class CommitLink : DbTransactionInterceptor, IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(45));
        private readonly Task _connections;
        private int _state;
        public bool Dropped => Volatile.Read(ref _state) == 2;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public CommitLink()
        {
            _listener.Start();
            _connections = AcceptAsync(_stop.Token);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Account>().Any())
                Interlocked.CompareExchange(ref _state, 1, 0);
            return ValueTask.FromResult(result);
        }

        private async Task AcceptAsync(CancellationToken ct)
        {
            var open = new List<Task>();
            var port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!);
            try
            {
                while (true)
                    open.Add(ForwardAsync(await _listener.AcceptTcpClientAsync(ct), port, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { await Task.WhenAll(open); }
        }

        private async Task ForwardAsync(TcpClient client, int port, CancellationToken ct)
        {
            using var incoming = client;
            using var db = new TcpClient();
            await db.ConnectAsync(IPAddress.Loopback, port, ct);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var request = client.GetStream().CopyToAsync(db.GetStream(), lifetime.Token);
            var response = ReplyAsync(db.GetStream(), client.GetStream(), lifetime.Token);
            await Task.WhenAny(request, response);
            lifetime.Cancel();
            try { await Task.WhenAll(request, response); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        private async Task ReplyAsync(NetworkStream source, NetworkStream target, CancellationToken ct)
        {
            var buffer = new byte[8192];
            while (await source.ReadAsync(buffer, ct) is var size && size > 0)
            {
                if (Interlocked.CompareExchange(ref _state, 2, 1) == 1) return;
                await target.WriteAsync(buffer.AsMemory(0, size), ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _connections; }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}
