using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.LlmGateway.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201170346_ClaimReservationRelease : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "ReservedInput",
            schema: "llm_gateway",
            table: "llm_grant_claims",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<long>(
            name: "ReservedOutput",
            schema: "llm_gateway",
            table: "llm_grant_claims",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<int>(
            name: "ReservedRequests",
            schema: "llm_gateway",
            table: "llm_grant_claims",
            type: "integer",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ReservedInput",
            schema: "llm_gateway",
            table: "llm_grant_claims");

        migrationBuilder.DropColumn(
            name: "ReservedOutput",
            schema: "llm_gateway",
            table: "llm_grant_claims");

        migrationBuilder.DropColumn(
            name: "ReservedRequests",
            schema: "llm_gateway",
            table: "llm_grant_claims");
    }
}
