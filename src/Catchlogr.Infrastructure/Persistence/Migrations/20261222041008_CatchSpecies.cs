using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CatchSpecies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OriginalSpecies",
                table: "Catches",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SpeciesId",
                table: "Catches",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OriginalSpecies",
                table: "Catches");

            migrationBuilder.DropColumn(
                name: "SpeciesId",
                table: "Catches");
        }
    }
}
