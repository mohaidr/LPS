using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Logger;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.Watchdog;
using LPS.UI.Common.Options;
using LPS.UI.Core.LPSValidators;
using LPS.UI.Core.Build.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Spectre.Console;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using LPS.Infrastructure.Nodes;
using FluentValidation;
using LPS.Infrastructure.Common;
using LPS.Infrastructure.GRPCClients.Factory;
using System.Text.Json.Serialization;

namespace LPS.UI.Common.Extensions
{


    public static class HostingExtensions
    {
        private const string DefaultLogEventId = "0000-0000-0000-0000";
        private const string FileLoggerConfigSection = "LPSAppSettings:FileLogger";
        private const string HttpClientConfigSection = "LPSAppSettings:HttpClient";
        private const string WatchdogConfigSection = "LPSAppSettings:Watchdog";
        private const string ClusterConfigSection = "LPSAppSettings:Cluster";

        public static IHostBuilder UseFileLogger(this IHostBuilder hostBuilder, FileLoggerOptions? lpsFileOptions = null)
        {
            var unused = hostBuilder.ConfigureServices((hostContext, services) =>
            {
                lpsFileOptions ??= hostContext.Configuration.GetSection(FileLoggerConfigSection).Get<FileLoggerOptions>();

                services.AddSingleton<ILogger>(serviceProvider =>
                {
                    FileLogger fileLogger;
                    var (validOptions, isValid) = ValidateOptions(
                        lpsFileOptions,
                        hostContext,
                        new FileLoggerValidator(),
                        FileLoggerConfigSection);

                    if (!isValid)
                    {
                        fileLogger = CreateDefaultFileLogger(serviceProvider);
                        LogConfigurationIssue(fileLogger, "Logger", FileLoggerConfigSection, validOptions == null);
                    }
                    else
                    {
                        var loggingConfig = validOptions != null
                            ? MapToLoggingConfiguration(validOptions)
                            : new LoggingConfiguration();
                        fileLogger = new FileLogger(
                            loggingConfig,
                            serviceProvider.GetRequiredService<IConsoleLogger>(),
                            serviceProvider.GetRequiredService<ILogFormatter>(),
                            serviceProvider.GetRequiredService<IRuntimeOperationIdProvider>());
                    }

                    LogAppliedConfiguration(fileLogger, !isValid || validOptions == null, "Logger Options", fileLogger);
                    return fileLogger;
                });
            });

            return hostBuilder;
        }

        public static IHostBuilder UseHttpClient(this IHostBuilder hostBuilder, HttpClientOptions? lpsHttpClientOptions = null)
        {
            hostBuilder.ConfigureServices((hostContext, services) =>
            {
                lpsHttpClientOptions ??= hostContext.Configuration.GetSection(HttpClientConfigSection).Get<HttpClientOptions>();

                services.AddSingleton<IClientConfiguration<HttpRequest>>(serviceProvider =>
                    ResolveHttpClientConfiguration(lpsHttpClientOptions, serviceProvider.GetRequiredService<ILogger>()));
            });

            return hostBuilder;
        }

        internal static HttpClientConfiguration ResolveHttpClientConfiguration(HttpClientOptions? options, ILogger logger)
        {
            if (options == null)
            {
                return UseDefaults($"{HttpClientConfigSection} section is missing.");
            }
            var validation = new HttpClientValidator().Validate(options);
            if (!validation.IsValid)
                return UseDefaults($"{HttpClientConfigSection} settings are invalid: {validation}");

            var config = MapToHttpClientConfiguration(options);
            if (config.AllowInvalidServerCertificates)
                logger.Log(DefaultLogEventId,
                    "HTTP client server certificate validation is disabled by LPSAppSettings:HttpClient:AllowInvalidServerCertificates. Use only in isolated test environments.",
                    LPSLoggingLevel.Warning);
            return config;

            HttpClientConfiguration UseDefaults(string reason)
            {
                logger.Log(DefaultLogEventId, $"{reason} Default HTTP client settings will be applied.", LPSLoggingLevel.Warning);
                var defaults = HttpClientConfiguration.GetDefaultInstance();
                LogAppliedConfiguration(defaults, true, "LPS Http Client", logger);
                return defaults;
            }
        }

