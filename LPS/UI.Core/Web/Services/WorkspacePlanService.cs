using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.LPSValidators;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspacePlanService : IWorkspacePlanService, IDisposable
{
    private readonly string _directory;
    private readonly IWorkspaceMetadataStore _metadata;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public WorkspacePlanService(WorkspaceOptions options, IWorkspaceMetadataStore metadata)
    {
        _metadata = metadata;
        _directory = Path.Combine(Path.GetFullPath(options.DataDirectory), "plans");
        Directory.CreateDirectory(_directory);
    }

    public Task<WorkspacePage<WorkspacePlanSummary>> ListAsync(CancellationToken token, int limit = 20,
        string? cursor = null, string? search = null, Guid? collectionId = null, bool unfiled = false)
        => _metadata.ListPlansAsync(limit, cursor, search, collectionId, unfiled, token);

    public Task<WorkspacePlanPreviews> PreviewAsync(IReadOnlyList<Guid> collectionIds, string? search, CancellationToken token)
        => _metadata.PreviewPlansAsync(collectionIds, search, token);

    public async Task<WorkspacePlan> GetAsync(Guid id, CancellationToken token)
        => (await ReadAsync(id, token)) with { CollectionId = await _metadata.GetPlanCollectionAsync(id, token) };

    private async Task<WorkspacePlan> ReadAsync(Guid id, CancellationToken token)
    {
        var path = Path.Combine(_directory, $"{id}.json");
        if (!File.Exists(path))
            throw new KeyNotFoundException("Plan not found.");
        return JsonSerializer.Deserialize<WorkspacePlan>(await File.ReadAllTextAsync(path, token), JsonOptions)
            ?? throw new InvalidDataException("The saved plan is empty.");
    }

    public async Task<WorkspacePlan> SaveAsync(Guid? id, PlanDto plan, CancellationToken token,
        IReadOnlyList<WorkspaceDisabledHeaders>? disabledHeaders = null)
    {
        if (plan.Rounds == null || plan.Iterations == null || plan.Variables == null || plan.Environments == null
            || plan.Rounds.Any(round => round == null || round.Iterations == null || round.ReferencedIterations == null
                || round.Iterations.Any(iteration => iteration == null || (iteration.HttpRequests == null && iteration.HttpRequest == null)))
            || plan.Iterations.Any(iteration => iteration == null || (iteration.HttpRequests == null && iteration.HttpRequest == null))
            || plan.Variables.Any(variable => variable == null) || plan.Environments.Any(environment => environment == null))
            throw new ValidationException(new[] { new ValidationFailure("Plan", "Plan collections cannot be null and every iteration requires an HTTP request.") });
        var validation = new PlanValidator(plan).Validate();
        foreach (var round in plan.Rounds)
            foreach (var iteration in round.Iterations.Concat(plan.Iterations.Where(item => round.ReferencedIterations.Contains(item.Name))))
                if (iteration.HttpRequests != null &&
                    string.IsNullOrWhiteSpace(BuildServices.LPSIteration.IterationRequests.GetBaseUrl(iteration, round.BaseUrl)) &&
                    iteration.HttpRequests.Any(request => request?.URL?.StartsWith("/", StringComparison.Ordinal) == true))
                    validation.Errors.Add(new ValidationFailure("BaseUrl", $"Iteration '{iteration.Name}' requires an iteration or round base URL for relative pages."));
        if (!plan.Rounds.Any(round => round.Iterations.Count > 0 || round.ReferencedIterations.Count > 0) && plan.Iterations.Count == 0)
            validation.Errors.Add(new ValidationFailure("Rounds", "Add at least one request to the plan."));
        if (!validation.IsValid)
            throw new ValidationException(validation.Errors);
        ValidateDisabledHeaders(plan, disabledHeaders);
        await _gate.WaitAsync(token);
        try
        {
            if (id.HasValue) await GetAsync(id.Value, token);
            var saved = new WorkspacePlan(id ?? Guid.NewGuid(), DateTimeOffset.UtcNow, plan,
                DisabledHeaders: disabledHeaders is { Count: > 0 } ? disabledHeaders : null);
            var path = Path.Combine(_directory, $"{saved.Id}.json");
            await _metadata.GetPlanCollectionAsync(saved.Id, token);
            await WorkspaceJsonFile.WriteAsync(path, saved, JsonOptions, token);
            await _metadata.SavePlanAsync(saved, token);
            return saved with { CollectionId = await _metadata.GetPlanCollectionAsync(saved.Id, token) };
        }
        finally { _gate.Release(); }
    }

    private static void ValidateDisabledHeaders(PlanDto plan, IReadOnlyList<WorkspaceDisabledHeaders>? groups)
    {
        if (groups == null) return;
        var requests = new HashSet<(int?, int, int?)>();
        foreach (var group in groups)
        {
            if (group?.Headers == null || !requests.Add((group.RoundIndex, group.IterationIndex, group.RequestIndex)))
                throw new ArgumentException("Disabled headers must belong to one request each.");
            var iterations = group.RoundIndex is int round ? plan.Rounds.ElementAtOrDefault(round)?.Iterations : plan.Iterations;
            var iteration = iterations?.ElementAtOrDefault(group.IterationIndex);
            var request = group.RequestIndex is int page
                ? iteration?.HttpRequests?.ElementAtOrDefault(page)
                : iteration?.HttpRequests == null ? iteration?.HttpRequest : null;
            if (request == null)
                throw new ArgumentException("Disabled headers refer to a request that is not in the plan.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request.HttpHeaders != null) names.UnionWith(request.HttpHeaders.Keys);
            foreach (var (name, value) in group.Headers)
                if (string.IsNullOrWhiteSpace(name) || value == null || !names.Add(name))
                    throw new ArgumentException("Disabled headers need names and values and cannot duplicate another header in the same request.");
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await GetAsync(id, token);
            File.Delete(Path.Combine(_directory, $"{id}.json"));
            await _metadata.DeletePlanAsync(id, token);
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}