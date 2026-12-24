using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SpeciesTallies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Tallies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TripId = table.Column<Guid>(type: "uuid", nullable: false),
                    SpeciesId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CustomSpeciesId = table.Column<Guid>(type: "uuid", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Removed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tallies", x => x.Id);
                    table.CheckConstraint("CK_Tally_Identity", "num_nonnulls(\"SpeciesId\", \"CustomSpeciesId\") = 1 AND \"Revision\" > 0");
                    table.ForeignKey(
                        name: "FK_Tallies_CustomSpecies_CustomSpeciesId",
                        column: x => x.CustomSpeciesId,
                        principalTable: "CustomSpecies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Tallies_FishingTrips_TripId",
                        column: x => x.TripId,
                        principalTable: "FishingTrips",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tallies_CustomSpeciesId",
                table: "Tallies",
                column: "CustomSpeciesId");

            migrationBuilder.CreateIndex(
                name: "IX_Tallies_TripId_CustomSpeciesId",
                table: "Tallies",
                columns: new[] { "TripId", "CustomSpeciesId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tallies_TripId_SpeciesId",
                table: "Tallies",
                columns: new[] { "TripId", "SpeciesId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Tallies");
        }
    }
}
