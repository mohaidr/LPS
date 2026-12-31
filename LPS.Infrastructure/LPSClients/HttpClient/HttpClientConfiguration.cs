using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
// If your enum lives elsewhere, adjust this using accordingly:
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.Common.Interfaces;

namespace LPS.Infrastructure.LPSClients
{
    public class HttpClientConfiguration : ILPSHttpClientConfiguration<HttpRequest>
    {
        private HttpClientConfiguration()
        {
            PooledConnectionLifetime = TimeSpan.FromSeconds(1500);
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(300);
            MaxConnectionsPerServer = 1000;
            Timeout = TimeSpan.FromSeconds(240);
            // NEW defaults
            HeaderMode = HeaderValidationMode.RawPassthrough; // Strict | Lenient| RawPassthrough  (default) 
            AllowHostOverride = false;                  // keep Host managed by HttpClient unless explicitly allowed
            ServerTimeHeader = null;                    // no server time header tracking by default
            ServerTimeFormat = ServerTimeFormat.Auto;   // auto-detect format when enabled
        }

        /// <summary>
        /// NEW: ctor with header policy.
        /// </summary>
        public HttpClientConfiguration(
            TimeSpan pooledConnectionLifetime,
            TimeSpan pooledConnectionIdleTimeout,
            int maxConnectionsPerServer,
            TimeSpan timeout,
            HeaderValidationMode headerMode,
            bool allowHostOverride = false,
            string? serverTimeHeader = null,
            ServerTimeFormat serverTimeFormat = ServerTimeFormat.Auto,
            bool logRequestBody = false,
            bool allowInvalidServerCertificates = false,
            bool enableMultipleHttp2Connections = true,
            bool allowAutoRedirect = true,
            bool useCookies = true,
            bool enableAutomaticDecompression = true)
        {
            PooledConnectionLifetime = pooledConnectionLifetime;
            PooledConnectionIdleTimeout = pooledConnectionIdleTimeout;
            MaxConnectionsPerServer = maxConnectionsPerServer;
            Timeout = timeout;
            EnableMultipleHttp2Connections = enableMultipleHttp2Connections;
            AllowAutoRedirect = allowAutoRedirect;
            UseCookies = useCookies;
            EnableAutomaticDecompression = enableAutomaticDecompression;
            HeaderMode = headerMode;
            AllowHostOverride = allowHostOverride;
            AllowInvalidServerCertificates = allowInvalidServerCertificates;
            ServerTimeHeader = serverTimeHeader;
            ServerTimeFormat = serverTimeFormat;
            LogRequestBody = logRequestBody;
        }

        public static HttpClientConfiguration GetDefaultInstance()
        {
            return new HttpClientConfiguration();
        }

        public TimeSpan PooledConnectionLifetime { get; }
        public TimeSpan PooledConnectionIdleTimeout { get; }
        public int MaxConnectionsPerServer { get; }
        public TimeSpan Timeout { get; }
        public bool EnableMultipleHttp2Connections { get; } = true;
        public bool AllowAutoRedirect { get; } = true;
        public bool UseCookies { get; } = true;
        public bool EnableAutomaticDecompression { get; } = true;

        /// <summary>
        /// NEW: Controls how request/content headers are validated/applied by the header service.
        /// </summary>
        public HeaderValidationMode HeaderMode { get; }

        /// <summary>
        /// NEW: When true (and if HeaderMode != Strict), allows overriding the Host header.
        /// Keep false unless you explicitly test virtual host/authority scenarios.
        /// </summary>
        public bool AllowHostOverride { get; }
        public bool AllowInvalidServerCertificates { get; }

        /// <summary>
        /// The response header name to read server processing time from.
        /// Examples: "Server-Timing", "X-Response-Time", "X-Runtime"
        /// </summary>
        public string? ServerTimeHeader { get; }

        /// <summary>
        /// Format of the server time header value.
        /// </summary>
        public ServerTimeFormat ServerTimeFormat { get; }
        public bool LogRequestBody { get; }
    }
}
