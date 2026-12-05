namespace ePriTrackerBackend.Controllers
{
    /// <summary>
    /// Decides which exception message may be shown to the client.
    /// Business errors thrown by the services (plain <see cref="Exception"/>, <see cref="ArgumentException"/>,
    /// <see cref="InvalidOperationException"/> – e.g. "Invalid product link or unsupported platform.") keep their message, as before.
    /// Anything else (database, network, null reference…) may contain internal details (server names, SQL, stack hints):
    /// it is logged and replaced by a generic sentence.
    /// </summary>
    public static class ClientErrors
    {
        public const string GenericMessage = "Something went wrong. Please try again later.";

        public static string MessageFor(Exception ex, HttpContext httpContext)
        {
            if (IsBusinessError(ex)) return ex.Message;

            var logger = httpContext?.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("ePriTrackerBackend.Controllers.ClientErrors");
            logger?.LogError(ex, "Unexpected error on {Method} {Path}", httpContext?.Request.Method, httpContext?.Request.Path.Value);
            return GenericMessage;
        }

        public static bool IsBusinessError(Exception ex)
            => ex.GetType() == typeof(Exception) || ex.GetType() == typeof(ArgumentException) || ex.GetType() == typeof(InvalidOperationException);
    }
}
