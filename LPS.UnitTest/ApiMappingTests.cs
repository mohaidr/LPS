using Apis.AutoMapper;
using Apis.Controllers;
using AutoMapper;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Entity;
using LPS.UI.Common.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using DomainHttpRequest = LPS.Domain.HttpRequest;

namespace LPS.UnitTest;

public class ApiMappingTests
{
    private static MapperConfiguration CreateConfiguration() =>
        new(configuration => configuration.AddProfile<LpsMappingProfile>(), NullLoggerFactory.Instance);

    [Fact]
    public void Profile_HasValidMappings()
    {
        CreateConfiguration().AssertConfigurationIsValid();
    }

    [Theory]
    [InlineData(RetryDelayStrategy.Fixed, null)]
    [InlineData(RetryDelayStrategy.Exponential, 11000)]
    public void Iterations_WithRetry_ReturnPolicyAsDto(RetryDelayStrategy strategy, int? maxDelay)
    {
        var iteration = CreateIteration(new RetryPolicy
        {
            If = "${LastResponse.StatusCode} >= 500",
            StopIf = "${LastResponse.StatusCode} = 400",
            MaxRetries = 5,
            Strategy = strategy,
            DelayInMs = 1000,
            MaxDelayInMs = maxDelay
        });

        var result = GetIterations(iteration);
        var dto = Assert.Single(Assert.IsAssignableFrom<IEnumerable<HttpIterationDto>>(result.Value));
        var retry = Assert.IsType<HttpRequestDto.RetryDto>(dto.HttpRequest.Retry);

        Assert.Equal(iteration.HttpRequest.Retry!.If, retry.If);
        Assert.Equal(iteration.HttpRequest.Retry.StopIf, retry.StopIf);
        Assert.Equal("5", retry.MaxRetries);
        Assert.Equal(strategy.ToString(), retry.Strategy);
        Assert.Equal("1000", retry.DelayInMs);
        Assert.Equal(maxDelay?.ToString(), retry.MaxDelayInMs);
        Assert.Equal("125", dto.HttpRequest.ThinkTime);
    }

    [Fact]
    public void Iterations_WithoutRetry_DoNotIntroducePolicy()
    {
        var result = GetIterations(CreateIteration(null));
        var dto = Assert.Single(Assert.IsAssignableFrom<IEnumerable<HttpIterationDto>>(result.Value));

        Assert.Null(dto.HttpRequest.Retry);
    }

    private static OkObjectResult GetIterations(HttpIteration iteration)
    {
        var runtimeEntityRegistryService = new Mock<IRuntimeEntityRegistryService>();
        runtimeEntityRegistryService.Setup(service => service.Query<HttpIteration>(It.IsAny<Func<HttpIteration, bool>?>()))
            .Returns([iteration]);
        var controller = new IterationsController(runtimeEntityRegistryService.Object, CreateConfiguration().CreateMapper());

        return Assert.IsType<OkObjectResult>(controller.GetAll());
    }

    private static HttpIteration CreateIteration(RetryPolicy? retry)
    {
        var logger = Mock.Of<LPS.Domain.Common.Interfaces.ILogger>();
        var operation = Mock.Of<IRuntimeOperationIdProvider>();
        var request = new DomainHttpRequest(new DomainHttpRequest.SetupCommand
        {
            Url = new URL("https://example.test"),
            HttpMethod = "GET",
            ThinkTime = 125,
            Retry = retry
        }, logger, operation);
        Assert.True(request.IsValid);
        var iteration = new HttpIteration(new HttpIteration.SetupCommand
        {
            Name = "RetryIteration",
            Mode = IterationMode.R,
            RequestCount = 1
        }, Mock.Of<IExpressionEvaluator>(), logger, operation);
        Assert.True(iteration.IsValid);
        iteration.SetHttpRequest(request);
        return iteration;
    }
}
