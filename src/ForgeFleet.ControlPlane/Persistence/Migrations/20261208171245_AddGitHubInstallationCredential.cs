using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261208171245_AddGitHubInstallationCredential : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "GitHubTokenCiphertext",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "GitHubTokenExpiresAt",
            schema: "control_plane",
            table: "agent_runs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_GitHubTokenExpiresAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "GitHubTokenExpiresAt",
            filter: "\"GitHubTokenExpiresAt\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_GitHubTokenExpiresAt",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "GitHubTokenCiphertext",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "GitHubTokenExpiresAt",
            schema: "control_plane",
            table: "agent_runs");
    }
}
