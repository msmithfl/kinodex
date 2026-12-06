#!/bin/sh
# Copies the library from the old (Railway) database into the one on the NAS (docs/synology.md). Run
# as root, once the project is running. The old database is only read.
#
# The old database's address is read from old-database.txt beside this script, so it isn't in Task
# Scheduler or any log; delete that file afterwards. Writes import.log beside it too.
#
# Refuses when the NAS already has titles, unless run with --replace (to copy again, for changes made
# on the old site since): what was there is saved as before-import-<time>.dump first.
set -eu
PATH=$PATH:/usr/local/bin # docker, which Task Scheduler doesn't always find
cd "$(dirname "$0")"
exec > import.log 2>&1
umask 077 # The dumps: root only

in_db() { docker exec kinodex-db "$@"; }
fail() { echo "STOPPED: $1"; exit 1; }

[ -s old-database.txt ] || fail "put the old database's address in old-database.txt first."
in_db pg_isready -q -U kinodex -d kinodex || fail "the kinodex-db container isn't running."

titles=0
if [ "$(in_db psql -U kinodex -d kinodex -tAc "select to_regclass('\"Titles\"') is not null")" = t ]; then
  titles=$(in_db psql -U kinodex -d kinodex -tAc 'select count(*) from "Titles"')
fi
if [ "$titles" != 0 ] && [ "${1:-}" != --replace ]; then
  fail "the NAS already has $titles titles. To replace them, run this with --replace."
fi

echo "Reading the old database..."
trap 'in_db rm -f /tmp/old.dump || true' EXIT
# Through stdin, so the address isn't in the command; Notepad's line endings taken off
tr -d '\r\n ' < old-database.txt | docker exec -i kinodex-db sh -c \
  'url=$(cat)
   pg_dump "$url" --format=custom --no-owner --no-acl --file=/tmp/old.dump 2> /tmp/old.err && code=0 || code=$?
   sed "s#://[^@]*@#://***@#g" /tmp/old.err # Never the password
   rm -f /tmp/old.err
   exit $code' \
  || fail "couldn't read the old database (see above). Nothing on the NAS has changed."

if [ "$titles" != 0 ]; then
  docker exec kinodex-db pg_dump -U kinodex --format=custom kinodex > "before-import-$(date +%Y%m%d-%H%M%S).dump"
fi

echo "Loading it..."
docker stop kinodex > /dev/null
# Loaded into a database of its own and swapped in only once it's whole
in_db dropdb -U kinodex --if-exists kinodex_import
in_db createdb -U kinodex kinodex_import
if ! in_db pg_restore -U kinodex -d kinodex_import --no-owner --no-acl --exit-on-error /tmp/old.dump; then
  docker start kinodex > /dev/null
  fail "couldn't load it (see above). The NAS's own database hasn't changed."
fi
in_db dropdb -U kinodex --force kinodex
in_db psql -q -U kinodex -d postgres -c 'alter database kinodex_import rename to kinodex'
docker start kinodex > /dev/null

echo "DONE: $(in_db psql -U kinodex -d kinodex -tAc 'select count(*) from "Titles"') titles copied. Now delete old-database.txt."
