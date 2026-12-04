using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204094930_PerCredentialRequestAllowance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "RequestLimit",
            schema: "llm_gateway",
            table: "llm_grant_credentials",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "RequestsUsed",
            schema: "llm_gateway",
            table: "llm_grant_credentials",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        // Every credential that already exists predates per-credential counting: the grant row's
        // RequestLimit bounded it and the grant row's RequestsUsed counted it. The default of zero
        // would refuse every one of those tokens on the next request, so the allowance and the spend
        // are moved onto the credential here. The spend goes to the credential whose hash is the
        // grant's key, because that is the token every earlier request presented; a finalization
        // credential cannot exist yet at this point. SPEC §15.2, ADR-0019.
        migrationBuilder.Sql(
            """
            UPDATE llm_gateway.llm_grant_credentials AS c
            SET "RequestLimit" = g."RequestLimit",
                "RequestsUsed" = CASE WHEN c."TokenHash" = g."TokenHash" THEN g."RequestsUsed" ELSE 0 END
            FROM llm_gateway.llm_grants AS g
            WHERE c."TokenHashOfGrant" = g."TokenHash";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RequestLimit",
            schema: "llm_gateway",
            table: "llm_grant_credentials");

        migrationBuilder.DropColumn(
            name: "RequestsUsed",
            schema: "llm_gateway",
            table: "llm_grant_credentials");
    }
}
