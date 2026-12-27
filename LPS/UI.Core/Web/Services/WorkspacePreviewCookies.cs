using System.Net;
using Microsoft.Extensions.Caching.Memory;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspacePreviewCookies
{
    CookieContainer GetOrCreate(Guid session);
}

internal sealed class WorkspacePreviewCookies : IWorkspacePreviewCookies, IDisposable
{
    private const int SessionLimit = 64;
    private readonly MemoryCache _sessions = new(new MemoryCacheOptions { SizeLimit = SessionLimit });
    private readonly object _gate = new();

    public CookieContainer GetOrCreate(Guid session)
    {
        if (session == Guid.Empty)
            throw new ArgumentException("A preview cookie session must be a non-empty GUID.");

        lock (_gate)
        {
            if (_sessions.TryGetValue<CookieContainer>(session, out var jar) && jar != null)
                return jar;
            if (_sessions.Count >= SessionLimit)
                _sessions.Compact(1.0 / SessionLimit);
            return _sessions.Set(session, new CookieContainer(capacity: 64, perDomainCapacity: 20, maxCookieSize: 4096),
                new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
        }
    }

    public void Dispose() => _sessions.Dispose();
}
