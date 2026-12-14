using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class Phase7Teams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RiskCap",
                table: "Tasks",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TeamRunId",
                table: "Tasks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TokensUsed",
                table: "Tasks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "TeamId",
                table: "MemoryFacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAt",
                table: "AgentTeams",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "AgentTeams",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "MaxParallel",
                table: "AgentTeams",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Rounds",
                table: "AgentTeams",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "StepBudget",
                table: "AgentTeams",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TokenBudget",
                table: "AgentTeams",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAt",
                table: "AgentTeams",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "AgentTeams",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "TeamRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TeamId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    TeamName = table.Column<string>(type: "TEXT", nullable: false),
                    Goal = table.Column<string>(type: "TEXT", nullable: false),
                    Pattern = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    PauseReason = table.Column<string>(type: "TEXT", nullable: true),
                    StepBudget = table.Column<int>(type: "INTEGER", nullable: false),
                    TokenBudget = table.Column<int>(type: "INTEGER", nullable: false),
                    StepsUsed = table.Column<int>(type: "INTEGER", nullable: false),
                    TokensUsed = table.Column<int>(type: "INTEGER", nullable: false),
                    MembersJson = table.Column<string>(type: "TEXT", nullable: false),
                    Rounds = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxParallel = table.Column<int>(type: "INTEGER", nullable: false),
                    ResultText = table.Column<string>(type: "TEXT", nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    ConversationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TeamRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TeamBoardItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TeamRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Seq = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    OwnerAgentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerName = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Input = table.Column<string>(type: "TEXT", nullable: false),
                    Output = table.Column<string>(type: "TEXT", nullable: true),
                    DependsOnJson = table.Column<string>(type: "TEXT", nullable: false),
                    Round = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Untrusted = table.Column<bool>(type: "INTEGER", nullable: false),
                    StepsUsed = table.Column<int>(type: "INTEGER", nullable: false),
                    TokensUsed = table.Column<int>(type: "INTEGER", nullable: false),
                    EditedByUser = table.Column<bool>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TeamBoardItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TeamBoardItems_TeamRuns_TeamRunId",
                        column: x => x.TeamRunId,
                        principalTable: "TeamRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_TeamRunId",
                table: "Tasks",
                column: "TeamRunId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTeams_UserId_Name",
                table: "AgentTeams",
                columns: new[] { "UserId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TeamBoardItems_TaskId",
                table: "TeamBoardItems",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_TeamBoardItems_TeamRunId_Seq",
                table: "TeamBoardItems",
                columns: new[] { "TeamRunId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TeamRuns_Status",
                table: "TeamRuns",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_TeamRuns_UserId_CreatedAt",
                table: "TeamRuns",
                columns: new[] { "UserId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TeamBoardItems");

            migrationBuilder.DropTable(
                name: "TeamRuns");

            migrationBuilder.DropIndex(
                name: "IX_Tasks_TeamRunId",
                table: "Tasks");

            migrationBuilder.DropIndex(
                name: "IX_AgentTeams_UserId_Name",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "RiskCap",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "TeamRunId",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "TokensUsed",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "TeamId",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "MaxParallel",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "Rounds",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "StepBudget",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "TokenBudget",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                table: "AgentTeams");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "AgentTeams");
        }
    }
}
