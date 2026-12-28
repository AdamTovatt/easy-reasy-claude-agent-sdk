using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyReasy.Claude.AgentSdk.Mcp;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// The reader copies the serializer's rule for choosing a constructor. These hold the copy to what the serializer of
/// the running .NET version does.
/// </summary>
public sealed class McpArgumentReaderTests
{
    /// <summary>Records which of its constructors ran, by their parameters.</summary>
    private abstract class Traced(string ran)
    {
        [JsonIgnore] public string Ran { get; } = ran;
    }

    private sealed class OnlyParameterized(string NAME) : Traced("String") { public string Name { get; } = NAME; }
    private sealed class OnlyParameterless() : Traced("") { public string? Name { get; set; } }

    private sealed class BothPublic : Traced
    {
        public BothPublic() : base("") { }
        public BothPublic(string name) : base("String") => Name = name;
        public string? Name { get; set; }
    }

    private sealed class PublicBesidePrivateParameterless : Traced
    {
        private PublicBesidePrivateParameterless() : base("") { }
        public PublicBesidePrivateParameterless(string name) : base("String") => Name = name;
        public string? Name { get; set; }
    }

    private sealed class MarkedOfSeveral : Traced
    {
        public MarkedOfSeveral() : base("") { }
        public MarkedOfSeveral(string name) : base("String") => Name = name;
        [JsonConstructor] public MarkedOfSeveral(string name, int amount) : base("String,Int32") => (Name, Amount) = (name, amount);
        public string? Name { get; set; }
        public int Amount { get; set; }
    }

    private sealed class MarkedPrivate : Traced
    {
        public MarkedPrivate() : base("") { }
        [JsonConstructor] private MarkedPrivate(string name) : base("String") => Name = name;
        public string? Name { get; set; }
    }

    private sealed class MarkedParameterless : Traced
    {
        [JsonConstructor] public MarkedParameterless() : base("") { }
        public MarkedParameterless(string name) : base("String") => Name = name;
        public string? Name { get; set; }
    }

    private sealed record PlainRecord(string Name, int Amount = 1)
    {
        [JsonIgnore] public string Ran { get; } = "String,Int32";
    }

    private readonly struct UnmarkedStruct
    {
        public UnmarkedStruct(string name) => (Name, Ran) = (name, "String");
        public string? Name { get; init; }
        [JsonIgnore] public string? Ran { get; }
    }

    private readonly struct MarkedStruct
    {
        [JsonConstructor] public MarkedStruct(string name) => (Name, Ran) = (name, "String");
        public string? Name { get; init; }
        [JsonIgnore] public string? Ran { get; }
    }

    private record struct PlainRecordStruct(string Name)
    {
        [JsonIgnore] public string? Ran { get; } = "String";
    }

    [Theory]
    [InlineData(typeof(OnlyParameterized))]
    [InlineData(typeof(OnlyParameterless))]
    [InlineData(typeof(BothPublic))]
    [InlineData(typeof(PublicBesidePrivateParameterless))]
    [InlineData(typeof(MarkedOfSeveral))]
    [InlineData(typeof(MarkedPrivate))]
    [InlineData(typeof(MarkedParameterless))]
    [InlineData(typeof(PlainRecord))]
    [InlineData(typeof(UnmarkedStruct))]
    [InlineData(typeof(MarkedStruct))]
    [InlineData(typeof(PlainRecordStruct))]
    public void ConstructorTheContractFollows_IsTheOneTheSerializerRuns(Type type)
    {
        object bound = JsonSerializer.Deserialize("""{"name":"n","amount":2}""", type, McpArgumentContract.BindingOptions)!;
        string ran = (string?)type.GetProperty(nameof(Traced.Ran))!.GetValue(bound) ?? "";

        ConstructorInfo? followed = McpArgumentReader.DeserializationConstructor(McpArgumentContract.BindingOptions.GetTypeInfo(type));

        Assert.Equal(ran, string.Join(",", followed?.GetParameters().Select(p => p.ParameterType.Name) ?? []));
        Assert.Equal("n", type.GetProperty("Name")!.GetValue(bound));
    }

    private sealed class Ambiguous
    {
        public Ambiguous(string name) => Name = name;
        public Ambiguous(string name, int amount) => Name = name;
        public string Name { get; }
    }

    [Fact]
    public void SeveralUnmarkedConstructors_AreChosenFromByNeither()
    {
        Assert.Null(McpArgumentReader.DeserializationConstructor(McpArgumentContract.BindingOptions.GetTypeInfo(typeof(Ambiguous))));
        Assert.Throws<NotSupportedException>(() =>
            JsonSerializer.Deserialize<Ambiguous>("""{"name":"n"}""", McpArgumentContract.BindingOptions));
    }
}
