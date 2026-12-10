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
        // not a positive integer, has no task revision, or names another project's task cannot be bound to
        // the new composite foreign key. Refuse the migration with the offending count rather than deleting
        // rows, inventing a revision, or copying another project's instruction onto the run.
        migrationBuilder.Sql(
            """
            DROP TABLE IF EXISTS _agent_run_revision_binding;

            CREATE TEMP TABLE _agent_run_revision_binding (
                "RunId" bigint PRIMARY KEY,
                "TaskId" bigint NOT NULL,
                "RequirementsRevision" bigint NOT NULL,
                "RepositoryUrl" character varying(200) NOT NULL,
                "Branch" character varying(200) NOT NULL,
                "Instruction" text NOT NULL
            ) ON COMMIT DROP;
            """);

        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                unmatchable bigint;
                duplicate_bindings bigint;
            BEGIN
                SELECT count(*) INTO unmatchable
                FROM control_plane.agent_runs r
                WHERE r."TaskId" !~ '^[1-9][0-9]*$'
                   OR NOT EXISTS (
                       SELECT 1
                       FROM control_plane.tasks t
                       JOIN control_plane.task_revisions tr
                         ON tr."TaskId" = t."TaskId"
                       WHERE t."TaskId" = CASE
                           WHEN r."TaskId" ~ '^[1-9][0-9]*$' THEN r."TaskId"::bigint
                           ELSE NULL
                       END
                         AND t."ProjectId" = r."ProjectId");

                IF unmatchable > 0 THEN
                    RAISE EXCEPTION
                        'Cannot bind % agent_runs row(s): their TaskId is not a minted task in the run''s project with a requirements revision.',
                        unmatchable;
                END IF;

                -- The revision a run executed is the one current at its claim time: when the Worker claimed
                -- it (StartedAt) or, for a run that never started, when it was created. A run that predates
                -- every revision falls back to the earliest revision, because no revision existed when it
                -- was claimed. The highest revision at or before the claim time is the current one, so a run
                -- created after revision 2 gets revision 2, not revision 1 merely because it is the first run.
                INSERT INTO _agent_run_revision_binding
                    ("RunId", "TaskId", "RequirementsRevision", "RepositoryUrl", "Branch", "Instruction")
                SELECT
                    claimed."RunId",
                    claimed."TaskId",
                    rev."RequirementsRevision",
                    rev."RepositoryUrl",
                    rev."Branch",
                    rev."Instruction"
                FROM (
                    SELECT
                        r."RunId",
                        r."TaskId"::bigint AS "TaskId",
                        COALESCE(r."StartedAt", r."CreatedAt") AS "ClaimedAt"
                    FROM control_plane.agent_runs r
                ) AS claimed
                JOIN LATERAL (
                    SELECT
                        tr."RequirementsRevision",
                        tr."RepositoryUrl",
                        tr."Branch",
                        tr."Instruction"
                    FROM control_plane.task_revisions tr
                    WHERE tr."TaskId" = claimed."TaskId"
                    ORDER BY
                        CASE WHEN tr."CreatedAt" <= claimed."ClaimedAt" THEN 0 ELSE 1 END,
                        CASE WHEN tr."CreatedAt" <= claimed."ClaimedAt"
                             THEN tr."RequirementsRevision" END DESC NULLS LAST,
                        CASE WHEN tr."CreatedAt" > claimed."ClaimedAt"
                             THEN tr."RequirementsRevision" END ASC NULLS LAST
                    LIMIT 1
                ) AS rev ON true;

                -- A legacy task could have more runs than revisions, or several retries claimed after the
                -- same revision. The new rule binds a revision to at most one run, so that shape cannot be
                -- represented without guessing. Refuse it with the count and the runbook rather than pairing
                -- a run with a revision it did not execute or letting the unique index fail later.
                SELECT count(*) INTO duplicate_bindings
                FROM (
                    SELECT 1
                    FROM _agent_run_revision_binding
                    GROUP BY "TaskId", "RequirementsRevision"
                    HAVING count(*) > 1
                ) AS duplicate_bindings;

                IF duplicate_bindings > 0 THEN
                    RAISE EXCEPTION
                        'Cannot bind % task revision(s): more than one legacy agent_runs row resolves to the same (TaskId, RequirementsRevision) at its claim time, so the new one-run-per-revision rule cannot be enforced. Reconcile the extra legacy runs before upgrading; see docs/dev-setup.md#binding-legacy-runs-to-revisions.',
                        duplicate_bindings;
                END IF;
            END $$;
            """);

        // Copy the revision current at each run's claim time onto the run. The snapshot is what the
        // inspection and lease surfaces return, so it must be the revision the run really executed rather
        // than whichever row happened to share its ordinal. SPEC §11.1, §11.4.
        migrationBuilder.Sql(
            """
            UPDATE control_plane.agent_runs r
            SET "RequirementsRevision" = binding."RequirementsRevision",
                "RepositoryUrl" = binding."RepositoryUrl",
                "Branch" = binding."Branch",
                "Instruction" = binding."Instruction"
            FROM _agent_run_revision_binding binding
            WHERE r."RunId" = binding."RunId";

            DROP TABLE _agent_run_revision_binding;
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
