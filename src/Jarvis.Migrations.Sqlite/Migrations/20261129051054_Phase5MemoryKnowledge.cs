using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class Phase5MemoryKnowledge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_KbChunks_DocId",
                table: "KbChunks");

            migrationBuilder.RenameColumn(
                name: "Collection",
                table: "KbDocuments",
                newName: "UserId");

            migrationBuilder.AddColumn<string>(
                name: "SourcesJson",
                table: "Messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Category",
                table: "MemoryFacts",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<byte[]>(
                name: "Embedding",
                table: "MemoryFacts",
                type: "BLOB",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingModel",
                table: "MemoryFacts",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAt",
                table: "MemoryFacts",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<int>(
                name: "ChunkCount",
                table: "KbDocuments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "CollectionId",
                table: "KbDocuments",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "KbDocuments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAt",
                table: "KbDocuments",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "Error",
                table: "KbDocuments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "IndexedAt",
                table: "KbDocuments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LinkedFolderId",
                table: "KbDocuments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsEmbedding",
                table: "KbDocuments",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "SizeBytes",
                table: "KbDocuments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "SourceType",
                table: "KbDocuments",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "KbDocuments",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "StoredFile",
                table: "KbDocuments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "KbDocuments",
                type: "TEXT",
                maxLength: 300,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "EmbeddingModel",
                table: "KbChunks",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Location",
                table: "KbChunks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Ordinal",
                table: "KbChunks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CollectionsJson",
                table: "Conversations",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Summary",
                table: "Conversations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SummaryMessageCount",
                table: "Conversations",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "KbCollections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    ConversationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KbCollections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "KbLinkedFolders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    CollectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    Pattern = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastScanAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KbLinkedFolders", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MemoryFacts_UserId",
                table: "MemoryFacts",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_KbDocuments_CollectionId_Path",
                table: "KbDocuments",
                columns: new[] { "CollectionId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_KbDocuments_Status",
                table: "KbDocuments",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_KbChunks_DocId_Ordinal",
                table: "KbChunks",
                columns: new[] { "DocId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_KbCollections_UserId_Name",
                table: "KbCollections",
                columns: new[] { "UserId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KbLinkedFolders_CollectionId",
                table: "KbLinkedFolders",
                column: "CollectionId");

            migrationBuilder.AddForeignKey(
                name: "FK_KbDocuments_KbCollections_CollectionId",
                table: "KbDocuments",
                column: "CollectionId",
                principalTable: "KbCollections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_KbDocuments_KbCollections_CollectionId",
                table: "KbDocuments");

            migrationBuilder.DropTable(
                name: "KbCollections");

            migrationBuilder.DropTable(
                name: "KbLinkedFolders");

            migrationBuilder.DropIndex(
                name: "IX_MemoryFacts_UserId",
                table: "MemoryFacts");

            migrationBuilder.DropIndex(
                name: "IX_KbDocuments_CollectionId_Path",
                table: "KbDocuments");

            migrationBuilder.DropIndex(
                name: "IX_KbDocuments_Status",
                table: "KbDocuments");

            migrationBuilder.DropIndex(
                name: "IX_KbChunks_DocId_Ordinal",
                table: "KbChunks");

            migrationBuilder.DropColumn(
                name: "SourcesJson",
                table: "Messages");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "Embedding",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "EmbeddingModel",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                table: "MemoryFacts");

            migrationBuilder.DropColumn(
                name: "ChunkCount",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "CollectionId",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "Error",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "IndexedAt",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "LinkedFolderId",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "NeedsEmbedding",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "SizeBytes",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "SourceType",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "StoredFile",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "KbDocuments");

            migrationBuilder.DropColumn(
                name: "EmbeddingModel",
                table: "KbChunks");

            migrationBuilder.DropColumn(
                name: "Location",
                table: "KbChunks");

            migrationBuilder.DropColumn(
                name: "Ordinal",
                table: "KbChunks");

            migrationBuilder.DropColumn(
                name: "CollectionsJson",
                table: "Conversations");

            migrationBuilder.DropColumn(
                name: "Summary",
                table: "Conversations");

            migrationBuilder.DropColumn(
                name: "SummaryMessageCount",
                table: "Conversations");

            migrationBuilder.RenameColumn(
                name: "UserId",
                table: "KbDocuments",
                newName: "Collection");

            migrationBuilder.CreateIndex(
                name: "IX_KbChunks_DocId",
                table: "KbChunks",
                column: "DocId");
        }
    }
}
