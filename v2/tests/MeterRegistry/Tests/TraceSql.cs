using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>只保存参数化语句正文，分开计量查询和建表，提供并发读取屏障。</summary>
sealed class TraceSql : DbCommandInterceptor
{
    private List<string>? statements;
    public Func<Task>? AfterRead { get; set; }
    public void Start() => statements = [];
    public string[] Stop()
    {
        var result = statements!.ToArray();
        statements = null;
        return result;
    }
    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
        DbDataReader result, CancellationToken ct = default)
    {
        statements?.Add(command.CommandText);
        if (AfterRead is { } hook && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)) await hook();
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data,
        int result, CancellationToken ct = default)
    {
        statements?.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData data,
        object? result, CancellationToken ct = default)
    {
        statements?.Add(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
