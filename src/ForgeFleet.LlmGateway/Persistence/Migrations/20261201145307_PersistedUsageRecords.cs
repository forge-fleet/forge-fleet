using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201145307_PersistedUsageRecords : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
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
            name: "llm_usage_records",
            schema: "llm_gateway");
    }
}
