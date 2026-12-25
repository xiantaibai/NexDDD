namespace NexDDD.Domain;

/// <summary>同一业务类型按派生类声明的成员序列比较并计算哈希值。</summary>
public abstract class ValueObject : IEquatable<ValueObject>
{
    /// <summary>按固定顺序提供参与业务相等性比较的成员，派生类应确保相等性和哈希计算使用同一序列。</summary>
    /// <returns>按固定顺序排列的业务比较成员。</returns>
    protected abstract IEnumerable<object?> GetEqualityComponents();

    /// <summary>先比较实际业务类型，再按顺序比较成员；空值和不同派生类型均不相等。</summary>
    /// <param name="other">另一个待比较的值对象，可为空。</param>
    /// <returns>对方非空、实际类型相同且比较成员依次相等时为真。</returns>
    public bool Equals(ValueObject? other) =>
        other is not null && GetType() == other.GetType()
        && GetEqualityComponents().SequenceEqual(other.GetEqualityComponents());

    /// <summary>将任意对象尝试转换为值对象后复用强类型比较，非值对象得到不相等结果。</summary>
    /// <param name="obj">待比较的任意对象，可为空。</param>
    /// <returns>对象是同一实际类型的值对象且比较成员相等时为真。</returns>
    public override bool Equals(object? obj) => Equals(obj as ValueObject);

    /// <summary>将实际类型及比较成员依次加入哈希计算，与同类型的成员相等性约定保持一致。</summary>
    /// <returns>由类型及全部比较成员共同计算的哈希值。</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GetType());
        foreach (var component in GetEqualityComponents())
            hash.Add(component);
        return hash.ToHashCode();
    }

    /// <summary>为派生类的相等运算符复用空值安全的值对象比较。</summary>
    /// <param name="left">比较左侧的值对象，可为空。</param>
    /// <param name="right">比较右侧的值对象，可为空。</param>
    /// <returns>两侧都为空，或非空且满足值对象相等约定时为真。</returns>
    protected static bool EqualOperator(ValueObject? left, ValueObject? right) => Equals(left, right);
    /// <summary>为派生类的不等运算符复用空值安全比较，并对相等结果取反。</summary>
    /// <param name="left">比较左侧的值对象，可为空。</param>
    /// <param name="right">比较右侧的值对象，可为空。</param>
    /// <returns>两侧不满足值对象相等约定时为真。</returns>
    protected static bool NotEqualOperator(ValueObject? left, ValueObject? right) => !Equals(left, right);

    /// <summary>创建当前值对象的浅拷贝，引用类型成员仍与原对象共享，不能当作深拷贝使用。</summary>
    /// <returns>保留当前成员引用的浅拷贝。</returns>
    public ValueObject GetCopy() => (ValueObject)MemberwiseClone();
}
