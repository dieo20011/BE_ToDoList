# TodoList API Application

This is a .NET 8 Web API application for a Todo List, using MongoDB as a database.

## Deployment Instructions for Render

Follow these steps to fix deployment issues and successfully deploy the application on Render:

### 1. Required Environment Variables

Make sure these environment variables are set in your Render Dashboard:

- `MONGO_CONNECTION_STRING`: Your MongoDB connection string (e.g., `mongodb+srv://user:password@cluster.mongodb.net/?retryWrites=true&w=majority`)
- `JWT_SECRET`: Required random secret of at least 32 UTF-8 bytes, shared by JWT signing and validation. Changing it invalidates existing sessions.
- `ASPNETCORE_ENVIRONMENT`: Set to `Production`

The `PORT` variable is automatically set by Render.

### 2. Fix Deployment Issues

The following issues have been fixed in this repository:

1. **MongoDB Driver Version**: Updated to a stable version (2.22.0)
2. **SSL Configuration**: Properly configured SSL for MongoDB connections
3. **Docker Configuration**: Updated the Dockerfile with proper SSL certificate handling
4. **Kestrel Configuration**: Configured to listen on the correct port (from environment variable)
5. **Health Check Endpoint**: Added `/health` and `/ping` endpoints for monitoring
6. **Fixed Code Issues**: Resolved all build errors and missing model classes

### 3. Deployment with render.yaml

The repository includes a `render.yaml` file for easy deployment. Simply:

1. Fork this repository
2. Update the `repo` URL in `render.yaml` to point to your forked repository
3. Connect your GitHub account to Render
4. Create a new blueprint from your repository
5. Click "Apply Blueprint"

### 4. Manual Deployment Steps

If you prefer to deploy manually:

1. Clone the repository
2. Build the Docker image:
   ```
   docker build -t todolist-api -f ToDoList_FS/Dockerfile .
   ```
3. Set the required environment variables in Render
4. Deploy as a Web Service on Render, pointing to your repository

### 5. Troubleshooting

If you encounter "exit status 1" errors in Render:
- Check the build logs for specific errors
- Verify MongoDB connection settings
- Ensure all required environment variables are set
- Check SSL/TLS certificate issues

## Sprint report

Each signed-in account can connect to TMT01Collection from Sprint. Use a PAT with
project read and Work Items read permissions. Work Items write is needed for status updates.
GET /api/tfs/connection returns 204 when disconnected, otherwise hasPat=true,
the display name, TFS identity and visible projects. The PAT stays on the server.
PUT accepts name and pat. DELETE removes the stored secret. The JWT subject determines
the MongoDB connection record. Tfs__OwnerId and Tfs__Pat are optional legacy defaults
only for the matching account until it saves or disconnects a personal connection.

GET /api/tfs/sprint?project=<guid>&start=2026-04-01&end=2026-04-30 uses inclusive
UTC+7 dates, cached per user, connection, project and range for two
minutes. Use refresh=true to bypass. Pass page (one-based), pageSize (1–100,
default 10), iteration, day and type (All, Task or Bug). The server returns the
requested items and filtered total. MongoDB TfsHistory stores per-account, per-project work item snapshots, including titles, states and daily activity. Changing or disconnecting the PAT clears that account’s snapshots. On a cache miss or manual refresh the API checks visible IDs and revision numbers in batches and reloads changed or missing histories. Ranges over 366 days omit empty chart columns. The chart and summary cover the selected
iteration across pages, independent of day and type filters. A work item is included if the PAT owner changed
it or it was assigned to them on a revision in the range. The chart counts personal
edits. The sprint filter, assignment and status reflect the latest revision.
PATCH /api/tfs/sprint/{id}/state takes project (GUID), revision and state. Only
currently assigned Tasks and Bugs in the chosen project are editable.

Use host secrets for JWT_SECRET and MONGO_CONNECTION_STRING. Persist and protect
the ASP.NET Core Data Protection key ring across restarts and replicas. Losing the
keys requires reconnecting each account. Do not log request bodies or PATs.
The API host must reach tfs.tmtco.dev. No background sync runs.

## Local Development

For the Angular development server on localhost:4200, use the LocalMongo profile
at https://localhost:7294. Run these commands from the backend repo with Docker running.

```powershell
# First run only. The volume starts empty, so sign up locally.
docker run -d --name todo-dev-mongo -p 127.0.0.1:27017:27017 -v todo-dev-data:/data/db mongo:7.0
# On later runs use docker start todo-dev-mongo instead of docker run.
dotnet run --project ToDoList_FS --configuration Release --launch-profile LocalMongo
```

The local database is separate from Atlas. The other launch profiles below
use different ports and database settings.

To run the application locally **without Docker** (recommended if Docker is not installed or not running):

1. Clone the repository
2. Run `dotnet restore`
3. Run `dotnet build`
4. Run `dotnet run --project ToDoList_FS`

The API will be available at `http://localhost:8080` (or `https://localhost:7291` in Development) with Swagger UI at `/swagger`.

### "ContainerBuildAndLaunch" failed – Docker settings.json not found

If you see:

```text
System.IO.FileNotFoundException: Could not find file '...\AppData\Roaming\Docker\settings.json'
```

the IDE is trying to run the **Docker** launch profile but Docker Desktop is not installed or has never been started.

**Fix options:**

1. **Run without Docker (easiest)**
   - In Visual Studio / Cursor: choose the **"http"** (or **"Project"**) launch profile instead of **"Docker"**, then run/debug.
   - Or from terminal: `dotnet run --project ToDoList_FS` (no Docker).

2. **Use Docker**
   - Install [Docker Desktop](https://www.docker.com/products/docker-desktop/), start it once so it creates `AppData\Roaming\Docker\settings.json`, then use the Docker profile if you want.

## Email verification for Panda

Set these server environment variables before restarting the API. Use the host secret store or .NET user secrets for local development. Keep credentials out of Angular, launchSettings.json and Git.

- SMTP_USER is the sending Gmail account.
- SMTP_APP_PASSWORD is the app password for that account, with spaces removed.
- AUTH_EMAIL_OTP=true enables verification for login and registration. Without this flag, sign-in uses passwords alone. With it enabled a delivery failure blocks sign-in.

Use a single API instance for this setup. Codes, cooldowns and attempt counters live in process memory. A restart cancels pending codes. Gmail SMTP needs outbound STARTTLS on port 587. Confirm existing account emails are correct before enabling this flag. Enabling it invalidates sessions issued without email verification. For multiple replicas use shared atomic challenge storage and distributed rate limits. Configure trusted proxy addresses at deployment so IP limits see the client address.
