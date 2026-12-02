using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ePriTrackerBackend.Migrations
{
    /// <inheritdoc />
    public partial class EnsureDefaultUserRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                IF NOT EXISTS (
                    SELECT 1 FROM [Role] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [RoleName] COLLATE Latin1_General_100_BIN2 = N'User'
                      AND DATALENGTH([RoleName]) = DATALENGTH(N'User')
                )
                    INSERT INTO [Role] ([RoleName]) VALUES (N'User');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The role may have existed before this migration or be assigned to users.
        }
    }
}
