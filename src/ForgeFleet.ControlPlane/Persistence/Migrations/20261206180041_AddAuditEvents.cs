using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261206180041_AddAuditEvents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "audit_events",
            schema: "control_plane",
            columns: table => new
            {
                AuditEventId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<long>(type: "bigint", nullable: true),
                ActorId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Capability = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                RunId = table.Column<long>(type: "bigint", nullable: true),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Reason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_events", x => x.AuditEventId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_ProjectId_AuditEventId",
            schema: "control_plane",
            table: "audit_events",
            columns: new[] { "ProjectId", "AuditEventId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "audit_events",
            schema: "control_plane");
    }
}
