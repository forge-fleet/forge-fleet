using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201122436_InitialControlPlaneSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "control_plane");

        migrationBuilder.CreateTable(
            name: "agent_runs",
            schema: "control_plane",
            columns: table => new
            {
                RunId = table.Column<string>(type: "text", nullable: false),
                TaskId = table.Column<string>(type: "text", nullable: false),
                AgentId = table.Column<string>(type: "text", nullable: false),
                AttemptId = table.Column<string>(type: "text", nullable: false),
                WorkspaceId = table.Column<string>(type: "text", nullable: true),
                RuntimeSessionId = table.Column<string>(type: "text", nullable: true),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                CleanupStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                LeaseEpoch = table.Column<long>(type: "bigint", nullable: false),
                Deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_runs", x => x.RunId);
            });

        migrationBuilder.CreateTable(
            name: "commands",
            schema: "control_plane",
            columns: table => new
            {
                CommandId = table.Column<string>(type: "text", nullable: false),
                RunId = table.Column<string>(type: "text", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                IdempotencyKey = table.Column<string>(type: "text", nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ActorId = table.Column<string>(type: "text", nullable: false),
                ExpectedRunVersion = table.Column<long>(type: "bigint", nullable: false),
                Mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Message = table.Column<string>(type: "text", nullable: true),
                GracePeriodTicks = table.Column<long>(type: "bigint", nullable: true),
                FinalizationActions = table.Column<int[]>(type: "integer[]", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Rejected = table.Column<bool>(type: "boolean", nullable: false),
                ConflictReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                RejectionReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                ResultingState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_commands", x => x.CommandId);
            });

        migrationBuilder.CreateTable(
            name: "outbox",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                RunId = table.Column<string>(type: "text", nullable: false),
                EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                PayloadJson = table.Column<string>(type: "text", nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DispatchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_outbox", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_commands_RunId_IdempotencyKey",
            schema: "control_plane",
            table: "commands",
            columns: new[] { "RunId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_commands_RunId_Sequence",
            schema: "control_plane",
            table: "commands",
            columns: ["RunId", "Sequence"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_outbox_DispatchedAt",
            schema: "control_plane",
            table: "outbox",
            column: "DispatchedAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_runs",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "commands",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "control_plane");
    }
}
