using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class Phase4CodeJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CodeJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Request = table.Column<string>(type: "text", nullable: false),
                    ProjectPath = table.Column<string>(type: "text", nullable: false),
                    IsNewProject = table.Column<bool>(type: "boolean", nullable: false),
                    Template = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProjectKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NextAction = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PlanJson = table.Column<string>(type: "text", nullable: true),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    MaxIterations = table.Column<int>(type: "integer", nullable: false),
                    CommandsOverride = table.Column<string>(type: "text", nullable: true),
                    AddTests = table.Column<bool>(type: "boolean", nullable: false),
                    BuildPassed = table.Column<bool>(type: "boolean", nullable: true),
                    BuildLog = table.Column<string>(type: "text", nullable: true),
                    SandboxNote = table.Column<string>(type: "text", nullable: true),
                    Feedback = table.Column<string>(type: "text", nullable: true),
                    ModelUsed = table.Column<string>(type: "text", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                    PrivateMode = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CodeJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CodeJobFiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Change = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    EditedByUser = table.Column<bool>(type: "boolean", nullable: false),
                    LinesAdded = table.Column<int>(type: "integer", nullable: false),
                    LinesRemoved = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CodeJobFiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CodeJobFiles_CodeJobs_JobId",
                        column: x => x.JobId,
                        principalTable: "CodeJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CodeJobFiles_JobId_Path",
                table: "CodeJobFiles",
                columns: new[] { "JobId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_CodeJobs_Status",
                table: "CodeJobs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_CodeJobs_UserId_CreatedAt",
                table: "CodeJobs",
                columns: new[] { "UserId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CodeJobFiles");

            migrationBuilder.DropTable(
                name: "CodeJobs");
        }
    }
}
