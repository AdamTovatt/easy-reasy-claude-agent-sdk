namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// One place a value is accepted.
/// </summary>
/// <param name="Shape">How the value is described and what it holds.</param>
/// <param name="IsNullable">Whether it is declared nullable, which makes it optional.</param>
/// <param name="AcceptsNull">Whether an explicit null is passed on.</param>
/// <param name="IsOpaque">Whether a converter reads the value as a whole, so what it holds can't be checked.</param>
internal sealed record ArgumentValue(TypeShape Shape, bool IsNullable, bool AcceptsNull, bool IsOpaque);

/// <summary>
/// An argument with a name: a delegate parameter, or a member of an object type.
/// </summary>
internal sealed record ArgumentMember(string JsonName, ArgumentValue Value, bool IsRequired, string? Description);

/// <summary>
/// An object type and its members, one instance per type in a contract. The arguments object that separate delegate
/// parameters form together has no type.
/// </summary>
/// <param name="type">The type, null for that arguments object.</param>
/// <param name="description">What the type says about itself.</param>
internal sealed class ArgumentObject(Type? type = null, string? description = null)
{
    private IReadOnlyList<ArgumentMember>? _members;

    public Type? Type { get; } = type;
    public string? Description { get; } = description;
    public IReadOnlyList<ArgumentMember> Members => _members ?? throw new InvalidOperationException("The members are not read yet.");

    /// <summary>
    /// Completes the object, once: a type that refers back to itself has to exist before its members can be read.
    /// </summary>
    public void SetMembers(IReadOnlyList<ArgumentMember> members)
    {
        if (_members != null)
            throw new InvalidOperationException("The members are already read.");

        _members = members;
    }
}

/// <summary>
/// What a value holds. Generating a schema, finding cycles and checking a call all walk the
/// arguments through this, so they always agree on what a value holds.
/// </summary>
internal abstract record TypeShape
{
    /// <summary>A value read as a whole, with nothing inside it to describe.</summary>
    public sealed record Scalar(Type Type) : TypeShape;
    public sealed record ArrayOf(ArgumentValue Items) : TypeShape;
    public sealed record MapOf(ArgumentValue Values) : TypeShape;
    public sealed record ObjectOf(ArgumentObject Object) : TypeShape;
}
