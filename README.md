# Amnikon Projects API

This ASP.NET Core API runs the standalone Projects workspace on the local computer. Projects, tasks, billing records, and audit history are stored in SQL Server. Amounts are in Indian rupees.

## Run the app

Copy Projects.Api/appsettings.Development.example.json to Projects.Api/appsettings.Development.json for local SQL Server development (the latter is ignored by Git), or configure the two connection strings through environment variables. Do not reuse the local certificate-trust setting on a remote instance.

Create a database named `ProjectManagement` on `localhost\SQLEXPRESS`. In Visual Studio, open [Amnikon.Projects.slnx](Amnikon.Projects.slnx) with the .NET 10 SDK and run the **Projects.Api** profile. The development profile uses Windows Authentication, with certificate trust configured for the local instance. The Windows account running the API needs permission to create its tables on first run and to read and write them afterward. The API listens at http://127.0.0.1:5184.

The administrator signs in with the email and password for the `admin` row (ID 1) in `User.dbo.Users`. Use **Roles and Permissions → Add user** to add an account. The API adds role and team columns to the existing table and verifies ASP.NET Core Identity password hashes at sign-in. On Windows, run the API under the same Windows account and project path so the default ASP.NET Core Data Protection key store can preserve sessions across restarts. Resetting a password ends that user's existing sessions.

Override the database connections with `ConnectionStrings__Projects` and `ConnectionStrings__Users` when using another instance. The API creates `dbo.ProjectRecords` and `dbo.ProjectAudit` in the projects database. The account used by the backend needs permission to add role and team columns on first launch, and to read and insert user rows after that. Configure certificate validation for a remote instance and keep credentials out of source control.

In the frontend folder, run npm ci for initial setup and npm run dev to start the app at http://127.0.0.1:5173. Open that address in Edge and sign in with the local administrator account.

Project approvals, billing checks, and closure rules run in the backend. Audit history records the account or system action responsible for updates. Set Projects__UseSampleData=false to start with no sample projects.

## Microsoft sign-in

Create a single-tenant Microsoft Entra ID app registration with a **Web** redirect URI of `https://<projects-host>/api/auth/microsoft/callback`. Use the HTTPS origin that serves Projects and forwards `/api` to the loopback C# API. Configure the proxy to set `X-Forwarded-Proto: https` for TLS requests.

Set these values in the API environment:

- `MicrosoftSignIn__TenantId` and `MicrosoftSignIn__ClientId` from the app registration.
- `MicrosoftSignIn__ClientSecret` from your secret store.
- `MicrosoftSignIn__PublicOrigin` to the Projects HTTPS origin, without a path.
- `MicrosoftSignIn__AccountLinks__<Entra-object-ID>` to the existing Projects account ID, for example `user-2`. Add one entry per linked person. Use the user's object ID in the configured tenant.

Restart the backend after updating the configuration. The button enables once the provider settings and at least one account link are present. Projects continues to enforce the linked account's existing role and team. [Microsoft Entra sign-in setup](https://learn.microsoft.com/en-us/entra/msidweb/getting-started/quickstart-webapp)

## Smoke test

Run `node tests/smoke.mjs` against a separate API instance configured with disposable SQL Server databases. Set `SMOKE_DISPOSABLE=1`, `BASE_URL`, `SMOKE_ADMIN_EMAIL`, and `SMOKE_ADMIN_PASSWORD` for that instance. The smoke test writes sample records.

## Source layout

- `Projects.Api/Program.cs` starts the application and wires its services.
- `Projects.Api/Endpoints` defines the HTTP routes.
- `Projects.Api/Middleware` checks local access and returns API errors.
- `Projects.Api/Authentication` handles sign-in, session validation, and user database reads.
- `Projects.Api/Domain` defines workspace models and access rules.
- `Projects.Api/Workspaces` manages records, with SQL Server access under `Storage` and workflow rules under `Validation`.
