using System.Linq.Expressions;

namespace NexDDD.Context;

/// <summary>令业务按操作分别给出可翻译的数据范围，授权读取不自动授权写入。</summary>
public interface IDataRule<T> where T : class
{
    Expression<Func<T, bool>> Read { get; }
    Expression<Func<T, bool>> Write { get; }
}

/// <summary>由宿主核实回收站权限及同一物理库内获准读取的目标租户。</summary>
public interface IExtendedReadAccess
{
    bool CanReadDeleted(Type entity);
    bool CanReadSharedTenant(Type entity, long tenantId);
}

/// <summary>只返回受限的无跟踪结果，特殊读取不切换上下文或关闭其他过滤器。</summary>
public interface IRestrictedReader<T> where T : class
{
    Task<IReadOnlyList<TResult>> DeletedAsync<TResult>(Expression<Func<T, TResult>> select, CancellationToken ct = default);
    Task<IReadOnlyList<TResult>> AcrossAsync<TResult>(IEnumerable<long> tenants,
        Expression<Func<T, TResult>> select, CancellationToken ct = default);
}
