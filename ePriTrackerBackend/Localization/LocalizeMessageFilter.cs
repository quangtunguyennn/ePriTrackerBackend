using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;

namespace ePriTrackerBackend.Localization
{
    /// <summary>
    /// Global filter: responses shaped like <c>new { message = "...", ... }</c> → "message" is translated by the request's Accept-Language.
    /// Controllers keep English sentences; the JSON shape does not change (same field names, same order). Only anonymous objects
    /// with a string "message" property are handled – DTOs and other data pass through untouched.
    /// </summary>
    public sealed class LocalizeMessageFilter : IAsyncResultFilter
    {
        private readonly IStringLocalizer<SharedMessages> _localizer;

        public LocalizeMessageFilter(IStringLocalizer<SharedMessages> localizer)
        {
            _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        }

        public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.Result is ObjectResult result && result.Value != null)
            {
                var localized = Localize(result.Value, _localizer);
                if (!ReferenceEquals(localized, result.Value)) result.Value = localized;
            }
            return next();
        }

        /// <summary>Anonymous object with "message" → Dictionary with the same fields and the translated message; anything else is returned as is.</summary>
        public static object Localize(object value, IStringLocalizer localizer)
        {
            var type = value.GetType();
            if (!IsAnonymous(type)) return value;

            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            var message = properties.FirstOrDefault(p => p.Name == "message" && p.PropertyType == typeof(string));
            if (message == null) return value;

            var copy = new Dictionary<string, object>(properties.Length);
            foreach (var property in properties)
            {
                object current = property.GetValue(value);
                copy[property.Name] = property == message ? MessageTranslator.Translate(localizer, (string)current) : current;
            }
            return copy;
        }

        private static bool IsAnonymous(Type type)
            => type.IsDefined(typeof(CompilerGeneratedAttribute), false) && type.Name.Contains("AnonymousType");
    }
}
