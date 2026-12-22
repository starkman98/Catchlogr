using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PrivateSpecies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CustomSpeciesId",
                table: "Catches",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CustomSpecies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomSpecies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomSpecies_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Catches_CustomSpeciesId",
                table: "Catches",
                column: "CustomSpeciesId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Catch_Species",
                table: "Catches",
                sql: "\"SpeciesId\" IS NULL OR \"CustomSpeciesId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CustomSpecies_UserId",
                table: "CustomSpecies",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_Catches_CustomSpecies_CustomSpeciesId",
                table: "Catches",
                column: "CustomSpeciesId",
                principalTable: "CustomSpecies",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Catches_CustomSpecies_CustomSpeciesId",
                table: "Catches");

            migrationBuilder.DropTable(
                name: "CustomSpecies");

            migrationBuilder.DropIndex(
                name: "IX_Catches_CustomSpeciesId",
                table: "Catches");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Catch_Species",
                table: "Catches");

            migrationBuilder.DropColumn(
                name: "CustomSpeciesId",
                table: "Catches");
        }
    }
}
