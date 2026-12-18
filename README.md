# Amnikon Projects API

This ASP.NET Core API runs the standalone Projects workspace on the local computer. Projects, tasks, billing records, and audit history reset when the backend restarts. Amounts are in Indian rupees.

## Run the app

Open [Amnikon.Projects.slnx](Amnikon.Projects.slnx) in Visual Studio with the .NET 10 SDK and run the Projects.Api profile. The API listens at http://127.0.0.1:5184.

In the [pm-frontend repository](https://github.com/Sxhilshxikh/pm-frontend), open its frontend folder and run npm ci for initial setup and npm run dev to start the app at http://127.0.0.1:5173. Open that address in Edge. The workspace opens directly without sign-in.

Project approvals, billing checks, and closure rules run in the backend. Because this is a local workspace, audit entries use a shared workspace label. Set Projects__UseSampleData=false to start with no sample projects.

## Smoke test

Run node tests/smoke.mjs against a separate instance and set SMOKE_DISPOSABLE=1 and BASE_URL for that instance.

## Source layout

- `Projects.Api/Program.cs` starts the application and wires its services.
- `Projects.Api/Endpoints` defines the HTTP routes.
- `Projects.Api/Middleware` checks local access and returns API errors.
- `Projects.Api/Domain` defines workspace models and access rules.
- `Projects.Api/Workspaces` manages in-memory records, with workflow rules under `Validation`.

