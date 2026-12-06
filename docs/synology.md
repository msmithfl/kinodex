# Kinodex on a Synology NAS

Kinodex runs as its own Container Manager project, beside whatever else is on the NAS, and downloads
the app ready built. (For any other machine, see [self-hosting.md](self-hosting.md).) Needs DSM 7.2 or
later on an Intel or AMD model, and a Cloudflare Tunnel already running.

Files (`synology/`): `docker-compose.yml`, `env.example`, `import.sh` (copies the old database),
`backup.sh` (the nightly dump).

## 1. The image

`.github/workflows/image.yml` builds it on every push to main. Once only, in GitHub:

1. Before the first build: the repository's **Settings → Secrets and variables → Actions →
   Variables → New repository variable**: `VITE_CLERK_PUBLISHABLE_KEY`, with the live site's value
   (Vercel → the project → Settings → Environment Variables). It starts with `pk_live_`, and isn't a
   secret. (A build that failed for want of it: Actions → Image → Run workflow.)
2. After the first build: your profile's **Packages → kinodex → Package settings → Change
   visibility → Public**, so the NAS can download it without signing in. The image has no secrets
   in it.

## 2. The folder

1. In File Station, make the folder `docker/kinodex`.
2. Copy everything in `synology/` into it.
3. Rename `env.example` to `.env` and fill it in, with the live site's values for all but
   `POSTGRES_PASSWORD`. Keep a copy of `DATA_PROTECTION_SECRET` in a password manager.

## 3. The project

**Container Manager → Project → Create**: name `kinodex`, path `docker/kinodex`, and use the
`docker-compose.yml` that's there. Leave the web portal off. Once it's built, `kinodex` and
`kinodex-db` are running and `http://<NAS address>:7780` opens. Signing in there won't work:
Clerk's live keys only work on the site's own domain.

If the DSM firewall is on, allow port 7780 the way the other apps' ports are.

## 4. The library

1. In `docker/kinodex`, make a text file `old-database.txt` holding only the old database's public
   address (Railway → Postgres → Variables → `DATABASE_PUBLIC_URL`).
2. **Control Panel → Task Scheduler → Create → Scheduled Task → User-defined script**: user `root`,
   not enabled (so it never runs by itself), and the script
   ```
   sh /volume1/docker/kinodex/import.sh
   ```
3. Select it and press **Run**. After a minute, `import.log` in the folder ends with `DONE` and how many
   titles were copied, or `STOPPED` and why.

To copy again later, for changes made on the old site since, add ` --replace` to the script. It
replaces everything on the NAS with the old site's library (saving what was there first).

When finished, delete `old-database.txt` and the task.

## 5. The address

1. In the Cloudflare dashboard, add a route to the existing tunnel, as for the other apps: the
   hostname, and the service `http://<NAS address>:7780`. Nothing changes on the NAS.
2. Clerk: keep the same instance. If the address is on a different domain from before, see
   [self-hosting.md → Clerk](self-hosting.md#4-clerk). If the publishable key changes, change the GitHub
   variable too, run the Image workflow again and update (below).

## 6. Backups

Add this line to the nightly backup task's script, after its other backups and before any `exit`:

```
sh /volume1/docker/kinodex/backup.sh
```

It writes `/volume1/backups/kinodex/kinodex-<date>.dump` and keeps two weeks of them. It exits with 1
when it fails, so a script that tracks failures can catch it
(`sh /volume1/docker/kinodex/backup.sh || failed=1`).

To restore one into an empty or broken database, as root, with the `kinodex` container stopped:

```
docker exec -i kinodex-db pg_restore -U kinodex -d kinodex --clean --if-exists --no-owner < /volume1/backups/kinodex/kinodex-<date>.dump
```

## Updating

Merging to main builds a new image. Then **Container Manager → Project → kinodex → Action → Build**
downloads it and starts it again; the data stays. To go back to an older one, put its commit in place
of `latest` in `docker-compose.yml`, unless the newer one changed the database.
