#!/bin/sh
set -eu

if [ "$(id -u)" = 0 ]; then
    chown postgres:postgres "$(dirname "$PGDATA")"
    exec gosu postgres /bin/sh "$0"
fi

umask 077
passfile=/var/lib/postgresql/.pgpass
escaped_password=$(printf '%s' "$REPLICATION_PASSWORD" | sed 's/[\\:]/\\&/g')
printf 'postgres:5432:replication:lab6_replicator:%s\n' "$escaped_password" > "$passfile"

primary_connection="host=postgres port=5432 user=lab6_replicator passfile=$passfile application_name=lab6_replica"
if [ -s "$PGDATA/PG_VERSION" ]; then
    primary_id=$(psql -XAtw "$primary_connection dbname=replication replication=true connect_timeout=3" \
        -c IDENTIFY_SYSTEM | cut -d '|' -f 1)
    replica_id=$(LC_ALL=C pg_controldata "$PGDATA" | awk -F ': *' '/Database system identifier/ {print $2}')
    if [ -n "$primary_id" ] && [ "$primary_id" != "$replica_id" ]; then
        backup=$(mktemp -d "$PGDATA.previous.XXXXXX")
        mv "$PGDATA" "$backup/data"
        printf 'Primary cluster changed. Previous replica data saved in %s/data\n' "$backup"
    fi
fi

if [ ! -s "$PGDATA/PG_VERSION" ]; then
    staging="$PGDATA.bootstrap"
    rm -rf "$staging"
    trap 'rm -rf "$staging"' EXIT
    pg_basebackup -d "$primary_connection" \
        -D "$staging" --wal-method=stream --write-recovery-conf --no-password
    mv "$staging" "$PGDATA"
    trap - EXIT
fi

test -f "$PGDATA/standby.signal"
exec postgres -c hot_standby=on -c listen_addresses='*' -c hba_file=/opt/lab6/pg_hba.conf
