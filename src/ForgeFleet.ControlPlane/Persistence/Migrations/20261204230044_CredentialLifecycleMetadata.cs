using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204230044_CredentialLifecycleMetadata : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CredentialExpiresAt",
            schema: "control_plane",
            table: "agent_runs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "CredentialInputTokenLimit",
            schema: "control_plane",
            table: "agent_runs",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CredentialMaxConcurrentRequests",
            schema: "control_plane",
            table: "agent_runs",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "CredentialOutputTokenLimit",
            schema: "control_plane",
            table: "agent_runs",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CredentialRequestLimit",
            schema: "control_plane",
            table: "agent_runs",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CredentialExpiresAt",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CredentialInputTokenLimit",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CredentialMaxConcurrentRequests",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CredentialOutputTokenLimit",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CredentialRequestLimit",
            schema: "control_plane",
            table: "agent_runs");
    }
}
