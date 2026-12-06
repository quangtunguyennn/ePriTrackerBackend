using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ePriTrackerBackend.Migrations
{
    /// <summary>
    /// READ COMMITTED reads use row versions (the last committed data) instead of shared locks.
    /// Without it, the tracking list (Item JOIN Product) and the price job saving the crawl schedule of 50 products in one
    /// transaction lock each other's rows in opposite order → SQL Server deadlock, the list request fails with a 500 and the
    /// requests piling up behind it stall the API for tens of seconds (k6 mixed test, 06/12/2026: 6.31% errors → 0%).
    /// Database setting only – no model change. SQL Server only: the tests (SQLite) skip it.
    /// </summary>
    public partial class EnableReadCommittedSnapshot : Migration
    {
        private const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider != SqlServer) return;
            // ALTER DATABASE cannot run inside a transaction; ROLLBACK IMMEDIATE closes the other connections to switch the setting
            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;",
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider != SqlServer) return;
            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE;",
                suppressTransaction: true);
        }
    }
}
