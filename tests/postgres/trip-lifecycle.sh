#!/usr/bin/env bash
# Run from the repository root after restoring the API. No published ports or shared database.
set -euo pipefail
export ConnectionStrings__DefaultConnection='Host=localhost;Database=unused'
ef=(dotnet ef migrations script --project src/Catchlogr.Infrastructure --startup-project src/Catchlogr.Api)
base=20261222001429_AddClientCreateIds
tallies=20261222051508_SpeciesTallies
tmp=$(mktemp -d)
container=
cleanup() {
  if [[ -n "$container" ]]; then docker stop "$container" >/dev/null || true; fi
  rm -f "$tmp/taps.sql" "$tmp/base.sql" "$tmp/upgrade.sql"
  rmdir "$tmp/socket" "$tmp"
}
trap cleanup EXIT
mkdir "$tmp/socket"
container=$(docker run --rm -d --network none --mount "type=bind,src=$tmp/socket,dst=/var/run/postgresql" \
  -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16)
"${ef[@]}" 0 "$base" -o "$tmp/base.sql"
"${ef[@]}" "$tallies" --no-build -o "$tmp/taps.sql"
"${ef[@]}" "$base" "$tallies" --no-build -o "$tmp/upgrade.sql"
query() { docker exec -i "$container" psql -q -U postgres -v ON_ERROR_STOP=1; }
# Wait for the final server, not the temporary initialization postmaster.
for attempt in {1..60}; do
  if docker exec "$container" sh -c 'test "$(cat /proc/1/comm)" = postgres && pg_isready -q -U postgres'; then
    break
  fi
  sleep 1
done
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
 ASSERT NOT EXISTS (SELECT FROM "Tallies");
 INSERT INTO "Tallies" ("Id","TripId","SpeciesId","Revision","Removed")
 SELECT gen_random_uuid(),"Id",'urn:lsid:dyntaxa.se:Taxon:206139',1,false FROM "FishingTrips";
 BEGIN
   INSERT INTO "Tallies" ("Id","TripId","SpeciesId","Revision","Removed")
   SELECT gen_random_uuid(),"TripId","SpeciesId",2,true FROM "Tallies";
   RAISE EXCEPTION 'Duplicate species tally accepted';
 EXCEPTION WHEN unique_violation THEN
   GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
   ASSERT violated = 'IX_Tallies_TripId_SpeciesId';
 END;
 BEGIN
   UPDATE "Tallies" SET "SpeciesId"=NULL;
   RAISE EXCEPTION 'Tally without identity accepted';
 EXCEPTION WHEN check_violation THEN
   GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
   ASSERT violated = 'CK_Tally_Identity';
 END;
 UPDATE "Tallies" SET "Removed"=true,"Revision"=2;
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE "PlannedEndTime" IS NULL) = 3;
 ASSERT (SELECT count(*) FROM "Catches" WHERE "CustomSpeciesId" IS NULL AND "SpeciesId" IS NULL AND "OriginalSpecies" IS NULL
         AND "Species"='  löja  ' AND extract(microseconds from "CaughtAt")::int % 1000000 = 123456) = 3;
 BEGIN
   UPDATE "Catches" SET "CustomSpeciesId"=gen_random_uuid();
   RAISE EXCEPTION 'Missing private reference accepted';
 EXCEPTION WHEN foreign_key_violation THEN
   GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
   ASSERT violated = 'FK_Catches_CustomSpecies_CustomSpeciesId';
 END;
 BEGIN
   UPDATE "Catches" SET "CustomSpeciesId"=gen_random_uuid(), "SpeciesId"='urn:lsid:dyntaxa.se:Taxon:206139';
   RAISE EXCEPTION 'Two species identities accepted';
 EXCEPTION WHEN check_violation THEN
   GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
   ASSERT violated = 'CK_Catch_Species';
 END;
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
query < "$tmp/taps.sql"
query <<'SQL'
DO $$
BEGIN
 ASSERT (SELECT count(*) FROM "Catches" WHERE "TimingJson" IS NULL AND extract(microseconds from "CaughtAt")::int % 1000000 = 123456) = 3;
 BEGIN
   UPDATE "Catches" SET "CaughtAt"=NULL;
   RAISE EXCEPTION 'Missing catch timing accepted';
 EXCEPTION WHEN check_violation THEN NULL;
 END;
 BEGIN
   UPDATE "Catches" SET "TimingJson"='{"Precision":"Unknown"}';
   RAISE EXCEPTION 'Two catch timings accepted';
 EXCEPTION WHEN check_violation THEN NULL;
 END;
 ASSERT (SELECT count(*) FROM "Tallies" WHERE "TapHistory" IS NULL AND "Revision"=2 AND "Removed") = 3;
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE "IsActive") = 2;
 ASSERT (SELECT count(*) FROM "FishingTrips" WHERE NOT "IsActive" AND "EndTime" IS NULL) = 1;
 ASSERT (SELECT count(*) FROM "CatchPhotos" p JOIN "Catches" c ON p."CatchId"=c."Id"
         JOIN "FishingTrips" t ON t."Id"=c."TripId") = 3;
END $$;
SQL
python3 tests/postgres/trip-chronology.py "$container"
CATCHLOGR_TRIP_TEST_SOCKET="$tmp/socket" dotnet test tests/Catchlogr.Api.IntegrationTests -m:1 \
  --filter "FullyQualifiedName~TripLifecycleTests.EndBoundaryCorrection|FullyQualifiedName~TripLifecycleTests.PlannedEndRoundTrip|FullyQualifiedName~SpeciesSyncTests|FullyQualifiedName~Tally_|FullyQualifiedName~PrivateSpecies_RejectsForeign"
echo 'Trip lifecycle upgrade and constraints passed'
