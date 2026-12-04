using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261204111928_BoundRunIdentifiers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Narrowing text to varchar(200) fails on any row that is already longer. Run creation is
        // added in the previous migration and bounds these values, so this guards data written by
        // hand. Naming the offending rows beats a raw "value too long", and truncating would
        // silently change an identifier that other rows and the Gateway key on.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE
                offending text;
            BEGIN
                SELECT string_agg(problem, ', ')
                INTO offending
                FROM (
                    SELECT format('RunId=%s TaskId=%s chars', "RunId", length("TaskId")) AS problem
                    FROM control_plane.agent_runs WHERE length("TaskId") > 200
                    UNION ALL
                    SELECT format('RunId=%s AgentId=%s chars', "RunId", length("AgentId"))
                    FROM control_plane.agent_runs WHERE length("AgentId") > 200
                    UNION ALL
                    SELECT format('RunId=%s AttemptId=%s chars', "RunId", length("AttemptId"))
                    FROM control_plane.agent_runs WHERE length("AttemptId") > 200
                ) AS overlong;

                IF offending IS NOT NULL THEN
                    RAISE EXCEPTION
                        'agent_runs has an identifier longer than 200 characters, so the column cannot be narrowed: %. Shorten it, then re-run the migration.',
                        offending;
                END IF;
            END $$;
            """);

        migrationBuilder.AlterColumn<string>(
            name: "TaskId",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "AttemptId",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AlterColumn<string>(
            name: "AgentId",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "TaskId",
            schema: "control_plane",
            table: "agent_runs",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200);

        migrationBuilder.AlterColumn<string>(
            name: "AttemptId",
            schema: "control_plane",
            table: "agent_runs",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200);

        migrationBuilder.AlterColumn<string>(
            name: "AgentId",
            schema: "control_plane",
            table: "agent_runs",
            type: "text",
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200);
    }
}
