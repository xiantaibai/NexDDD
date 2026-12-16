using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;

namespace NexDDD.Provider.Snowflake;

/// <summary>绑定业务分配的唯一节点和受信任的持久卷，不能从进程号或机器名推断节点。</summary>
public sealed class SnowflakeOptions
{
    /// <summary>必填，由运维在整个标识空间内唯一分配的节点号，范围为 0 至 1023。重复分配可导致重复标识。</summary>
    public required int NodeId { get; init; }

    /// <summary>必填，已存在的持久目录绝对路径。同节点所有进程必须使用同一可靠独占文件，禁止克隆或回滚。</summary>
    public required string StateDirectory { get; init; }

    internal string StatePath()
    {
        if (NodeId is < 0 or > 1023) throw new ArgumentOutOfRangeException(nameof(NodeId));
        if (!Path.IsPathFullyQualified(StateDirectory) || !Directory.Exists(StateDirectory))
            throw new ArgumentException("请指定已有的持久目录绝对路径。", nameof(StateDirectory));
        return Path.Combine(StateDirectory, FormattableString.Invariant($"nexddd-{NodeId}.node"));
    }
}

/// <summary>仅通过公开 Builder 注册独立的长整型生成器，在宿主启动检查时独占节点。</summary>
public static class SnowflakeExtensions
{
    /// <summary>仅供运维为从未使用过的节点初始化一次。已有文件一律拒绝覆盖。</summary>
    public static void ProvisionNewNode(this SnowflakeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var file = new FileStream(options.StatePath(), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Watermark.Write(file, options.NodeId, -1);
    }

    public static INexDddBuilder AddSnowflake(this INexDddBuilder builder, SnowflakeOptions options, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (name != null) ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var path = options.StatePath();
        foreach (var existing in builder.Services)
        {
            if (existing.ServiceType == typeof(IIdGenerator<long>) && Equals(existing.ServiceKey, name))
                throw new InvalidOperationException($"重复的 long 生成器 {name ?? "默认"}。");
            if (!existing.IsKeyedService && existing.ImplementationInstance is Node node && node.Id == options.NodeId)
                throw new InvalidOperationException("默认及命名生成器不能复用同一节点号。");
        }
        IIdGenerator<long> Create(IServiceProvider sp) =>
            new Generator(options.NodeId, path, sp.GetRequiredService<TimeProvider>());
        builder.Services.AddSingleton(new Node(options.NodeId));
        if (name == null) builder.Services.AddSingleton(Create);
        else builder.Services.AddKeyedSingleton<IIdGenerator<long>>(name, (sp, _) => Create(sp));
        builder.Services.AddSingleton<INexDddConfigurationCheck>(sp => new Check(sp, name));
        return builder;
    }

    /// <summary>在单一注册集合内识别重复分配，不共享跨宿主静态状态。</summary>
    private sealed record Node(int Id);

    /// <summary>启动时取得指定单例，尽早发现状态缺失、损坏或节点已被占用。</summary>
    private sealed class Check(IServiceProvider services, string? name) : INexDddConfigurationCheck
    {
        public void Validate() => services.GetProvider<IIdGenerator<long>>(name);
    }
}

/// <summary>将固定格式的节点号和已预留毫秒连同校验摘要同步落盘，拒绝损坏或错配的记录。</summary>
internal static class Watermark
{
    private const int Size = 48;
    internal static void Write(FileStream file, int node, long time)
    {
        Span<byte> data = stackalloc byte[Size];
        "NXS1"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32BigEndian(data[4..], node);
        BinaryPrimitives.WriteInt64BigEndian(data[8..], time);
        SHA256.HashData(data[..16], data[16..]);
        file.Position = 0;
        file.Write(data);
        file.Flush(true);
    }

    internal static long Read(FileStream file, int node)
    {
        Span<byte> data = stackalloc byte[Size];
        if (file.Length != Size) throw new InvalidDataException("节点状态长度异常。");
        file.ReadExactly(data);
        var time = BinaryPrimitives.ReadInt64BigEndian(data[8..]);
        if (!data[..4].SequenceEqual("NXS1"u8) || BinaryPrimitives.ReadInt32BigEndian(data[4..]) != node ||
            time < -1 || time >= 1L << 41 || !data[16..].SequenceEqual(SHA256.HashData(data[..16])))
            throw new InvalidDataException("节点状态或校验摘要不匹配。");
        return time;
    }
}

/// <summary>按时间、节点和序列组装标识。每个新毫秒先持久预留，重启后整段弃用。</summary>
internal sealed class Generator : IIdGenerator<long>, IDisposable
{
    private const long Epoch = 1577836800000L; // 2020 年 1 月 1 日零时，协调世界时。
    private readonly int _node;
    private readonly TimeProvider _clock;
    private readonly FileStream _lease;
    private readonly Lock _gate = new();
    private long _millisecond;
    private int _sequence = 4095;
    private bool _stopped;

    internal Generator(int node, string path, TimeProvider clock)
    {
        _node = node;
        _clock = clock;
        _lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try { _millisecond = Watermark.Read(_lease, node); }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public ValueTask<long> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_stopped, this);
            var now = _clock.GetUtcNow().ToUnixTimeMilliseconds() - Epoch;
            if (now < 0 || (now == 0 && _node == 0) || now >= 1L << 41) throw new InvalidOperationException("时间超出标识有效范围。");
            if (now < _millisecond) throw new InvalidOperationException("检测到时间回拨，禁止发号。");
            if (now != _millisecond)
            {
                try { Watermark.Write(_lease, _node, now); }
                catch
                {
                    _stopped = true;
                    throw;
                }
                _millisecond = now;
                _sequence = -1;
            }
            if (_sequence == 4095)
                throw new InvalidOperationException("该毫秒已耗尽或被前一进程预留，请等待时钟向前推进。");
            return new((now << 22) | ((long)_node << 12) | (uint)++_sequence);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _lease.Dispose();
        }
    }
}
