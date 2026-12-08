using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ForgeFleet.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261208075441_AddTasks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "tasks",
            schema: "control_plane",
            columns: table => new
            {
                TaskId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<long>(type: "bigint", nullable: false),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tasks", x => x.TaskId);
                table.ForeignKey(
                    name: "FK_tasks_projects_ProjectId",
                    column: x => x.ProjectId,
                    principalSchema: "control_plane",
                    principalTable: "projects",
                    principalColumn: "ProjectId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "task_revisions",
            schema: "control_plane",
            columns: table => new
            {
                TaskId = table.Column<long>(type: "bigint", nullable: false),
                RequirementsRevision = table.Column<long>(type: "bigint", nullable: false),
                Instruction = table.Column<string>(type: "text", nullable: false),
                RepositoryUrl = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_task_revisions", x => new { x.TaskId, x.RequirementsRevision });
                table.ForeignKey(
                    name: "FK_task_revisions_tasks_TaskId",
                    column: x => x.TaskId,
                    principalSchema: "control_plane",
                    principalTable: "tasks",
                    principalColumn: "TaskId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_tasks_ProjectId_TaskId",
            schema: "control_plane",
            table: "tasks",
            columns: new[] { "ProjectId", "TaskId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "task_revisions",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "tasks",
            schema: "control_plane");
    }
}
