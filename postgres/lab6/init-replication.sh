#!/bin/sh
set -eu

psql -X -h postgres -U postgres -d UserService -v ON_ERROR_STOP=1 \
    --set=replication_password="$REPLICATION_PASSWORD" <<'SQL'
SELECT 'CREATE ROLE lab6_replicator WITH LOGIN REPLICATION'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'lab6_replicator') \gexec
ALTER ROLE lab6_replicator WITH LOGIN REPLICATION PASSWORD :'replication_password';
SQL
