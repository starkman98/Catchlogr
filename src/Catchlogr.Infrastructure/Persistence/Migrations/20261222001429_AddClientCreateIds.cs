using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddClientCreateIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClientCreateId",
                table: "FishingTrips",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ClientCreateId",
                table: "Catches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreateUserId",
                table: "Catches",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_FishingTrip_Create",
                table: "FishingTrips",
                columns: new[] { "UserId", "ClientCreateId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Catch_Create",
                table: "Catches",
                columns: new[] { "CreateUserId", "ClientCreateId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_FishingTrip_Create",
                table: "FishingTrips");

            migrationBuilder.DropIndex(
                name: "UX_Catch_Create",
                table: "Catches");

            migrationBuilder.DropColumn(
                name: "ClientCreateId",
                table: "FishingTrips");

            migrationBuilder.DropColumn(
                name: "ClientCreateId",
                table: "Catches");

            migrationBuilder.DropColumn(
                name: "CreateUserId",
                table: "Catches");
        }
    }
}
