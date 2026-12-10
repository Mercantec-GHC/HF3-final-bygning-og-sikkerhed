# Environment configuration

The API reads `appsettings*.json` first. A local `.env` file is used only as a fallback for keys missing from appsettings. The file is searched in the current directory and its parent directories, or can be selected with `DOTNET_ENV_FILE`.

If a key exists in appsettings, that value wins. Values from `.env` fill only missing keys. Copy `.env.example` to `.env` and replace all `CHANGE_ME` values. Keep the real `.env` outside Git.

Nested ASP.NET Core keys use two underscores, for example:

```text
ConnectionStrings__SafetyDb=Host=db;Port=5432;Database=byggeplads_safety;Username=safety_admin;Password=...
Security__HmacSharedSecret=...
WebPush__PrivateKey=...
DmiWind__ApiKey=...
```

`ASPNETCORE_ENVIRONMENT` and `ASPNETCORE_URLS` are read early by the host builder. Other application settings use the appsettings-first fallback behavior described above.
