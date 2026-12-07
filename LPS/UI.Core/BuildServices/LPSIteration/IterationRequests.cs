using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.UI.Common.DTOs;

namespace LPS.UI.Core.BuildServices.LPSIteration;

internal static class IterationRequests
{
    public static string? GetBaseUrl(HttpIterationDto iteration, string? roundBaseUrl) =>
        string.IsNullOrWhiteSpace(iteration.BaseUrl) ? roundBaseUrl : iteration.BaseUrl;

    public static IReadOnlyList<HttpRequestDto> Resolve(HttpIterationDto iteration, string? roundBaseUrl)
    {
        var result = new List<HttpRequestDto>();
        foreach (var request in iteration.Requests)
        {
            if (request == null)
                throw new ArgumentException($"Iteration '{iteration.Name}' contains an empty request.");
            request.DeepCopy(out var copy);
            if (iteration.HttpRequests != null)
                copy.URL = new RequestSequenceUrl(GetBaseUrl(iteration, roundBaseUrl), copy.URL).Url;
            else if (!string.IsNullOrWhiteSpace(roundBaseUrl) && copy.URL != null &&
                !copy.URL.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !copy.URL.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (roundBaseUrl.StartsWith("$") && copy.URL.StartsWith("$"))
                    throw new InvalidOperationException("Runtime binding of both the single-page base URL and local URL is not supported.");
                copy.URL = $"{roundBaseUrl}{copy.URL}";
            }
            result.Add(copy);
        }
        if (result.Count == 0)
            throw new ArgumentException($"Iteration '{iteration.Name}' requires an HTTP request.");
        return result;
    }
}
