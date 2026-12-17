# PAPI Status Page

The wallboard shows each server's Polaris API version, check results and response times.
The header dot and browser tab icon turn green when every server passes. Failed checks,
incomplete scans and configuration errors turn both red. `Checked at` shows when the
scan finished in Eastern Time. It stays hidden if the scan never started. Reload the
page for a fresh scan. The four check indicators follow the order of the results on
each card. A client setup failure appears as a single failed step.

Request `/?format=prtg` for PRTG XML. A successful scan reports the time in milliseconds for
`ApiVersionGet`, `OrganizationsGet` and `BibKeywordSearch`. API key validation also affects
the overall status. A failed check produces an error message identifying the server and
operation. PRTG ignores measurements on failed scans, so those responses omit channels.

API key validation requires an explicit zero `PAPIErrorCode` in the response body.
Organization and keyword search checks require a nonempty list of records with
no null entries. Each organization must have a positive `OrganizationID` and
each search record must have a positive `ControlNumber`. The list length must
match the row count in `PAPIErrorCode`.
For keyword searches, this count applies to the returned page. The search must
also find more than 100 matches across all pages. Empty or inconsistent results
mark the server unhealthy on the dashboard and produce a PRTG error.

Each server contributes three channels. Split lists longer than 16 servers across
sensors to stay within PRTG's 50-channel limit. The dashboard can show larger lists.
Use distinct server names for consistent channel history. Repeated names receive
numbered suffixes in display order, skipping names already in use.

## Build and test

