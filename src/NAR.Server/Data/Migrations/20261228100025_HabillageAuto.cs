using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NAR.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class HabillageAuto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HabillageAuto",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HabillageLogoNoir",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "HabillagePalette",
                table: "Channels",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "retro95");

            migrationBuilder.AddColumn<int>(
                name: "HabillageSonId",
                table: "Channels",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IdentId",
                table: "Channels",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Fourni",
                table: "AtelierSounds",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Automatique",
                table: "AtelierCreations",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Role",
                table: "AtelierCreations",
                type: "TEXT",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HabillageAuto",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "HabillageLogoNoir",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "HabillagePalette",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "HabillageSonId",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "IdentId",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "Fourni",
                table: "AtelierSounds");

            migrationBuilder.DropColumn(
                name: "Automatique",
                table: "AtelierCreations");

            migrationBuilder.DropColumn(
                name: "Role",
                table: "AtelierCreations");
        }
    }
}
