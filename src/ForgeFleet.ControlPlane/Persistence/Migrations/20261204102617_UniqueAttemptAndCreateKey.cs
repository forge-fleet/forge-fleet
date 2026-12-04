using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204102617_UniqueAttemptAndCreateKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CreateIdempotencyKey",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_AttemptId",
            schema: "control_plane",
            table: "agent_runs",
            column: "AttemptId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_AttemptId",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CreateIdempotencyKey",
            schema: "control_plane",
            table: "agent_runs");
    }
}
