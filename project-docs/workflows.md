# Workflow Diagrams

This document shows the two main workflows we discussed for BudgetTracker:

- Entity Framework Core database changes
- Mobile delivery: the site, installed to a phone's home screen

## 1. Entity Framework Core Workflow

```mermaid
flowchart TD
    A[Change model or Fluent API configuration] --> B[Create migration]
    B --> C[Review generated migration]
    C --> D[Apply database update]
    D --> E[Run app and verify behavior]
    C --> F[Generate SQL script if needed]

    A1["Models and configurations<br/>BudgetTracker.Domain/Models<br/>BudgetTracker.Domain/Data/Configurations"]
    B1["dotnet ef migrations add Name<br/>project: Domain<br/>startup: Server"]
    D1["dotnet ef database update<br/>records migration in __EFMigrationsHistory"]

    A --- A1
    B --- B1
    D --- D1
```

```mermaid
sequenceDiagram
    participant Dev as Developer
    participant EF as EF Core
    participant Snap as Model Snapshot
    participant Db as PostgreSQL

    Dev->>EF: Change entity or Fluent API config
    Dev->>EF: dotnet ef migrations add NewChange
    EF->>Snap: Compare current model to snapshot
    EF->>Dev: Generate migration files
    Dev->>EF: dotnet ef database update
    EF->>Db: Run migration SQL
    Db->>EF: Success
```

### What gets updated

- A new migration file pair in [BudgetTracker.Domain/Migrations](../BudgetTracker.Domain/Migrations)
- [BudgetTrackerDbContextModelSnapshot.cs](../BudgetTracker.Domain/Migrations/BudgetTrackerDbContextModelSnapshot.cs)
- The database schema through `__EFMigrationsHistory`

## 2. Mobile Delivery Workflow

The phone app is the deployed site, added to the home screen. There is no second build: deploying the client updates the
app the next time it opens. Details and the App Store alternative are in [mobile-strategy.md](mobile-strategy.md).

```mermaid
flowchart LR
    A[React + Vite build] --> B[Deploy the Worker and client]
    B --> C[Website]
    B --> D[Home screen app, same address]
```
