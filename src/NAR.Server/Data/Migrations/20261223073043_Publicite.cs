using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NAR.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Publicite : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CampagneId",
                table: "PlaylistEntries",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CoupureAuto",
                table: "PlaylistEntries",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PrevuLe",
                table: "PlaylistEntries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Coupures",
                table: "MediaAssets",
                type: "TEXT",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CoupureProgrammeMinMinutes",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<int>(
                name: "CoupurePubSeconds",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: 180);

            migrationBuilder.AddColumn<int>(
                name: "CoupureToutesMinutes",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "CoupuresActives",
                table: "Channels",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Campagnes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Annonceur = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    Active = table.Column<bool>(type: "INTEGER", nullable: false),
                    ChannelId = table.Column<int>(type: "INTEGER", nullable: true),
                    Debut = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Fin = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Jours = table.Column<int>(type: "INTEGER", nullable: false),
                    HeureDebut = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    HeureFin = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    PassagesParJour = table.Column<int>(type: "INTEGER", nullable: true),
                    Objectif = table.Column<int>(type: "INTEGER", nullable: true),
                    Priorite = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Campagnes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Campagnes_Channels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "Channels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PassagesPub",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ChannelId = table.Column<int>(type: "INTEGER", nullable: false),
                    CampagneId = table.Column<int>(type: "INTEGER", nullable: true),
                    AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    AtMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Seconds = table.Column<double>(type: "REAL", nullable: false),
                    Complet = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PassagesPub", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CampagneSpot",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CampagneId = table.Column<int>(type: "INTEGER", nullable: false),
                    AssetId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CampagneSpot", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CampagneSpot_Campagnes_CampagneId",
                        column: x => x.CampagneId,
                        principalTable: "Campagnes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CampagneSpot_MediaAssets_AssetId",
                        column: x => x.AssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CampagneSpot_AssetId",
                table: "CampagneSpot",
                column: "AssetId");

            migrationBuilder.CreateIndex(
                name: "IX_CampagneSpot_CampagneId",
                table: "CampagneSpot",
                column: "CampagneId");

            migrationBuilder.CreateIndex(
                name: "IX_Campagnes_ChannelId",
                table: "Campagnes",
                column: "ChannelId");

            migrationBuilder.CreateIndex(
                name: "IX_PassagesPub_AtMs",
                table: "PassagesPub",
                column: "AtMs");

            migrationBuilder.CreateIndex(
                name: "IX_PassagesPub_ChannelId_AtMs_AssetId",
                table: "PassagesPub",
                columns: new[] { "ChannelId", "AtMs", "AssetId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CampagneSpot");

            migrationBuilder.DropTable(
                name: "PassagesPub");

            migrationBuilder.DropTable(
                name: "Campagnes");

            migrationBuilder.DropColumn(
                name: "CampagneId",
                table: "PlaylistEntries");

            migrationBuilder.DropColumn(
                name: "CoupureAuto",
                table: "PlaylistEntries");

            migrationBuilder.DropColumn(
                name: "PrevuLe",
                table: "PlaylistEntries");

            migrationBuilder.DropColumn(
                name: "Coupures",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "CoupureProgrammeMinMinutes",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "CoupurePubSeconds",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "CoupureToutesMinutes",
                table: "Channels");

            migrationBuilder.DropColumn(
                name: "CoupuresActives",
                table: "Channels");
        }
    }
}
