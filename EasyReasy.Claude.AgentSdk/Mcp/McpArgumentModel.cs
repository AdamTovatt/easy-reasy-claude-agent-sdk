using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// One place a value is accepted.
/// </summary>
/// <param name="Shape">How the value is described and what it holds.</param>
/// <param name="IsNullable">Whether it is declared nullable, which makes it optional.</param>
/// <param name="AcceptsNull">Whether an explicit null is passed on.</param>
/// <param name="Description">What the declaration says about the value, or else what its type says about itself.</param>
internal sealed record ArgumentValue(TypeShape Shape, bool IsNullable, bool AcceptsNull, string? Description = null);

/// <summary>
/// An argument with a name: a delegate parameter, or a member of an object type.
/// </summary>
internal sealed record ArgumentMember(string JsonName, ArgumentValue Value, bool IsRequired);

/// <summary>
/// An object type and its members, one instance per type in a contract. The arguments object that separate delegate
/// parameters form together has no type.
/// </summary>
/// <param name="type">The type, null for that arguments object.</param>
/// <param name="description">What the type says about itself, for where it is described apart from its uses.</param>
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
    /// <summary>A value the serializer reads as a whole, with nothing inside it to describe.</summary>
    public sealed record Scalar(Type Type) : TypeShape;

    /// <summary>
    /// A value read by a converter that its type or the member holding it declares. Only the converter knows what it
    /// accepts, so nothing is said about it beyond what an enum's converter writes.
    /// </summary>
    /// <param name="Type">The type that is read.</param>
    /// <param name="WrittenValues">How the converter writes each value of an enum, null for any other type and when it can't write.</param>
    public sealed record Converted(Type Type, IReadOnlyList<JsonElement>? WrittenValues) : TypeShape;

    public sealed record ArrayOf(ArgumentValue Items) : TypeShape;
    public sealed record MapOf(ArgumentValue Values) : TypeShape;
    public sealed record ObjectOf(ArgumentObject Object) : TypeShape;
}
