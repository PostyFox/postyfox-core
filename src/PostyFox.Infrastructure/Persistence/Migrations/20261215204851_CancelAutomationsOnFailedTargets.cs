using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PostyFox.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261215204851_CancelAutomationsOnFailedTargets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Automations left pending on targets that failed before delivery (they never get a DueAt).
        migrationBuilder.Sql("""
            UPDATE post_target_automations AS a
            SET "Status" = 'Cancelled'
            FROM post_targets AS t
            WHERE a."PostTargetId" = t."Id"
              AND a."Status" = 'Pending'
              AND t."Status" IN ('Failed', 'Cancelled');
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Data fix only: nothing to undo.
    }
}
