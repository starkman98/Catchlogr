using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TripLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "FishingTrips",
                type: "boolean",
                nullable: true);

            migrationBuilder.Sql("""UPDATE "FishingTrips" SET "IsActive" = FALSE WHERE "EndTime" IS NOT NULL;""");

            migrationBuilder.CreateIndex(
                name: "UX_FishingTrip_Active",
                table: "FishingTrips",
                column: "UserId",
                unique: true,
                filter: "\"IsActive\" IS TRUE");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FishingTrip_End",
                table: "FishingTrips",
                sql: "\"EndTime\" IS NULL OR (\"IsActive\" IS FALSE AND \"EndTime\" > \"StartTime\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_FishingTrip_Active",
                table: "FishingTrips");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FishingTrip_End",
                table: "FishingTrips");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "FishingTrips");
        }
    }
}
