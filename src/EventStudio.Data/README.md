# EventStudio.Data

EF Core + SQLite (WAL mode) persistence (§11) and the services built directly on it.

- `EventStudioDbContext` — tables for M1: Events, EventAccess, StreamSessions, Incidents, Recordings, AuditLog.
  Viewers/ChatMessages arrive in M2, PairedDevices in M4 (each as a new migration).
- `DatabaseInitializer` — backs up the DB file, then applies migrations (§14 upgrade).
- `SecretStore` — `secrets.bin`, DPAPI-encrypted on Windows (SEC-09).
- `EventService` — CRUD, links/PINs, QR, invite text, state changes + audit, deletion (FR-EVT-*).

Add a migration:
```
dotnet tool restore
dotnet ef migrations add <Name> --project src/EventStudio.Data
```
