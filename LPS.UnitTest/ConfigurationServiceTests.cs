using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LPS.UI.Core.Services;
using Xunit;

namespace LPS.UnitTest
{
    public class ConfigurationServiceTests : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("lps-configuration-tests-").FullName;

        [Fact]
        public void TrySaveConfiguration_ReportsSuccessAfterWritingTheConfiguration()
        {
            var path = Path.Combine(_directory, "plan.json");

            var saved = ConfigurationService.TrySaveConfiguration(path,
                new Dictionary<string, string> { ["name"] = "Recorded" });

            Assert.True(saved);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("Recorded", json.RootElement.GetProperty("name").GetString());
        }

        [Theory]
        [InlineData("plan.unsupported", false)]
        [InlineData("plan.json", true)]
        public void TrySaveConfiguration_ReportsFailureWhenTheConfigurationCannotBeWritten(string name, bool directory)
        {
            var path = Path.Combine(_directory, name);
            if (directory)
                Directory.CreateDirectory(path);

            var saved = ConfigurationService.TrySaveConfiguration(path,
                new Dictionary<string, string> { ["name"] = "Recorded" });

            Assert.False(saved);
            Assert.False(File.Exists(path));
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
