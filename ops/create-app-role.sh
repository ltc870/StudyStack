#!/usr/bin/env bash
# StudyStack: create or update the API's own database role, studystack_app.
#
# Run as root from the stack's repo folder:
#   sudo ops/create-app-role.sh
#
# It works on the stack its own repo folder belongs to:
#   - an environment: ~/applications/environments/<test|production>/studystack-<env>
#     on homeserver, whose .env sets COMPOSE_FILE and COMPOSE_PROJECT_NAME
#
# Safe to run again: it creates the role if it's missing, sets its password from
# APP_DB_PASSWORD in .env, and applies the grants again. Run it:
#   - once per environment, before the API is switched to studystack_app
#   - after restoring a dump into a new database (the dump's GRANTs need the role)
#   - after changing APP_DB_PASSWORD in .env (then restart the api container)
#
# What studystack_app may do: connect to the app's database, and read, add, change
# and delete rows in its tables (the migration history table: read only). It can't
# create, change or drop tables, create temporary tables, connect to the postgres
# database, or do anything a superuser can. Tables that future migrations create
# (as POSTGRES_USER) get the same row rights automatically (default privileges).
# Migrations, backups and the container's own health check keep using POSTGRES_USER.
#
# The password never appears on a command line or the screen: only the APP_DB_PASSWORD
# line of .env is read, and it reaches psql through a pipe. The server stores it as a
# SCRAM hash (log_statement is off, so the statement isn't logged).

set -euo pipefail

REPO_DIR="${REPO_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
APP_ROLE="studystack_app"

fail() {
  echo "FAILED: $*" >&2
  exit 1
}

cd "$REPO_DIR" || fail "cannot cd to $REPO_DIR"
[[ -f .env ]] || fail "no .env in $REPO_DIR"

# Which compose files: an environment's .env names them in COMPOSE_FILE, and docker
# compose reads that from .env by itself. Otherwise name the file.
# (The same rule as ops/deploy.sh.)
compose=(docker compose)
if ! grep -q '^COMPOSE_FILE=' .env; then
  compose+=(-f docker-compose.prod.yml)
fi

# Only this one line of .env is read. Hex only (openssl rand -hex 32), so it can be
# quoted for psql without escaping.
APP_DB_PASSWORD="$(sed -n 's/^APP_DB_PASSWORD=//p' .env | tail -1)"
if [[ ! "$APP_DB_PASSWORD" =~ ^[0-9a-f]{32,}$ ]]; then
  fail "APP_DB_PASSWORD in .env is missing, shorter than 32 characters or not hex (generate one with: openssl rand -hex 32)"
fi

project="$("${compose[@]}" config 2>/dev/null | sed -n '1s/^name: //p' || true)"
[[ -n "$project" ]] || fail "docker compose config failed in $REPO_DIR (run it by hand to see why)"

# psql reads its commands from a pipe: first a line that sets the password variable
# (printf is a bash builtin, so the password is never on a command line), then the SQL.
# The single quotes make the container's shell expand $POSTGRES_USER and $POSTGRES_DB
# from the container's own environment (as in ops/backup-db.sh). psql's variables:
# db = the app's database, owner = the role that owns its tables, app = the new role.
# shellcheck disable=SC2016  # the single quotes are on purpose (see above)
{
  printf "\\set app_pw '%s'\n" "$APP_DB_PASSWORD"
  cat <<'SQL'
-- The role: created once, then its attributes and password set on every run.
SELECT format('CREATE ROLE %I', :'app')
 WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app') \gexec
ALTER ROLE :"app" WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS
  PASSWORD :'app_pw';
\unset app_pw

-- Databases: nobody connects or makes temporary tables by default (superusers are
-- unaffected); only the app role may connect, and only to the app's database.
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
REVOKE ALL ON DATABASE postgres FROM PUBLIC;
GRANT CONNECT ON DATABASE :"db" TO :"app";

-- Tables: row rights only. The migration history is read only (the API checks it
-- for pending migrations at startup). Identity columns need no sequence rights.
GRANT USAGE ON SCHEMA public TO :"app";
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO :"app";
SELECT format('REVOKE INSERT, UPDATE, DELETE ON TABLE %I FROM %I', '__EFMigrationsHistory', :'app')
 WHERE to_regclass('public."__EFMigrationsHistory"') IS NOT NULL \gexec

-- Tables created later by the owner (migrations) get the same row rights.
ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"app";

-- Evidence: attributes, database access, table rights, default privileges.
\du :app
\l :db
\dp public.*
\ddp
SQL
} | "${compose[@]}" exec -T postgres \
  sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -X -q -P pager=off -v ON_ERROR_STOP=1 \
         -v db="$POSTGRES_DB" -v owner="$POSTGRES_USER" -v app='"$APP_ROLE" \
  || fail "psql stopped at the error above ($project); nothing after it was applied"

echo "OK $APP_ROLE is set up in $project"
