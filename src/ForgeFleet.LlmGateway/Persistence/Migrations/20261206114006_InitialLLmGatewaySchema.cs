using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261206114006_InitialLLmGatewaySchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "llm_gateway");

        migrationBuilder.CreateTable(
            name: "llm_grants",
            schema: "llm_gateway",
            columns: table => new
            {
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                AllowedModels = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RequestLimit = table.Column<int>(type: "integer", nullable: false),
                MaxConcurrentRequests = table.Column<int>(type: "integer", nullable: false),
                RequestsUsed = table.Column<int>(type: "integer", nullable: false),
                InputLimit = table.Column<long>(type: "bigint", nullable: false),
                OutputLimit = table.Column<long>(type: "bigint", nullable: false),
                ReservedFinalizationInput = table.Column<long>(type: "bigint", nullable: false),
                ReservedFinalizationOutput = table.Column<long>(type: "bigint", nullable: false),
                ActualInputTokens = table.Column<long>(type: "bigint", nullable: false),
                ActualOutputTokens = table.Column<long>(type: "bigint", nullable: false),
                ActualRequests = table.Column<int>(type: "integer", nullable: false),
                OutstandingInputReservations = table.Column<long>(type: "bigint", nullable: false),
                OutstandingOutputReservations = table.Column<long>(type: "bigint", nullable: false),
                OutstandingRequestReservations = table.Column<int>(type: "integer", nullable: false),
                UnknownInputTokens = table.Column<long>(type: "bigint", nullable: false),
                UnknownOutputTokens = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_llm_grants", x => x.TokenHash);
            });

        migrationBuilder.CreateTable(
            name: "llm_usage_records",
            schema: "llm_gateway",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                AttemptId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                RequestId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                InputTokens = table.Column<long>(type: "bigint", nullable: false),
                OutputTokens = table.Column<long>(type: "bigint", nullable: false),
                UsageEstimated = table.Column<bool>(type: "boolean", nullable: false),
                LatencyMilliseconds = table.Column<long>(type: "bigint", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_llm_usage_records", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "llm_grant_claims",
            schema: "llm_gateway",
            columns: table => new
            {
                ClaimId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ReservedInput = table.Column<long>(type: "bigint", nullable: false),
                ReservedOutput = table.Column<long>(type: "bigint", nullable: false),
                ReservedRequests = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_llm_grant_claims", x => x.ClaimId);
                table.ForeignKey(
                    name: "FK_llm_grant_claims_llm_grants_TokenHash",
                    column: x => x.TokenHash,
                    principalSchema: "llm_gateway",
                    principalTable: "llm_grants",
                    principalColumn: "TokenHash",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "llm_grant_credentials",
            schema: "llm_gateway",
            columns: table => new
            {
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                TokenHashOfGrant = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                RequestLimit = table.Column<int>(type: "integer", nullable: false),
                RequestsUsed = table.Column<int>(type: "integer", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_llm_grant_credentials", x => x.TokenHash);
                table.ForeignKey(
                    name: "FK_llm_grant_credentials_llm_grants_TokenHashOfGrant",
                    column: x => x.TokenHashOfGrant,
                    principalSchema: "llm_gateway",
                    principalTable: "llm_grants",
                    principalColumn: "TokenHash",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_llm_grant_claims_TokenHash_ExpiresAt",
            schema: "llm_gateway",
            table: "llm_grant_claims",
            columns: new[] { "TokenHash", "ExpiresAt" });

        migrationBuilder.CreateIndex(
            name: "IX_llm_grant_credentials_TokenHashOfGrant",
            schema: "llm_gateway",
            table: "llm_grant_credentials",
            column: "TokenHashOfGrant");

        migrationBuilder.CreateIndex(
            name: "IX_llm_grants_AttemptId",
            schema: "llm_gateway",
            table: "llm_grants",
            column: "AttemptId");

        migrationBuilder.CreateIndex(
            name: "IX_llm_usage_records_AttemptId_Id",
            schema: "llm_gateway",
            table: "llm_usage_records",
            columns: new[] { "AttemptId", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "llm_grant_claims",
            schema: "llm_gateway");

        migrationBuilder.DropTable(
            name: "llm_grant_credentials",
            schema: "llm_gateway");

        migrationBuilder.DropTable(
            name: "llm_usage_records",
            schema: "llm_gateway");

        migrationBuilder.DropTable(
            name: "llm_grants",
            schema: "llm_gateway");
    }
}
