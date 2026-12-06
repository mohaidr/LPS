using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LPS.Infrastructure.Common;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspacePlanDefaultsService : IWorkspacePlanDefaultsService
{
    private readonly WorkspacePlanDefaults _defaults;

    public WorkspacePlanDefaultsService()
    {
        var roots = new Dictionary<string, Type>
        {
            ["plan"] = typeof(PlanDto),
            ["round"] = typeof(RoundDto),
            ["iteration"] = typeof(HttpIterationDto),
            ["request"] = typeof(HttpRequestDto),
            ["payload"] = typeof(PayloadDto),
            ["retry"] = typeof(HttpRequestDto.RetryDto),
            ["capture"] = typeof(CaptureHandlerDto)
        };
        var types = new Dictionary<string, IReadOnlyDictionary<string, WorkspacePropertyDefaults>>();
        foreach (var type in roots.Values) AddType(type);
        _defaults = new("yaml", SerializationHelper.OmitsYamlDefaults, SerializationHelper.OmitsEmptyYamlValues,
            roots.ToDictionary(pair => pair.Key, pair => pair.Value.FullName!), types);

        void AddType(Type type)
        {
            if (types.ContainsKey(type.FullName!)) return;
            var instance = Activator.CreateInstance(type)!;
            var properties = new Dictionary<string, WorkspacePropertyDefaults>();
            types.Add(type.FullName!, properties);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length != 0 ||
                    property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.Always)
                    continue;
                var objectType = IsDto(property.PropertyType) ? property.PropertyType : null;
                var elementType = property.PropertyType.GetInterfaces().Append(property.PropertyType)
                    .FirstOrDefault(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    ?.GetGenericArguments()[0];
                var itemType = elementType != null && IsDto(elementType) ? elementType : null;
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                properties.Add(name, new(SerializationHelper.GetYamlPropertyDefault(property),
                    SerializationHelper.GetOmittedYamlPropertyValues(property, instance), objectType?.FullName, itemType?.FullName));
                if (objectType != null) AddType(objectType);
                if (itemType != null) AddType(itemType);
            }
        }
    }

    private static bool IsDto(Type type) => type.IsClass && type.Assembly == typeof(PlanDto).Assembly;

    public WorkspacePlanDefaults Get(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _defaults;
    }
}
