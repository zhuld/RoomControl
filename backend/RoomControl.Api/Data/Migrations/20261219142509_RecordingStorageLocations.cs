using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoomControl.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class RecordingStorageLocations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecordingRoot",
                table: "SiteSettings",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageRoot",
                table: "CameraRecordings",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RecordingRoot",
                table: "SiteSettings");

            migrationBuilder.DropColumn(
                name: "StorageRoot",
                table: "CameraRecordings");
        }
    }
}
