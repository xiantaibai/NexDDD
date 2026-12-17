/// <summary>由可信入口提供租户与商户范围，商户为空表示本租户全部商户。</summary>
sealed record User(string Id, long Tenant, string? Merchant)
{
    public bool CanWrite { get; set; } = true;
}

/// <summary>安装区间左闭右开，未填写的业务条件不参与查询。</summary>
sealed record Filter(DateTimeOffset From, DateTimeOffset Until, string? Number = null,
    string? Merchant = null, bool? Active = null, string? NamePrefix = null);

/// <summary>列表和导出只返回目录所需字段。</summary>
sealed record Row(string Number, string Name, string Merchant, bool Active, DateTimeOffset Installed);

/// <summary>详情携带并发版本供下一次编辑使用。</summary>
sealed record Detail(string Number, string Name, string Merchant, bool Active, long Version);

/// <summary>只报告当前租户内的表号冲突。</summary>
sealed class Duplicate : Exception;

/// <summary>不存在与当前范围不可见使用相同的响应。</summary>
sealed class Missing : Exception;

/// <summary>编辑所用版本已失效，需重新读取。</summary>
sealed class Conflict : Exception;
