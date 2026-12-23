using ePriTrackerBackend.Services.Monitoring;

namespace ePriTrackerBackend.Extensions
{
    /// <summary>
    /// The four golden signals of the Admin page (latency, traffic, errors, saturation), measured inside the backend.
    /// Everything stays in memory for the last 60 minutes: no extra container, database table or disk file.
    /// </summary>
    public static class MonitoringServiceCollectionExtensions
    {
        public static IServiceCollection AddGoldenSignals(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<GoldenSignalsOptions>().Bind(configuration.GetSection(GoldenSignalsOptions.SectionName));
            services.AddSingleton<RequestMetrics>();
            services.AddSingleton<SaturationMetrics>();
            services.AddSingleton<IGoldenSignalsService, GoldenSignalsService>();
            services.AddHostedService<SaturationSampler>();
            return services;
        }

        /// <summary>Times every request. Call it first after builder.Build(), so the time covers all the other middleware.</summary>
        public static IApplicationBuilder UseGoldenSignals(this IApplicationBuilder app)
            => app.UseMiddleware<RequestMetricsMiddleware>();
    }
}
