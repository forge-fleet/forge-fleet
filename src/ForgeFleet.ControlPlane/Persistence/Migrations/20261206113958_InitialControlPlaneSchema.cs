using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261206113958_InitialControlPlaneSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "control_plane");

        migrationBuilder.CreateTable(
            name: "projects",
            schema: "control_plane",
            columns: table => new
            {
                ProjectId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerActorId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_projects", x => x.ProjectId);
            });

        migrationBuilder.CreateTable(
            name: "workers",
            schema: "control_plane",
            columns: table => new
            {
                WorkerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Capabilities = table.Column<string[]>(type: "text[]", nullable: false),
                EgressPolicyRevision = table.Column<long>(type: "bigint", nullable: true),
                DeregisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workers", x => x.WorkerId);
            });

        migrationBuilder.CreateTable(
            name: "agent_runs",
            schema: "control_plane",
            columns: table => new
            {
                RunId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<long>(type: "bigint", nullable: false),
                TaskId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                AgentId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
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
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                TerminationReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                GraceExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CredentialExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CredentialRequestLimit = table.Column<int>(type: "integer", nullable: true),
                CredentialMaxConcurrentRequests = table.Column<int>(type: "integer", nullable: true),
                CredentialInputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                CredentialOutputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                CreateIdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_runs", x => x.RunId);
                table.ForeignKey(
                    name: "FK_agent_runs_projects_ProjectId",
                    column: x => x.ProjectId,
                    principalSchema: "control_plane",
                    principalTable: "projects",
                    principalColumn: "ProjectId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "agent_events",
            schema: "control_plane",
            columns: table => new
            {
                EventId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                RunId = table.Column<long>(type: "bigint", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PayloadJson = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_events", x => x.EventId);
                table.ForeignKey(
                    name: "FK_agent_events_agent_runs_RunId",
                    column: x => x.RunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "commands",
            schema: "control_plane",
            columns: table => new
            {
                CommandId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                RunId = table.Column<long>(type: "bigint", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                IdempotencyKey = table.Column<string>(type: "text", nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ActorId = table.Column<string>(type: "text", nullable: false),
                ExpectedRunVersion = table.Column<long>(type: "bigint", nullable: false),
                Mode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Message = table.Column<string>(type: "text", nullable: true),
                GracePeriodTicks = table.Column<long>(type: "bigint", nullable: true),
                FinalizationActions = table.Column<int[]>(type: "integer[]", nullable: false),
                ExtensionInputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                ExtensionOutputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                ExtensionRequestLimit = table.Column<int>(type: "integer", nullable: true),
                ExtensionMaxConcurrentRequests = table.Column<int>(type: "integer", nullable: true),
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
                table.ForeignKey(
                    name: "FK_commands_agent_runs_RunId",
                    column: x => x.RunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "leases",
            schema: "control_plane",
            columns: table => new
            {
                LeaseId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                RunId = table.Column<long>(type: "bigint", nullable: false),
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
                table.ForeignKey(
                    name: "FK_leases_agent_runs_RunId",
                    column: x => x.RunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "command_deliveries",
            schema: "control_plane",
            columns: table => new
            {
                CommandId = table.Column<long>(type: "bigint", nullable: false),
                LeaseEpoch = table.Column<long>(type: "bigint", nullable: false),
                RunId = table.Column<long>(type: "bigint", nullable: false),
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
                table.ForeignKey(
                    name: "FK_command_deliveries_agent_runs_RunId",
                    column: x => x.RunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_command_deliveries_commands_CommandId",
                    column: x => x.CommandId,
                    principalSchema: "control_plane",
                    principalTable: "commands",
                    principalColumn: "CommandId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_agent_events_RunId_Sequence",
            schema: "control_plane",
            table: "agent_events",
            columns: new[] { "RunId", "Sequence" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_AttemptId",
            schema: "control_plane",
            table: "agent_runs",
            column: "AttemptId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_ProjectId",
            schema: "control_plane",
            table: "agent_runs",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_command_deliveries_RunId_LeaseEpoch",
            schema: "control_plane",
            table: "command_deliveries",
            columns: new[] { "RunId", "LeaseEpoch" });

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
            columns: new[] { "RunId", "Sequence" },
            unique: true);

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

        migrationBuilder.CreateIndex(
            name: "IX_projects_OwnerActorId",
            schema: "control_plane",
            table: "projects",
            column: "OwnerActorId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_events",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "command_deliveries",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "leases",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "workers",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "commands",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "agent_runs",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "projects",
            schema: "control_plane");
    }
}