        public static IHostBuilder UseWatchdog(this IHostBuilder hostBuilder, WatchdogOptions? watchdogOptions = null)
        {
            hostBuilder.ConfigureServices((hostContext, services) =>
            {
                watchdogOptions ??= hostContext.Configuration.GetSection(WatchdogConfigSection).Get<WatchdogOptions>();

                services.AddSingleton<IWatchdog>(serviceProvider =>
                {
                    var (validOptions, isValid) = ValidateOptions(
                        watchdogOptions,
                        hostContext,
                        new WatchdogValidator(),
                        WatchdogConfigSection);

                    var fileLogger = serviceProvider.GetRequiredService<ILogger>();
                    var grpcClientFactory = serviceProvider.GetRequiredService<ICustomGrpcClientFactory>();
                    var clusterConfiguration = serviceProvider.GetRequiredService<IClusterConfiguration>();
                    var operationIdProvider = serviceProvider.GetRequiredService<IRuntimeOperationIdProvider>();

                    // Construct exactly one Watchdog: its constructor starts a background sampler, so an
                    // eagerly-created default would leak a second sampler that keeps logging/throttling.
                    Watchdog watchdog;
                    if (isValid && validOptions != null)
                    {
                        watchdog = MapToWatchdog(validOptions, fileLogger, operationIdProvider, grpcClientFactory, clusterConfiguration, serviceProvider.GetRequiredService<ICoolingTracker>());
                    }
                    else
                    {
                        LogConfigurationIssue(fileLogger, "Watchdog", WatchdogConfigSection, validOptions == null);
                        watchdog = Watchdog.GetDefaultInstance(fileLogger, operationIdProvider, grpcClientFactory, clusterConfiguration, serviceProvider.GetRequiredService<ICoolingTracker>());
                    }

                    LogAppliedConfiguration(watchdog, !isValid || validOptions == null, "Watchdog Configuration", fileLogger);
                    return watchdog;
                });
            });

            return hostBuilder;
        }

        public static IHostBuilder UseClusterConfiguration(this IHostBuilder hostBuilder, ClusterConfigurationOptions? lpsClusterOptions = null)
        {
            hostBuilder.ConfigureServices((hostContext, services) =>
            {
                lpsClusterOptions ??= hostContext.Configuration.GetSection(ClusterConfigSection).Get<ClusterConfigurationOptions>();

                services.AddSingleton<IClusterConfiguration>(serviceProvider =>
                {
                    if (LPS.Infrastructure.Distributed.ClusterRunSettings.Current is { } run)
                        return new ClusterConfiguration(run.MasterAddress, new Uri(run.MasterAddress).Port, false, run.ExpectedWorkers);
                    var (validOptions, isValid) = ValidateOptions(
                        lpsClusterOptions,
                        hostContext,
                        new ClusteredConfigurationValidator(),
                        ClusterConfigSection);

                    var logger = serviceProvider.GetRequiredService<ILogger>();

                    // Invalid/missing cluster options -> assume a single-node test (default).
                    ClusterConfiguration instance;
                    if (isValid && validOptions != null)
                    {
                        instance = MapToClusterConfiguration(validOptions);
                    }
                    else
                    {
                        LogConfigurationIssue(logger, "Cluster", ClusterConfigSection, validOptions == null);
                        instance = ClusterConfiguration.GetDefaultInstance(INode.NodeIP, GlobalSettings.DefaultMasterNodePort);
                    }

                    LogAppliedConfiguration(instance, !isValid || validOptions == null, "LPS Cluster Configuration", logger);

                    return instance;
                });
            });

            return hostBuilder;
        }

        public static IHostBuilder UseInfluxDB(this IHostBuilder hostBuilder, InfluxDBOptions? influxDBOptions = null)
        {
            hostBuilder.ConfigureServices((hostContext, services) =>
            {
                influxDBOptions ??= hostContext.Configuration.GetSection("LPSAppSettings:InfluxDB").Get<InfluxDBOptions>();

                // Validate and register InfluxDB writer
                var (validOptions, isValid) = ValidateOptions(
                    influxDBOptions,
                    hostContext,
                    new InfluxDBValidator(),
                    "LPSAppSettings:InfluxDB");

                // Register the validated options for InfluxDBWriter
                services.AddSingleton(sp =>
                {
                    var logger = sp.GetRequiredService<ILogger>();
                    
                    if (!isValid || validOptions == null)
                    {
                        LogConfigurationIssue(logger, "InfluxDB", "LPSAppSettings:InfluxDB", validOptions == null);
                        // Return disabled options
                        return new LPS.Infrastructure.Monitoring.MetricsServices.InfluxDBOptions
                        {
                            Enabled = false,
                            Url = string.Empty,
                            Token = string.Empty,
                            Organization = string.Empty,
                            Bucket = string.Empty
                        };
                    }

                    var infraOptions = new LPS.Infrastructure.Monitoring.MetricsServices.InfluxDBOptions
                    {
                        Enabled = validOptions.Enabled ?? false,
                        Url = validOptions.Url ?? string.Empty,
                        Token = validOptions.Token ?? string.Empty,
                        Organization = validOptions.Organization ?? string.Empty,
                        Bucket = validOptions.Bucket ?? "lps-metrics"
                    };

                    LogAppliedConfiguration(infraOptions, false, "InfluxDB Configuration", logger);
                    return infraOptions;
                });

                services.AddHttpClient<LPS.Infrastructure.Monitoring.MetricsServices.IInfluxDBWriter, 
                    LPS.Infrastructure.Monitoring.MetricsServices.InfluxDBWriter>();
            });

            return hostBuilder;
        }

        #region Helper Methods

        private static (TOptions? validOptions, bool isValid) ValidateOptions<TOptions>(
            TOptions? providedOptions,
            HostBuilderContext hostContext,
            IValidator<TOptions> validator,
            string configSection)
            where TOptions : class
        {
            var options = providedOptions ?? hostContext.Configuration.GetSection(configSection).Get<TOptions>();
            if (options == null)
            {
                return (null, false);
            }

            var validationResult = validator.Validate(options);

            if (!validationResult.IsValid)
            {
                validationResult.PrintValidationErrors();
            }

            return validationResult.IsValid ? (options, true) : (null, false);
        }

