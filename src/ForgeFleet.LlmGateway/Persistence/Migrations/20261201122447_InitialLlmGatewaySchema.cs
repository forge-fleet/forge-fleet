using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201122447_InitialLlmGatewaySchema : Migration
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
                InFlight = table.Column<int>(type: "integer", nullable: false),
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

        migrationBuilder.CreateIndex(
            name: "IX_llm_grants_AttemptId",
            schema: "llm_gateway",
            table: "llm_grants",
            column: "AttemptId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "llm_grants",
            schema: "llm_gateway");
    }
}
