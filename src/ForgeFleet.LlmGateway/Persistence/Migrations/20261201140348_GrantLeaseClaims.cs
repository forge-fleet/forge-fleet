using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201140348_GrantLeaseClaims : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "InFlight",
            schema: "llm_gateway",
            table: "llm_grants");

        migrationBuilder.CreateTable(
            name: "llm_grant_claims",
            schema: "llm_gateway",
            columns: table => new
            {
                ClaimId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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

        migrationBuilder.CreateIndex(
            name: "IX_llm_grant_claims_TokenHash_ExpiresAt",
            schema: "llm_gateway",
            table: "llm_grant_claims",
            columns: new[] { "TokenHash", "ExpiresAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "llm_grant_claims",
            schema: "llm_gateway");

        migrationBuilder.AddColumn<int>(
            name: "InFlight",
            schema: "llm_gateway",
            table: "llm_grants",
            type: "integer",
            nullable: false,
            defaultValue: 0);
    }
}
