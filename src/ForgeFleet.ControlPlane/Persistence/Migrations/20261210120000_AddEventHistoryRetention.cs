using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210120000_AddEventHistoryRetention : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Null means no event has aged out. The sweep advances it to the highest deleted sequence, so
        // the history read can say "history expires" instead of returning an empty list and the next
        // append cannot reuse a number. SPEC §12.3, ADR-0042.
        migrationBuilder.AddColumn<long>(
            name: "EventHistoryPrunedThroughSequence",
            schema: "control_plane",
            table: "agent_runs",
            type: "bigint",
            nullable: true);

        // Retention selects finished runs by FinishedAt, and the existing composite index is filtered
        // to completed cleanup. A partial index on FinishedAt alone keeps the sweep off a table scan.
        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_FinishedAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "FinishedAt",
            filter: "\"FinishedAt\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_FinishedAt",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "EventHistoryPrunedThroughSequence",
            schema: "control_plane",
            table: "agent_runs");
    }
}
