# Self-hosting Kinodex

On a Synology NAS, follow [synology.md](synology.md) instead: nothing to build, and no command line.

Kinodex runs as two containers: the app (the API, which also serves the web app) and Postgres. A
Cloudflare Tunnel, or any HTTPS reverse proxy, makes it reachable from your phone and away from home.
Sign-in still goes through Clerk, a hosted service; its free tier is plenty for a household. The
plan to replace it with built-in accounts is in `docs/roadmap.md`.

Files: `Dockerfile` (builds the web app and the API into one image), `docker-compose.yml` (the app
and the database), `.env.example` (the settings to fill in).

## 1. Settings

Copy `.env.example` to `.env` next to `docker-compose.yml` and fill it in:

- **`POSTGRES_PASSWORD`, `DATA_PROTECTION_SECRET`:** long random strings, at least 32 characters for
  the second one, e.g. `node -e "console.log(require('crypto').randomBytes(48).toString('base64'))"`.
  Moving from a hosted copy? Use the same `DATA_PROTECTION_SECRET` it had, or the saved Jellyfin
  connection can't be read and has to be set up again in Settings → Jellyfin.
- **`VITE_CLERK_PUBLISHABLE_KEY`, `CLERK_DOMAIN`:** from the Clerk dashboard (API keys). See
  "Clerk" below before changing anything there.
- **`TMDB_API_KEY`:** free from themoviedb.org (Settings → API).
- **`JELLYFIN_ALLOW_PRIVATE_ADDRESSES`:** `true` to connect to Jellyfin by its home-network address
  (e.g. `http://192.168.1.10:8096`). Leave it `false` if you use its public address
  (`https://jellyfin.yourdomain.com`).

`.env` holds secrets and is kept out of git.

## 2. Start it

```
docker compose up -d --build
```

The first build takes a few minutes. The app is then at `http://localhost:5000` (`KINODEX_PORT`). The
database's tables are created (and later updated) by the app itself when it starts. Updating to a
newer Kinodex: `git pull`, then the same command again.

## 3. The tunnel

In the Cloudflare dashboard (Zero Trust → Networks → Tunnels), add a public hostname to your
tunnel, e.g. `kinodex.yourdomain.com`, with the service `http://localhost:5000` (or the machine's
address and port, if `cloudflared` runs elsewhere). Cloudflare adds the DNS record and the HTTPS
certificate; it's free, and one tunnel can carry any number of hostnames.

HTTPS matters: phones only allow the camera barcode scanner on secure pages.

## 4. Clerk

Your library is stored under your Clerk user's id. **Keep the same Clerk instance**: a new one (or
switching between development and production) gives you a new id, and your library won't show.

- **Same domain as before** (e.g. you already use `kinodex.yourdomain.com`, or move that address to
  the tunnel): nothing to change.
- **A new address:** in the Clerk dashboard, change the production instance's domain (Domains) to
  the new one and add the DNS records it asks for. Your users and their ids stay the same. Then
  update `CLERK_DOMAIN` and `VITE_CLERK_PUBLISHABLE_KEY` if they changed, and rebuild
  (`docker compose up -d --build`; the publishable key is built into the web app).
- **Webhook (optional):** if you use one (`CLERK_WEBHOOK_SECRET`), point it at
  `https://<your address>/api/webhooks/clerk`.

## 5. Moving your data from a hosted database

Copy the data before the app first starts, so it isn't mixed with a fresh empty database:

1. Start only the database: `docker compose up -d db`
2. Dump the old database. Take its public connection address from the old host (e.g. Railway's
   `DATABASE_PUBLIC_URL`) and run, with your own address in place of `<old address>`:
   ```
   docker run --rm -v "${PWD}:/backup" postgres:17 pg_dump "<old address>" --format=custom --no-owner --no-acl --file=/backup/kinodex.dump
   ```
   (`postgres:17` here so you don't need Postgres installed; it must be at least the old server's version.)
3. Load it into the new one:
   ```
   docker compose cp kinodex.dump db:/tmp/kinodex.dump
   docker compose exec db pg_restore -U kinodex -d kinodex --no-owner --no-acl /tmp/kinodex.dump
   docker compose exec db rm /tmp/kinodex.dump
   ```
   (Copied in rather than piped with `<`, which Windows PowerShell doesn't have.)
4. Start the app: `docker compose up -d --build`

Once it's working, delete `kinodex.dump` (it's your whole library), and shut down the old host's
database.

## 6. Backups

The data lives in the `kinodex-db` Docker volume. Back it up regularly, e.g. on a schedule:

```
docker compose exec -T db pg_dump -U kinodex --format=custom --file=/tmp/kinodex-backup.dump kinodex
docker compose cp db:/tmp/kinodex-backup.dump kinodex-backup.dump
```

(Don't save it with `>` instead: Windows PowerShell 5.1 rewrites the file as text, and it can't be
restored.)

Keep copies off the machine (another drive, cloud storage). Restore one into an
empty database as in step 5.3.
