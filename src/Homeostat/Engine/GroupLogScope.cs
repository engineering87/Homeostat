namespace Homeostat.Engine;

/// <summary>The log scope of a run in a group: one property, <c>HealingGroup</c>.</summary>
internal sealed class GroupLogScope(string group) : IReadOnlyList<KeyValuePair<string, object?>>
{
    public int Count => 1;

    public KeyValuePair<string, object?> this[int index]
        => index == 0 ? new("HealingGroup", group) : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        yield return this[0];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => $"HealingGroup:{group}";
}
