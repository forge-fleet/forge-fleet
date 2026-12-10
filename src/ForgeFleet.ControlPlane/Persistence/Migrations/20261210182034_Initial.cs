using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210182034_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "control_plane");

        migrationBuilder.CreateTable(
            name: "AspNetRoles",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                NormalizedName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ConcurrencyStamp = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetRoles", x => x.Id);
            });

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
            name: "AspNetRoleClaims",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                RoleId = table.Column<string>(type: "text", nullable: false),
                ClaimType = table.Column<string>(type: "text", nullable: true),
                ClaimValue = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetRoleClaims", x => x.Id);
                table.ForeignKey(
                    name: "FK_AspNetRoleClaims_AspNetRoles_RoleId",
                    column: x => x.RoleId,
                    principalSchema: "control_plane",
                    principalTable: "AspNetRoles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "tasks",
            schema: "control_plane",
            columns: table => new
            {
                TaskId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<long>(type: "bigint", nullable: false),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tasks", x => x.TaskId);
                table.ForeignKey(
                    name: "FK_tasks_projects_ProjectId",
                    column: x => x.ProjectId,
                    principalSchema: "control_plane",
                    principalTable: "projects",
                    principalColumn: "ProjectId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "users",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                ActorId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                ProjectId = table.Column<long>(type: "bigint", nullable: false),
                Capabilities = table.Column<string[]>(type: "text[]", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UserName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                NormalizedUserName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                NormalizedEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                EmailConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: true),
                SecurityStamp = table.Column<string>(type: "text", nullable: true),
                ConcurrencyStamp = table.Column<string>(type: "text", nullable: true),
                PhoneNumber = table.Column<string>(type: "text", nullable: true),
                PhoneNumberConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                TwoFactorEnabled = table.Column<bool>(type: "boolean", nullable: false),
                LockoutEnd = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LockoutEnabled = table.Column<bool>(type: "boolean", nullable: false),
                AccessFailedCount = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_users", x => x.Id);
                table.ForeignKey(
                    name: "FK_users_projects_ProjectId",
                    column: x => x.ProjectId,
                    principalSchema: "control_plane",
                    principalTable: "projects",
                    principalColumn: "ProjectId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "task_revisions",
            schema: "control_plane",
            columns: table => new
            {
                TaskId = table.Column<long>(type: "bigint", nullable: false),
                RequirementsRevision = table.Column<long>(type: "bigint", nullable: false),
                Instruction = table.Column<string>(type: "text", nullable: false),
                RepositoryUrl = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_task_revisions", x => new { x.TaskId, x.RequirementsRevision });
                table.ForeignKey(
                    name: "FK_task_revisions_tasks_TaskId",
                    column: x => x.TaskId,
                    principalSchema: "control_plane",
                    principalTable: "tasks",
                    principalColumn: "TaskId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AspNetUserClaims",
            schema: "control_plane",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<string>(type: "text", nullable: false),
                ClaimType = table.Column<string>(type: "text", nullable: true),
                ClaimValue = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetUserClaims", x => x.Id);
                table.ForeignKey(
                    name: "FK_AspNetUserClaims_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "control_plane",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AspNetUserLogins",
            schema: "control_plane",
            columns: table => new
            {
                LoginProvider = table.Column<string>(type: "text", nullable: false),
                ProviderKey = table.Column<string>(type: "text", nullable: false),
                ProviderDisplayName = table.Column<string>(type: "text", nullable: true),
                UserId = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetUserLogins", x => new { x.LoginProvider, x.ProviderKey });
                table.ForeignKey(
                    name: "FK_AspNetUserLogins_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "control_plane",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AspNetUserRoles",
            schema: "control_plane",
            columns: table => new
            {
                UserId = table.Column<string>(type: "text", nullable: false),
                RoleId = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetUserRoles", x => new { x.UserId, x.RoleId });
                table.ForeignKey(
                    name: "FK_AspNetUserRoles_AspNetRoles_RoleId",
                    column: x => x.RoleId,
                    principalSchema: "control_plane",
                    principalTable: "AspNetRoles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AspNetUserRoles_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "control_plane",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AspNetUserTokens",
            schema: "control_plane",
            columns: table => new
            {
                UserId = table.Column<string>(type: "text", nullable: false),
                LoginProvider = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AspNetUserTokens", x => new { x.UserId, x.LoginProvider, x.Name });
                table.ForeignKey(
                    name: "FK_AspNetUserTokens_users_UserId",
                    column: x => x.UserId,
                    principalSchema: "control_plane",
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "agent_runs",
            schema: "control_plane",
            columns: table => new
            {
                RunId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<long>(type: "bigint", nullable: false),
                TaskId = table.Column<long>(type: "bigint", nullable: false),
                RequirementsRevision = table.Column<long>(type: "bigint", nullable: false),
                RepositoryUrl = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Instruction = table.Column<string>(type: "text", nullable: false),
                AgentId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                WorkspaceId = table.Column<string>(type: "text", nullable: true),
                RuntimeSessionId = table.Column<string>(type: "text", nullable: true),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                CleanupStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CleanupCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false),
                LeaseEpoch = table.Column<long>(type: "bigint", nullable: false),
                Deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EventHistoryPrunedThroughSequence = table.Column<long>(type: "bigint", nullable: true),
                TerminationReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                GraceExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CredentialExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CredentialRequestLimit = table.Column<int>(type: "integer", nullable: true),
                CredentialMaxConcurrentRequests = table.Column<int>(type: "integer", nullable: true),
                CredentialInputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                CredentialOutputTokenLimit = table.Column<long>(type: "bigint", nullable: true),
                GitHubTokenCiphertext = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                GitHubTokenExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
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
                table.ForeignKey(
                    name: "FK_agent_runs_task_revisions_TaskId_RequirementsRevision",
                    columns: x => new { x.TaskId, x.RequirementsRevision },
                    principalSchema: "control_plane",
                    principalTable: "task_revisions",
                    principalColumns: new[] { "TaskId", "RequirementsRevision" },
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
            name: "IX_AspNetRoleClaims_RoleId",
            schema: "control_plane",
            table: "AspNetRoleClaims",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "RoleNameIndex",
            schema: "control_plane",
            table: "AspNetRoles",
            column: "NormalizedName",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AspNetUserClaims_UserId",
            schema: "control_plane",
            table: "AspNetUserClaims",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_AspNetUserLogins_UserId",
            schema: "control_plane",
            table: "AspNetUserLogins",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_AspNetUserRoles_RoleId",
            schema: "control_plane",
            table: "AspNetUserRoles",
            column: "RoleId");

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
            name: "IX_agent_runs_CreatedAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "CreatedAt",
            filter: "\"State\" = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_FinishedAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "FinishedAt",
            filter: "\"FinishedAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_FinishedAt_CleanupCompletedAt",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "FinishedAt", "CleanupCompletedAt" },
            filter: "\"CleanupCompletedAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_GitHubTokenExpiresAt",
            schema: "control_plane",
            table: "agent_runs",
            column: "GitHubTokenExpiresAt",
            filter: "\"GitHubTokenExpiresAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_ProjectId_RunId",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "ProjectId", "RunId" });

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_State_CleanupStatus",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "State", "CleanupStatus" });

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_ProjectId_AuditEventId",
            schema: "control_plane",
            table: "audit_events",
            columns: new[] { "ProjectId", "AuditEventId" });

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
            name: "IX_leases_EndedAt",
            schema: "control_plane",
            table: "leases",
            column: "EndedAt",
            filter: "\"EndedAt\" IS NOT NULL");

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

        migrationBuilder.CreateIndex(
            name: "IX_tasks_ProjectId_TaskId",
            schema: "control_plane",
            table: "tasks",
            columns: new[] { "ProjectId", "TaskId" });

        migrationBuilder.CreateIndex(
            name: "EmailIndex",
            schema: "control_plane",
            table: "users",
            column: "NormalizedEmail");

        migrationBuilder.CreateIndex(
            name: "IX_users_ProjectId",
            schema: "control_plane",
            table: "users",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "UserNameIndex",
            schema: "control_plane",
            table: "users",
            column: "NormalizedUserName",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AspNetRoleClaims",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "AspNetUserClaims",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "AspNetUserLogins",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "AspNetUserRoles",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "AspNetUserTokens",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "agent_events",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "audit_events",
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
            name: "AspNetRoles",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "users",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "commands",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "agent_runs",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "task_revisions",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "tasks",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "projects",
            schema: "control_plane");
    }
}
