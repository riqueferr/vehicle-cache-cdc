#!/bin/bash
# Runs once, on an empty data directory (/docker-entrypoint-initdb.d).
# Schema and roles: ADR-0004 (debezium owns the tables so it can create the filtered publication).
set -euo pipefail
# psql reads the passwords from the environment (\getenv), so they never appear in an argument list.
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
\getenv debezium_pw DEBEZIUM_PASSWORD
\getenv writer_pw WRITER_PASSWORD
CREATE ROLE debezium WITH LOGIN REPLICATION PASSWORD :'debezium_pw';
CREATE ROLE writer WITH LOGIN PASSWORD :'writer_pw';
GRANT CREATE ON DATABASE fleet TO debezium;

-- The CHECKs refuse rows the worker could not parse: an empty id, or a timestamp outside years 0001-9999 (infinity too).
CREATE TABLE vehicles (
    vehicle_id text        PRIMARY KEY CHECK (vehicle_id <> ''),
    state      text        NOT NULL,
    updated_at timestamptz NOT NULL CHECK (updated_at >= '0001-01-01 00:00:00+00' AND updated_at < '10000-01-01 00:00:00+00')
);
ALTER TABLE vehicles REPLICA IDENTITY FULL;

CREATE TABLE positions (
    position_id bigint           GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    vehicle_id  text             NOT NULL CHECK (vehicle_id <> ''),
    lat         double precision NOT NULL CHECK (lat BETWEEN -90 AND 90),
    lng         double precision NOT NULL CHECK (lng BETWEEN -180 AND 180),
    recorded_at timestamptz      NOT NULL CHECK (recorded_at >= '0001-01-01 00:00:00+00' AND recorded_at < '10000-01-01 00:00:00+00')
);

ALTER TABLE vehicles  OWNER TO debezium;
ALTER TABLE positions OWNER TO debezium;
GRANT SELECT, INSERT, UPDATE, DELETE ON vehicles TO writer;
GRANT SELECT, INSERT ON positions TO writer; -- insert-only (ADR-0004)
GRANT USAGE ON SEQUENCE positions_position_id_seq TO writer;
SQL
