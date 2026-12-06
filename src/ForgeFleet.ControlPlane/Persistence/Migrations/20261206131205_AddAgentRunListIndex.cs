using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <summary>
/// Replaces the single-column <c>ProjectId</c> index on <c>agent_runs</c> with the composite
/// <c>(ProjectId, RunId)</c> index the run list pages on. The project predicate is the prefix, so it still
/// serves every read that filters by project alone, while the trailing run id lets the list descend a
/// project's runs by cursor without a sort. Append-only: this follows the initial schema and is never
/// squashed (ADR-0030, ADR-0032). SPEC §12.3.
/// </summary>
public partial class _20261206131205_AddAgentRunListIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_ProjectId",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_ProjectId_RunId",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "ProjectId", "RunId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_ProjectId_RunId",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_ProjectId",
            schema: "control_plane",
            table: "agent_runs",
            column: "ProjectId");
    }
}
