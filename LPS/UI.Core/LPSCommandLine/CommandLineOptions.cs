using System.CommandLine;
using System.Reflection;
using LPS.Infrastructure.Watchdog;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.Common.Interfaces;
using LPS.UI.Common.Options;

namespace LPS.UI.Core.LPSCommandLine
{
    public static class CommandLineOptions
    {
        static CommandLineOptions()
        {
            // No changes needed here
        }

        // Helper method to add case variations
        private static void AddCaseInsensitiveAliases(Option option, params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                option.AddAlias(alias);
                var lowerAlias = alias.ToLowerInvariant();
                if (alias != lowerAlias)
                {
                    option.AddAlias(lowerAlias);
                }
                var upperAlias = alias.ToUpperInvariant();
                if (alias != upperAlias)
                {
                    option.AddAlias(upperAlias);
                }
                if (alias.StartsWith("--") && alias.Length > 2)
                {
                    var name = alias.Substring(2);
                    var camelCaseName = char.ToLowerInvariant(name[0]) + name.Substring(1);
                    var camelCaseAlias = "--" + camelCaseName;
                    if (alias != camelCaseAlias)
                    {
                        option.AddAlias(camelCaseAlias);
                    }
                }
            }
        }
        public static class LPSCommandOptions
        {
            static LPSCommandOptions()
            {
                // Set default values for non string types (types to be parsed) if needed
                SupportH2C.SetDefaultValue("false");


                // Shortcut aliases
                PlanNameOption.AddAlias("-n");
                RoundNameOption.AddAlias("-rn");
                StartupDelayOption.AddAlias("-sd");
                DelayClientCreationOption.AddAlias("-dcc");
                NumberOfClientsOption.AddAlias("-nc");
                ArrivalDelayOption.AddAlias("-ad");
                RunInParallelOption.AddAlias("-rip");
                RunClientsSequentiallyOption.AddAlias("-rcs");
                SaveOption.AddAlias("-s");
                IterationNameOption.AddAlias("-in");
                RequestCountOption.AddAlias("-rc");
                Duration.AddAlias("-d");
                BatchSize.AddAlias("-bs");
                CoolDownTime.AddAlias("-cdt");
                HttpMethodOption.AddAlias("-hm");
                HttpVersionOption.AddAlias("-hv");
                UrlOption.AddAlias("-u");
                HeaderOption.AddAlias("-h");
                PayloadOption.AddAlias("-p");
                IterationModeOption.AddAlias("-im");
                MaximizeThroughputOption.AddAlias("-mt");
                DownloadHtmlEmbeddedResources.AddAlias("-dhtmler");
                SaveResponse.AddAlias("-sr");
                SupportH2C.AddAlias("-sh2c");
                SupportH2C.AddAlias("-h2c");
                FailureRuleOption.AddAlias("-fr");
                TerminationRuleOption.AddAlias("-tr");
                ClientCertificatePathOption.AddAlias("-ccp");
                ClientCertificatePasswordOption.AddAlias("-ccpw");

                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(PlanNameOption, "--name");
                AddCaseInsensitiveAliases(FailureRuleOption, "--failurerule");
                AddCaseInsensitiveAliases(TerminationRuleOption, "--terminationrule");
                AddCaseInsensitiveAliases(RoundNameOption, "--roundname");
                AddCaseInsensitiveAliases(StartupDelayOption, "--startupdelay");
                AddCaseInsensitiveAliases(DelayClientCreationOption, "--delayclientcreation");
                AddCaseInsensitiveAliases(NumberOfClientsOption, "--numberofclients");
                AddCaseInsensitiveAliases(ArrivalDelayOption, "--arrivaldelay");
                AddCaseInsensitiveAliases(RampDurationOption, "--rampduration");
                AddCaseInsensitiveAliases(RunInParallelOption, "--runinparallel");
                AddCaseInsensitiveAliases(RunClientsSequentiallyOption, "--runClientsSequentially");
                AddCaseInsensitiveAliases(SaveOption, "--save");
                AddCaseInsensitiveAliases(IterationNameOption, "--iterationname");
                AddCaseInsensitiveAliases(RequestCountOption, "--requestcount");
                AddCaseInsensitiveAliases(Duration, "--duration");
                AddCaseInsensitiveAliases(BatchSize, "--batchsize");
                AddCaseInsensitiveAliases(CoolDownTime, "--cooldowntime");
                AddCaseInsensitiveAliases(HttpMethodOption, "--method", "--httpmethod");
                AddCaseInsensitiveAliases(HttpVersionOption, "--httpversion");
                AddCaseInsensitiveAliases(UrlOption, "--url");
                AddCaseInsensitiveAliases(HeaderOption, "--header");
                AddCaseInsensitiveAliases(PayloadOption, "--payload");
                AddCaseInsensitiveAliases(IterationModeOption, "--iterationmode");
                AddCaseInsensitiveAliases(MaximizeThroughputOption, "--maximizethroughput");
                AddCaseInsensitiveAliases(DownloadHtmlEmbeddedResources, "--downloadhtmlembeddedresources");
                AddCaseInsensitiveAliases(SaveResponse, "--saveresponse");
                AddCaseInsensitiveAliases(SupportH2C, "--supporth2c");
            }


            public static Option<string> PlanNameOption { get; } = new Option<string>(
                "--name", () => "Quick-Test-Plan", "Plan name")
            {
                IsRequired = false,
                Arity = ArgumentArity.ExactlyOne
            };
            // Add next to TerminationRuleOption
            /// <summary>
            /// Failure rule using inline expression syntax.
            /// Format: "metric;[errorStatusCodes]" where metric is like "ErrorRate > 0.05" or "TotalTime.P95 > 5000"
            /// Examples:
            ///   --failurerule "ErrorRate > 0.05"
            ///   --failurerule "ErrorRate > 0.05;>= 500"
            ///   --failurerule "TotalTime.P95 > 5000"
            /// </summary>
            public static Option<IList<string>> FailureRuleOption { get; } = new(
                "--failurerule",
                description: "Failure rule with inline expression. Format: 'metric[;errorStatusCodes]'. " +
                             "Examples: 'ErrorRate > 0.05', 'ErrorRate > 0.05;>= 500', 'TotalTime.P95 > 5000'. " +
                             "Repeat to define multiple rules.")
            {
                AllowMultipleArgumentsPerToken = true,
                IsRequired = false
            };

