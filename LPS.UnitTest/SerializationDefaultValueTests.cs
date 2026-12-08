using System.Collections.Generic;
using System.Linq;
using LPS.Infrastructure.Common;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Services;
using System.Threading;
using System.Text.Json;
using Xunit;
using System.ComponentModel;
using YamlDotNet.Serialization;

namespace LPS.UnitTest
{
    public class SerializationDefaultValueTests
    {
        [Theory]
        [InlineData("true")]
        [InlineData("false")]
        [InlineData("$FreshCapture")]
        public void CaptureFreshness_RoundTripsThroughJsonYamlAndDeepCopies(string value)
        {
            var request = new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET", CaptureEveryResponse = value };
            request.DeepCopy(out var copy);
            Assert.Equal(value, copy.CaptureEveryResponse);
            var yaml = SerializationHelper.SerializeToYaml(request);
            Assert.Equal(value != "true", yaml.Contains("captureEveryResponse:"));
            Assert.Equal(value, SerializationHelper.DeserializeFromYaml<HttpRequestDto>(yaml).CaptureEveryResponse);
            Assert.Equal(value, SerializationHelper.Deserialize<HttpRequestDto>(SerializationHelper.Serialize(request)).CaptureEveryResponse);
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            Assert.Equal("true", defaults.Types[defaults.Roots["request"]]["captureEveryResponse"].DefaultValue);
            Assert.Equal(value, request.CaptureEveryResponse);
        }

        public sealed class PropertyPolicyDto
        {
            [DefaultValue("false")]
            [YamlMember(Alias = "WIRE_VALUE", ApplyNamingConventions = false, DefaultValuesHandling = DefaultValuesHandling.Preserve)]
            public string Preserved { get; set; } = "false";

            [DefaultValue("false")]
            [YamlIgnore]
            public string Ignored { get; set; } = "false";
        }

        [Theory]
        [InlineData("false")]
        [InlineData("")]
        [InlineData(null)]
        public void WorkspaceDefaults_UseActualPerPropertyYamlRulesAndRestoreTheSource(string? value)
        {
            var dto = new PropertyPolicyDto { Preserved = value!, Ignored = value! };
            var preserved = SerializationHelper.GetOmittedYamlPropertyValues(typeof(PropertyPolicyDto).GetProperty(nameof(PropertyPolicyDto.Preserved))!, dto);
            var ignored = SerializationHelper.GetOmittedYamlPropertyValues(typeof(PropertyPolicyDto).GetProperty(nameof(PropertyPolicyDto.Ignored))!, dto);
            Assert.DoesNotContain(value, preserved);
            Assert.Contains(value, ignored);
            Assert.Contains("WIRE_VALUE:", SerializationHelper.SerializeToYaml(dto));
            Assert.Equal(value, dto.Preserved);
            Assert.Equal(value, dto.Ignored);
        }

        private static PlanDto BuildPlan(string? httpVersion = null, string? supportH2C = null, string? runClientsSequentially = null)
        {
            var request = new HttpRequestDto
            {
                URL = "https://example.com",
                HttpMethod = "GET"
            };

            if (httpVersion != null) request.HttpVersion = httpVersion;
            if (supportH2C != null) request.SupportH2C = supportH2C;

            return new PlanDto
            {
                Name = "T",
                Rounds = new List<RoundDto>
                {
                    new RoundDto
                    {
                        Name = "R",
                        RunClientsSequentially = runClientsSequentially,
                        Iterations = new List<HttpIterationDto>
                        {
                            new HttpIterationDto { Name = "I", HttpRequest = request }
                        }
                    }
                }
            };
        }

        [Fact]
        public void SerializeToYaml_OmitsDefaultValuedProperties()
        {
            // HttpVersion defaults to "2.0" and SupportH2C to "false" via the DTO constructor.
            var yaml = SerializationHelper.SerializeToYaml(BuildPlan());

            Assert.DoesNotContain("httpVersion", yaml);
            Assert.DoesNotContain("supportH2C", yaml);
            Assert.DoesNotContain("runClientsSequentially", yaml);
            Assert.Contains("example.com", yaml);
        }

