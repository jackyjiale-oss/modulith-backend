using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TemplateName.Modules.Files.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFileListIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_CreatedAt_Id",
                schema: "files",
                table: "FileObjects",
                columns: new[] { "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_OriginalFileName_Id",
                schema: "files",
                table: "FileObjects",
                columns: new[] { "OriginalFileName", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_OwnerUserId_OriginalFileName_Id",
                schema: "files",
                table: "FileObjects",
                columns: new[] { "OwnerUserId", "OriginalFileName", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_OwnerUserId_SizeBytes_Id",
                schema: "files",
                table: "FileObjects",
                columns: new[] { "OwnerUserId", "SizeBytes", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_SizeBytes_Id",
                schema: "files",
                table: "FileObjects",
                columns: new[] { "SizeBytes", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FileObjects_ThumbnailStorageKey",
                schema: "files",
                table: "FileObjects",
                column: "ThumbnailStorageKey",
                unique: true,
                filter: "[ThumbnailStorageKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FileObjects_CreatedAt_Id",
                schema: "files",
                table: "FileObjects");

            migrationBuilder.DropIndex(
                name: "IX_FileObjects_OriginalFileName_Id",
                schema: "files",
                table: "FileObjects");

            migrationBuilder.DropIndex(
                name: "IX_FileObjects_OwnerUserId_OriginalFileName_Id",
                schema: "files",
                table: "FileObjects");

            migrationBuilder.DropIndex(
                name: "IX_FileObjects_OwnerUserId_SizeBytes_Id",
                schema: "files",
                table: "FileObjects");

            migrationBuilder.DropIndex(
                name: "IX_FileObjects_SizeBytes_Id",
                schema: "files",
                table: "FileObjects");

            migrationBuilder.DropIndex(
                name: "IX_FileObjects_ThumbnailStorageKey",
                schema: "files",
                table: "FileObjects");
        }
    }
}
