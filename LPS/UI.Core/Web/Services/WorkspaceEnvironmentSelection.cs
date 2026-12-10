using FluentValidation;
using FluentValidation.Results;
using LPS.UI.Common.DTOs;

namespace LPS.UI.Core.Web.Services;

internal static class WorkspaceEnvironmentSelection
{
    internal static EnvironmentDto? Select(PlanDto plan, string? name)
    {
        if (name == null) return null;
        var matches = plan.Environments.Where(environment =>
            string.Equals(environment.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (string.IsNullOrWhiteSpace(name) || matches.Length != 1)
            throw new ValidationException([new ValidationFailure("EnvironmentName",
                "Choose an existing, uniquely named environment, or use Globals only.")]);
        return matches[0];
    }
}
