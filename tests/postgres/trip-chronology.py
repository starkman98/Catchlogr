"""Race both write orders inside the disposable PostgreSQL container."""
from contextlib import contextmanager
import subprocess
import sys
import time

PSQL = ["docker", "exec", "-i", sys.argv[1], "psql", "-XqAt", "-U", "postgres", "-v", "ON_ERROR_STOP=1"]
TRIP = '''SELECT "Id" FROM "FishingTrips" WHERE "Name" = 'B' '''
CLOSE = '''UPDATE "FishingTrips" SET "EndTime"="StartTime"+interval '75 minutes',
           "IsActive"=false WHERE "Name"='B';'''
INSERT = '''INSERT INTO "Catches" ("Id","TripId","Species","CaughtAt","LastModified")
            SELECT gen_random_uuid(),"Id",'Late',"StartTime"+interval '90 minutes',now()
            FROM "FishingTrips" WHERE "Name"='B';'''
MOVE = '''UPDATE "Catches" SET "CaughtAt"=t."StartTime"+interval '90 minutes'
          FROM "FishingTrips" t WHERE "TripId"=t."Id" AND t."Name"='B';'''


def query(sql):
    return subprocess.check_output(PSQL, text=True, input=sql, timeout=15).strip()


@contextmanager
def connection():
    with subprocess.Popen(PSQL, text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE) as process:
        try:
            yield process
        finally:
            if process.poll() is None:
                process.stdin.close()
                process.wait(timeout=15)


def send(process, sql):
    process.stdin.write(sql + "\n")
    process.stdin.flush()


def wait_for_lock(process, pid):
    deadline = time.monotonic() + 10
    while process.poll() is None:
        if query(f"SELECT cardinality(pg_blocking_pids({pid})) > 0;") == "t":
            return
        if time.monotonic() > deadline:
            raise TimeoutError("Second writer did not reach the parent lock")
        time.sleep(0.05)


def race(first, second):
    query(f'''DELETE FROM "Catches" WHERE "Species"='Late' AND "TripId"=({TRIP});
              UPDATE "FishingTrips" SET "IsActive"=true,"EndTime"=NULL WHERE "Name"='B';
              UPDATE "Catches" SET "CaughtAt"=t."StartTime"+interval '1 hour'
              FROM "FishingTrips" t WHERE "TripId"=t."Id" AND t."Name"='B';''')
    with connection() as winner, connection() as loser:
        send(winner, "BEGIN; " + first + " SELECT 1;")
        assert winner.stdout.readline().strip() == "1"
        send(loser, "SET statement_timeout='12s'; SELECT pg_backend_pid();")
        pid = int(loser.stdout.readline())
        send(loser, second + "\n\\q")
        wait_for_lock(loser, pid)
        send(winner, "COMMIT;\n\\q")
        assert winner.wait(timeout=10) == 0, winner.stderr.read()
        assert loser.wait(timeout=10) != 0, "Both conflicting writes committed"
        error = loser.stderr.read()
        assert "Catch outside trip bounds" in error, error
    assert query('''SELECT count(*) FROM "Catches" c JOIN "FishingTrips" t ON c."TripId"=t."Id"
                    WHERE c."CaughtAt"<t."StartTime" OR c."CaughtAt">t."EndTime";''') == "0"


for change in [INSERT, MOVE]:
    race(change, CLOSE)
    race(CLOSE, change)
print("Concurrent catch insert/update and closure passed in both orders")
