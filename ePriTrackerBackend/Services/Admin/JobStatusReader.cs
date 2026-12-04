using ePriTrackerBackend.Models.DTOs;
using Hangfire;
using Hangfire.Storage;

namespace ePriTrackerBackend.Services.Admin
{
    /// <summary>Reads background job status – separated from Hangfire so tests do not need a Hangfire storage.</summary>
    public interface IJobStatusReader
    {
        IReadOnlyList<RecurringJobStatusDTO> GetRecurringJobs();
        JobCountsDTO GetJobCounts();
    }

    /// <summary>Reads from the Hangfire storage in use (SQL Server) – same data as the /hangfire dashboard.</summary>
    public class HangfireJobStatusReader : IJobStatusReader
    {
        public IReadOnlyList<RecurringJobStatusDTO> GetRecurringJobs()
        {
            using var connection = JobStorage.Current.GetConnection();
            return connection.GetRecurringJobs()
                .OrderBy(j => j.Id)
                .Select(j => new RecurringJobStatusDTO
                {
                    Id = j.Id,
                    Cron = j.Cron,
                    LastExecution = AsUtc(j.LastExecution),
                    LastState = j.LastJobState,
                    NextExecution = AsUtc(j.NextExecution),
                    Error = j.Error
                })
                .ToList();
        }

        public JobCountsDTO GetJobCounts()
        {
            var stats = JobStorage.Current.GetMonitoringApi().GetStatistics();
            return new JobCountsDTO
            {
                Succeeded = stats.Succeeded,
                Failed = stats.Failed,
                Processing = stats.Processing,
                Enqueued = stats.Enqueued,
                Scheduled = stats.Scheduled
            };
        }

        // Hangfire stores UTC times as DateTime
        private static DateTimeOffset? AsUtc(DateTime? value)
            => value.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)) : null;
    }
}
