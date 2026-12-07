using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261207175704_AddObservabilityIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_leases_EndedAt",
            schema: "control_plane",
            table: "leases",
            column: "EndedAt",
            filter: "\"EndedAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_CreatedAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "CreatedAt",
            filter: "\"State\" = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_FinishedAt_CleanupCompletedAt",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "FinishedAt", "CleanupCompletedAt" },
            filter: "\"CleanupCompletedAt\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_leases_EndedAt",
            schema: "control_plane",
            table: "leases");

        migrationBuilder.DropIndex(
            name: "IX_agent_runs_CreatedAt",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropIndex(
            name: "IX_agent_runs_FinishedAt_CleanupCompletedAt",
            schema: "control_plane",
            table: "agent_runs");
    }
}
