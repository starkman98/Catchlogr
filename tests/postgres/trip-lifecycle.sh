#!/usr/bin/env bash
# Run from the repository root after restoring the API. No published ports or shared database.
set -euo pipefail
export ConnectionStrings__DefaultConnection='Host=localhost;Database=unused'
ef=(dotnet ef migrations script --project src/Catchlogr.Infrastructure --startup-project src/Catchlogr.Api)
base=20261222001429_AddClientCreateIds
tmp=$(mktemp -d)
container=
cleanup() {
  if [[ -n "$container" ]]; then docker stop "$container" >/dev/null || true; fi
  rm -f "$tmp/base.sql" "$tmp/upgrade.sql"
  rmdir "$tmp/socket" "$tmp"
}
trap cleanup EXIT
mkdir "$tmp/socket"
container=$(docker run --rm -d --network none --mount "type=bind,src=$tmp/socket,dst=/var/run/postgresql" \
  -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16)
"${ef[@]}" 0 "$base" -o "$tmp/base.sql"
"${ef[@]}" "$base" --no-build -o "$tmp/upgrade.sql"
query() { docker exec -i "$container" psql -q -U postgres -v ON_ERROR_STOP=1; }
query < "$tmp/base.sql"
query <<'SQL'
INSERT INTO "FishingTrips" ("Id","UserId","Name","StartTime","EndTime","CreatedAt","LastModified")
SELECT gen_random_uuid(),'00000000-0000-0000-0000-000000000001',n,now()-interval '2 hours',
CASE WHEN n='Known' THEN now() END,now(),now() FROM unnest(ARRAY['Known','A','B']) n;
INSERT INTO "Catches" ("Id","TripId","Species","CaughtAt","LastModified")
SELECT gen_random_uuid(),"Id",'  löja  ',date_trunc('second',now())-interval '1 hour'+interval '0.123456 seconds',now() FROM "FishingTrips";
INSERT INTO "CatchPhotos" ("Id","CatchId","ContentType","CreatedAtUtc","SizeBytes","StorageKey")
SELECT gen_random_uuid(),"Id",'image/jpeg',now(),100,"Id"::text FROM "Catches";
SQL
query < "$tmp/upgrade.sql"
query <<'SQL'
DO $$
DECLARE
 violated text;
BEGIN
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE "PlannedEndTime" IS NULL) = 3;
 ASSERT (SELECT count(*) FROM "Catches" WHERE "SpeciesId" IS NULL AND "OriginalSpecies" IS NULL
         AND "Species"='  löja  ' AND extract(microseconds from "CaughtAt")::int % 1000000 = 123456) = 3;
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE "IsActive" IS NULL) = 2;
 ASSERT (SELECT NOT "IsActive" AND "EndTime" IS NOT NULL FROM "FishingTrips" WHERE "Name"='Known');
 UPDATE "FishingTrips" SET "IsActive"=true WHERE "Name"='A';
 BEGIN
   UPDATE "FishingTrips" SET "IsActive"=true WHERE "Name"='B';
   RAISE EXCEPTION 'Duplicate active accepted';
 EXCEPTION WHEN unique_violation THEN NULL;
 END;
 BEGIN
   INSERT INTO "FishingTrips" ("Id","UserId","Name","StartTime","EndTime","CreatedAt","LastModified","IsActive")
   VALUES (gen_random_uuid(),gen_random_uuid(),'Childless',now(),now(),now(),now(),false);
   RAISE EXCEPTION 'Invalid end accepted';
 EXCEPTION WHEN check_violation THEN
   GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
   IF violated IS DISTINCT FROM 'CK_FishingTrip_End' THEN
     RAISE EXCEPTION 'Unexpected constraint %', violated;
   END IF;
 END;
 UPDATE "FishingTrips" SET "IsActive"=false WHERE "Name"='A';
 UPDATE "FishingTrips" SET "IsActive"=true WHERE "Name"='B';
 INSERT INTO "FishingTrips" ("Id","UserId","Name","StartTime","CreatedAt","LastModified","IsActive")
 VALUES (gen_random_uuid(),gen_random_uuid(),'Other owner',now(),now(),now(),true);
END $$;
SQL
query <<'SQL'
DO $$
BEGIN
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE "IsActive") = 2;
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE NOT "IsActive" AND "EndTime" IS NULL) = 1;
 ASSERT (SELECT count(*) FROM "CatchPhotos" p JOIN "Catches" c ON p."CatchId"=c."Id"
         JOIN "FishingTrips" t ON t."Id"=c."TripId") = 3;
END $$;
SQL
python3 tests/postgres/trip-chronology.py "$container"
CATCHLOGR_TRIP_TEST_SOCKET="$tmp/socket" dotnet test tests/Catchlogr.Api.IntegrationTests -m:1 \
  --filter "FullyQualifiedName~TripLifecycleTests.EndBoundaryCorrection|FullyQualifiedName~TripLifecycleTests.PlannedEndRoundTrip|FullyQualifiedName~SpeciesSyncTests"
echo 'Trip lifecycle upgrade and constraints passed'
