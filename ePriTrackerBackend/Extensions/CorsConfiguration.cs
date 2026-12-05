namespace ePriTrackerBackend.Extensions
{
    /// <summary>
    /// CORS: only the frontend origins listed in "Cors:AllowedOrigins" may call the API from a browser.
    /// - Dev machine: appsettings.Development.json lists the Vite dev server (http://localhost:5173).
    /// - Server: set the environment variables <c>Cors__AllowedOrigins__0=https://your-domain</c>, <c>Cors__AllowedOrigins__1=...</c>.
    /// Missing outside Development → the app refuses to start with clear instructions (a forgotten setting must not silently block or open the API).
    /// The JWT travels in the Authorization header (no cookies), so credentials are not allowed.
    /// </summary>
    public static class CorsConfiguration
    {
        public const string PolicyName = "Frontend";
        public const string AllowedOriginsKey = "Cors:AllowedOrigins";

        public static IServiceCollection AddFrontendCors(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            string[] origins = GetAllowedOrigins(configuration, environment);
            services.AddCors(options => options.AddPolicy(PolicyName, policy => policy
                .WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod()));
            return services;
        }

        /// <exception cref="InvalidOperationException">No valid origin configured outside Development.</exception>
        public static string[] GetAllowedOrigins(IConfiguration configuration, IHostEnvironment environment)
        {
            string[] origins = (configuration.GetSection(AllowedOriginsKey).Get<string[]>() ?? Array.Empty<string>())
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Select(o => o.Trim().TrimEnd('/'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (string origin in origins)
            {
                if (origin == "*" || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.AbsolutePath != "/")
                    throw new InvalidOperationException($"\"{AllowedOriginsKey}\" contains an invalid origin \"{origin}\". Use the frontend address only, e.g. https://epritracker.example.com (no path, no \"*\").");
            }

            if (origins.Length == 0 && !environment.IsDevelopment())
                throw new InvalidOperationException($"\"{AllowedOriginsKey}\" is not configured. Set the frontend address with the environment variable Cors__AllowedOrigins__0=https://your-frontend-domain.");

            return origins;
        }
    }
}
