using System;
using System.Collections.Generic;
using System.Linq;
using LPS.Domain.LPSSession;
using LPS.UI.Core.LPSValidators;
using LPS.UI.Core.Recording;
using LPS.UI.Core.Recording.Har;
using Xunit;

namespace LPS.UnitTest
{
    public class HarToPlanConverterTests
    {
        private static HarRoot MultipartHar(params HarPostParam[] parts)
        {
            return new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "fetch",
                            Request = new HarRequest
                            {
                                Method = "POST",
                                Url = "https://api.example.com/upload",
                                PostData = new HarPostData
                                {
                                    MimeType = "multipart/form-data; boundary=x",
                                    Params = new List<HarPostParam>(parts)
                                }
                            }
                        }
                    }
                }
            };
        }

        [Fact]
        public void Convert_MapsMultipartTextAndFileParts()
        {
            var har = MultipartHar(
                new HarPostParam { Name = "title", Value = "Hello" },
                new HarPostParam { Name = "avatar", FileName = "me.png", ContentType = "image/png" });

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");
            var payload = result.Plan.Rounds[0].Iterations[0].HttpRequests[0].Payload;

            Assert.Equal(Payload.PayloadType.Multipart, payload.Type);

            Assert.Single(payload.Multipart.Fields);
            Assert.Equal("title", payload.Multipart.Fields[0].Name);
            Assert.Equal("Hello", payload.Multipart.Fields[0].Value);

            Assert.Single(payload.Multipart.Files);
            Assert.Equal("avatar", payload.Multipart.Files[0].Name);
            Assert.Equal("files/me.png", payload.Multipart.Files[0].Path);

            Assert.Single(result.FileUploads);
            Assert.Equal("me.png", result.FileUploads[0].OriginalFileName);
        }

        [Fact]
        public void FileUpload_SetPath_UpdatesTheFileFieldPath()
        {
            var har = MultipartHar(new HarPostParam { Name = "doc", FileName = "a.pdf", ContentType = "application/pdf" });

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");
            result.FileUploads[0].SetPath("C:/data/real.pdf");

            var file = result.Plan.Rounds[0].Iterations[0].HttpRequests[0].Payload.Multipart.Files[0];
            Assert.Equal("C:/data/real.pdf", file.Path);
        }

        [Fact]
        public void Convert_JsonBody_IsRawPayload()
        {
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "fetch",
                            Request = new HarRequest
                            {
                                Method = "POST",
                                Url = "https://api.example.com/login",
                                PostData = new HarPostData
                                {
                                    MimeType = "application/json",
                                    Text = "{\"user\":\"a\"}"
                                }
                            }
                        }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");
            var payload = result.Plan.Rounds[0].Iterations[0].HttpRequests[0].Payload;

            Assert.Equal(Payload.PayloadType.Raw, payload.Type);
            Assert.Equal("{\"user\":\"a\"}", payload.Raw);
            Assert.Empty(result.FileUploads);
        }

        [Fact]
        public void Convert_AppliesLoadShapeOptions()
        {
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "document",
                            Request = new HarRequest { Method = "GET", Url = "https://api.example.com/" }
                        }
                    }
                }
            };

            var shape = new RecordPlanOptions
            {
                NumberOfClients = "500",
                ArrivalDelay = "50",
                RunInParallel = true,
                Duration = "600"
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P", shape);
            var round = result.Plan.Rounds[0];
            var iteration = round.Iterations[0];

            Assert.Equal("500", round.NumberOfClients);
            Assert.Equal("50", round.ArrivalDelay);
            Assert.Equal("true", round.RunInParallel);
            Assert.Equal("D", iteration.Mode);
            Assert.Equal("600", iteration.Duration);
        }

        [Fact]
        public void Convert_UsesRoundNameFromShape()
        {
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "document",
                            Request = new HarRequest { Method = "GET", Url = "https://api.example.com/" }
                        }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P", new RecordPlanOptions { RoundName = "Login" });

            Assert.Equal("Login", result.Plan.Rounds[0].Name);
        }

        [Theory]
        [InlineData("https://api.example.com/products/1", "GET_products_1")]
        [InlineData("https://api.example.com/products", "GET_products")]
        [InlineData("https://api.example.com/api/v1/orders/7", "GET_orders_7")]
        [InlineData("https://api.example.com/", "GET_api_example_com")]
        public void Convert_PageName_IncludesParentSegment(string url, string expectedName)
        {
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "fetch",
                            Request = new HarRequest { Method = "GET", Url = url }
                        }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");

            Assert.Equal(expectedName, result.Plan.Rounds[0].Iterations[0].HttpRequests[0].Name);
        }

        [Fact]
        public void Convert_ThinkTime_SetsPageDelayFromIdleGap()
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "document",
                            StartedDateTime = t0,
                            Time = 200,
                            Request = new HarRequest { Method = "GET", Url = "https://api.example.com/a" }
                        },
                        new HarEntry
                        {
                            ResourceType = "document",
                            StartedDateTime = t0.AddMilliseconds(1200),
                            Time = 50,
                            Request = new HarRequest { Method = "GET", Url = "https://api.example.com/b" }
                        }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P", new RecordPlanOptions { ThinkTime = true });
            var iteration = Assert.Single(result.Plan.Rounds[0].Iterations);
            Assert.Null(iteration.HttpRequest);
            Assert.True(string.IsNullOrEmpty(iteration.StartupDelay));
            Assert.True(string.IsNullOrEmpty(iteration.HttpRequests[0].ThinkTime));
            Assert.Equal("1000", iteration.HttpRequests[1].ThinkTime);
        }

        [Fact]
        public void Convert_ThinkTime_IsClampedByMaxThinkTime()
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry { ResourceType = "document", StartedDateTime = t0, Time = 0, Request = new HarRequest { Method = "GET", Url = "https://api.example.com/a" } },
                        new HarEntry { ResourceType = "document", StartedDateTime = t0.AddMilliseconds(60000), Time = 0, Request = new HarRequest { Method = "GET", Url = "https://api.example.com/b" } }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P", new RecordPlanOptions { ThinkTime = true, MaxThinkTime = 5000 });

            Assert.Equal("5000", result.Plan.Rounds[0].Iterations[0].HttpRequests[1].ThinkTime);
        }

        [Fact]
        public void Convert_WithoutThinkTime_LeavesPageDelaysUnset()
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var har = new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry { ResourceType = "document", StartedDateTime = t0, Time = 10, Request = new HarRequest { Method = "GET", Url = "https://api.example.com/a" } },
                        new HarEntry { ResourceType = "document", StartedDateTime = t0.AddMilliseconds(5000), Time = 10, Request = new HarRequest { Method = "GET", Url = "https://api.example.com/b" } }
                    }
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");

            var iteration = Assert.Single(result.Plan.Rounds[0].Iterations);
            Assert.All(iteration.HttpRequests, page => Assert.True(string.IsNullOrEmpty(page.ThinkTime)));
            Assert.True(string.IsNullOrEmpty(iteration.StartupDelay));
        }

        [Fact]
        public void Convert_PagesKeepRecordedOrderAndRepeatedRequestsInOneJourney()
        {
            var start = DateTimeOffset.UtcNow;
            HarEntry entry(string path, int offset) => new()
            {
                ResourceType = "fetch", StartedDateTime = start.AddMilliseconds(offset), Time = 100,
                Request = new() { Method = "GET", Url = $"https://api.example.com/{path}" }
            };
            var har = new HarRoot
            {
                Log = new() { Entries = [entry("a", 2000), entry("a", 0), entry("b", 1000)] }
            };
            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P",
                new RecordPlanOptions { RequestCount = "3", ThinkTime = true });
            var journey = Assert.Single(Assert.Single(result.Plan.Rounds).Iterations);

            Assert.Null(journey.HttpRequest);
            Assert.Equal("3", journey.RequestCount);
            Assert.Equal(new[] { "https://api.example.com/a", "https://api.example.com/b", "https://api.example.com/a" },
                journey.HttpRequests.Select(page => page.URL));
            Assert.Equal(3, journey.HttpRequests.Select(page => page.Name).Distinct().Count());
            Assert.Equal(new[] { null, "900", "900" }, journey.HttpRequests.Select(page => page.ThinkTime));
        }

        [Theory]
        [InlineData(0, "0")]
        [InlineData(100, "0")]
        [InlineData(1000, "900")]
        [InlineData(3000000000L, "2147483647")]
        public void Convert_PageThinkTimeUsesPreviousKeptResponseAndStaysWithinSupportedRange(long offset, string? expected)
        {
            var start = DateTimeOffset.UtcNow;
            var har = new HarRoot
            {
                Log = new()
                {
                    Entries =
                    [
                        new() { ResourceType = "fetch", StartedDateTime = start, Time = 200,
                            Request = new() { Method = "GET", Url = "https://api.example.com/first" } },
                        new() { ResourceType = "fetch", StartedDateTime = start.AddMilliseconds(10), Time = 300,
                            Request = new() { Method = "GET", Url = "https://ignored.example.com/resource" } },
                        new() { ResourceType = "fetch", StartedDateTime = start.AddMilliseconds(offset + 100), Time = 0,
                            Request = new() { Method = "GET", Url = "https://api.example.com/last" } }
                    ]
                }
            };
            var result = new HarToPlanConverter().Convert(har,
                new CaptureFilter(onlyHosts: ["api.example.com"]), "P", new RecordPlanOptions { ThinkTime = true });

            Assert.Equal(expected, result.Plan.Rounds[0].Iterations[0].HttpRequests[1].ThinkTime);
        }

        [Theory]
        [InlineData("https://www.noon.com/_vs/st/mp-identity-api-configs/configs", false)]
        [InlineData("https://www.noon.com/_svc/order/session/get", false)]
        [InlineData("https://www.noon.com/_VS/configs", false)]
        [InlineData("https://www.noon.com/api/_vs/configs", true)]
        [InlineData("https://www.noon.com/products?next=/_vs/configs", true)]
        [InlineData("https://www.noon.com/_vs-other/configs", true)]
        [InlineData("/_vs/configs", false)]
        [InlineData("/products?next=/_vs/configs", true)]
        public void CaptureFilter_PathPrefixesMatchOnlyTheStartOfThePath(string url, bool keep)
        {
            var filter = new CaptureFilter(ignorePathStartsWith: ["  /_vs/  ", "/_svc/", "", " "]);
            var entry = new HarEntry { Request = new() { Method = "GET", Url = url }, ResourceType = "fetch" };

            Assert.Equal(keep, filter.ShouldKeep(entry));
        }

        [Fact]
        public void Convert_CombinesPathPrefixesAndSubstringsWithoutLosingOrderOrPacing()
        {
            var start = DateTimeOffset.UtcNow;
            HarEntry entry(string path, int offset, string method = "GET") => new()
            {
                ResourceType = "fetch", StartedDateTime = start.AddMilliseconds(offset), Time = 100,
                Request = new() { Method = method, Url = "https://www.noon.com" + path }
            };
            var har = new HarRoot
            {
                Log = new()
                {
                    Entries =
                    [
                        entry("/products", 0),
                        entry("/_vs/st/mp-identity-api-configs/configs", 1000),
                        entry("/_svc/telemetry/events", 2000),
                        entry("/api/events?name=adserver-api", 3000),
                        entry("/cart", 4000, "POST"),
                        entry("/checkout", 5000)
                    ]
                }
            };
            var filter = new CaptureFilter(ignorePaths: ["adserver-api"], ignorePathStartsWith: ["/_vs/", "/_svc/"]);

            var result = new HarToPlanConverter().Convert(har, filter, "P", new RecordPlanOptions { ThinkTime = true });
            var pages = Assert.Single(Assert.Single(result.Plan.Rounds).Iterations).HttpRequests;

            Assert.Equal(new[] { "https://www.noon.com/products", "https://www.noon.com/cart", "https://www.noon.com/checkout" },
                pages.Select(page => page.URL));
            Assert.Equal("POST", pages[1].HttpMethod);
            Assert.Equal("3900", pages[1].ThinkTime);
            Assert.Equal("900", pages[2].ThinkTime);
            Assert.True(new PlanValidator(result.Plan).Validate().IsValid);
        }

        [Theory]
        [InlineData("data:application/json,{}")]
        [InlineData("blob:https://api.example.com/resource")]
        [InlineData("wss://api.example.com/live")]
        [InlineData("file:///capture.json")]
        [InlineData("about:blank")]
        [InlineData("not a URL")]
        [InlineData("https://api.example.com\\resource")]
        [InlineData("//api.example.com/resource")]
        public void Convert_SkipsUnreplayableUrlsWithoutLosingLaterRequests(string url)
        {
            AssertUnreplayableUrlIsSkipped(url);
        }

        [Fact]
        public void Convert_SkipsHttpUrlsBeyondTheSupportedUriLength()
        {
            AssertUnreplayableUrlIsSkipped("https://api.example.com/collect?value=" + new string('a', 70000));
        }

        private static void AssertUnreplayableUrlIsSkipped(string url)
        {
            var start = DateTimeOffset.UtcNow;
            HarEntry entry(string requestUrl, int offset, int time) => new()
            {
                ResourceType = "fetch", StartedDateTime = start.AddMilliseconds(offset), Time = time,
                Request = new() { Method = "GET", Url = requestUrl }
            };
            var har = new HarRoot
            {
                Log = new()
                {
                    Entries =
                    [
                        entry("https://api.example.com/first", 0, 100),
                        entry(url, 200, 1000),
                        entry("https://api.example.com/last", 500, 0)
                    ]
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P",
                new RecordPlanOptions { ThinkTime = true });
            var pages = Assert.Single(Assert.Single(result.Plan.Rounds).Iterations).HttpRequests;

            Assert.Equal(new[] { "https://api.example.com/first", "https://api.example.com/last" },
                pages.Select(page => page.URL));
            Assert.Equal("400", pages[1].ThinkTime);
            Assert.True(new PlanValidator(result.Plan).Validate().IsValid);
        }

        [Theory]
        [InlineData("/api/resource")]
        [InlineData("${BaseUrl}/api/resource")]
        public void Convert_PreservesSupportedPathsAndBindings(string url)
        {
            var har = new HarRoot
            {
                Log = new()
                {
                    Entries = [new() { ResourceType = "fetch", Request = new() { Method = "GET", Url = url } }]
                }
            };

            var result = new HarToPlanConverter().Convert(har, new CaptureFilter(), "P");

            Assert.Equal(url, Assert.Single(Assert.Single(Assert.Single(result.Plan.Rounds).Iterations).HttpRequests).URL);
        }

        private static HarRoot HarWithHeaders(params (string Name, string Value)[] headers)
        {
            return new HarRoot
            {
                Log = new HarLog
                {
                    Entries = new List<HarEntry>
                    {
                        new HarEntry
                        {
                            ResourceType = "document",
                            Request = new HarRequest
                            {
                                Method = "GET",
                                Url = "https://api.example.com/",
                                Headers = headers.Select(h => new HarHeader { Name = h.Name, Value = h.Value }).ToList()
                            }
                        }
                    }
                }
            };
        }

        [Fact]
        public void Convert_IgnoreHeader_WildcardIsPrefix_PlainIsExact()
        {
            var har = HarWithHeaders(
                ("accept", "x"),
                ("sec-ch-ua", "y"),
                ("sec-ch-ua-mobile", "m"),
                ("sec-fetch-dest", "z"),
                ("cookie", "c"));

            // "sec-fetch-*" = prefix; "sec-ch-ua" = exact (must NOT drop sec-ch-ua-mobile); "cookie" = exact.
            var filter = new CaptureFilter(ignoreHeaders: new[] { "sec-fetch-*", "sec-ch-ua", "cookie" });
            var headers = new HarToPlanConverter().Convert(har, filter, "P")
                .Plan.Rounds[0].Iterations[0].HttpRequests[0].HttpHeaders;

            Assert.True(headers.ContainsKey("accept"));
            Assert.False(headers.ContainsKey("sec-fetch-dest"));    // prefix match
            Assert.False(headers.ContainsKey("sec-ch-ua"));          // exact match
            Assert.True(headers.ContainsKey("sec-ch-ua-mobile"));    // exact must not over-match
            Assert.False(headers.ContainsKey("cookie"));             // exact match
        }

        [Fact]
        public void Convert_MinimalHeaders_DropsFingerprintNoise_KeepsEssentials()
        {
            var har = HarWithHeaders(
                ("accept", "x"),
                ("user-agent", "ua"),
                ("cookie", "c"),
                ("sec-ch-ua", "y"),
                ("sec-fetch-dest", "z"),
                ("priority", "u=0"),
                ("upgrade-insecure-requests", "1"));

            var filter = new CaptureFilter(minimalHeaders: true);
            var headers = new HarToPlanConverter().Convert(har, filter, "P")
                .Plan.Rounds[0].Iterations[0].HttpRequests[0].HttpHeaders;

            Assert.True(headers.ContainsKey("accept"));
            Assert.True(headers.ContainsKey("user-agent"));
            Assert.True(headers.ContainsKey("cookie"));
            Assert.False(headers.ContainsKey("sec-ch-ua"));
            Assert.False(headers.ContainsKey("sec-fetch-dest"));
            Assert.False(headers.ContainsKey("priority"));
            Assert.False(headers.ContainsKey("upgrade-insecure-requests"));
        }
    }
}
