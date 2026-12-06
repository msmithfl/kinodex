#!/bin/sh
# Dumps Kinodex's database to /volume1/backups/kinodex, keeping two weeks (docs/synology.md). Run as
# root by the nightly backup task, before the snapshot and Hyper Backup. Fails (exit 1) when the
# dump does, leaving the older ones alone.
set -eu
PATH=$PATH:/usr/local/bin # docker, which Task Scheduler doesn't always find

dir=${1:-/volume1/backups/kinodex}
file=$dir/kinodex-$(date +%Y-%m-%d).dump
umask 077
mkdir -p "$dir"

# Under another name until it's whole, so a failed dump never passes for a backup
trap 'rm -f "$file.partial"' EXIT
if ! docker exec kinodex-db pg_dump -U kinodex --format=custom kinodex > "$file.partial"; then
  echo "Kinodex backup FAILED" >&2
  exit 1
fi
mv "$file.partial" "$file"
find "$dir" -name 'kinodex-*.dump' -mtime +14 -exec rm -f {} \;
echo "Kinodex backed up to $file"
