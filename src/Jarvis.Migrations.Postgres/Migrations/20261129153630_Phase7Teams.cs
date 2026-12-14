using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Postgres.Migrations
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
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TeamRunId",
                table: "Tasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TokensUsed",
                table: "Tasks",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "TeamId",
                table: "MemoryFacts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Pattern",
                table: "AgentTeams",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "AgentTeams",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAt",
                table: "AgentTeams",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "AgentTeams",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "MaxParallel",
                table: "AgentTeams",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Rounds",
                table: "AgentTeams",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "StepBudget",
                table: "AgentTeams",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TokenBudget",
                table: "AgentTeams",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAt",
                table: "AgentTeams",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "AgentTeams",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "TeamRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TeamId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    TeamName = table.Column<string>(type: "text", nullable: false),
                    Goal = table.Column<string>(type: "text", nullable: false),
                    Pattern = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PauseReason = table.Column<string>(type: "text", nullable: true),
                    StepBudget = table.Column<int>(type: "integer", nullable: false),
                    TokenBudget = table.Column<int>(type: "integer", nullable: false),
                    StepsUsed = table.Column<int>(type: "integer", nullable: false),
                    TokensUsed = table.Column<int>(type: "integer", nullable: false),
                    MembersJson = table.Column<string>(type: "text", nullable: false),
                    Rounds = table.Column<int>(type: "integer", nullable: false),
                    MaxParallel = table.Column<int>(type: "integer", nullable: false),
                    ResultText = table.Column<string>(type: "text", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TeamRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TeamBoardItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TeamRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    OwnerAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerName = table.Column<string>(type: "text", nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Input = table.Column<string>(type: "text", nullable: false),
                    Output = table.Column<string>(type: "text", nullable: true),
                    DependsOnJson = table.Column<string>(type: "text", nullable: false),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Untrusted = table.Column<bool>(type: "boolean", nullable: false),
                    StepsUsed = table.Column<int>(type: "integer", nullable: false),
                    TokensUsed = table.Column<int>(type: "integer", nullable: false),
                    EditedByUser = table.Column<bool>(type: "boolean", nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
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

            migrationBuilder.AlterColumn<string>(
                name: "Pattern",
                table: "AgentTeams",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "AgentTeams",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(80)",
                oldMaxLength: 80);
        }
    }
}
