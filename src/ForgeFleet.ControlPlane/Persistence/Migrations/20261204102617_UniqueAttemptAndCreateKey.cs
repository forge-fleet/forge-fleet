using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204102617_UniqueAttemptAndCreateKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CreateIdempotencyKey",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        // No create path existed before this migration, so a real deployment holds no runs and the
        // index builds trivially. A development database that was seeded by hand did reuse one
        // attempt id, and the index cannot build over those duplicates. Failing here names them
        // instead of surfacing a bare "could not create unique index": which colliding run is the
        // real one is an operator decision, and deleting rows during a migration is not one a schema
        // change should make.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                offending text;
            BEGIN
                SELECT string_agg(format('%s (%s rows)', "AttemptId", n), ', ')
                INTO offending
                FROM (
                    SELECT "AttemptId", count(*) AS n
                    FROM control_plane.agent_runs
                    GROUP BY "AttemptId"
                    HAVING count(*) > 1
                ) AS duplicates;

                IF offending IS NOT NULL THEN
                    RAISE EXCEPTION
                        'agent_runs has duplicate AttemptId values, so the per-attempt unique index cannot be created: %. Delete or rekey all but one run per attempt, then re-run the migration.',
                        offending;
                END IF;
            END $$;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_AttemptId",
            schema: "control_plane",
            table: "agent_runs",
            column: "AttemptId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_AttemptId",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "CreateIdempotencyKey",
            schema: "control_plane",
            table: "agent_runs");
    }
}