Install the .NET 10 SDK and run these commands from the repository root.
The build restores [Clc.Prtg 0.1.0-beta.1](https://www.nuget.org/packages/Clc.Prtg/0.1.0-beta.1)
from NuGet.org. No other repository checkout is required.

```powershell
dotnet restore .\src\papi-status-page.sln --locked-mode
dotnet build .\src\papi-status-page.sln -c Release --no-restore
dotnet test .\src\papi-status-page.sln -c Release --no-build
```

The tests use simulated Polaris responses and isolated settings. They require no
SQL Server, live API access or local operational configuration. The wallboard uses
server-rendered Razor views, local CSS and SVG icons. It requires no JavaScript or
third-party frontend libraries.

Both projects track their dependency locks, including the `win-x64` target.
After an intentional dependency update, run `dotnet restore .\src\papi-status-page.sln --force-evaluate`
and review both `packages.lock.json` files.

## Clc.Deployment releases

[CI](.github/workflows/ci.yml) runs on branch pushes and pull requests to
`master`. It checks the release configuration and runs the locked Release
build and tests on a GitHub-hosted Windows runner with read-only repository
access. Merging to `master` runs CI without publishing a release.

[The release configuration](.clc/release.json) uses contract 4 and the
conventional application and test projects. It enables read-only configuration
validation before replacement. When upgrading the toolkit, update
`orchestration.sharedRevision`, every toolkit workflow and checkout reference,
and the matching `Clc.Deployment.AspNetCore` package and locks together.

To repeat CI's additional routing check locally, use PowerShell 7 with a
separate checkout of [the pinned toolkit](https://github.com/clcdpc/clc-deployment/tree/35c62247da6891725c725f77006d361710212182).
This test uses sample tag strings offline. It creates no tags or releases.

```powershell
./tests/Test-ReleaseRouting.ps1 -ToolkitRoot ../clc-deployment
```

### Before enabling releases

Follow the toolkit's [GitHub setup guide](https://github.com/clcdpc/clc-deployment/blob/35c62247da6891725c725f77006d361710212182/docs/github-setup.md).
Protect `master` and version tags, restrict release operators, enable immutable
releases and allow access to the shared workflows. Use a dedicated restricted
Windows runner per target. Each target ID is both its environment name and
its runner label. Allow commissioning from protected `master` and only the
appropriate release tags in each environment.

Set `CLC_RUNTIME_ACCOUNT` and, if needed, `CLC_HTTPS_BINDINGS` exclusively on
each target environment. Remove definitions at repository and organization
scope. The DEV and Production targets both run ASP.NET Core in `Production`
with separate host configuration. The tag selects the target.

### Release and acceptance

**Pushing a DEV or stable version tag requests deployment.** The
[tag workflow](.github/workflows/build.yml) calls the shared builder to
qualify the exact tagged source, then publishes the verified `release.zip`
as an immutable GitHub Release. Use a beta for the first packaging check.

| Example tag | Result after qualification |
| --- | --- |
| `v0.1.0-beta.1` or `v0.1.0-rc.1` | Publish only |
| `v0.1.0-dev.1` | Publish and deploy to `papi-status-page-dev` |
| `v0.1.0` | Publish and deploy to `papi-status-page-production` from protected `master` history |

After deployment, check the release receipt in `Deployment\state.json` and
the identity at `/health/ready`. Verify the dashboard and PRTG separately.
With the four-server configuration, expect four successful checks per server
and 12 distinct timing channels across Prod, Dev, Train and Auth Only.

### Recovery

If preparation or configuration validation fails before replacement, fix
the reported issue and rerun the failed deployment job for the same release.
If replacement or readiness fails, preserve the state record, attempt ID
and verified backup. Confirm IIS is stopped and follow the pinned
[recovery procedure](https://github.com/clcdpc/clc-deployment/blob/35c62247da6891725c725f77006d361710212182/docs/deployment.md#retry-and-recovery)
to restore the previous application or authorize a repair forward. A
first-install restore without an earlier successful receipt leaves IIS stopped.
External settings and other persistent data require separate recovery.

## Configure the application

`Clc.Configuration` reads one startup snapshot from
`C:\ProgramData\clc-papi-status-page\Config\application.json` on Windows.
Use the [example](src/papi-status-page/application.Example.json) as a template.
To find the application data directory on the current machine without starting
the site or performing any checks, run the following command after building.

```powershell
dotnet .\src\papi-status-page\bin\Release\net10.0\papi-status-page.dll --clc-appdata-directory
```

### Local development and unmanaged installations

Create the `Config` directory under the reported location. For an existing
.NET 10 installation, copy `C:\ProgramData\papi-status-page\Config\application.json`
to the new location before switching builds. Preserve the original file and
its access restrictions. Logs follow the new root.

### Fresh Clc.Deployment hosts

Let the toolkit create `C:\ProgramData\clc-papi-status-page`. Fresh initialization
fails if the directory, IIS site or application pool already exists.

1. Dispatch [Initialize Deployment Host](.github/workflows/initialize-deployment.yml)
   from protected `master` for the intended target. Run **Preview** first
   and review the proposed paths, site, pool and HTTPS bindings.
2. After approval run **Initialize** for the same target and inputs. The toolkit
   creates the application root and its `Config`, `Logs` and `Application` directories.
   Enter the runtime account credentials in IIS Manager and confirm the
   HTTPS hostname and certificate.
3. Provision `Config\application.json` under that root. Grant the runtime
   identity read access to the configuration and write access to `Logs`.
4. Check the settings with the [read-only validator](#read-only-deployment-validation)
   and dispatch **Validate** for the same target before deploying.

### Server settings

Keep operational settings outside the checkout and published site.

1. To migrate from the Framework version, place the original `config/config.json`
   array under the `Servers` property of the new JSON object. Preserve the names
   and display order for stable PRTG channels. Omit `DisplayOrder` to use 99
   or supply a base-10 integer. Each configured server needs an absolute HTTP or
   HTTPS URL in `Hostname` and nonblank `AccessId` and `AccessKey` values.
   The wallboard, PRTG and deployment validator reject the example hostname and
   placeholder credentials. Staff overrides still use `StaffDomain`,
   `StaffUsername` and `StaffPassword` for the version check.
2. For custom requests, carry over `db_server` and `application_name` from the old
   Web.config. The default dashboard runs independently of SQL Server.
3. Restart the app after editing the file. A missing or malformed file stops
   startup. Within a valid file, invalid server entries are reported by position
   starting at 1. The dashboard still checks valid entries. PRTG reports an
   error for an incomplete scan.

To run locally, use `dotnet run --project .\src\papi-status-page`.
Open `/` for the dashboard and `/?format=prtg` for sensor XML. Each request
performs a fresh scan.

### Read-only deployment validation

Validate a staged configuration before starting the host. Use an absolute path
and the intended ASP.NET Core environment (`Production` or `Staging`).

```powershell
dotnet .\src\papi-status-page\bin\Release\net10.0\papi-status-page.dll --validate-deployment --configuration-path "C:\ProgramData\clc-papi-status-page\Config\application.json" --environment Production
```

The command returns a single contract-v2 JSON response and exits with 0 for
success or 1 for failure. Both validation and readiness require 1–16 servers,
each with an absolute HTTP or HTTPS URL in `Hostname`, a nonblank access ID
and key, and a valid display order if supplied. Replace the example host
(`papi.example.org`) and both placeholders (`<access ID>` and `<access key>`).
`Servers.2.Invalid` identifies the second entry. The command does not start
the site, write logs, contact Polaris or query SQL.

### Deployment readiness

`GET /health/ready` returns the Clc.Deployment version 2 JSON contract with
the application ID, release ID, source commit, runtime environment and status.
The endpoint is anonymous and sends `Cache-Control: no-store`. It returns 200
once a release host has started in Production or Staging with a valid server
list. Invalid server entries keep readiness at 503 while the dashboard remains
available for diagnosis. A missing or malformed configuration file prevents startup.

Ordinary Debug and Release builds have a synthetic identity and return 503.
The deployment builder supplies `ClcApplicationId=papi-status-page`,
`ClcReleaseId` (for example `v0-1-0-dev-1`) and `ClcSourceCommit` (full Git SHA)
for a framework-dependent `win-x64` Release build. The assembly records these
values and `Clc.IdentityKind=Release`. The companion package is pinned to
`0.1.0-beta.20` to match the deployment toolkit.

Readiness never calls Polaris or SQL. A Polaris outage must remain visible
through the dashboard and `/?format=prtg` without making the monitor unavailable.

### Custom requests

Supply either a base64-encoded UTF-8 server array in `config` or the individual
`hostname`, `accessId` and `accessKey` parameters. Use the `x-api-key` header
for authorization. The existing `api_key` parameter is also supported.
Use HTTPS and send sensitive values in a form body instead of the URL.
The application identity needs read access to the `ApiKeys` table in
`clc_web_membership` through Windows integrated authentication. Verify the SQL
server certificate and connectivity with Microsoft.Data.SqlClient before rollout.

### Logging

`Clc.Logging` writes daily logs under the application's `Logs` directory.
For configured servers, the monitor logs the first failure and subsequent
recovery of each check. Request overrides do not update that state.
If scans overlap, each request returns its own results. Once a newer scan
updates the log state, an older scan finishing later cannot change it.
Configuration and SQL errors are logged without including the submitted config
or API keys. To enable optional Application Insights telemetry, set
`APPLICATIONINSIGHTS_CONNECTION_STRING` in the host environment.

## Manual IIS packaging for unmanaged installations

For managed hosts, use the Clc.Deployment release workflow after commissioning.
For manual installations, keep machine-specific Visual Studio publish profiles
in `src/papi-status-page/Properties/PublishProfiles/`. Git ignores these profiles.

Install the .NET 10 Hosting Bundle on the IIS server. Give the app pool identity
read access to the external configuration and write access to the log directory.
Package to a clean staging folder for review with the following command.

```powershell
dotnet publish .\src\papi-status-page\papi-status-page.csproj -c Release -o .\artifacts\site
```

The Web SDK generates the IIS `web.config`. The package includes the example
configuration and excludes the legacy and operational server files. Check
`artifacts/site` for files left over from earlier builds. Back up the current
site and its configuration, then stage the new version in a separate directory.
Verify the dashboard and `/?format=prtg` before switching IIS to the new version.

## License

Central Library Consortium licenses the code it wrote for this project under
[AGPL-3.0-only](LICENSE). Third-party components retain their own licenses.
See the [copyright notice](COPYRIGHT.md).
