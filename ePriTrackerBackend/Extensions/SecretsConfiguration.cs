using System.Text;

namespace ePriTrackerBackend.Extensions
{
    /// <summary>
    /// Reads secret values. NEVER put them in appsettings.json (that file is on GitHub):
    /// - Dev machine: User Secrets – <c>dotnet user-secrets set "JwtSettings:SecretKey" "..."</c> (run in the project folder).
    /// - Server: environment variables, e.g. <c>JwtSettings__SecretKey</c>, <c>YouTubeApiKey</c>, <c>SmtpSettings__Password</c>.
    /// Missing JWT key → the app cannot start (clear error); missing YouTube / SMTP → that feature is disabled, the rest still runs.
    /// </summary>
    public static class SecretsConfiguration
    {
        public const string JwtSecretKey = "JwtSettings:SecretKey";
        public const string YouTubeApiKey = "YouTubeApiKey";
        public const string SmtpPassword = "SmtpSettings:Password";

        /// <summary>HMAC-SHA256 needs a key of at least 256 bits.</summary>
        public const int MinJwtKeyBytes = 32;

        public const int DefaultTokenLifetimeMinutes = 60;

        /// <exception cref="InvalidOperationException">Not configured or the key is too short.</exception>
        public static byte[] GetJwtSigningKey(IConfiguration configuration)
        {
            string key = configuration?[JwtSecretKey];
            if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < MinJwtKeyBytes)
            {
                throw new InvalidOperationException(
                    $"\"{JwtSecretKey}\" is not configured (at least {MinJwtKeyBytes} bytes required). " +
                    "Dev machine: run in the ePriTrackerBackend folder: dotnet user-secrets set \"JwtSettings:SecretKey\" \"<long random string>\". " +
                    "Server: set the environment variable JwtSettings__SecretKey.");
            }
            return Encoding.UTF8.GetBytes(key);
        }

        /// <summary>"JwtSettings:DurationInMinutes", limited to 5 minutes – 1 day; missing / invalid → 60 minutes.</summary>
        public static int GetTokenLifetimeMinutes(IConfiguration configuration)
        {
            if (!int.TryParse(configuration?["JwtSettings:DurationInMinutes"], out int minutes) || minutes <= 0)
                return DefaultTokenLifetimeMinutes;
            return Math.Clamp(minutes, 5, 1440);
        }

        public static bool HasValue(IConfiguration configuration, string key)
            => !string.IsNullOrWhiteSpace(configuration?[key]);

        /// <summary>Path of secrets.json (User Secrets) of the assembly containing <typeparamref name="TMarker"/>; null if no UserSecretsId is declared.</summary>
        public static string UserSecretsPath<TMarker>()
        {
            var attribute = typeof(TMarker).Assembly
                .GetCustomAttributes(typeof(Microsoft.Extensions.Configuration.UserSecrets.UserSecretsIdAttribute), false)
                .OfType<Microsoft.Extensions.Configuration.UserSecrets.UserSecretsIdAttribute>().FirstOrDefault();
            if (attribute == null) return null;
            try { return Microsoft.Extensions.Configuration.UserSecrets.PathHelper.GetSecretsPathFromSecretsId(attribute.UserSecretsId); }
            catch (InvalidOperationException) { return null; }
        }

        /// <summary>
        /// Dev machine without a JWT key (or with a key that is too short) → generate 64 random bytes and save them to User Secrets (other keys are kept)
        /// to reuse next time, and use it right away for this run. Development only – servers must still set the environment variable.
        /// </summary>
        /// <returns>true if a new key was just generated.</returns>
        public static bool EnsureDevelopmentJwtKey(IConfigurationManager configuration, IHostEnvironment environment, string secretsFilePath)
        {
            if (configuration == null || environment == null || !environment.IsDevelopment()) return false;
            string current = configuration[JwtSecretKey];
            if (!string.IsNullOrWhiteSpace(current) && Encoding.UTF8.GetByteCount(current) >= MinJwtKeyBytes) return false;

            string key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
            if (!string.IsNullOrEmpty(secretsFilePath))
            {
                try
                {
                    SaveToSecretsFile(secretsFilePath, JwtSecretKey, key);
                    Console.WriteLine($"[Secrets] Generated JwtSettings:SecretKey for this dev machine and saved it to User Secrets ({secretsFilePath}).");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Text.Json.JsonException)
                {
                    // Could not write (e.g. secrets.json has a syntax error – not overwritten so other keys are not lost) → the key is only used for this run
                    Console.WriteLine($"[Secrets] Could not save the JWT key to User Secrets ({ex.Message}) – using a temporary key; after a restart users must sign in again.");
                }
            }
            configuration.AddInMemoryCollection(new Dictionary<string, string> { [JwtSecretKey] = key });
            return true;
        }

        /// <summary>Writes one key to secrets.json in the same format as "dotnet user-secrets" (flat "A:B" keys), keeping other keys.</summary>
        private static void SaveToSecretsFile(string path, string name, string value)
        {
            var root = new System.Text.Json.Nodes.JsonObject();
            if (File.Exists(path))
            {
                string text = File.ReadAllText(path);
                if (!string.IsNullOrWhiteSpace(text))
                    root = System.Text.Json.Nodes.JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    }) as System.Text.Json.Nodes.JsonObject
                        ?? throw new System.Text.Json.JsonException("secrets.json is not a JSON object");
            }

            // Remove the old nested form (if any) so the value lives in one place only
            int colon = name.IndexOf(':');
            if (colon > 0 && root[name.Substring(0, colon)] is System.Text.Json.Nodes.JsonObject section)
                section.Remove(name.Substring(colon + 1));
            root[name] = value;

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