        private static void LogConfigurationIssue(ILogger logger, string configType, string configSection, bool isMissing)
        {
            var message = isMissing
                ? $"{configSection} Section is missing from the settings file. Default settings will be applied."
                : "Options are not valid. Default settings will be applied. Fix the errors below.";
            logger.Log(DefaultLogEventId, message, LPSLoggingLevel.Warning);
        }

        private static void LogAppliedConfiguration<T>(T configuration, bool isDefault, string configName, ILogger _logger)
        {
            if (isDefault)
            {
                // serialize as strings (camelCase shown; remove arg if you want exact names)
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                };
                options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                
                string jsonString = JsonSerializer.Serialize(configuration, options);
                AnsiConsole.MarkupLine($"[yellow]Warn:[/] Applied Default {configName}:\r\n{jsonString}");
                _logger.Log(AppConstants.EmptyLogId, $"Applied Default {configName}: {jsonString}", LPSLoggingLevel.Warning);
            }
        }

        private static FileLogger CreateDefaultFileLogger(IServiceProvider serviceProvider)
        {
            return new FileLogger(
                new LoggingConfiguration(),
                serviceProvider.GetRequiredService<IConsoleLogger>(),
                serviceProvider.GetRequiredService<ILogFormatter>(), 
                serviceProvider.GetRequiredService<IRuntimeOperationIdProvider>());
        }

        private static LoggingConfiguration MapToLoggingConfiguration(FileLoggerOptions options)
        {
            #pragma warning disable CS8629 // Nullable value type may be null.
            return new LoggingConfiguration
            {
                LogFilePath = options.LogFilePath,
                LoggingLevel = options.LoggingLevel.Value,
                ConsoleLoggingLevel = options.ConsoleLogingLevel.Value,
                EnableConsoleLogging = options.EnableConsoleLogging.Value,
                DisableConsoleErrorLogging = options.DisableConsoleErrorLogging.Value,
                DisableFileLogging = options.DisableFileLogging.Value
            };
        }

        private static HttpClientConfiguration MapToHttpClientConfiguration(HttpClientOptions options)
        {
            return new HttpClientConfiguration(
                pooledConnectionLifetime: TimeSpan.FromSeconds(options.PooledConnectionLifeTimeInSeconds!.Value),
                pooledConnectionIdleTimeout: TimeSpan.FromSeconds(options.PooledConnectionIdleTimeoutInSeconds!.Value),
                maxConnectionsPerServer: options.MaxConnectionsPerServer!.Value,
                timeout: TimeSpan.FromSeconds(options.ClientTimeoutInSeconds!.Value),
                headerMode: options.HeaderValidationMode!.Value,
                allowHostOverride: options.AllowHostOverride!.Value,
                serverTimeHeader: options.ServerTimeHeader,
                serverTimeFormat: options.ServerTimeFormat ?? ServerTimeFormat.Auto,
                logRequestBody: options.LogRequestBody ?? false,
                allowInvalidServerCertificates: options.AllowInvalidServerCertificates ?? false,
                enableMultipleHttp2Connections: options.EnableMultipleHttp2Connections ?? true,
                allowAutoRedirect: options.AllowAutoRedirect ?? true,
                useCookies: options.UseCookies ?? true,
                enableAutomaticDecompression: options.EnableAutomaticDecompression ?? true);
        }


        private static ClusterConfiguration MapToClusterConfiguration(ClusterConfigurationOptions options)
        {
            var GrpcPort = options.MasterNodePort ?? GlobalSettings.DefaultMasterNodePort;
            var masterIsWorker = options.MasterNodeIsWorker ?? true;
            return new ClusterConfiguration(options.MasterNodeIP, GrpcPort, masterIsWorker, options.ExpectedNumberOfWorkers.Value);
        }

        private static Watchdog MapToWatchdog(
            WatchdogOptions options,
            ILogger logger,
            IRuntimeOperationIdProvider operationIdProvider,
                        ICustomGrpcClientFactory customGrpcClientFactory,
            IClusterConfiguration clusterConfiguration,
            ICoolingTracker coolingTracker)
        {
            #pragma warning disable CS8629 // Nullable value type may be null.
            return new Watchdog(
                options.MaxMemoryMB.Value,
                options.MaxCPUPercentage.Value,
                options.CoolDownMemoryMB.Value,
                options.CoolDownCPUPercentage.Value,
                options.MaxConcurrentConnectionsCountPerHostName.Value,
                options.CoolDownConcurrentConnectionsCountPerHostName.Value,
                options.CoolDownRetryTimeInMs.Value,
                options.MaxCoolingPeriod.Value,
                options.ResumeCoolingAfter.Value,
                options.SuspensionMode.Value,
                logger,
                operationIdProvider, 
                customGrpcClientFactory, 
                clusterConfiguration, coolingTracker);
            #pragma warning restore CS8629 // Nullable value type may be null.
        }

        #endregion
    }
}
