using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;
using NexDDD.Provider.Snowflake;

namespace NexDDD.Snowflake.Tests;

/// <summary>以独立目录和受控时钟验证节点互斥、时间边界、并发和宿主重启。</summary>
public sealed class SnowflakeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly Clock _clock = new();
    public void Dispose() => _dir.Delete(true);

    private SnowflakeOptions Node(int number) => new() { NodeId = number, StateDirectory = _dir.FullName };
    private INexDddBuilder Builder() => new ServiceCollection().AddSingleton<TimeProvider>(_clock).AddNexDDD();
    private ServiceProvider Host(int number) => Builder().AddSnowflake(Node(number)).Services.BuildServiceProvider(true);

    [Fact]
    public async Task ConcurrentNodesUseEntireSequenceThenFailClosed()
    {
        Node(0).ProvisionNewNode();
        Node(1023).ProvisionNewNode();
        using var host = Builder().AddSnowflake(Node(0)).AddSnowflake(Node(1023), "meter").Services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        var first = host.GetProvider<IIdGenerator<long>>();
        var second = host.GetProvider<IIdGenerator<long>>("meter");
        Assert.IsType<GuidGenerator>(host.GetProvider<IIdGenerator<Guid>>());
        var all = new ConcurrentDictionary<long, byte>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8192), new ParallelOptions { MaxDegreeOfParallelism = 32 },
            async (index, ct) =>
            {
                var id = await (index % 2 == 0 ? first : second).NextAsync(ct);
                Assert.Equal(index % 2 == 0 ? 0L : 1023L, (id >> 12) & 1023);
                Assert.True(all.TryAdd(id, 0));
            });
        Assert.Equal(8192, all.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await first.NextAsync());
        _clock.Now = _clock.Now.AddMilliseconds(1);
        Assert.True(await first.NextAsync() > all.Keys.Max());
    }

    [Fact]
    public async Task RestartSkipsReservedWindowAndRollbackNeverIssues()
    {
        Node(8).ProvisionNewNode();
        long last;
        using (var host = Host(8)) last = await host.GetProvider<IIdGenerator<long>>().NextAsync();
        using var restarted = Host(8);
        var ids = restarted.GetProvider<IIdGenerator<long>>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ids.NextAsync());
        _clock.Now = _clock.Now.AddSeconds(-1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ids.NextAsync());
        _clock.Now = _clock.Now.AddSeconds(2);
        var after = await ids.NextAsync();
        Assert.True(after > last);
        _clock.Now = _clock.Now.AddMilliseconds(-1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ids.NextAsync());
    }

    [Fact]
    public async Task CancellationAndInvalidClockDoNotConsumeSlots()
    {
        Node(1).ProvisionNewNode();
        using var host = Host(1);
        var ids = host.GetProvider<IIdGenerator<long>>();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ids.NextAsync(new CancellationToken(true)));
        var normal = _clock.Now;
        _clock.Now = DateTimeOffset.UnixEpoch;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ids.NextAsync());
        _clock.Now = DateTimeOffset.MaxValue;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ids.NextAsync());
        _clock.Now = normal;
        Assert.Equal(0L, await ids.NextAsync() & 4095);
    }

    [Fact]
    public void ConflictingRegistrationAndInvalidNodeAreRejected()
    {
        var builder = Builder().AddSnowflake(Node(5)).AddSnowflake(Node(6), "other");
        Assert.Throws<InvalidOperationException>(() => builder.AddSnowflake(Node(5), "again"));
        Assert.Throws<InvalidOperationException>(() => builder.AddSnowflake(Node(7), "other"));
        Assert.Throws<InvalidOperationException>(() => builder.AddSnowflake(Node(7)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Builder().AddSnowflake(Node(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Builder().AddSnowflake(Node(1024)));
        Assert.Throws<ArgumentException>(() => Builder().AddSnowflake(Node(1), " "));
    }

    [Fact]
    public async Task HostOwnsLeaseAndOtherNodesRemainIndependent()
    {
        Node(7).ProvisionNewNode();
        Node(9).ProvisionNewNode();
        using var other = Host(9);
        using var duplicate = Host(7);
        using (var first = Host(7))
        {
            first.ValidateNexDDD();
            Assert.ThrowsAny<IOException>(duplicate.ValidateNexDDD);
            Assert.NotEqual(await first.GetProvider<IIdGenerator<long>>().NextAsync(),
                await other.GetProvider<IIdGenerator<long>>().NextAsync());
        }
        duplicate.ValidateNexDDD();
        Assert.Equal(1L, await other.GetProvider<IIdGenerator<long>>().NextAsync() & 4095);
    }

    [Fact]
    public void MissingCorruptOrReinitializedStateIsRejected()
    {
        using var bad = Host(3);
        Assert.Throws<FileNotFoundException>(bad.ValidateNexDDD);
        Node(3).ProvisionNewNode();
        Assert.ThrowsAny<IOException>(() => Node(3).ProvisionNewNode());
        var file = Assert.Single(_dir.GetFiles()).FullName;
        var contents = File.ReadAllBytes(file);
        contents[^1] ^= 1;
        File.WriteAllBytes(file, contents);
        Assert.Throws<InvalidDataException>(bad.ValidateNexDDD);
        File.WriteAllBytes(file, []);
        Assert.Throws<InvalidDataException>(bad.ValidateNexDDD);
    }

    /// <summary>由测试推进 UTC 毫秒，固定窗口可确定性覆盖全部序列和回拨。</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
