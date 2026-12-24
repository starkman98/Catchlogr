using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catchlogr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardTripChronology : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // At READ COMMITTED the volatile trigger queries see the preceding lock holder's commit.
            migrationBuilder.Sql("""
                CREATE FUNCTION check_catch_bounds() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                    parent "FishingTrips"%ROWTYPE;
                BEGIN
                    SELECT * INTO parent FROM "FishingTrips" WHERE "Id" = NEW."TripId" FOR UPDATE;
                    IF NEW."CaughtAt" < parent."StartTime" OR NEW."CaughtAt" > parent."EndTime" THEN
                        RAISE EXCEPTION 'Catch outside trip bounds'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Trip_CatchBounds';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER check_catch_bounds BEFORE INSERT OR UPDATE OF "CaughtAt", "TripId" ON "Catches"
                    FOR EACH ROW EXECUTE FUNCTION check_catch_bounds();

                CREATE FUNCTION check_trip_bounds() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT FROM "Catches" WHERE "TripId" = NEW."Id"
                               AND ("CaughtAt" < NEW."StartTime" OR "CaughtAt" > NEW."EndTime")) THEN
                        RAISE EXCEPTION 'Catch outside trip bounds'
                            USING ERRCODE = '23514', CONSTRAINT = 'CK_Trip_CatchBounds';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER check_trip_bounds BEFORE UPDATE OF "StartTime", "EndTime" ON "FishingTrips"
                    FOR EACH ROW EXECUTE FUNCTION check_trip_bounds();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER check_trip_bounds ON "FishingTrips";
                DROP FUNCTION check_trip_bounds();
                DROP TRIGGER check_catch_bounds ON "Catches";
                DROP FUNCTION check_catch_bounds();
                """);
        }
    }
}
