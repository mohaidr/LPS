using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LPS.Infrastructure.Common;
using LPS.Infrastructure.Common.LPSSerializer;
using LPS.UI.Common.DTOs;

namespace LPS.UnitTest;

public sealed class SerializationRuntimeTypeTests
{
    [Theory]
    [InlineData("concrete")]
    [InlineData("base")]
    [InlineData("interface")]
    [InlineData("object")]
    public void Serialization_PreservesRuntimeFieldsAndDoesNotMutateTheSource(string declaredType)
    {
        var source = new ExtendedSettings { Name = "example", Attempts = 3, Labels = ["original"] };
        var json = declaredType switch
        {
            "base" => SerializationHelper.Serialize<BaseSettings>(source),
            "interface" => SerializationHelper.Serialize<ISettings>(source),
            "object" => SerializationHelper.Serialize<object>(source),
            _ => SerializationHelper.Serialize(source)
        };
        var yaml = declaredType switch
        {
            "base" => SerializationHelper.SerializeToYaml<BaseSettings>(source),
            "interface" => SerializationHelper.SerializeToYaml<ISettings>(source),
            "object" => SerializationHelper.SerializeToYaml<object>(source),
            _ => SerializationHelper.SerializeToYaml(source)
        };

        foreach (var restored in new[]
        {
            SerializationHelper.Deserialize<ExtendedSettings>(json),
            SerializationHelper.DeserializeFromYaml<ExtendedSettings>(yaml)
        })
        {
            Assert.Equal(3, restored.Attempts);
            Assert.Equal(["original"], restored.Labels);
            Assert.Equal("example", restored.Name);
        }
        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("empty", out _));
        Assert.NotNull(source.Empty);
        Assert.Empty(source.Empty);
        Assert.Equal(["original"], source.Labels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlanExport_PreservesRealFieldsThroughObjectOrAbstractDtoBase(bool abstractBase)
    {
        var source = new PlanDto
        {
            Name = "Runtime type export",
            Rounds =
            [
                new RoundDto
                {
                    Name = "Main",
                    Iterations =
                    [
                        new HttpIterationDto
                        {
                            Name = "Producer", RequestCount = "2",
                            HttpRequest = new HttpRequestDto
                            {
                                URL = "https://example.test/echo", HttpMethod = "POST",
                                HttpHeaders = new() { ["X-Test"] = "preserved" }
                            }
                        }
                    ]
                }
            ]
        };
        var json = abstractBase
            ? SerializationHelper.Serialize<DtoBase<PlanDto>>(source)
            : SerializationHelper.Serialize<object>(source);
        var yaml = abstractBase
            ? SerializationHelper.SerializeToYaml<DtoBase<PlanDto>>(source)
            : SerializationHelper.SerializeToYaml<object>(source);

        foreach (var restored in new[]
        {
            SerializationHelper.Deserialize<PlanDto>(json),
            SerializationHelper.DeserializeFromYaml<PlanDto>(yaml)
        })
        {
            Assert.Equal(source.Name, restored.Name);
            var iteration = Assert.Single(Assert.Single(restored.Rounds).Iterations);
            Assert.Equal("2", iteration.RequestCount);
            Assert.Equal("https://example.test/echo", iteration.HttpRequest.URL);
            Assert.Equal("POST", iteration.HttpRequest.HttpMethod);
            Assert.Equal("preserved", iteration.HttpRequest.HttpHeaders["X-Test"]);
        }
        Assert.NotNull(source.Rounds[0].Iterations[0].HttpRequest.Before);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("interface")]
    [InlineData("object")]
    [InlineData("list")]
    [InlineData("dictionary")]
    public void Cloning_PreservesDerivedInstancesAndCopiesTheirMutableData(string declaredType)
    {
        var source = new ExtendedSettings { Name = "original", Attempts = 3, Labels = ["original"] };
        object copy = declaredType switch
        {
            "base" => source.CloneObject<BaseSettings>(),
            "interface" => source.CloneObject<ISettings>(),
            "object" => source.CloneObject<object>(),
            "list" => new List<BaseSettings> { source }.CloneObject()[0],
            _ => new Dictionary<string, BaseSettings> { ["item"] = source }.DeepClone()["item"]
        };

        var restored = Assert.IsType<ExtendedSettings>(copy);
        Assert.Equal(3, restored.Attempts);
        Assert.Equal("original", restored.Name);
        Assert.Equal(["original"], restored.Labels);
        Assert.NotSame(source, restored);
        restored.Labels.Add("copy only");
        Assert.Equal(["original"], source.Labels);
    }

    [Fact]
    public void Cloning_SupportsRuntimeTypesWithJsonConstructorsWithoutADefaultConstructor()
    {
        ISettings source = new ConstructorSettings("original", 3);

        var copy = Assert.IsType<ConstructorSettings>(source.CloneObject());

        Assert.Equal("original", copy.Name);
        Assert.Equal(3, copy.Attempts);
        Assert.NotSame(source, copy);
    }

    [Fact]
    public void ObjectConverter_WritesRuntimeValuesIncludingNestedValuesAndHonorsJsonAttributes()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonAliasConverter<object>() }
        };
        object value = new Dictionary<string, object?>
        {
            ["settings"] = new ExtendedSettings { Name = "example", Attempts = 3 },
            ["values"] = new object?[] { "text", 7, false, null },
            ["json"] = JsonSerializer.Deserialize<JsonElement>("""{"nested":[1,true]}"""),
            ["empty"] = new object()
        };

        var actual = JsonNode.Parse(JsonSerializer.Serialize(value, options))!;

        Assert.Equal(3, actual["settings"]!["attempts"]!.GetValue<int>());
        Assert.Equal("example", actual["settings"]!["name"]!.GetValue<string>());
        Assert.Null(actual["settings"]!["secret"]);
        Assert.Equal("text", actual["values"]![0]!.GetValue<string>());
        Assert.Equal(7, actual["values"]![1]!.GetValue<int>());
        Assert.False(actual["values"]![2]!.GetValue<bool>());
        Assert.Null(actual["values"]![3]);
        Assert.True(actual["json"]!["nested"]![1]!.GetValue<bool>());
        Assert.Empty(Assert.IsType<JsonObject>(actual["empty"]));
    }

    [Fact]
    public void AliasConverter_PreservesTypedAliasesWithObjectValuedProperties()
    {
        var options = new JsonSerializerOptions
        {
            Converters = { new JsonAliasConverter<AliasedSettings>(), new JsonAliasConverter<object>() }
        };
        var value = new AliasedSettings { Name = "example", Value = new ExtendedSettings { Attempts = 3 } };

        var actual = JsonNode.Parse(JsonSerializer.Serialize(value, options))!;

        Assert.Equal("example", actual["wire_name"]!.GetValue<string>());
        Assert.Equal(3, actual["Value"]!["Attempts"]!.GetValue<int>());
    }

    [Fact]
    public void Serialization_PreservesNullInputs()
    {
        Assert.Equal("null", SerializationHelper.Serialize<object?>(null));
        Assert.Null(SerializationHelper.DeserializeFromYaml<object>(SerializationHelper.SerializeToYaml<object?>(null)));
    }

    public interface ISettings
    {
        string Name { get; }
    }

    public class BaseSettings : ISettings
    {
        public string Name { get; set; } = "";
    }

    public sealed class ExtendedSettings : BaseSettings
    {
        public int Attempts { get; set; }
        public List<string> Labels { get; set; } = [];
        public List<string>? Empty { get; set; } = [];
        [JsonIgnore]
        public string Secret { get; set; } = "not exported";
    }

    public sealed class ConstructorSettings(string name, int attempts) : ISettings
    {
        public string Name { get; } = name;
        public int Attempts { get; } = attempts;
    }

    public sealed class AliasedSettings
    {
        [JsonAlias("wire_name")]
        public string Name { get; set; } = "";
        public object? Value { get; set; }
    }
}
