using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Postgres.Migrations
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
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TriggeredBy",
                table: "Tasks",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AgentId",
                table: "MemoryFacts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "Agents",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<bool>(
                name: "AutoApprovePlan",
                table: "Agents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CollectionsJson",
                table: "Agents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAt",
                table: "Agents",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "Agents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "InputsDescription",
                table: "Agents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsEnabled",
                table: "Agents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "MaxSteps",
                table: "Agents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MaxTokens",
                table: "Agents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OutputFormat",
                table: "Agents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "RiskCeiling",
                table: "Agents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "TemplateId",
                table: "Agents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TimeoutMinutes",
                table: "Agents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAt",
                table: "Agents",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<bool>(
                name: "UseUserMemory",
                table: "Agents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "Agents",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "AgentTriggers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Cron = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Path = table.Column<string>(type: "text", nullable: true),
                    Pattern = table.Column<string>(type: "text", nullable: true),
                    Input = table.Column<string>(type: "text", nullable: true),
                    WebhookSecretHash = table.Column<string>(type: "text", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    NextRunAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastRunAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "text", nullable: true)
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
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Json = table.Column<string>(type: "text", nullable: false),
                    Note = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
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

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "Agents",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(80)",
                oldMaxLength: 80);

            migrationBuilder.AddColumn<string>(
                name: "TriggerJson",
                table: "Agents",
                type: "text",
                nullable: true);
        }
    }
}
