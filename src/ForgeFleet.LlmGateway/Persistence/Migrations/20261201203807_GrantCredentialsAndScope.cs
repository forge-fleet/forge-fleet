using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201203807_GrantCredentialsAndScope : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "llm_grant_credentials",
            schema: "llm_gateway",
            columns: table => new
            {
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                TokenHashOfGrant = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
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
            name: "IX_llm_grant_credentials_TokenHashOfGrant",
            schema: "llm_gateway",
            table: "llm_grant_credentials",
            column: "TokenHashOfGrant");

        // Every grant that already exists was issued as an ordinary credential, and its token hash
        // was the lookup key before this table existed. Backfilling keeps those tokens resolving
        // instead of turning every already-minted credential into an unknown one on deploy. The
        // column was populated from the grant itself, so this is a pure move, not a re-scope.
        // SPEC LLM-01, ADR-0018.
        migrationBuilder.Sql(
            """
            INSERT INTO llm_gateway.llm_grant_credentials ("TokenHash", "TokenHashOfGrant", "Scope", "RevokedAt")
            SELECT g."TokenHash", g."TokenHash", 'Ordinary', g."RevokedAt"
            FROM llm_gateway.llm_grants g
            ON CONFLICT ("TokenHash") DO NOTHING;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "llm_grant_credentials",
            schema: "llm_gateway");
    }
}
