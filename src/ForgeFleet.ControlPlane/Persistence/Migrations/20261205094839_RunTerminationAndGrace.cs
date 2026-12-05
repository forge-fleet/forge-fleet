using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261205094839_RunTerminationAndGrace : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "GraceExpiresAt",
            schema: "control_plane",
            table: "agent_runs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TerminationReason",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(48)",
            maxLength: 48,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "GraceExpiresAt",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "TerminationReason",
            schema: "control_plane",
            table: "agent_runs");
    }
}
