using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EasyReasy.Claude.AgentSdk.Mcp;
using Xunit;
using DataAnnotations = System.ComponentModel.DataAnnotations;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// The one rule a tool's schema and its binding follow: what is required, what may be null, and what a value may be.
/// </summary>
public sealed class McpToolArgumentsTests
{
    private enum Size { Small, Big }

    [JsonConverter(typeof(DashedConverter))]
    private enum Dashed { VerySmall, VeryBig }

    private sealed class DashedConverter : JsonConverter<Dashed>
    {
        public override Dashed Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() == "very-big" ? Dashed.VeryBig : throw new JsonException("not dashed");

        public override void Write(Utf8JsonWriter writer, Dashed value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    private sealed record EnumArgs(
        Size One,
        Size? Maybe,
        List<Size>? Many,
        Dictionary<string, Size>? ByName,
        Dictionary<Size, int>? BySize,
        Dashed Own = Dashed.VerySmall);

    [Theory]
    [InlineData("""{"one":"Big"}""", "Big")]
    [InlineData("""{"one":"big"}""", "Big")]
    [InlineData("""{"one":1}""", "Big")]
    [InlineData("""{"one":0,"maybe":"Big"}""", "Small Big")]
    [InlineData("""{"one":0,"maybe":1}""", "Small Big")]
    [InlineData("""{"one":0,"many":["Big",0]}""", "Small Big,Small")]
    [InlineData("""{"one":0,"byName":{"a":"Big","b":1}}""", "Small a=Big,b=Big")]
    [InlineData("""{"one":0,"bySize":{"Big":7}}""", "Small Big=7")]
    public async Task EnumInAnArgsObject_BindsFromItsNameAndItsNumber(string arguments, string expected)
    {
        Tool tool = new Tool((EnumArgs args) => string.Join(" ", new[]
        {
            args.One.ToString(),
            args.Maybe?.ToString(),
            args.Many == null ? null : string.Join(",", args.Many),
            args.ByName == null ? null : string.Join(",", args.ByName.Select(e => $"{e.Key}={e.Value}")),
            args.BySize == null ? null : string.Join(",", args.BySize.Select(e => $"{e.Key}={e.Value}"))
        }.Where(part => part != null)));

        Assert.Equal(expected, await tool.AcceptedAsync(arguments));
    }

    [Fact]
    public async Task EnumWithItsOwnConverter_KeepsIt()
    {
        Tool tool = new Tool((EnumArgs args) => args.Own.ToString());

        Assert.Equal(
            "{}",
            (await tool.SchemaAsync()).GetProperty("properties").GetProperty("own").GetRawText());
        Assert.Equal("VeryBig", await tool.AcceptedAsync("""{"one":0,"own":"very-big"}"""));
        Assert.Contains("not dashed", await tool.RefusedAsync("""{"one":0,"own":"VeryBig"}"""));
    }

    [JsonConverter(typeof(UpperCaseConverter))]
    private enum Shade { Light, Dark }

    private sealed class UpperCaseConverter() : JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper);

    private sealed record ShadeArgs(Shade Shade, int Amount);

    [Fact]
    public async Task EnumWithItsOwnNames_IsDescribedByThem_AndBindsFromThemEverywhere()
    {
        foreach (Tool tool in new[] { new Tool((ShadeArgs args) => args.Shade), new Tool((Shade shade, int amount) => shade) })
        {
            JsonElement shade = (await tool.SchemaAsync()).GetProperty("properties").GetProperty("shade");
            Assert.Equal("""["LIGHT","DARK"]""", shade.GetProperty("enum").GetRawText());
            Assert.Equal("Dark", await tool.AcceptedAsync("""{"shade":"DARK","amount":1}"""));
        }
    }

    private sealed class SizeCodeConverter : JsonConverter<Size>
    {
        public override Size Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() switch { "s" => Size.Small, "b" => Size.Big, _ => throw new JsonException("no code") };

        public override void Write(Utf8JsonWriter writer, Size value, JsonSerializerOptions options)
            => writer.WriteStringValue(value == Size.Big ? "b" : "s");
    }

    /// <summary>Named by a member, where it overrides the converter <see cref="Shade"/> declares.</summary>
    private sealed class ShadeCodeConverter : JsonConverter<Shade>
    {
        public override Shade Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() == "d" ? Shade.Dark : Shade.Light;

        public override void Write(Utf8JsonWriter writer, Shade value, JsonSerializerOptions options)
            => writer.WriteStringValue(value == Shade.Dark ? "d" : "l");
    }