            /// <summary>
            /// Termination rule using inline expression syntax.
            /// Format: "metric;gracePeriod;[errorStatusCodes]" where metric is like "ErrorRate > 0.10"
            /// Examples:
            ///   --terminationrule "ErrorRate > 0.10;00:05:00"
            ///   --terminationrule "ErrorRate > 0.10;00:05:00;>= 500"
            ///   --terminationrule "TotalTime.P90 > 3000;00:02:00"
            /// </summary>
            public static Option<IList<string>> TerminationRuleOption { get; } = new(
                "--terminationrule",
                description: "Termination rule with inline expression. Format: 'metric;gracePeriod[;errorStatusCodes]'. " +
                             "Examples: 'ErrorRate > 0.10;00:05:00', 'TotalTime.P90 > 3000;00:02:00'. " +
                             "Repeat to define multiple rules.")
            {
                AllowMultipleArgumentsPerToken = true,
                IsRequired = false
            };

            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--roundname", () => "Quick-Test-Round", "Round name")
            {
                IsRequired = false,
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> StartupDelayOption { get; } = new Option<string>(
                "--startupDelay", "Add startup (in milliseconds) delay to your round")
            {
                IsRequired = false
            };
            public static Option<string> NumberOfClientsOption { get; } = new Option<string>(
                "--numberofclients", () => "1", "Number of clients to perform the test round")
            {
                IsRequired = false
            };

            public static Option<string?> ArrivalDelayOption { get; } = new Option<string?>(
                "--arrivaldelay", "Time in milliseconds to wait before a new client arrives")
            {
                IsRequired = false
            };

            public static Option<string?> RampDurationOption { get; } = new Option<string?>(
                "--rampduration", "Seconds over which to distribute client arrivals; mutually exclusive with --arrivaldelay");

            public static Option<string> DelayClientCreationOption { get; } = new Option<string>(
                name: "--delayclientcreation",
                description: "Delay client creation until needed",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string> RunInParallelOption { get; } = new Option<string>(
                name: "--runinparallel",
                description: "Execute your iterations in parallel",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string> RunClientsSequentiallyOption { get; } = new Option<string>(
                name: "--runClientsSequentially",
                description: "Run each client after the previous client completes",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne
            };

            public static Option<bool> SaveOption { get; } = new Option<bool>(
                "--save", () => false, "Save the test as yaml/json file to disk")
            {
                IsRequired = false
            };

            public static Option<string> UrlOption { get; } = new Option<string>(
                "--url", "URL")
            {
                IsRequired = true
            };

            public static Option<string> HttpMethodOption { get; } = new Option<string>(
                "--method", () => "GET", "HTTP method")
            {
                IsRequired = false
            };

            public static Option<IList<string>> HeaderOption { get; } = new Option<IList<string>>(
                "--header", "Header")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<string> IterationNameOption { get; } = new Option<string>(
                "--iterationname", () => "Quick-Http-Iteration", "Iteration name")
            {
                IsRequired = false
            };

            public static Option<string> IterationModeOption { get; } = new Option<string>(
                "--iterationmode", () => IterationMode.R.ToString(), "Defines iteration mode")
            {
                IsRequired = false
            };

            public static Option<string> MaximizeThroughputOption { get; } = new Option<string>(
                name: "--maximizethroughput",
                description: "Maximize test throughput. Maximizing test throughput may lead to significantly higher CPU and memory usage.",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string?> RequestCountOption { get; } = new Option<string?>(
                "--requestcount", "Number of requests")
            {
                IsRequired = false
            };

            public static Option<string?> Duration { get; } = new Option<string?>(
                "--duration", "Duration in seconds")
            {
                IsRequired = false
            };

            public static Option<string?> CoolDownTime { get; } = new Option<string?>(
                "--cooldowntime", "Cooldown time in milliseconds")
            {
                IsRequired = false
            };

            public static Option<string?> BatchSize { get; } = new Option<string?>(
                "--batchsize", "Batch size")
            {
                IsRequired = false
            };

            public static Option<string> HttpVersionOption { get; } = new Option<string>(
                "--httpversion", () => "2.0", "HTTP version")
            {
                IsRequired = false
            };

            public static Option<string> DownloadHtmlEmbeddedResources { get; } = new Option<string>(
                name: "--downloadhtmlembeddedresources",
                description: "Download HTML embedded resources",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string> SaveResponse { get; } = new Option<string>(
                name: "--saveresponse",
                description: "Save HTTP response",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };
            public static Option<string?> SupportH2C { get; } = new Option<string?>(
                name: "--supporth2c",
                description: "Enables support for HTTP/2 over clear text. If used with a non-HTTP/2 protocol, it will override the protocol setting and enforce HTTP/2.",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string> PayloadOption { get; } = new Option<string>(
                "--payload", () => string.Empty, "Request payload")
            {
                IsRequired = false
            };

            public static Option<string?> ClientCertificatePathOption { get; } = new Option<string?>(
                "--clientcertificatepath", "Path to client certificate file (PFX/PEM) for mutual TLS authentication")
            {
                IsRequired = false
            };

            public static Option<string?> ClientCertificatePasswordOption { get; } = new Option<string?>(
                "--clientcertificatepassword", "Password for the client certificate file")
            {
                IsRequired = false
            };
        }
        public static class LPSRunCommandOptions
        {
            public static Option<string?> ListenOption { get; } = new("--listen", "Own HTTP callback address; workers default to an automatic port");
            static LPSRunCommandOptions()
            {
                RoundNameOption.AddAlias("-rn");
                AddCaseInsensitiveAliases(RoundNameOption, "--roundname");
                TagOption.AddAlias("-t");
                AddCaseInsensitiveAliases(TagOption, "--tag");

                EnvironmentOption.AddAlias("-e");
                AddCaseInsensitiveAliases(EnvironmentOption, "--environment");
            }
            public static Option<IList<string>> RoundNameOption { get; } = new Option<IList<string>>(
            "--roundname", "Round name")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> TagOption { get; } = new Option<IList<string>>(
                "--tag", "tag(s)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> EnvironmentOption { get; } = new Option<IList<string>>(
            "--environment", "Run a against a specifiv environment(s)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };
            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name"
            )
            {
                Arity = ArgumentArity.ExactlyOne
            };
        }
        public static class LPSRecordCommandOptions
        {
            static LPSRecordCommandOptions()
            {
                BrowserOption.AddValidator(result =>
                {
                    if (result.Tokens.Any(token => token.Value is not ("chromium" or "chrome" or "edge")))
                        result.ErrorMessage = "Recording browser must be chromium, chrome, or edge.";
                });
                PlanNameOption.AddAlias("-n");
                UrlOption.AddAlias("-u");
                IgnoreContentTypeOption.AddAlias("-ict");
                IgnoreExtensionOption.AddAlias("-iext");
                IgnoreMethodOption.AddAlias("-im");
                IgnoreResourceTypeOption.AddAlias("-irt");
                OnlyHostOption.AddAlias("-oh");
                IgnoreHostOption.AddAlias("-ih");
                IgnorePathOption.AddAlias("-ip");
                IgnoreHeaderOption.AddAlias("-ihdr");
                MinimalHeadersOption.AddAlias("-mh");
                PromptFilesOption.AddAlias("-pf");
                NumberOfClientsOption.AddAlias("-nc");
                ArrivalDelayOption.AddAlias("-ad");
                RunInParallelOption.AddAlias("-rip");
                RequestCountOption.AddAlias("-rc");
                DurationOption.AddAlias("-d");
                ThinkTimeOption.AddAlias("-tt");
                MaxThinkTimeOption.AddAlias("-mtt");
                AppendOption.AddAlias("-a");
                UpdateOption.AddAlias("-up");
                RoundNameOption.AddAlias("-rn");
            }

            // Positional output file (defaults to plan.yaml). Extension selects YAML vs JSON.
            public static Argument<string> OutputFileArgument { get; } = new Argument<string>(
                "output",
                () => "RecordedPlan.yaml",
                "Output plan file to write (.yaml, .yml or .json)")
            {
                Arity = ArgumentArity.ZeroOrOne
            };

            public static Option<string> PlanNameOption { get; } = new Option<string>(
                "--name", "Name for the generated plan (defaults to the output file name)")
            {
                IsRequired = false
            };

            public static Option<string> UrlOption { get; } = new Option<string>(
                "--url", "Optional start URL to open when the browser launches")
            {
                IsRequired = false
            };

            public static Option<bool> HeadlessOption { get; } = new Option<bool>(
                "--headless", () => false, "Run the browser without a visible window")
            {
                IsRequired = false
            };

            public static Option<string> BrowserOption { get; } = new Option<string>(
                "--browser", "Browser to record with: chromium (bundled, default), chrome, or edge (installed)")
            {
                IsRequired = false,
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<bool> EnableAutomationOption { get; } = new Option<bool>(
                "--enable-automation", () => false, "Enable Chromium automation reporting (navigator.webdriver=true); recording remains active either way");

            public static Option<bool> InstallOption { get; } = new Option<bool>(
                "--install", () => false, "Install the Playwright Chromium browser and exit")
            {
                IsRequired = false
            };

            public static Option<bool> PromptFilesOption { get; } = new Option<bool>(
                "--prompt-files", () => false, "After recording, interactively ask for a local path for each captured file upload")
            {
                IsRequired = false
            };

            public static Option<string> NumberOfClientsOption { get; } = new Option<string>(
                "--number-of-clients", "Virtual clients per round in the generated plan (default 1)")
            {
                IsRequired = false
            };

            public static Option<string> ArrivalDelayOption { get; } = new Option<string>(
                "--arrival-delay", "Delay in milliseconds between client arrivals (default 0)")
            {
                IsRequired = false
            };

            public static Option<bool> RunInParallelOption { get; } = new Option<bool>(
                "--run-in-parallel", () => false, "Run the round's iterations in parallel; pages within a journey stay ordered")
            {
                IsRequired = false
            };

            public static Option<string> RequestCountOption { get; } = new Option<string>(
                "--request-count", "Complete journey repetitions per client (request-count mode, default 1)")
            {
                IsRequired = false
            };

            public static Option<string> DurationOption { get; } = new Option<string>(
                "--duration", "Repeat the recorded journey for this many seconds per client (switches to duration mode)")
            {
                IsRequired = false
            };

            public static Option<bool> ThinkTimeOption { get; } = new Option<bool>(
                "--think-time", () => false, "Preserve recorded idle gaps as each page's thinkTime before it is sent")
            {
                IsRequired = false
            };

            public static Option<string> MaxThinkTimeOption { get; } = new Option<string>(
                "--max-think-time", "Cap each think-time value in milliseconds (clamps long human pauses)")
            {
                IsRequired = false
            };

            public static Option<bool> AppendOption { get; } = new Option<bool>(
                "--append", () => false, "Append to the existing plan file instead of overwriting it")
            {
                IsRequired = false
            };

            public static Option<bool> UpdateOption { get; } = new Option<bool>(
                "--update", () => false, "Update matching requests (by method + URL + body) in the existing plan instead of adding duplicates; new requests are appended")
            {
                IsRequired = false
            };

            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--round", "Round for new requests (with --append or --update); also the round to create")
            {
                IsRequired = false
            };

            public static Option<IList<string>> IgnoreContentTypeOption { get; } = new Option<IList<string>>(
                "--ignore-content-type", "Response content-type(s) to ignore (substring match)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnoreExtensionOption { get; } = new Option<IList<string>>(
                "--ignore-extension", "URL file extension(s) to ignore (e.g. .css .js)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnoreMethodOption { get; } = new Option<IList<string>>(
                "--ignore-method", "HTTP method(s) to ignore (e.g. OPTIONS)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnoreResourceTypeOption { get; } = new Option<IList<string>>(
                "--ignore-resource-type", "Playwright resource type(s) to ignore (e.g. image font stylesheet)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> OnlyHostOption { get; } = new Option<IList<string>>(
                "--only-host", "Keep ONLY requests to these host(s), exact match. Best way to drop third-party noise.")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnoreHostOption { get; } = new Option<IList<string>>(
                "--ignore-host", "Host(s) to ignore, exact match (e.g. analytics/tracking domains)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnorePathOption { get; } = new Option<IList<string>>(
                "--ignore-path", "Drop requests whose URL path/query contains any of these substrings (e.g. /cdn-cgi/)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnorePathStartsWithOption { get; } = new Option<IList<string>>(
                "--ignore-path-starts-with", "Drop requests whose URL path starts with any of these prefixes (case-insensitive; excludes the query)")
            {
                IsRequired = false,
                Arity = ArgumentArity.OneOrMore,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<IList<string>> IgnoreHeaderOption { get; } = new Option<IList<string>>(
                "--ignore-header", "Drop request header(s) by exact name, or by prefix with a trailing '*' (e.g. cookie sec-*)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<bool> MinimalHeadersOption { get; } = new Option<bool>(
                "--minimal-headers", () => false, "Drop common browser-fingerprint headers (sec-ch-*, sec-fetch-*, priority, upgrade-insecure-requests)")
            {
                IsRequired = false
            };
        }
        public static class LPSCreateCommandOptions
        {
            static LPSCreateCommandOptions()
            {

            }
            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name"
            )
            {
                Arity = ArgumentArity.ExactlyOne
            };


            public static Option<string> PlanNameOption { get; } = new Option<string>(
                "--name", "Plan name")
            {
                IsRequired = true,
                Arity = ArgumentArity.ExactlyOne
            };
        }
        public static class LPSRoundCommandOptions
        {
            static LPSRoundCommandOptions()
            {
                // Shortcut aliases
                RoundNameOption.AddAlias("-n");
                BaseUrlOption.AddAlias("-burl");
                StartupDelayOption.AddAlias("-sd");
                DelayClientCreation.AddAlias("-dcc");
                NumberOfClientsOption.AddAlias("-nc");
                ArrivalDelayOption.AddAlias("-ad");
                RunInParallel.AddAlias("-rip");
                RunClientsSequentially.AddAlias("-rcs");
                TagOption.AddAlias("-t");

                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(RoundNameOption, "--name");
                AddCaseInsensitiveAliases(BaseUrlOption, "--baseurl");
                AddCaseInsensitiveAliases(StartupDelayOption, "--startupdelay");
                AddCaseInsensitiveAliases(DelayClientCreation, "--delayclientcreation");
                AddCaseInsensitiveAliases(NumberOfClientsOption, "--numberofclients");
                AddCaseInsensitiveAliases(ArrivalDelayOption, "--arrivaldelay");
                AddCaseInsensitiveAliases(RampDurationOption, "--rampduration");
                AddCaseInsensitiveAliases(RunInParallel, "--runinparallel");
                AddCaseInsensitiveAliases(RunClientsSequentially, "--runClientsSequentially");
                AddCaseInsensitiveAliases(TagOption, "--tag");
            }
            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name"
            )
            {
                Arity = ArgumentArity.ExactlyOne
            };


            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--name", "Round name")
            {
                IsRequired = true,
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> BaseUrlOption { get; } = new Option<string>(
            "--baseUrl", "Base URL of the target endpostring")
            {
                IsRequired = false,
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> StartupDelayOption { get; } = new Option<string>(
                "--startupDelay", "Add startup (in milliseconds) delay to your round")
            {
                IsRequired = false
            };

            public static Option<string> NumberOfClientsOption { get; } = new Option<string>(
                "--numberofclients", () => 1.ToString(), "Number of clients to perform the test round")
            {
                IsRequired = true
            };

            public static Option<string> ArrivalDelayOption { get; } = new Option<string>(
                "--arrivaldelay", "Time in milliseconds to wait before a new client arrives. It must be greater than 0 when the number of clients is more than 1")
            {
                IsRequired = false
            };

            public static Option<string?> RampDurationOption { get; } = new Option<string?>(
                "--rampduration", "Seconds over which to distribute client arrivals; mutually exclusive with --arrivaldelay");

            public static Option<string> DelayClientCreation { get; } = new Option<string>(
               name: "--delayclientcreation",
               description: "Delay client creation until needed",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string?> RunInParallel { get; } = new Option<string?>(
                name: "--runinparallel",
                description: "Execute your iterations in parallel",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string?> RunClientsSequentially { get; } = new Option<string?>(
                name: "--runClientsSequentially",
                description: "Run each client after the previous client completes",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne
            };

            public static Option<IList<string>> TagOption { get; } = new Option<IList<string>>(
                    "--tag", "tag")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };
        }
        public static class RefCommandOptions
        {
            static RefCommandOptions()
            {
                // Shortcut aliases
                RoundNameOption.AddAlias("-rn");
                IterationNameOption.AddAlias("-n");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(RoundNameOption, "--roundName");
                AddCaseInsensitiveAliases(IterationNameOption, "--name");
            }

            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name")
            {
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--roundname", "Round name")
            {
                IsRequired = true,
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> IterationNameOption { get; } = new Option<string>(
                "--name", "Iteration name")
            {
                IsRequired = true
            };
        }
        public static class VariableCommandOptions
        {
            static VariableCommandOptions()
            {
                // Shortcut aliases
                NameOption.AddAlias("-n");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(NameOption, "--name");

                // Shortcut aliases
                ValueOption.AddAlias("-v");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(ValueOption, "--value");

                // Shortcut aliases
                AsOption.AddAlias("-as");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(AsOption, "--as");


                // Shortcut aliases
                RegexOption.AddAlias("-r");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(RegexOption, "--regex");

                // Shortcut aliases
                EnvironmentOption.AddAlias("-e");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(EnvironmentOption, "--environment");
            }

            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name")
            {
                Arity = ArgumentArity.ExactlyOne
            };

            public static Option<string> NameOption { get; } = new Option<string>(
                "--name", "Variable name")
            {
                IsRequired = true
            };

            public static Option<IList<string>> EnvironmentOption { get; } = new Option<IList<string>>(
            "--environment", "Run a against a specifiv environment(s)")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };

            public static Option<string> ValueOption { get; } = new Option<string>(
                "--value", "Variable value")
            {
                IsRequired = true
            };

            public static Option<string> AsOption { get; } = new Option<string>(
                "--as", () => string.Empty, "Read the variable As (Text, Json or XML)")
            {
                IsRequired = false
            };

            public static Option<string> RegexOption { get; } = new Option<string>(
                "--regex", () => string.Empty, "regex to apply at your value")
            {
                IsRequired = false
            };
        }
        public static class CaptureCommandOptions
        {
            static CaptureCommandOptions()
            {
                IterationNameOption.AddAlias("-in");
                AddCaseInsensitiveAliases(IterationNameOption, "--iterationname");
                RoundNameOption.AddAlias("-rn");
                AddCaseInsensitiveAliases(RoundNameOption, "--roundname");


                // Shortcut aliases
                ToOption.AddAlias("-to");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(ToOption, "--to");
                // Shortcut aliases
                AsOption.AddAlias("-as");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(AsOption, "--as");


                // Shortcut aliases
                RegexOption.AddAlias("-r");
                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(RegexOption, "--regex");

                MakeGlobal.AddAlias("-mg");
                AddCaseInsensitiveAliases(MakeGlobal, "--makeglobal");


            }

            public static Option<string> IterationNameOption { get; } = new Option<string>(
                "--iterationname", "Iteration name")
            {
                IsRequired = true
            };
            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--roundName", "Round name")
            {
                IsRequired = false
            };
            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name")
            {
                Arity = ArgumentArity.ExactlyOne
            };


            public static Option<string> ToOption { get; } = new Option<string>(
                "--to", "Variable name")
            {
                IsRequired = true
            };

            public static Option<string> AsOption { get; } = new Option<string>(
                "--as", () => string.Empty, "Read the variable As (Text, Json or XML)")
            {
                IsRequired = false
            };


            public static Option<string> MakeGlobal { get; } = new Option<string>(
                name: "--makeGlobal",
                description: "Store the response as a global variable",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };

            public static Option<string> RegexOption { get; } = new Option<string>(
                "--regex", () => string.Empty, "regex to apply at your value")
            {
                IsRequired = false
            };

        }
        public static class LPSIterationCommandOptions
        {
            static LPSIterationCommandOptions()
            {
                // Shortcut aliases
                StartupDelayOption.AddAlias("-sd");
                RoundNameOption.AddAlias("-rn");
                IterationNameOption.AddAlias("-n");
                GlobalOption.AddAlias("-g");
                RequestCountOption.AddAlias("-rc");
                Duration.AddAlias("-d");
                BatchSize.AddAlias("-bs");
                CoolDownTime.AddAlias("-cdt");
                HttpMethodOption.AddAlias("-hm");
                HttpVersionOption.AddAlias("-hv");
                UrlOption.AddAlias("-u");
                HeaderOption.AddAlias("-h");
                PayloadOption.AddAlias("-p");
                IterationModeOption.AddAlias("-im");
                MaximizeThroughputOption.AddAlias("-mt");
                DownloadHtmlEmbeddedResources.AddAlias("-dhtmler");
                SaveResponse.AddAlias("-sr");
                SupportH2C.AddAlias("-sh2c");
                SupportH2C.AddAlias("-h2c");
                ClientCertificatePathOption.AddAlias("-ccp");
                ClientCertificatePasswordOption.AddAlias("-ccpw");

                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(RoundNameOption, "--roundName");
                AddCaseInsensitiveAliases(IterationNameOption, "--name");
                AddCaseInsensitiveAliases(StartupDelayOption, "--startupdelay");
                AddCaseInsensitiveAliases(GlobalOption, "--global");
                AddCaseInsensitiveAliases(RequestCountOption, "--requestcount");
                AddCaseInsensitiveAliases(Duration, "--duration");
                AddCaseInsensitiveAliases(BatchSize, "--batchsize");
                AddCaseInsensitiveAliases(CoolDownTime, "--cooldowntime");
                AddCaseInsensitiveAliases(HttpMethodOption, "--method", "--httpmethod");
                AddCaseInsensitiveAliases(HttpVersionOption, "--httpversion");
                AddCaseInsensitiveAliases(UrlOption, "--url");
                AddCaseInsensitiveAliases(HeaderOption, "--header");
                AddCaseInsensitiveAliases(PayloadOption, "--payload");
                AddCaseInsensitiveAliases(IterationModeOption, "--iterationmode");
                AddCaseInsensitiveAliases(MaximizeThroughputOption, "--maximizethroughput");
                AddCaseInsensitiveAliases(DownloadHtmlEmbeddedResources, "--downloadhtmlembeddedresources");
                AddCaseInsensitiveAliases(SaveResponse, "--saveresponse");
                AddCaseInsensitiveAliases(SupportH2C, "--supporth2c");
                AddCaseInsensitiveAliases(ClientCertificatePathOption, "--clientcertificatepath");
                AddCaseInsensitiveAliases(ClientCertificatePasswordOption, "--clientcertificatepassword");
            }
            public static Argument<string> ConfigFileArgument { get; } = new Argument<string>(
                "config", // This makes it positional
                "Test configuration file name"
            )
            {
                Arity = ArgumentArity.ExactlyOne
            };
            public static Option<string> RoundNameOption { get; } = new Option<string>(
                "--roundname", "Round name")
            {
                IsRequired = false,
                Arity = ArgumentArity.ExactlyOne
            };
            public static Option<string> IterationNameOption { get; } = new Option<string>(
                "--name", "Iteration name")
            {
                IsRequired = true
            };
            public static Option<string> IterationModeOption { get; } = new Option<string>(
                "--iterationMode", "Defines iteration mode")
            {
                IsRequired = true
            };
            public static Option<string> StartupDelayOption { get; } = new Option<string>(
                "--startupdelay", "Add startup delay (in milliseconds) to your iteration")
            {
                IsRequired = false
            };
            public static Option<string> MaximizeThroughputOption { get; } = new Option<string>(
                name: "--maximizethroughput",
                description: "Maximize test throughput. Maximizing test throughput may lead to significantly higher CPU and memory usage.",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };
            public static Option<string?> RequestCountOption { get; } = new Option<string?>(
                "--requestcount", "Number of requests")
            {
                IsRequired = false
            };
            public static Option<string?> Duration { get; } = new Option<string?>(
                "--duration", "Duration in seconds")
            {
                IsRequired = false
            };
            public static Option<string?> CoolDownTime { get; } = new Option<string?>(
                "--cooldowntime", "Cooldown time in milliseconds")
            {
                IsRequired = false
            };
            public static Option<string?> BatchSize { get; } = new Option<string?>(
                "--batchsize", "Batch size")
            {
                IsRequired = false
            };
            public static Option<string> HttpMethodOption { get; } = new Option<string>(
                "--method", "HTTP method")
            {
                IsRequired = true
            };
            public static Option<string> HttpVersionOption { get; } = new Option<string>(
                "--httpversion", () => "2.0", "HTTP version")
            {
                IsRequired = false
            };
            public static Option<string> UrlOption { get; } = new Option<string>(
                "--url", "URL")
            {
                IsRequired = true
            };
            public static Option<string> DownloadHtmlEmbeddedResources { get; } = new Option<string>(
                name: "--downloadhtmlembeddedresources",
                description: "Download HTML embedded resources",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };
            public static Option<string> SaveResponse { get; } = new Option<string>(
                name: "--saveresponse",
                description: "Save HTTP response",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };
            public static Option<string?> SupportH2C { get; } = new Option<string?>(
                name: "--supporth2c",
                description: "Enables support for HTTP/2 over clear text. If used with a non-HTTP/2 protocol, it will override the protocol setting and enforce HTTP/2.",
                parseArgument: ParseBoolOptionArgument)
            {
                IsRequired = false,
                Arity = ArgumentArity.ZeroOrOne // Allows zero or one argument
            };
            public static Option<IList<string>> HeaderOption { get; } = new Option<IList<string>>(
                "--header", "Header")
            {
                IsRequired = false,
                AllowMultipleArgumentsPerToken = true
            };
            public static Option<string> PayloadOption { get; } = new Option<string>(
                "--payload", "Request payload")
            {
                IsRequired = false
            };
            public static Option<bool> GlobalOption { get; } = new Option<bool>(
                "--global", () => false, "Save as a global iteration")
            {
                IsRequired = false
            };

            public static Option<string?> ClientCertificatePathOption { get; } = new Option<string?>(
                "--clientcertificatepath", "Path to client certificate file (PFX/PEM) for mutual TLS authentication")
            {
                IsRequired = false
            };

            public static Option<string?> ClientCertificatePasswordOption { get; } = new Option<string?>(
                "--clientcertificatepassword", "Password for the client certificate file")
            {
                IsRequired = false
            };
        }
        public static class LPSLoggerCommandOptions
        {
            static LPSLoggerCommandOptions()
            {
                // Shortcut aliases
                LogFilePathOption.AddAlias("-lfp");
                DisableFileLoggingOption.AddAlias("-dfl");
                EnableConsoleLoggingOption.AddAlias("-ecl");
                DisableConsoleErrorLoggingOption.AddAlias("-dcel");
                LoggingLevelOption.AddAlias("-ll");
                ConsoleLoggingLevelOption.AddAlias("-cll");

                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(LogFilePathOption, "--logfilepath");
                AddCaseInsensitiveAliases(DisableFileLoggingOption, "--disablefilelogging");
                AddCaseInsensitiveAliases(EnableConsoleLoggingOption, "--enableconsolelogging");
                AddCaseInsensitiveAliases(DisableConsoleErrorLoggingOption, "--disableconsoleerrorlogging");
                AddCaseInsensitiveAliases(LoggingLevelOption, "--logginglevel");
                AddCaseInsensitiveAliases(ConsoleLoggingLevelOption, "--consolelogginglevel");
            }

            public static Option<string> LogFilePathOption { get; } = new Option<string>(
                "--logfilepath", "Path to log file")
            {
                IsRequired = false
            };

            public static Option<bool?> EnableConsoleLoggingOption { get; } = new Option<bool?>(
                "--enableconsolelogging", "Enable console logging")
            {
                IsRequired = false
            };

            public static Option<bool?> DisableConsoleErrorLoggingOption { get; } = new Option<bool?>(
                "--disableconsoleerrorlogging", "Disable console error logging")
            {
                IsRequired = false
            };

            public static Option<bool?> DisableFileLoggingOption { get; } = new Option<bool?>(
                "--disablefilelogging", "Disable file logging")
            {
                IsRequired = false
            };

            public static Option<LPSLoggingLevel?> LoggingLevelOption { get; } = new Option<LPSLoggingLevel?>(
                "--logginglevel", "Logging level")
            {
                IsRequired = false
            };

            public static Option<LPSLoggingLevel?> ConsoleLoggingLevelOption { get; } = new Option<LPSLoggingLevel?>(
                "--consolelogginglevel", "Console logging level")
            {
                IsRequired = false
            };
        }
        public static class LPSHttpClientCommandOptions
        {
            static LPSHttpClientCommandOptions()
            {
                // Shortcut aliases
                MaxConnectionsPerServerOption.AddAlias("-mcps");
                PoolConnectionLifetimeOption.AddAlias("-pclt");
                PoolConnectionIdleTimeoutOption.AddAlias("-pcit");
                ClientTimeoutOption.AddAlias("-cto");

                HeaderValidationModeOption.AddAlias("-hvm");
                AllowHostOverrideOption.AddAlias("-aho");
                ServerTimeHeaderOption.AddAlias("-sth");
                ServerTimeFormatOption.AddAlias("-stf");

                // Case-insensitive long aliases
                AddCaseInsensitiveAliases(MaxConnectionsPerServerOption, "--maxconnectionsperserver");
                AddCaseInsensitiveAliases(PoolConnectionLifetimeOption, "--poolconnectionlifetime");
                AddCaseInsensitiveAliases(PoolConnectionIdleTimeoutOption, "--poolconnectionidletimeout");
                AddCaseInsensitiveAliases(ClientTimeoutOption, "--clienttimeout");

                AddCaseInsensitiveAliases(HeaderValidationModeOption, "--headervalidationmode");
                AddCaseInsensitiveAliases(AllowHostOverrideOption, "--allowhostoverride");
                AddCaseInsensitiveAliases(ServerTimeHeaderOption, "--servertimeheader");
                AddCaseInsensitiveAliases(ServerTimeFormatOption, "--servertimeformat");
                AddCaseInsensitiveAliases(LogRequestBodyOption, "--logrequestbody");

                // Helpful completions
                HeaderValidationModeOption.AddCompletions("Strict", "Lenient", "RawPassthrough");
                ServerTimeFormatOption.AddCompletions("Auto", "Milliseconds", "Seconds", "ServerTiming");
            }

            public static Option<int?> MaxConnectionsPerServerOption { get; } = new Option<int?>(
                "--maxconnectionsperserver", "Max connections per server")
            {
                IsRequired = false
            };

            public static Option<int?> PoolConnectionLifetimeOption { get; } = new Option<int?>(
                "--poolconnectionlifetime", "Pooled connection lifetime in seconds")
            {
                IsRequired = false
            };

            public static Option<int?> PoolConnectionIdleTimeoutOption { get; } = new Option<int?>(
                "--poolconnectionidletimeout", "Pooled connection idle timeout in seconds")
            {
                IsRequired = false
            };

            public static Option<int?> ClientTimeoutOption { get; } = new Option<int?>(
                "--clienttimeout", "Client timeout in seconds")
            {
                IsRequired = false
            };

            // NEW: Header validation policy (defaults to Lenient if not provided)
            public static Option<HeaderValidationMode> HeaderValidationModeOption { get; } =
                new Option<HeaderValidationMode>("--headervalidationmode",
                    description: "Header validation policy: Strict | Lenient | RawPassthrough")
                { IsRequired = false };

            public static Option<bool?> AllowHostOverrideOption { get; } =
                new Option<bool?>("--allowhostoverride", "Allow overriding the Host header") { IsRequired = false };

            public static Option<string?> ServerTimeHeaderOption { get; } =
                new Option<string?>("--servertimeheader", "Response header name to read server processing time (e.g., 'Server-Timing', 'X-Response-Time')")
                { IsRequired = false };

            public static Option<ServerTimeFormat?> ServerTimeFormatOption { get; } =
                new Option<ServerTimeFormat?>("--servertimeformat", "Format of the server time header value: Auto | Milliseconds | Seconds | ServerTiming")
                { IsRequired = false };

            public static Option<bool?> LogRequestBodyOption { get; } =
                new Option<bool?>("--logrequestbody", "Log up to 16 KiB of each serialized request body at Verbose level (may contain sensitive data)")
                { IsRequired = false };

        }
        public static class LPSWatchdogCommandOptions
        {
            static LPSWatchdogCommandOptions()
            {
                // Shortcut aliases
                MaxMemoryMB.AddAlias("-mmm");
                MaxCPUPercentage.AddAlias("-mcp");
                CoolDownMemoryMB.AddAlias("-cdmm");
                CoolDownCPUPercentage.AddAlias("-cdcp");
                MaxConcurrentConnectionsCountPerHostName.AddAlias("-mcccphn");
                CoolDownConcurrentConnectionsCountPerHostName.AddAlias("-cdcccphn");
                MaxCoolingPeriod.AddAlias("-maxcp");
                ResumeCoolingAfter.AddAlias("-rca");
                CoolDownRetryTimeInMs.AddAlias("-cdrtims");
                SuspensionMode.AddAlias("-sm");

                // Add case-insensitive aliases
                AddCaseInsensitiveAliases(MaxMemoryMB, "--maxmemorymb");
                AddCaseInsensitiveAliases(MaxCPUPercentage, "--maxcpupercentage");
                AddCaseInsensitiveAliases(CoolDownMemoryMB, "--cooldownmemorymb");
                AddCaseInsensitiveAliases(CoolDownCPUPercentage, "--cooldowncpupercentage");
                AddCaseInsensitiveAliases(MaxConcurrentConnectionsCountPerHostName, "--maxconcurrentconnectionscountperhostname");
                AddCaseInsensitiveAliases(CoolDownConcurrentConnectionsCountPerHostName, "--cooldownconcurrentconnectionscountperhostname");
                AddCaseInsensitiveAliases(CoolDownRetryTimeInMs, "--cooldownretrytimeinms");
                AddCaseInsensitiveAliases(MaxCoolingPeriod, "--maxcoolingperiod");
                AddCaseInsensitiveAliases(ResumeCoolingAfter, "--resumecoolingafter");
                AddCaseInsensitiveAliases(SuspensionMode, "--suspensionmode");
            }

            public static Option<int?> MaxMemoryMB { get; } = new Option<int?>(
                "--maxmemorymb", "Memory threshold in MB")
            {
                IsRequired = false
            };

            public static Option<int?> MaxCPUPercentage { get; } = new Option<int?>(
                "--maxcpupercentage", "CPU threshold percentage")
            {
                IsRequired = false
            };

            public static Option<int?> CoolDownMemoryMB { get; } = new Option<int?>(
                "--cooldownmemorymb", "Memory cooldown in MB")
            {
                IsRequired = false
            };

            public static Option<int?> CoolDownCPUPercentage { get; } = new Option<int?>(
                "--cooldowncpupercentage", "CPU cooldown percentage")
            {
                IsRequired = false
            };

            public static Option<int?> MaxConcurrentConnectionsCountPerHostName { get; } = new Option<int?>(
                "--maxconcurrentconnectionscountperhostname", "Max concurrent connections per hostname")
            {
                IsRequired = false
            };

            public static Option<int?> CoolDownConcurrentConnectionsCountPerHostName { get; } = new Option<int?>(
                "--cooldownconcurrentconnectionscountperhostname", "Cooldown concurrent connections per hostname")
            {
                IsRequired = false
            };

            public static Option<int?> CoolDownRetryTimeInMs { get; } = new Option<int?>(
                "--cooldownretrytimeinms", "Cooldown retry interval in milliseconds")
            {
                IsRequired = false
            };

            public static Option<int?> MaxCoolingPeriod { get; } = new Option<int?>(
                "--maxcoolingperiod", "Maximum cooling period in seconds")
            {
                IsRequired = false
            };

            public static Option<int?> ResumeCoolingAfter { get; } = new Option<int?>(
                "--resumecoolingafter", "Resume cooling after seconds")
            {
                IsRequired = false
            };

            public static Option<SuspensionMode?> SuspensionMode { get; } = new Option<SuspensionMode?>(
                "--suspensionmode", "Suspension approach ('All' or 'Any')")
            {
                IsRequired = false
            };
        }
        public static class LPSClusterCommandOptions
        {
            static LPSClusterCommandOptions()
            {
                MasterNodeIPOption.AddAlias("-mip");
                GRPCPortOption.AddAlias("-gp");
                ExpectedWorkersOption.AddAlias("-ew");
                MasterNodeIsWorkerOption.AddAlias("-miw");

                AddCaseInsensitiveAliases(MasterNodeIPOption, "--masternodeip");
                AddCaseInsensitiveAliases(GRPCPortOption, "--grpcport");
                AddCaseInsensitiveAliases(ExpectedWorkersOption, "--expectednumberofworkers");
                AddCaseInsensitiveAliases(MasterNodeIsWorkerOption, "--masternodeisworker");
            }

            public static Option<string?> MasterNodeIPOption { get; } =
                new("--masternodeip", "Master node IP or hostname") { IsRequired = false };

            public static Option<int?> GRPCPortOption { get; } =
                new("--masternodeport", "Master node port (--grpcport and -gp remain aliases)") { IsRequired = false };

            public static Option<int?> ExpectedWorkersOption { get; } =
                new("--expectednumberofworkers", "Expected number of worker nodes") { IsRequired = false };

            public static Option<bool?> MasterNodeIsWorkerOption { get; } =
                new("--masternodeisworker", "Treat master as a worker node as well") { IsRequired = false };

            private static void AddCaseInsensitiveAliases<T>(Option<T> opt, params string[] aliases)
            {
                foreach (var a in aliases) opt.AddAlias(a);
            }
        }
        
        public static class LPSDashboardCommandOptions
        {
            static LPSDashboardCommandOptions()
            {
                BuiltInDashboardOption.AddAlias("-bid");
                PortOption.AddAlias("-p");
                RefreshRateOption.AddAlias("-rr");

                AddCaseInsensitiveAliases(BuiltInDashboardOption, "--builtindashboard");
                AddCaseInsensitiveAliases(PortOption, "--port");
                AddCaseInsensitiveAliases(RefreshRateOption, "--refreshrate");
            }

            public static Option<bool?> BuiltInDashboardOption { get; } =
                new("--builtindashboard", "Enable or disable built-in dashboard") { IsRequired = false };

            public static Option<int?> PortOption { get; } =
                new("--port", "Dashboard port") { IsRequired = false };

            public static Option<int?> RefreshRateOption { get; } =
                new("--refreshrate", "Dashboard refresh rate in seconds (controls SignalR push interval)") { IsRequired = false };

            private static void AddCaseInsensitiveAliases<T>(Option<T> opt, params string[] aliases)
            {
                foreach (var a in aliases) opt.AddAlias(a);
            }
        }

        public static class LPSInfluxDBCommandOptions
        {
            static LPSInfluxDBCommandOptions()
            {
                EnabledOption.AddAlias("-ie");
                UrlOption.AddAlias("-iu");
                TokenOption.AddAlias("-it");
                OrganizationOption.AddAlias("-io");
                BucketOption.AddAlias("-ib");

                AddCaseInsensitiveAliases(EnabledOption, "--influxdbenabled");
                AddCaseInsensitiveAliases(UrlOption, "--influxdburl");
                AddCaseInsensitiveAliases(TokenOption, "--influxdbtoken");
                AddCaseInsensitiveAliases(OrganizationOption, "--influxdborganization");
                AddCaseInsensitiveAliases(BucketOption, "--influxdbbucket");
            }

            public static Option<bool?> EnabledOption { get; } =
                new("--influxdbenabled", "Enable or disable InfluxDB integration") { IsRequired = false };

            public static Option<string?> UrlOption { get; } =
                new("--influxdburl", "InfluxDB server URL") { IsRequired = false };

            public static Option<string?> TokenOption { get; } =
                new("--influxdbtoken", "InfluxDB authentication token") { IsRequired = false };

            public static Option<string?> OrganizationOption { get; } =
                new("--influxdborganization", "InfluxDB organization name") { IsRequired = false };

            public static Option<string?> BucketOption { get; } =
                new("--influxdbbucket", "InfluxDB bucket name") { IsRequired = false };

            private static void AddCaseInsensitiveAliases<T>(Option<T> opt, params string[] aliases)
            {
                foreach (var a in aliases) opt.AddAlias(a);
            }
        }
        
        public static string ParseBoolOptionArgument(System.CommandLine.Parsing.ArgumentResult result)
        {
            if (result.Tokens.Count == 0)
            {
                return "true"; // Default to "false" when no value is provided
            }

            return result.Tokens[0].Value;

            throw new ArgumentException("Unexpected number of tokens for the option.");
        }
        public static void AddOptionsToCommand(Command command, Type optionsType)
        {
            var properties = optionsType.GetProperties(
                BindingFlags.Public | BindingFlags.Static);

            foreach (var property in properties)
            {
                if (property.PropertyType.IsGenericType &&
                    property.PropertyType.GetGenericTypeDefinition() ==
                    typeof(Option<>))
                {
                    var optionInstance = (Option)property.GetValue(null);
                    command.AddOption(optionInstance);
                }
            }
        }
    }
}
