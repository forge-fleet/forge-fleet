using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204142740_CommandDelivery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "command_deliveries",
            schema: "control_plane",
            columns: table => new
            {
                CommandId = table.Column<string>(type: "text", nullable: false),
                LeaseEpoch = table.Column<long>(type: "bigint", nullable: false),
                RunId = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Attempt = table.Column<int>(type: "integer", nullable: false),
                DeliveredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Result = table.Column<string>(type: "text", nullable: true),
                ErrorCode = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_command_deliveries", x => new { x.CommandId, x.LeaseEpoch });
            });

        migrationBuilder.CreateIndex(
            name: "IX_command_deliveries_RunId_LeaseEpoch",
            schema: "control_plane",
            table: "command_deliveries",
            columns: new[] { "RunId", "LeaseEpoch" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "command_deliveries",
            schema: "control_plane");
    }
}
