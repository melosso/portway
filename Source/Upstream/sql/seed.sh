#!/bin/bash
set -euo pipefail

sql() { /opt/mssql-tools18/bin/sqlcmd -C -I -b -S sql -U sa "$@"; }

for db in 500 700 CRM; do
  sql -Q "IF DB_ID('$db') IS NULL CREATE DATABASE [$db]"
  # Service/Cancellations reads the tables of Service/Requests
  for endpoint in Company/Departments Company/Divisions Company/Employees Service/Requests Service/Cancellations; do
    sql -d "$db" -i "/endpoints/$endpoint/definitions/database_objects.sql" >/dev/null
  done
  sql -d "$db" -i /sql/rows.sql
  echo "$db seeded"
done
