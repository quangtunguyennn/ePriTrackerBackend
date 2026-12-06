using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    /// <summary>Recognises database errors the services handle on purpose.</summary>
    public static class DbErrors
    {
        /// <summary>
        /// The insert broke a unique index (another request saved the same product link / tracking row a moment earlier).
        /// SQL Server: 2601 (unique index), 2627 (unique constraint); SQLite (tests): "UNIQUE constraint failed".
        /// </summary>
        public static bool IsUniqueViolation(DbUpdateException ex)
        {
            var inner = ex?.InnerException;
            if (inner is SqlException sql) return sql.Number is 2601 or 2627;
            return inner != null && inner.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase);
        }
    }
}