    private sealed class SizeCodeArgs
    {
        [JsonConverter(typeof(SizeCodeConverter))] public Size Code { get; set; }
        [JsonConverter(typeof(SizeCodeConverter))] public Size? Maybe { get; set; }
        [JsonConverter(typeof(UpperCaseConverter))] public Size Upper { get; set; }
        [JsonConverter(typeof(ShadeCodeConverter))] public Shade Shade { get; set; }
        public Size Plain { get; set; }
    }

    [Fact]
    public async Task EnumMemberWithItsOwnConverter_IsDescribedByWhatThatWrites()
    {
        Tool tool = new Tool((SizeCodeArgs args) => $"{args.Code} {args.Maybe} {args.Upper} {args.Shade} {args.Plain}");
        JsonElement properties = (await tool.SchemaAsync()).GetProperty("properties");

        Assert.Equal(
            new[] { """["s","b"]""", """["s","b"]""", """["SMALL","BIG"]""", """["l","d"]""", """["Small","Big"]""" }
                .Select(names => $"{{\"type\":\"string\",\"enum\":{names}}}"),
            properties.EnumerateObject().Select(p => p.Value.GetRawText()));
        Assert.Equal("Big Big Big Dark Big", await tool.AcceptedAsync("""{"code":"b","maybe":"b","upper":"BIG","shade":"d","plain":"Big"}"""));
        Assert.Contains("no code", await tool.RefusedAsync("""{"code":"Big","upper":"BIG","shade":"d","plain":"Big"}"""));
    }

    /// <summary>Hands every value on to the options, as a converter that only adds to reading does.</summary>
    private sealed class DelegatingConverter : JsonConverter<Size>
    {
        public override Size Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<Size>(ref reader, options);

        public override void Write(Utf8JsonWriter writer, Size value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, options);
    }

    private sealed class FailingWriteConverter : JsonConverter<Size>
    {
        public override Size Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Size.Big;

        public override void Write(Utf8JsonWriter writer, Size value, JsonSerializerOptions options)
            => throw new InvalidOperationException("only reads");
    }

    private sealed class SameForAllConverter : JsonConverter<Size>
    {
        public override Size Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Size.Big;

        public override void Write(Utf8JsonWriter writer, Size value, JsonSerializerOptions options) => writer.WriteStringValue("any");
    }

    private sealed class WritingArgs
    {
        [JsonConverter(typeof(DelegatingConverter))] public Size Delegated { get; set; }
        [JsonConverter(typeof(FailingWriteConverter))] public Size Unwritable { get; set; }
        [JsonConverter(typeof(SameForAllConverter))] public Size Same { get; set; }
    }

    [Fact]
    public async Task EnumConverterThatDelegatesFailsOrRepeatsItself_LeavesTheToolRegistered()
    {
        Tool tool = new Tool((WritingArgs args) => args.Delegated);

        Assert.Equal(
            """{"delegated":{"type":"string","enum":["Small","Big"]},"unwritable":{},"same":{"type":"string","enum":["any"]}}""",
            (await tool.SchemaAsync()).GetProperty("properties").GetRawText());
        Assert.Equal("Big", await tool.AcceptedAsync("""{"delegated":"Big","unwritable":0,"same":0}"""));
    }

    [Theory]
    [InlineData("""{"size":"Big","sizes":["Big"]}""", "Big Big")]
    [InlineData("""{"size":"big","sizes":[]}""", "Big ")]
    [InlineData("""{"size":"1","sizes":[]}""", "Big ")]
    [InlineData("""{"size":1,"sizes":[1]}""", "Big Big")]
    [InlineData("""{"size":null,"sizes":["Small"]}""", " Small")]
    [InlineData("""{"sizes":["Small"]}""", " Small")]
    public async Task NullableAndListedEnumAsSeparateParameters_BindFromNameAndNumber(string arguments, string expected)
    {
        Tool tool = new Tool((Size? size, List<Size> sizes) => $"{size} {string.Join(",", sizes)}");

        Assert.Equal(expected, await tool.AcceptedAsync(arguments));
    }

    [Fact]
    public async Task EnumInAResult_IsStillWrittenAsItsNumber()
    {
        Tool tool = new Tool((string text) => new { Size = Size.Big });

        Assert.Equal("""{"Size":1}""", await tool.AcceptedAsync("""{"text":""}"""));
    }

    private sealed class ClassArgs
    {
        public string Text { get; set; } = null!;
        public int Count { get; set; }
        public string? Note { get; set; }
        public string Greeting { get; set; } = "Hello";
        public int Limit { get; set; } = 10;
        public List<string> Tags { get; set; } = [];
        public required string? Reason { get; set; }
        [DataAnnotations.Required] public string? Code { get; set; }
        [JsonRequired] public int? Rank { get; set; }
    }

    private const string ClassArgsMinimum = "\"text\":\"t\",\"count\":1,\"reason\":null,\"code\":\"c\",\"rank\":null";

