using System.Text.RegularExpressions;

namespace NexDDD.Database.Tests;

/// <summary>核对各驱动的版本自增赋值，兼容 SQL Server 对长整数常量的显式类型转换。</summary>
internal static partial class VersionSql
{
    public static bool IncrementsVersion(string sql)
    {
        var unquoted = sql.Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");
        return Increment().IsMatch(unquoted);
    }

    [GeneratedRegex(@"\bVersion\s*=\s*(?:\w+\.)?Version\s*\+\s*(?:1|CAST\(1 AS bigint\))\s*(?:,|FROM\b|WHERE\b|;|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Increment();
}
