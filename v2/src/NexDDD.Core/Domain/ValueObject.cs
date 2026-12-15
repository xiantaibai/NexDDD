namespace NexDDD.Domain;

/// <summary>同一业务类型按派生类声明的成员序列比较并计算哈希值。</summary>
public abstract class ValueObject : IEquatable<ValueObject>
{
    protected abstract IEnumerable<object?> GetEqualityComponents();

    public bool Equals(ValueObject? other) =>
        other is not null && GetType() == other.GetType()
        && GetEqualityComponents().SequenceEqual(other.GetEqualityComponents());

    public override bool Equals(object? obj) => Equals(obj as ValueObject);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GetType());
        foreach (var component in GetEqualityComponents())
            hash.Add(component);
        return hash.ToHashCode();
    }

    protected static bool EqualOperator(ValueObject? left, ValueObject? right) => Equals(left, right);
    protected static bool NotEqualOperator(ValueObject? left, ValueObject? right) => !Equals(left, right);

    public ValueObject GetCopy() => (ValueObject)MemberwiseClone();
}
