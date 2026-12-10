using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261210000644_BindAgentRunToTaskRevision : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Add the snapshot columns nullable first: existing rows have no revision binding yet, and the
        // columns cannot be required until every row has been backfilled from task_revisions. SPEC §11.1.
        migrationBuilder.AddColumn<long>(
            name: "RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RepositoryUrl",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Branch",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Instruction",
            schema: "control_plane",
            table: "agent_runs",
            type: "text",
            nullable: true);

        // A legacy run named its task as text. Its task may now be a minted key, but a row whose TaskId is
        // not a positive integer or has no task revision cannot be bound to the new composite foreign key.
        // Refuse the migration with the offending count rather than deleting rows or inventing a revision.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                unmatchable bigint;
                ambiguous bigint;
            BEGIN
                SELECT count(*) INTO unmatchable
                FROM control_plane.agent_runs r
                WHERE r."TaskId" !~ '^[1-9][0-9]*$'
                   OR NOT EXISTS (
                       SELECT 1
                       FROM control_plane.task_revisions tr
                       WHERE tr."TaskId" = CASE
                           WHEN r."TaskId" ~ '^[1-9][0-9]*$' THEN r."TaskId"::bigint
                           ELSE NULL
                       END);

                IF unmatchable > 0 THEN
                    RAISE EXCEPTION
                        'Cannot bind % agent_runs row(s): their TaskId is not a minted task with a requirements revision.',
                        unmatchable;
                END IF;

                SELECT count(*) INTO ambiguous
                FROM (
                    SELECT r."TaskId"
                    FROM control_plane.agent_runs r
                    GROUP BY r."TaskId"
                    HAVING count(*) > (
                        SELECT count(*)
                        FROM control_plane.task_revisions tr
                        WHERE tr."TaskId" = r."TaskId"::bigint)
                ) AS tasks_with_more_runs_than_revisions;

                IF ambiguous > 0 THEN
                    RAISE EXCEPTION
                        'Cannot bind % task(s): they have more agent_runs than requirements revisions, so a unique (TaskId, RequirementsRevision) binding cannot be inferred.',
                        ambiguous;
                END IF;
            END $$;
            """);

        // Pair a task's runs with its revisions in chronological order. A run created before revisions
        // existed is bound to the earliest revision; the newest run gets the newest revision. The pairing is
        // deterministic and never leaves a run on a revision another run already owns. SPEC §11.1.
        migrationBuilder.Sql(
            """
            WITH ranked_runs AS (
                SELECT
                    r."RunId",
                    r."TaskId"::bigint AS "TaskId",
                    row_number() OVER (
                        PARTITION BY r."TaskId"
                        ORDER BY r."CreatedAt", r."RunId") AS ordinal
                FROM control_plane.agent_runs r
            ),
            ranked_revisions AS (
                SELECT
                    tr."TaskId",
                    tr."RequirementsRevision",
                    tr."Instruction",
                    tr."RepositoryUrl",
                    tr."Branch",
                    row_number() OVER (
                        PARTITION BY tr."TaskId"
                        ORDER BY tr."RequirementsRevision") AS ordinal
                FROM control_plane.task_revisions tr
            )
            UPDATE control_plane.agent_runs r
            SET "RequirementsRevision" = rev."RequirementsRevision",
                "RepositoryUrl" = rev."RepositoryUrl",
                "Branch" = rev."Branch",
                "Instruction" = rev."Instruction"
            FROM ranked_runs run
            JOIN ranked_revisions rev
              ON rev."TaskId" = run."TaskId" AND rev.ordinal = run.ordinal
            WHERE r."RunId" = run."RunId";
            """);

        // Tighten only after every row has a snapshot. The conversion is explicit so a legacy text id is
        // never silently truncated; the precheck above has already proven every value is a positive key.
        migrationBuilder.Sql(
            """
            ALTER TABLE control_plane.agent_runs
                ALTER COLUMN "TaskId" TYPE bigint USING "TaskId"::bigint,
                ALTER COLUMN "RequirementsRevision" SET NOT NULL,
                ALTER COLUMN "RepositoryUrl" SET NOT NULL,
                ALTER COLUMN "Branch" SET NOT NULL,
                ALTER COLUMN "Instruction" SET NOT NULL;
            """);

        // PostgreSQL rebuilds the indexes that referenced TaskId as part of ALTER COLUMN TYPE; none of the
        // pre-existing indexes (AttemptId, ProjectId, RunId, timestamps) include it, so there is nothing to
        // recreate by hand. The new composite index is both the one-run-per-revision guarantee and the
        // index the foreign key needs. SPEC §11.1, §16.4.
        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_agent_runs_task_revisions_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision" },
            principalSchema: "control_plane",
            principalTable: "task_revisions",
            principalColumns: new[] { "TaskId", "RequirementsRevision" },
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_agent_runs_task_revisions_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs");

        // Restore the old shape: the snapshot columns disappear and TaskId becomes text again. The numeric
        // ids survive as text, so a re-up migration can pair them with their revisions again.
        migrationBuilder.Sql(
            """
            ALTER TABLE control_plane.agent_runs
                ALTER COLUMN "TaskId" TYPE character varying(200) USING "TaskId"::text;
            """);

        migrationBuilder.DropColumn(
            name: "Branch",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "Instruction",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "RepositoryUrl",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs");
    }
}
