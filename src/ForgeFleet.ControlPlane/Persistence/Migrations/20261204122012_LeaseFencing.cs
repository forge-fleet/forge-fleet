using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204122012_LeaseFencing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "leases",
            schema: "control_plane",
            columns: table => new
            {
                LeaseId = table.Column<string>(type: "text", nullable: false),
                RunId = table.Column<string>(type: "text", nullable: false),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                WorkerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                LeaseEpoch = table.Column<long>(type: "bigint", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_leases", x => x.LeaseId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_leases_RunId",
            schema: "control_plane",
            table: "leases",
            column: "RunId",
            unique: true,
            filter: "\"EndedAt\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_leases_RunId_EndedAt",
            schema: "control_plane",
            table: "leases",
            columns: new[] { "RunId", "EndedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_leases_WorkerId",
            schema: "control_plane",
            table: "leases",
            column: "WorkerId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "leases",
            schema: "control_plane");
    }
}
