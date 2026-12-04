using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204154319_AgentEventLog : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "agent_events",
            schema: "control_plane",
            columns: table => new
            {
                EventId = table.Column<string>(type: "text", nullable: false),
                RunId = table.Column<string>(type: "text", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PayloadJson = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_events", x => x.EventId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_agent_events_RunId_Sequence",
            schema: "control_plane",
            table: "agent_events",
            columns: new[] { "RunId", "Sequence" },
            unique: true);

        // The outbox was this history in waiting: every row was an event with no other reader. It is
        // projected into the event log rather than dropped, so a run accepted before this change keeps
        // its history. Sequence is assigned per run from the outbox id, which was monotone, and every
        // existing row was written by the platform, so its source is Observed. ADR-0023.
        migrationBuilder.Sql(
            """
            INSERT INTO control_plane.agent_events ("EventId", "RunId", "Sequence", "Type", "Source", "OccurredAt", "PayloadJson")
            SELECT 'evt-' || o."Id"::text,
                   o."RunId",
                   ROW_NUMBER() OVER (PARTITION BY o."RunId" ORDER BY o."Id"),
                   o."EventType",
                   'Observed',
                   o."OccurredAt",
                   o."PayloadJson"
            FROM control_plane.outbox o;
            """);

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "control_plane");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_events",
            schema: "control_plane");

        migrationBuilder.CreateTable(
            name: "outbox",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                DispatchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PayloadJson = table.Column<string>(type: "text", nullable: false),
                RunId = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_outbox", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_DispatchedAt",
            schema: "control_plane",
            table: "outbox",
            column: "DispatchedAt");
    }
}
