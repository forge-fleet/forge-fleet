using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261205082709_CommandBudgetExtension : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "ExtensionInputTokenLimit",
            schema: "control_plane",
            table: "commands",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ExtensionMaxConcurrentRequests",
            schema: "control_plane",
            table: "commands",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ExtensionOutputTokenLimit",
            schema: "control_plane",
            table: "commands",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ExtensionRequestLimit",
            schema: "control_plane",
            table: "commands",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ExtensionInputTokenLimit",
            schema: "control_plane",
            table: "commands");

        migrationBuilder.DropColumn(
            name: "ExtensionMaxConcurrentRequests",
            schema: "control_plane",
            table: "commands");

        migrationBuilder.DropColumn(
            name: "ExtensionOutputTokenLimit",
            schema: "control_plane",
            table: "commands");

        migrationBuilder.DropColumn(
            name: "ExtensionRequestLimit",
            schema: "control_plane",
            table: "commands");
    }
}