    private const string ClassArgsWithDefaults =
        """{"Text":"t","Count":1,"Note":null,"Greeting":"Hello","Limit":10,"Tags":[],"Reason":null,"Code":"c","Rank":null}""";

    [Fact]
    public async Task ArgsClass_RequiresWhatHasNoDefaultAndIsNotNullable_AndWhatIsMarkedRequired()
    {
        Tool tool = new Tool((ClassArgs args) => args);

        Assert.Equal(["text", "count", "reason", "code", "rank"], await tool.RequiredAsync());
        Assert.Equal(ClassArgsWithDefaults, await tool.AcceptedAsync($"{{{ClassArgsMinimum}}}"));
        Assert.Equal(
            "Missing required argument 'text'. Missing required argument 'count'. Missing required argument 'reason'. "
            + "Missing required argument 'code'. Missing required argument 'rank'.",
            await tool.RefusedAsync("{}"));
    }

    [Fact]
    public async Task ArgsClass_NullStandsForADefault_AndIsRefusedWhereThereIsNone()
    {
        Tool tool = new Tool((ClassArgs args) => args);

        Assert.Equal(
            ClassArgsWithDefaults,
            await tool.AcceptedAsync($"{{{ClassArgsMinimum},\"note\":null,\"greeting\":null,\"limit\":null,\"tags\":null}}"));
        Assert.Equal(
            "Argument 'text' must not be null. Argument 'count' must not be null. Argument 'code' must not be null.",
            await tool.RefusedAsync("""{"text":null,"count":null,"reason":null,"code":null,"rank":null}"""));
    }

    private sealed record RecordArgs(string Text, [DataAnnotations.Required] string? Code, [property: DataAnnotations.Required] string? Tag, string? Note, string Greeting = "Hello", int Limit = 10);

    [Fact]
    public async Task ArgsRecord_FollowsItsConstructorParameters()
    {
        Tool tool = new Tool((RecordArgs args) => $"{args.Text}|{args.Code}|{args.Tag}|{args.Note}|{args.Greeting}|{args.Limit}");

        Assert.Equal(["text", "code", "tag"], await tool.RequiredAsync());
        Assert.Equal("t|c|g||Hello|10", await tool.AcceptedAsync("""{"Text":"t","code":"c","tag":"g"}"""));
        Assert.Equal("t|c|g||Hello|10", await tool.AcceptedAsync("""{"text":"t","code":"c","tag":"g","note":null,"greeting":null,"limit":null}"""));
        Assert.Equal("Argument 'code' must not be null. Argument 'tag' must not be null. Missing required argument 'text'.", await tool.RefusedAsync("""{"code":null,"tag":null}"""));
    }

    private sealed record NullableDefaults(string? Note = "none", int? Limit = 5);

    [Fact]
    public async Task NullForANullableArgumentWithADefault_IsPassedOn()
    {
        Tool record = new Tool((NullableDefaults args) => $"{args.Note ?? "null"} {args.Limit?.ToString() ?? "null"}");
        Tool separate = new Tool((string? note = "none", int? limit = 5) => $"{note ?? "null"} {limit?.ToString() ?? "null"}");

        foreach (Tool tool in new[] { record, separate })
        {
            Assert.Equal("none 5", await tool.AcceptedAsync("{}"));
            Assert.Equal("null null", await tool.AcceptedAsync("""{"note":null,"limit":null}"""));
        }
    }

    private sealed record InitializedArgs(string Name)
    {
        public int Limit { get; init; } = 10;
        public string Greeting { get; init; } = "Hello";
        public int Count { get; init; }
        [DefaultValue(0)] public int Offset { get; init; } = 0;
    }

