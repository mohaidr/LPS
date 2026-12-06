namespace LPS.UI.Core.Web.Models;

/// <summary>A property's YAML default and the types of any nested DTO values.</summary>
public sealed record WorkspacePropertyDefaults(object? DefaultValue, IReadOnlyList<object?> OmittedValues, string? ObjectType, string? ItemType);

/// <summary>Existing YAML export omission rules, keyed by Workspace JSON property names.</summary>
public sealed record WorkspacePlanDefaults(
    string Format,
    bool OmitDefaultValues,
    bool OmitEmptyValues,
    IReadOnlyDictionary<string, string> Roots,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkspacePropertyDefaults>> Types);
