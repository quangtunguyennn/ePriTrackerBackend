using ePriTrackerBackend.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace ePriTrackerBackend.Tests
{
    /// <summary>CORS only allows the configured frontend origins; a missing or unsafe setting on a server stops the app.</summary>
    public class CorsConfigurationTests
    {
        private sealed class Env(string name) : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = name;
            public string ApplicationName { get; set; } = "test";
            public string ContentRootPath { get; set; } = "";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        private static IConfiguration Config(params string[] origins)
            => new ConfigurationBuilder().AddInMemoryCollection(
                origins.Select((o, i) => new KeyValuePair<string, string?>($"Cors:AllowedOrigins:{i}", o))).Build();

        [Fact]
        public void ConfiguredOrigins_AreNormalised()
        {
            var origins = CorsConfiguration.GetAllowedOrigins(Config("https://epritracker.example.com/", " https://www.epritracker.example.com ", "https://epritracker.example.com"), new Env(Environments.Production));

            Assert.Equal(new[] { "https://epritracker.example.com", "https://www.epritracker.example.com" }, origins);
        }

        [Fact]
        public void MissingOrigins_OnServer_StopsTheApp()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => CorsConfiguration.GetAllowedOrigins(Config(), new Env(Environments.Production)));
            Assert.Contains("Cors__AllowedOrigins__0", ex.Message);
        }

        [Fact]
        public void MissingOrigins_OnDevMachine_IsAllowed()
            => Assert.Empty(CorsConfiguration.GetAllowedOrigins(Config(), new Env(Environments.Development)));

        [Theory]
        [InlineData("*")]
        [InlineData("epritracker.example.com")]          // no scheme
        [InlineData("https://epritracker.example.com/app")]  // path
        [InlineData("ftp://epritracker.example.com")]
        public void UnsafeOrInvalidOrigin_IsRejected(string origin)
            => Assert.Throws<InvalidOperationException>(() => CorsConfiguration.GetAllowedOrigins(Config(origin), new Env(Environments.Production)));

        [Fact]
        public void DevelopmentSettings_AllowTheViteDevServer()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ePriTrackerBackend", "appsettings.Development.json");
            var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(path)).Build();

            Assert.Contains("http://localhost:5173", CorsConfiguration.GetAllowedOrigins(config, new Env(Environments.Development)));
        }
    }
}
