-- APICenter: least-privilege grant TEMPLATE for ONE legacy MySQL database.
-- Placeholders only. Copy to deploy/sql/<db>-grants.sql per wave and fill from that module's table in
-- .claude/DATABASE_SCHEMA.md. Run by the legacy server admin (never by the app, never by an agent).
-- Engine and version unconfirmed (Q5). Avoids 8.0-only features (roles), so it works on 5.7, 8.x and MariaDB.
--
-- Placeholders:
--   <DB>             the legacy schema name (quote with backticks when it contains a hyphen, e.g. `eorder-approval`)
--   <APP_HOST>       the API server host or address pattern (one statement per API server, no '%')
--   <PASSWORD>       injected from the secret store at run time, never committed
--   <READ_TABLES>    tables the API only reads
--   <WRITE_TABLES>   tables the API inserts into and updates (also every table it locks with FOR UPDATE)
--   <DELETE_TABLES>  tables flagged deletable (hard delete); soft-delete tables never need DELETE

CREATE USER IF NOT EXISTS 'apic_<DB_SHORT>'@'<APP_HOST>' IDENTIFIED BY '<PASSWORD>'
  REQUIRE SSL                       -- remove only if the server has no TLS (Q5) and the owner accepts it
  WITH MAX_USER_CONNECTIONS 30;

-- Read: every mapped table.
GRANT SELECT ON `<DB>`.`<READ_TABLES>`  TO 'apic_<DB_SHORT>'@'<APP_HOST>';

-- Write: INSERT and UPDATE on mapped writable tables. FOR UPDATE needs UPDATE (or DELETE) on the table.
GRANT SELECT, INSERT, UPDATE ON `<DB>`.`<WRITE_TABLES>` TO 'apic_<DB_SHORT>'@'<APP_HOST>';

-- Hard delete: only tables the dba flagged deletable.
GRANT DELETE ON `<DB>`.`<DELETE_TABLES>` TO 'apic_<DB_SHORT>'@'<APP_HOST>';

-- One GRANT per table (repeat the lines above per table). Never:
--   GRANT ALL, GRANT ... ON `<DB>`.*, GRANT ... ON *.*, WITH GRANT OPTION,
--   CREATE, ALTER, DROP, INDEX, REFERENCES, TRIGGER, CREATE ROUTINE, EXECUTE, LOCK TABLES, FILE, PROCESS, SUPER.
-- MyISAM tables: SELECT only (no transactions or row locks, so APICenter never writes them).

-- Verify (read only):
--   SHOW GRANTS FOR 'apic_<DB_SHORT>'@'<APP_HOST>';
-- Rollback (removes access, keeps data):
--   DROP USER 'apic_<DB_SHORT>'@'<APP_HOST>';
