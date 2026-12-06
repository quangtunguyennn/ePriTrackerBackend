using System.IO.Compression;
using ePriTrackerBackend.Hubs;
using Microsoft.AspNetCore.ResponseCompression;

namespace ePriTrackerBackend.Extensions
{
    /// <summary>
    /// Compresses API responses (Brotli, else Gzip) for browsers that accept it – JSON usually shrinks to 15–30%.
    /// - Fastest level: CPU is the backend's bottleneck under load, and the fastest level still gives most of the saving.
    /// - Not for /api/auth (responses carry tokens and one-time codes: compressing secrets next to user input over HTTPS is
    ///   what the BREACH attack exploits) nor the SignalR hub.
    /// - Behind Nginx, compression can be done by Nginx instead (see DEPLOY.md); doing it in both places is harmless
    ///   (Nginx does not compress an already compressed response).
    /// </summary>
    public static class ResponseCompressionConfiguration
    {
        public static IServiceCollection AddApiResponseCompression(this IServiceCollection services)
        {
            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.Providers.Add<BrotliCompressionProvider>();
                options.Providers.Add<GzipCompressionProvider>();
            });
            services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
            services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
            return services;
        }

        /// <summary>Paths whose responses are never compressed.</summary>
        public static bool IsExcluded(PathString path)
            => path.StartsWithSegments("/api/auth") || path.StartsWithSegments(NotificationHub.Path);

        public static IApplicationBuilder UseApiResponseCompression(this IApplicationBuilder app)
            => app.UseWhen(context => !IsExcluded(context.Request.Path), branch => branch.UseResponseCompression());
    }
}