        [Fact]
        public void SerializeToYaml_KeepsNonDefaultValues()
        {
            var yaml = SerializationHelper.SerializeToYaml(BuildPlan(httpVersion: "1.1", supportH2C: "true"));

            Assert.Contains("1.1", yaml);
            Assert.Contains("supportH2C", yaml);
        }

        [Theory]
        [InlineData("false")]
        [InlineData("true")]
        [InlineData("$UseH2C")]
        [InlineData("")]
        [InlineData(null)]
        public void WorkspaceDefaults_AgreeWithYamlExportWithoutChangingTheRequest(string? value)
        {
            var plan = BuildPlan();
            var request = plan.Rounds[0].Iterations[0].HttpRequest;
            request.SupportH2C = value!;
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            var properties = defaults.Types[defaults.Roots["request"]];
            var omitted = properties["supportH2C"].OmittedValues.Contains(value);
            var yaml = SerializationHelper.SerializeToYaml(plan);
            Assert.Equal(!omitted, yaml.Contains("supportH2C:"));
            Assert.Equal(value, request.SupportH2C);
            Assert.Equal("2.0", properties["httpVersion"].DefaultValue);
            Assert.DoesNotContain("version:", yaml);
        }

        [Fact]
        public void WorkspaceDefaults_DescribeNestedWorkspaceJsonFieldsNotExportAliasesOrConstructorDefaults()
        {
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            var root = defaults.Types[defaults.Roots["plan"]];
            var round = defaults.Types[root["rounds"].ItemType!];
            var iteration = defaults.Types[round["iterations"].ItemType!];
            var request = defaults.Types[iteration["httpRequest"].ObjectType!];
            Assert.Contains("httpVersion", request.Keys);
            Assert.DoesNotContain("version", request.Keys);
            var capture = defaults.Types[request["capture"].ObjectType!];
            Assert.Null(capture["makeGlobal"].DefaultValue);
            var json = JsonSerializer.Serialize(defaults, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Contains("\"defaultValue\":\"false\"", json);
            Assert.Contains("\"omitDefaultValues\":true", json);
        }

        [Theory]
        [InlineData("2.0")]
        [InlineData("1.1")]
        [InlineData("$Version")]
        [InlineData("")]
        [InlineData(null)]
        public void WorkspaceDefaults_AgreeWithYamlVersionAlias(string? version)
        {
            var request = new HttpRequestDto { HttpVersion = version! };
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            var property = defaults.Types[defaults.Roots["request"]]["httpVersion"];
            Assert.Equal(!property.OmittedValues.Contains(version), SerializationHelper.SerializeToYaml(request).Contains("version:"));
            Assert.Equal(version, request.HttpVersion);
        }

        [Theory]
        [InlineData("false")]
        [InlineData("true")]
        [InlineData("")]
        [InlineData(null)]
        public void WorkspaceDefaults_DoNotConfuseConstructorValuesWithDeclaredDefaults(string? value)
        {
            var capture = new CaptureHandlerDto { MakeGlobal = value! };
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            var property = defaults.Types[defaults.Roots["capture"]]["makeGlobal"];
            Assert.Equal(!property.OmittedValues.Contains(value), SerializationHelper.SerializeToYaml(capture).Contains("makeGlobal:"));
            Assert.Equal(value, capture.MakeGlobal);
        }

        [Fact]
        public void WorkspaceDefaults_FollowCleanupOfNullableEnumZero()
        {
            var payload = new PayloadDto { Type = (LPS.Domain.LPSSession.Payload.PayloadType)0 };
            var defaults = new WorkspacePlanDefaultsService().Get(CancellationToken.None);
            var property = defaults.Types[defaults.Roots["payload"]]["type"];
            Assert.Contains(payload.Type, property.OmittedValues);
            Assert.DoesNotContain("type:", SerializationHelper.SerializeToYaml(payload));
            Assert.Equal(0, (int)payload.Type);
        }

        [Fact]
        public void RunClientsSequentially_RoundTripsInYaml()
        {
            var yaml = SerializationHelper.SerializeToYaml(BuildPlan(runClientsSequentially: "true"));
            var plan = SerializationHelper.DeserializeFromYaml<PlanDto>(yaml);

            Assert.Contains("runClientsSequentially: true", yaml);
            Assert.Equal("true", plan.Rounds[0].RunClientsSequentially);
        }
    }
}
