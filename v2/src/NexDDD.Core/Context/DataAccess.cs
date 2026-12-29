using System.Linq.Expressions;

namespace NexDDD.Context;

/// <summary>令业务按操作分别给出可翻译的数据范围，授权读取不自动授权写入。</summary>
/// <typeparam name="T">需要限定读取与写入范围的实体类型。</typeparam>
public interface IDataRule<T> where T : class
{
    /// <summary>可翻译的读取范围条件，查询时与租户及其他过滤条件共同生效。</summary>
    Expression<Func<T, bool>> Read { get; }
    /// <summary>可翻译的写入范围条件，读取可见不表示满足此写入授权。</summary>
    Expression<Func<T, bool>> Write { get; }
}

/// <summary>由宿主核实回收站权限及同一物理库内获准读取的目标租户。</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface IExtendedReadAccess
{
    /// <summary>判断当前主体能否读取指定实体的已删除记录，其他数据范围约束仍须生效。</summary>
    /// <param name="entity">待检查或登记的实体类型或实例。</param>
    /// <returns>当前主体获准读取该实体的已删除记录时为真。</returns>
    bool CanReadDeleted(Type entity);
    /// <summary>判断平台主体能否读取同一物理库中指定租户的实体，不能据此取得写权限。</summary>
    /// <param name="entity">待检查或登记的实体类型或实例。</param>
    /// <param name="tenantId">目标租户的标识。</param>
    /// <returns>当前主体获准跨租户读取指定实体时为真，不授予写权限。</returns>
    bool CanReadSharedTenant(Type entity, long tenantId);
}

/// <summary>只返回受限的无跟踪结果，特殊读取不切换上下文或关闭其他过滤器。</summary>
/// <typeparam name="T">需要执行特殊受限读取的实体类型。</typeparam>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface IRestrictedReader<T> where T : class
{
    /// <summary>投影读取获准访问的已删除记录，保留租户及数据权限过滤。</summary>
    /// <param name="select">由提供程序翻译执行的结果投影表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
    /// <returns>经过授权与其他数据过滤后得到的已删除记录投影。</returns>
    Task<IReadOnlyList<TResult>> DeletedAsync<TResult>(Expression<Func<T, TResult>> select, CancellationToken ct = default);
    /// <summary>在同一物理库内投影读取获准租户集合，逐项核验授权且不改变当前租户上下文。</summary>
    /// <param name="tenants">请求读取的租户标识集合，每个目标均须获得授权。</param>
    /// <param name="select">由提供程序翻译执行的结果投影表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
    /// <returns>目标租户集合内符合访问约束的只读投影结果。</returns>
    Task<IReadOnlyList<TResult>> AcrossAsync<TResult>(IEnumerable<long> tenants,
        Expression<Func<T, TResult>> select, CancellationToken ct = default);
}