    private sealed class DemandingArgs(string name)
    {
        public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));
        public int Limit { get; init; } = 10;
    }

    [Fact]
    public async Task InitializerBesideConstructorParameters_IsADefault()
    {
        Tool tool = new Tool((InitializedArgs args) => $"{args.Name} {args.Limit} {args.Greeting} {args.Count} {args.Offset}");

        Assert.Equal(["name", "count"], await tool.RequiredAsync());
        Assert.Equal("n 10 Hello 1 0", await tool.AcceptedAsync("""{"name":"n","count":1,"limit":null}"""));
    }

    [Fact]
    public async Task InitializerBesideAConstructorThatRefusesNull_IsNotSeen()
        => Assert.Equal(["name", "limit"], await new Tool((DemandingArgs args) => "ok").RequiredAsync());

    private sealed record EnumDefaultArgs(Size? Size = Size.Big)
    {
        public int Limit { get; init; } = 10;
    }

    [Fact]
    public async Task NullableEnumDefault_IsUsedAndHidesNoOtherDefault()
    {
        Tool record = new Tool((EnumDefaultArgs args) => $"{args.Size} {args.Limit}");
        Tool separate = new Tool((Size? size = Size.Big, int limit = 10) => $"{size} {limit}");

        foreach (Tool tool in new[] { record, separate })
        {
            Assert.False((await tool.SchemaAsync()).TryGetProperty("required", out _));
            Assert.Equal("Big 10", await tool.AcceptedAsync("{}"));
        }
    }

    private sealed class ChosenConstructorArgs
    {
        public ChosenConstructorArgs() => Name = "unnamed";
        [JsonConstructor] public ChosenConstructorArgs(string name, int amount = 3) => (Name, Amount) = (name, amount);
        public string Name { get; }
        public int Amount { get; }
    }

    [Fact]
    public async Task MarkedConstructor_IsTheOneTheContractFollows()
    {
        Tool tool = new Tool((ChosenConstructorArgs args) => $"{args.Name} {args.Amount}");

        Assert.Equal(["name"], await tool.RequiredAsync());
        Assert.Equal("n 3", await tool.AcceptedAsync("""{"name":"n"}"""));
    }

    public static TheoryData<Delegate, string, string> SingleScalars() => new TheoryData<Delegate, string, string>
    {
        { (Guid x) => "ok", """{"type":"string","format":"uuid"}""", "\"6f9619ff-8b86-d011-b42d-00c04fc964ff\"" },
        { (Uri x) => "ok", """{"type":"string","format":"uri"}""", "\"https://example.com\"" },
        { (DateTime x) => "ok", """{"type":"string","format":"date-time"}""", "\"2024-01-02T03:04:05Z\"" },
        { (DateTimeOffset x) => "ok", """{"type":"string","format":"date-time"}""", "\"2024-01-02T03:04:05Z\"" },
        { (DateOnly x) => "ok", """{"type":"string","format":"date"}""", "\"2024-01-02\"" },
        { (TimeOnly x) => "ok", """{"type":"string"}""", "\"03:04:05\"" },
        { (TimeSpan x) => "ok", """{"type":"string"}""", "\"03:04:05\"" },
        { (Version x) => "ok", """{"type":"string"}""", "\"1.2\"" },
        { (byte[] x) => "ok", """{"type":"string","contentEncoding":"base64"}""", "\"AQID\"" },
        { (char x) => "ok", """{"type":"string"}""", "\"a\"" },
        { (string x) => "ok", """{"type":"string"}""", "\"a\"" },
        { (bool x) => "ok", """{"type":"boolean"}""", "true" },
        { (long x) => "ok", """{"type":"integer"}""", "1" },
        { (decimal x) => "ok", """{"type":"number"}""", "1.5" },
        { (double x) => x.ToString(System.Globalization.CultureInfo.InvariantCulture) == "NaN" ? "ok" : "no", """{"type":"number"}""", "\"NaN\"" },
        { (Size x) => "ok", """{"type":"string","enum":["Small","Big"]}""", "\"Big\"" },
        { (JsonElement x) => "ok", "{}", "[1]" },
        { (JsonArray x) => "ok", """{"type":"array"}""", "[1]" },
        { (List<int> x) => "ok", """{"type":"array","items":{"type":"integer"}}""", "[1]" }
    };

    [Theory]
    [MemberData(nameof(SingleScalars))]
    public async Task SingleParameterNotReadFromAnObject_IsAPropertyOfTheArguments(Delegate handler, string schema, string value)
    {
        Tool tool = new Tool(handler);

        Assert.Equal($"{{\"type\":\"object\",\"properties\":{{\"x\":{schema}}},\"required\":[\"x\"]}}", (await tool.SchemaAsync()).GetRawText());
        Assert.Equal("ok", await tool.AcceptedAsync($"{{\"x\":{value}}}"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task ArgumentsThatAreNoObject_LeaveSeparateParametersMissing(string arguments)
        => Assert.Equal(
            "Missing required argument 'text'.",
            await new Tool((string text, int limit = 1) => "ok").RefusedAsync(arguments));

    private sealed class Names : List<string>;
    private sealed record NamesArgs(Names Names, List<string> Plain);

    [Fact]
    public async Task ItemsOfACustomCollectionClass_MayBeNull()
    {
        Tool tool = new Tool((NamesArgs args) => $"{args.Names[0] ?? "null"}");

        Assert.Equal("null", await tool.AcceptedAsync("""{"names":[null],"plain":[]}"""));
        Assert.Equal("Argument 'plain[0]' must not be null.", await tool.RefusedAsync("""{"names":[],"plain":[null]}"""));
    }

    private sealed class ThrowingArgs
    {
        public ThrowingArgs() => throw new InvalidOperationException("not now");
        public int Limit { get; set; } = 10;
        public string? Note { get; set; }
    }

    [Fact]
    public async Task ConstructorThatThrows_LeavesTheToolRegisteredWithoutReadableDefaults()
    {
        Tool tool = new Tool((ThrowingArgs args) => "ok");

        Assert.Equal(["limit"], await tool.RequiredAsync());
        Assert.Equal("Missing required argument 'limit'.", await tool.RefusedAsync("{}"));
        Assert.Equal("not now", await tool.RefusedAsync("""{"limit":1}"""));
    }

    private sealed class ThrowingGetterArgs
    {
        private string? _name;
        public string Name { get => _name ?? throw new InvalidOperationException("not set"); set => _name = value; }
    }

    [Fact]
    public async Task GetterThatThrowsUntilSet_IsARequiredArgument()
    {
        Tool tool = new Tool((ThrowingGetterArgs args) => args.Name);

        Assert.Equal(["name"], await tool.RequiredAsync());
        Assert.Equal("n", await tool.AcceptedAsync("""{"name":"n"}"""));
    }

    [Fact]
    public async Task UnreadableSeparateArgument_IsNamed()
    {
        Assert.StartsWith("Argument 'count' can't be read.", await new Tool((string text, int count) => "ok").RefusedAsync("""{"text":"","count":"many"}"""));
    }

    private sealed record IgnoredParameter(string Text, [property: JsonIgnore] string Secret = "none");

    [Fact]
    public async Task IgnoredPropertyOfAConstructorParameter_IsNotAnArgument()
    {
        Tool tool = new Tool((IgnoredParameter args) => $"{args.Text} {args.Secret}");

        Assert.Equal(["text"], (await tool.SchemaAsync()).GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal("t none", await tool.AcceptedAsync("""{"text":"t","secret":"sent"}"""));
    }

    private sealed class ConstructorArgs(string? title, string body)
    {
        public string Title { get; } = title ?? "Untitled";
        public string? Body { get; } = body;
    }

    [Fact]
    public async Task ConstructorParameter_DecidesForThePropertyItFills()
    {
        Tool tool = new Tool((ConstructorArgs args) => $"{args.Title}|{args.Body}");

        Assert.Equal(["body"], await tool.RequiredAsync());
        Assert.Equal("Untitled|b", await tool.AcceptedAsync("""{"title":null,"body":"b"}"""));
        Assert.Equal("Missing required argument 'body'.", await tool.RefusedAsync("{}"));
    }

    private sealed record Item(string Name, int Amount = 1);
    private sealed record Order(Item First, List<Item> Items, Dictionary<string, Item> ByKey, List<string?>? Notes, List<List<Item>>? Groups);

    [Theory]
    [InlineData("""{"first":{},"items":[],"byKey":{}}""", "Missing required argument 'first.name'.")]
    [InlineData("""{"first":null,"items":[],"byKey":{}}""", "Argument 'first' must not be null.")]
    [InlineData("""{"first":{"name":"a"},"items":[{"name":"b"},{}],"byKey":{}}""", "Missing required argument 'items[1].name'.")]
    [InlineData("""{"first":{"name":"a"},"items":[null],"byKey":{}}""", "Argument 'items[0]' must not be null.")]
    [InlineData("""{"first":{"name":"a"},"items":[],"byKey":{"x":{"name":null}}}""", "Argument 'byKey.x.name' must not be null.")]
    [InlineData("""{"first":{"name":"a"},"items":[],"byKey":{"x":null}}""", "Argument 'byKey.x' must not be null.")]
    [InlineData("""{"first":{"name":"a"},"items":[],"byKey":{},"groups":[[{}]]}""", "Missing required argument 'groups[0][0].name'.")]
    public async Task NestedArguments_AreRefusedByTheirPath(string arguments, string expected)
    {
        Assert.Equal(expected, await new Tool((Order order) => "ok").RefusedAsync(arguments));
        Assert.Equal(
            expected.Replace(" '", " 'order."),
            await new Tool((Order order, int? priority) => "ok").RefusedAsync($"{{\"order\":{arguments}}}"));
    }

    [Fact]
    public async Task NestedArguments_AreBoundWithTheirDefaults()
    {
        Tool tool = new Tool((Order order) => $"{order.First.Amount} {order.Items[0].Amount} {order.ByKey["x"].Amount} {order.Notes![0] ?? "null"}");

        Assert.Equal("1 1 2 null", await tool.AcceptedAsync(
            """{"first":{"name":"a","amount":null},"items":[{"name":"b","amount":null}],"byKey":{"x":{"name":"c","amount":2}},"notes":[null]}"""));
    }

    [Fact]
    public async Task SeparateParameters_FollowTheSameRule()
    {
        Tool tool = new Tool((string text, string? note, JsonElement raw, int? rank, string greeting = "Hello", int limit = 5)
            => $"{text}|{note}|{raw.ValueKind}|{rank}|{greeting}|{limit}");

        Assert.Equal(["text", "raw"], await tool.RequiredAsync());
        Assert.Equal("t||Null||Hello|5", await tool.AcceptedAsync("""{"text":"t","raw":null}"""));
        Assert.Equal("t||Null||Hello|5", await tool.AcceptedAsync("""{"text":"t","note":null,"raw":null,"greeting":null,"limit":null}"""));
        Assert.Equal("Argument 'text' must not be null. Missing required argument 'raw'.", await tool.RefusedAsync("""{"text":null}"""));
    }

    [Description("A parcel")]
    private sealed record Parcel(
        [Description("Who gets it")] string Receiver,
        [property: Description("How big it is")] Size Size,
        [Description("What is inside")] Parcel? Inner,
        Label Label,
        [Description("The way back")] Label? Return);

    [Description("A printed label")]
    private sealed class Label
    {
        [Description("The text on it")] public string Text { get; set; } = null!;
    }

    [Fact]
    public async Task Descriptions_ReachTheSchema()
    {
        JsonElement properties = (await new Tool((Parcel parcel) => "ok").SchemaAsync()).GetProperty("properties");

        Assert.Equal("Who gets it", Description(properties.GetProperty("receiver")));
        Assert.Equal("How big it is", Description(properties.GetProperty("size")));
        Assert.Equal("What is inside", Description(properties.GetProperty("inner")));
        Assert.Equal("#/$defs/Parcel", properties.GetProperty("inner").GetProperty("$ref").GetString());
        Assert.Equal("A printed label", Description(properties.GetProperty("label")));
        Assert.Equal("The way back", Description(properties.GetProperty("return")));
        Assert.Equal("The text on it", Description(properties.GetProperty("label").GetProperty("properties").GetProperty("text")));
    }

    [Description("How urgent")]
    private enum Urgency { Low, High }

    [Description("A linked note")]
    private sealed record Linked(Urgency Urgency, Linked? Next, [Description("The one before")] Linked? Previous);

    [Fact]
    public async Task DescriptionOfAType_IsWrittenWhereTheTypeIs()
    {
        const string Properties =
            """{"urgency":{"type":"string","enum":["Low","High"],"description":"How urgent"},"next":{"$ref":"#/$defs/Linked"},"previous":{"$ref":"#/$defs/Linked","description":"The one before"}}""";
        JsonElement schema = await new Tool(([Description("The first note")] Linked first) => "ok").SchemaAsync();
        JsonElement definition = schema.GetProperty("$defs").GetProperty("Linked");

        Assert.Equal("The first note", Description(schema));
        Assert.Equal("A linked note", Description(definition));
        Assert.Equal(Properties, schema.GetProperty("properties").GetRawText());
        Assert.Equal(Properties, definition.GetProperty("properties").GetRawText());
        Assert.Equal("The item", Description(await new Tool(([Description("The item")] Item item) => "ok").SchemaAsync()));
    }

    [Fact]
    public async Task DescriptionOfASeparateParameter_ReachesTheSchema()
    {
        JsonElement schema = await new Tool(([Description("What to say")] string text, int count) => "ok").SchemaAsync();

        Assert.Equal("What to say", Description(schema.GetProperty("properties").GetProperty("text")));
        Assert.False(schema.GetProperty("properties").GetProperty("count").TryGetProperty("description", out _));
    }

    private sealed class UnsettableArgs
    {
        public string Text { get; set; } = null!;
        [JsonPropertyName("sum")] public int Total { get; set; }
        public int Length => Text.Length;
        public string Private { get; private set; } = null!;
        [JsonIgnore] public string Ignored { get; set; } = null!;
        [JsonExtensionData] public Dictionary<string, JsonElement> Rest { get; set; } = null!;
        [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public List<string> Filled { get; } = [];
    }

    [Fact]
    public async Task MembersTheSerializerNeverSets_AreNotArguments()
    {
        Tool tool = new Tool((UnsettableArgs args) => $"{args.Text}|{args.Total}|{args.Filled.Count}|{args.Rest.Count}");

        Assert.Equal(["text", "sum", "filled"], (await tool.SchemaAsync()).GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["text", "sum"], await tool.RequiredAsync());
        Assert.Equal("t|3|1|1", await tool.AcceptedAsync("""{"text":"t","sum":3,"filled":["x"],"other":null}"""));
    }

    private sealed class NullIsEmptyConverter : JsonConverter<string>
    {
        public override bool HandleNull => true;

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() ?? "empty";

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    private sealed class ItemNameConverter : JsonConverter<Item>
    {
        public override Item Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            return new Item(document.RootElement.GetProperty("label").GetString()!);
        }

        public override void Write(Utf8JsonWriter writer, Item value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    private sealed class ConvertedArgs
    {
        [JsonConverter(typeof(NullIsEmptyConverter))] public string Text { get; set; } = null!;
        [JsonConverter(typeof(ItemNameConverter))] public Item Item { get; set; } = null!;
    }

    [Fact]
    public async Task MemberWithItsOwnConverter_IsReadByItAndStillRequired()
    {
        Tool tool = new Tool((ConvertedArgs args) => $"{args.Text}|{args.Item.Name}");

        Assert.Equal("empty|n", await tool.AcceptedAsync("""{"text":null,"item":{"label":"n"}}"""));
        Assert.Equal("Argument 'item' must not be null. Missing required argument 'text'.", await tool.RefusedAsync("""{"item":null}"""));
    }

    [Description("Free text")]
    [JsonConverter(typeof(TextConverter<Point>))]
    private sealed class Point : IFromText { public string Label { get; set; } = null!; public string Text { get; set; } = null!; }

    [JsonConverter(typeof(TextConverter<PointList>))]
    private sealed class PointList : List<Item>, IFromText { public string Text { get; set; } = null!; }

    [JsonConverter(typeof(TextConverter<PointMap>))]
    private sealed class PointMap : Dictionary<string, Item>, IFromText { public string Text { get; set; } = null!; }

    private interface IFromText { string Text { get; set; } }

    /// <summary>Takes any JSON, to show that nothing in it is checked.</summary>
    private sealed class TextConverter<T> : JsonConverter<T> where T : IFromText, new()
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            return new T { Text = document.RootElement.GetRawText() };
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    private sealed record OwnConverterArgs(Point Point, PointList List, PointMap Map);

    [Fact]
    public async Task TypesWithTheirOwnConverter_AreLeftOpenAndNotCheckedInside()
    {
        Tool tool = new Tool((OwnConverterArgs args) => $"{args.Point.Text} {args.List.Text} {args.Map.Text}");

        Assert.Equal(
            """{"type":"object","properties":{"point":{"description":"Free text"},"list":{},"map":{}},"required":["point","list","map"]}""",
            (await tool.SchemaAsync()).GetRawText());
        Assert.Equal("""{"label":null} [{}] {"a":null}""", await tool.AcceptedAsync("""{"point":{"label":null},"list":[{}],"map":{"a":null}}"""));
    }

    [Fact]
    public async Task TypeWithItsOwnConverterAsTheOnlyParameter_ReceivesTheWholeArguments()
    {
        Assert.Equal("{}", await new Tool((PointList list) => list.Text).AcceptedAsync("{}"));
        Assert.Equal(
            """{"description":"Free text","type":"object"}""",
            (await new Tool((Point point) => "ok").SchemaAsync()).GetRawText());
        Assert.Equal(
            """{"description":"Where to go","type":"object"}""",
            (await new Tool(([Description("Where to go")] Point point) => "ok").SchemaAsync()).GetRawText());
    }

    [JsonConverter(typeof(JsonNumberEnumConverter<Level>))]
    private enum Level { Low, High }

    [Fact]
    public async Task EnumWhoseConverterWritesNumbers_IsDescribedByThem()
    {
        JsonElement schema = await new Tool((Level level) => "ok").SchemaAsync();

        Assert.Equal("""{"enum":[0,1]}""", schema.GetProperty("properties").GetProperty("level").GetRawText());
    }

    private sealed record BlankDescriptionArgs([Description(" ")] [property: Description("The real one")] string Text);

    [Fact]
    public async Task BlankDescription_GivesWayToTheNext()
    {
        JsonElement schema = await new Tool((BlankDescriptionArgs args) => "ok").SchemaAsync();

        Assert.Equal("The real one", Description(schema.GetProperty("properties").GetProperty("text")));
    }

    private sealed record BuiltInArgs(TimeSpan Wait, DateOnly Day, byte[] Bytes, Version? Version, Type? Type);

    [Fact]
    public async Task TypesTheSerializerReadsAsAWhole_AreNotCheckedInside()
    {
        Tool tool = new Tool((BuiltInArgs args) => $"{args.Wait.TotalMinutes} {args.Day.Year} {args.Bytes.Length} {args.Version}");

        Assert.Equal(
            """{"wait":{"type":"string"},"day":{"type":"string","format":"date"},"bytes":{"type":"string","contentEncoding":"base64"},"version":{"type":"string"},"type":{}}""",
            (await tool.SchemaAsync()).GetProperty("properties").GetRawText());
        Assert.Equal("5 2024 3 1.2", await tool.AcceptedAsync("""{"wait":"00:05:00","day":"2024-01-02","bytes":"AQID","version":"1.2"}"""));
    }

    private sealed record Dictionaries(Dictionary<Size, Item> BySize, IReadOnlyDictionary<string, int> ByName);

    [Fact]
    public async Task EveryDictionary_IsDescribedAsTheObjectItIsReadFrom()
    {
        Tool tool = new Tool((Dictionaries args) => $"{args.BySize[Size.Big].Name} {args.ByName["a"]}");
        JsonElement properties = (await tool.SchemaAsync()).GetProperty("properties");

        Assert.Equal("object", properties.GetProperty("bySize").GetProperty("type").GetString());
        Assert.Equal("""{"type":"object","additionalProperties":{"type":"integer"}}""", properties.GetProperty("byName").GetRawText());
        Assert.Equal("n 1", await tool.AcceptedAsync("""{"bySize":{"Big":{"name":"n"}},"byName":{"a":1}}"""));
        Assert.Equal("Missing required argument 'bySize.Big.name'.", await tool.RefusedAsync("""{"bySize":{"Big":{}},"byName":{}}"""));
    }

    [Fact]
    public async Task SingleParameterThatTakesAnyObject_ReceivesTheRawArguments()
    {
        Tool tool = new Tool((object args) => ((JsonElement)args).GetRawText());

        const string Raw = """{"a":null,"b":1.50}""";
        Assert.Equal(Raw, await tool.AcceptedAsync(Raw));
        Assert.Equal(Raw, await new Tool((JsonObject args) => args.ToJsonString()).AcceptedAsync(Raw));
        Assert.Equal("""{"type":"object"}""", (await new Tool((JsonObject args) => "ok").SchemaAsync()).GetRawText());
        Assert.Equal(Raw, await new Tool((JsonNode args) => args.ToJsonString()).AcceptedAsync(Raw));
        Assert.Equal(Raw, await new Tool((JsonDocument args) => args.RootElement.GetRawText()).AcceptedAsync(Raw));
    }

    [Fact]
    public async Task ArgsObject_RefusesNullUnlessNullable()
    {
        Assert.Equal("The arguments must not be null.", await new Tool((Item args) => "ok").RefusedAsync("null"));
        Assert.Equal("none", await new Tool((Item? args) => args == null ? "none" : "some").AcceptedAsync("null"));
    }

    [Fact]
    public async Task CancellationToken_IsTheCallsOwnAndNoArgument()
    {
        using CancellationTokenSource source = new CancellationTokenSource();
        Delegate[] handlers =
        [
            (Item args, CancellationToken ct) => ct == source.Token,
            (string name, int amount, CancellationToken ct) => ct == source.Token,
            (CancellationToken ct) => ct == source.Token
        ];

        foreach (Delegate handler in handlers)
        {
            McpServerHandlers server = McpServers.SdkServer("test", s => s.Tool("tool", handler)).Handlers!;
            McpToolResult result = await server.CallTool!("tool", JsonSerializer.SerializeToElement(new { name = "n", amount = 1 }), source.Token);

            Assert.Equal("True", result.Content[0].Text);
            Assert.DoesNotContain("\"ct\"", (await server.ListTools!(default))[0].InputSchema!.Value.GetRawText());
        }
    }

    [Fact]
    public async Task ConcurrentCalls_ShareOneContract()
    {
        Tool tool = new Tool((Order order) => "ok");

        await Parallel.ForEachAsync(Enumerable.Range(0, 200), async (_, _) =>
            Assert.Equal("Missing required argument 'items[0].name'.", await tool.RefusedAsync("""{"first":{"name":"a"},"items":[{}],"byKey":{}}""")));
    }

    private static string? Description(JsonElement schema) => schema.GetProperty("description").GetString();

    private sealed class Tool(Delegate handler)
    {
        private readonly McpServerHandlers _handlers = McpServers.SdkServer("test", s => s.Tool("tool", handler)).Handlers!;

        public async Task<JsonElement> SchemaAsync()
            => Assert.Single(await _handlers.ListTools!(CancellationToken.None)).InputSchema!.Value;

        public async Task<IEnumerable<string?>> RequiredAsync()
            => (await SchemaAsync()).GetProperty("required").EnumerateArray().Select(e => e.GetString());

        public async Task<string?> AcceptedAsync(string arguments)
        {
            McpToolResult result = await CallAsync(arguments);
            Assert.False(result.IsError, result.Content[0].Text);
            return result.Content[0].Text;
        }

        public async Task<string?> RefusedAsync(string arguments)
        {
            McpToolResult result = await CallAsync(arguments);
            Assert.True(result.IsError, result.Content[0].Text);
            return result.Content[0].Text;
        }

        private Task<McpToolResult> CallAsync(string arguments)
        {
            using JsonDocument document = JsonDocument.Parse(arguments);
            return _handlers.CallTool!("tool", document.RootElement.Clone(), CancellationToken.None);
        }
    }
}
