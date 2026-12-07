#nullable enable
using System;
using LPS.Domain.Domain.Common.Interfaces;

namespace LPS.Domain.LPSRequest.LPSHttpRequest
{
    public sealed class RequestSequenceUrl : IValueObject
    {
        public RequestSequenceUrl(string? baseUrl, string path)
        {
            if (!string.IsNullOrWhiteSpace(baseUrl) && !baseUrl.StartsWith("$", StringComparison.Ordinal) &&
                (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                 !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)))
                throw new ArgumentException("The base URL must be HTTP(S), without credentials, a query, or a fragment.", nameof(baseUrl));
            if (!IsValidRequestUrl(path))
                throw new ArgumentException("A page must use an absolute HTTP(S) URL, a path beginning with '/', or a binding.", nameof(path));
            if (string.IsNullOrWhiteSpace(baseUrl) && path.StartsWith("/", StringComparison.Ordinal))
                throw new ArgumentException("A relative page path requires an iteration or round base URL.", nameof(baseUrl));
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.TrimEnd('/');
            Path = path;
        }

        public static bool IsAbsolute(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        public static bool IsValidRequestUrl(string? url) =>
            !string.IsNullOrWhiteSpace(url) && !url.StartsWith("//", StringComparison.Ordinal) && !url.Contains('\\') &&
            (url.StartsWith("/", StringComparison.Ordinal) || url.StartsWith("$", StringComparison.Ordinal) || IsAbsolute(url));

        public string? BaseUrl { get; }
        public string Path { get; }
        public string Url => IsAbsolute(Path) || BaseUrl == null || Path.StartsWith("$", StringComparison.Ordinal)
            ? Path
            : BaseUrl + Path;
    }
}
