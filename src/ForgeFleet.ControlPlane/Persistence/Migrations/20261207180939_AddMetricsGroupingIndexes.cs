using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261207180939_AddMetricsGroupingIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_State_CleanupStatus",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "State", "CleanupStatus" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_State_CleanupStatus",
            schema: "control_plane",
            table: "agent_runs");
    }
}
