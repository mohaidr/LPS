using System.Text.Json;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceCollectionService : IWorkspaceCollectionService, IDisposable
{
    private readonly string _path;
    private readonly IWorkspacePlanService _plans;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public WorkspaceCollectionService(WorkspaceOptions options, IWorkspacePlanService plans)
    {
        var directory = Path.GetFullPath(options.DataDirectory);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "collections.json");
        _plans = plans;
    }

    public async Task<IReadOnlyList<WorkspaceCollection>> ListAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await ReadAsync(token); }
        finally { _gate.Release(); }
    }

    public async Task<WorkspaceCollection> GetAsync(Guid id, CancellationToken token)
        => (await ListAsync(token)).FirstOrDefault(item => item.Id == id)
            ?? throw new KeyNotFoundException("Collection not found.");

    public async Task<WorkspaceCollection> SaveAsync(Guid? id, string name, CancellationToken token)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 60)
            throw new ArgumentException("Enter a collection name between 1 and 60 characters.");
        await _gate.WaitAsync(token);
        try
        {
            var collections = await ReadAsync(token);
            var existing = id.HasValue ? collections.FirstOrDefault(item => item.Id == id)
                ?? throw new KeyNotFoundException("Collection not found.") : null;
            if (collections.Any(item => item.Id != id && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A collection with this name already exists.");
            var saved = new WorkspaceCollection(id ?? Guid.NewGuid(), name, existing?.PlanIds ?? Array.Empty<Guid>());
            if (existing == null) collections.Add(saved);
            else collections[collections.IndexOf(existing)] = saved;
            await WorkspaceJsonFile.WriteAsync(_path, collections, JsonOptions, token);
            return saved;
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var collections = await ReadAsync(token);
            if (collections.RemoveAll(item => item.Id == id) == 0)
                throw new KeyNotFoundException("Collection not found.");
            await WorkspaceJsonFile.WriteAsync(_path, collections, JsonOptions, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<WorkspaceCollection>> MovePlanAsync(Guid planId, Guid? collectionId, CancellationToken token)
    {
        await _plans.GetAsync(planId, token);
        await _gate.WaitAsync(token);
        try
        {
            var collections = await ReadAsync(token);
            if (collectionId.HasValue && !collections.Any(item => item.Id == collectionId.Value))
                throw new KeyNotFoundException("Collection not found.");
            collections = collections.Select(item => item with
            {
                PlanIds = item.PlanIds.Where(id => id != planId)
                    .Concat(item.Id == collectionId ? new[] { planId } : Array.Empty<Guid>()).ToArray()
            }).ToList();
            await WorkspaceJsonFile.WriteAsync(_path, collections, JsonOptions, token);
            return collections;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<WorkspaceCollection>> ReadAsync(CancellationToken token)
        => !File.Exists(_path) ? new() : JsonSerializer.Deserialize<List<WorkspaceCollection>>(
            await File.ReadAllTextAsync(_path, token), JsonOptions)
            ?? throw new InvalidDataException("The saved collections are empty.");

    public void Dispose() => _gate.Dispose();
}
