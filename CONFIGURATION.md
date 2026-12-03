# ClientVetHub configuration

Runtime configuration is loaded from the normal ASP.NET Core configuration providers. For a quick production migration, place `appsettings.Production.json` beside the published DLLs and run the application with `ASPNETCORE_ENVIRONMENT=Production`.

The production file contains database, Redis, JWT, and SMTP credentials. It is intentionally ignored by Git. Restrict its filesystem permissions and do not commit it.

The same values can later be supplied through environment variables or a deployment secret store:

```text
ConnectionStrings__TenantDb
ConnectionStrings__MasterDb
ConnectionStrings__Redis
Jwt__Key
Smtp__Password
```

Credentials that were previously committed in source control should be rotated after the migration.
