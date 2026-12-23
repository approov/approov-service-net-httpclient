using Approov.Util.HttpSfv;

namespace Approov.Util.Sig;

public class SignatureParameters
{
    private readonly List<StringItem> _componentIdentifiers = new();
    private readonly List<(string Key, object Value)> _parameters = new();

    /// <summary>
    /// Covers a component. A component that is already covered with the same parameters is not
    /// added again: RFC 9421 section 2 allows each component identifier only once.
    /// </summary>
    public void AddComponentIdentifier(StringItem item)
    {
        if (!_componentIdentifiers.Exists(covered => IsSameComponent(covered, item)))
            _componentIdentifiers.Add(item);
    }

    // The order of the parameters makes no difference (RFC 9421 section 2).
    private static bool IsSameComponent(StringItem first, StringItem second)
        => first.Value == second.Value
            && first.Parameters.Count == second.Parameters.Count
            && first.Parameters.All(parameter => second.Parameters.Contains(parameter));

    public void AddParameter(string key, object value)
    {
        int existing = _parameters.FindIndex(parameter => parameter.Key == key);
        if (existing >= 0) _parameters[existing] = (key, value);
        else _parameters.Add((key, value));
    }

    public object? GetParameterValue(string key)
    {
        foreach (var (k, v) in _parameters)
            if (k == key) return v;
        return null;
    }

    public IReadOnlyList<StringItem> ToComponentValue() => _componentIdentifiers.AsReadOnly();

    public IReadOnlyList<(string Key, object Value)> GetParameters() => _parameters.AsReadOnly();
}
