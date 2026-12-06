#!/bin/bash
# Runs the image just built (kinodex:check) as the NAS would, from synology/, and tries the app, the
# import and the backup (.github/workflows/image.yml)
set -euo pipefail
nas=$(mktemp -d)
trap 'docker logs kinodex 2>&1 | tail -40; cat "$nas/import.log" 2>/dev/null || true' EXIT

cp synology/*.sh "$nas"
# The image from this pull request, not the published one
sed 's#image: ghcr.io/.*#image: kinodex:check#; s/pull_policy: always.*/pull_policy: never/' \
  synology/docker-compose.yml > "$nas/docker-compose.yml"
cat > "$nas/.env" <<'ENV'
KINODEX_PORT=7780
POSTGRES_PASSWORD=check
CLERK_DOMAIN=clerk.example.com
TMDB_API_KEY=check
DATA_PROTECTION_SECRET=only-for-this-check-0123456789abcdef
ENV
(cd "$nas" && docker compose up -d)

wait_for_app() {
  for _ in $(seq 60); do curl -fs -o /dev/null http://localhost:7780/ && return; sleep 1; done
  echo "The app didn't start"; return 1
}
sql() { docker exec kinodex-db psql -v ON_ERROR_STOP=1 -U kinodex -d "$1" -tAc "$2"; }
titles() { sql kinodex 'select count(*) from "Titles"'; }
check() { [ "$2" = "$3" ] || { echo "$1: expected $3, got $2"; exit 1; }; echo "ok: $1"; }

wait_for_app
check "a page of the app" "$(curl -fs http://localhost:7780/library | grep -c '<div id="root">')" 1
check "the API asks for sign-in" "$(curl -s -o /dev/null -w '%{http_code}' http://localhost:7780/api/settings)" 401
check "behind the tunnel's HTTPS" "$(curl -s -o /dev/null -w '%{http_code}' -H 'X-Forwarded-Proto: https' http://localhost:7780/)" 200

# An "old" database with a title in it, on the same server
docker exec kinodex-db sh -c 'createdb -U kinodex old && pg_dump -U kinodex kinodex | psql -q -v ON_ERROR_STOP=1 -U kinodex old' > /dev/null
add_title='insert into "Titles" ("Kind", "UserId", "Title", "Year", "Genres", "Collections", "PosterPath", "BackdropPath",
  "Review", "Rating", "HasWatched", "IsStreaming", "NotDuplicate", "CreatedAt")
  values ('"'movie', 'user_check', 'Alien', 1979, '{}', '{}', '', '', '', 0, false, false, false, now())"
sql old "$add_title" > /dev/null
printf 'postgresql://kinodex:check@localhost:5432/old\r\n' > "$nas/old-database.txt" # As Notepad saves it

sh "$nas/import.sh"
check "titles imported" "$(titles)" 1
wait_for_app
echo "ok: the app starts on the imported database"

sql old "$add_title" > /dev/null
if sh "$nas/import.sh"; then echo "Importing over a library should need --replace"; exit 1; fi
check "left alone without --replace" "$(titles)" 1
sh "$nas/import.sh" --replace
check "replaced" "$(titles)" 2
check "what was there is saved" "$(find "$nas" -name 'before-import-*.dump' -size +0 | wc -l)" 1

# An address that doesn't work changes nothing, and its password stays out of the log
echo 'postgresql://kinodex:hidden-password@localhost:1/old' > "$nas/old-database.txt"
if sh "$nas/import.sh" --replace; then echo "A failed read should stop the import"; exit 1; fi
check "left alone when the old database can't be read" "$(titles)" 2
if grep -q hidden-password "$nas/import.log"; then echo "The password is in the log"; exit 1; fi

wait_for_app
sh "$nas/backup.sh" "$nas/backups"
docker exec -i kinodex-db pg_restore --list < "$(echo "$nas"/backups/kinodex-*.dump)" | grep -q 'TABLE DATA public Titles'
echo "ok: the backup can be read back"
docker stop kinodex-db > /dev/null
if sh "$nas/backup.sh" "$nas/failed"; then echo "A failed backup should say so"; exit 1; fi
check "a failed backup leaves no file" "$(find "$nas/failed" -type f | wc -l)" 0
