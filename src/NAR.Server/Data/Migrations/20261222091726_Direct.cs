using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NAR.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Direct : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LiveBadge",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "LiveKey",
                table: "Channels",
                type: "TEXT",
                maxLength: 79,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LiveMode",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "LiveTake",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LiveBadge",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "LiveKey",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "LiveMode",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "LiveTake",
                table: "Channels");
        }
    }
}
