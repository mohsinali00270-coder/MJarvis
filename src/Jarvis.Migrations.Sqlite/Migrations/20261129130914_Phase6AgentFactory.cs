using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class Phase6AgentFactory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TriggerJson",
                table: "Agents");

            migrationBuilder.AddColumn<bool>(
                name: "InputUntrusted",
                table: "Tasks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TriggeredBy",
                table: "Tasks",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AgentId",
                table: "MemoryFacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AutoApprovePlan",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CollectionsJson",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAt",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "InputsDescription",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsEnabled",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "MaxSteps",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MaxTokens",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OutputFormat",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "RiskCeiling",
                table: "Agents",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "TemplateId",
                table: "Agents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TimeoutMinutes",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAt",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<bool>(
                name: "UseUserMemory",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "Agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "AgentTriggers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AgentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Cron = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Path = table.Column<string>(type: "TEXT", nullable: true),
                    Pattern = table.Column<string>(type: "TEXT", nullable: true),
                    Input = table.Column<string>(type: "TEXT", nullable: true),
                    WebhookSecretHash = table.Column<string>(type: "TEXT", nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    NextRunAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastRunAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTriggers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTriggers_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AgentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    Json = table.Column<string>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentVersions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_AgentId",
                table: "Tasks",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_UserId_Name",
                table: "Agents",
                columns: new[] { "UserId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTriggers_AgentId",
                table: "AgentTriggers",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTriggers_Type_Enabled_NextRunAt",
                table: "AgentTriggers",
                columns: new[] { "Type", "Enabled", "NextRunAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentVersions_AgentId_Version",
                table: "AgentVersions",
                columns: new[] { "AgentId", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentTriggers");

            migrationBuilder.DropTable(
                name: "AgentVersions");

            migrationBuilder.DropIndex(
                name: "IX_Tasks_AgentId",
                table: "Tasks");

            migrationBuilder.DropIndex(
                name: "IX_Agents_UserId_Name",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "InputUntrusted",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "TriggeredBy",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "AgentId",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "AutoApprovePlan",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "CollectionsJson",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "InputsDescription",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "IsEnabled",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "MaxSteps",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "MaxTokens",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "OutputFormat",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "RiskCeiling",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "TemplateId",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "TimeoutMinutes",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "UseUserMemory",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "Agents");

            migrationBuilder.AddColumn<string>(
                name: "TriggerJson",
                table: "Agents",
                type: "TEXT",
                nullable: true);
        }
    }
}
