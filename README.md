# lovamap-wrapper

## About

A .NET minimal API that controls access to the scientific computing tool LOVAMAP. It uses Docker to spin up containers on-demand that execute LOVAMAP on input files (.csv, .json, .dat, .txt, and image formats like .tif/.lif/.mat). Outputs are saved in an `Output` folder on the parent directory. Job submissions are added to a queue that are executed by a background service in FIFO order as resources become available.

## Authentication

The API supports two authentication flows:

### JWT (User) Authentication

1. Register: `POST /users` with `{ email, password }`
2. Connect: `POST /users/connect` with `{ email, password }` — returns a JWT
3. Include the JWT as `Authorization: Bearer <token>` on subsequent requests

### Client Credentials

1. Create a client: `POST /clients` with `{ name }` (admin only)
2. Generate a secret: `POST /clients/{clientId}/secrets` — returns a one-time secret
3. Connect: `POST /clients/connect` with `{ clientId, clientSecret }` — returns a JWT
4. Include the JWT as `Authorization: Bearer <token>` on subsequent requests

Endpoints are annotated with `.AllowClientOrUser()`, `.AllowUserRoles("Admin")`, or `.AllowAnonymous()`.

## Job Lifecycle

```
Pending ──► Running ──► Completed
                   ├──► Failed
                   └──► Stopped (cancelled)

Pending ──► Stopped (cancelled before execution)
```

- **Pending**: Job is queued, waiting for resources.
- **Running**: A Docker container is actively processing the job.
- **Completed**: Job finished successfully. Results are available.
- **Failed**: Job encountered an error during execution.
- **Stopped**: Job was cancelled by user (via `POST /jobs/{jobId}/cancel`).

The background service checks for `Stopped` status at dequeue time, so even if a job is cancelled between being queued and picked up, it will not execute.

## Job Types and Child Jobs

| Type | Enum | Description |
|------|------|-------------|
| Lovamap | `1` | Core LOVAMAP computation |
| MeshProcessing | `2` | Mesh unite or mesh generation |
| ParticleSegmentation | `3` | Particle segmentation workflow |
| BiomatchaSegmentation | `4` | BioMATCHA 3D segmentation on a GPU (in progress: requests are checked, but not run yet) |

**Child job naming convention**: When a parent job spawns child jobs (e.g., mesh processing), the child `JobId` is formed as `{parentJobId}-{suffix}`:

- `{parentJobId}-mesh-unite` — mesh unite processing
- `{parentJobId}-mesh-gen` — mesh generation
- `{parentJobId}-particle-mesh-gen` — particle mesh generation

This convention is used by the cascade cancel feature to find and stop child jobs.

## API Endpoints

### Health & Info

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/` | Anonymous | Returns "LOVAMAP wrapper is running" |
| `GET` | `/health` | Anonymous | Health check |
| `GET` | `/info` | Anonymous | Returns Docker image versions for lovamap, segmentation-workflows, and particle-segmentation |

### Client Management

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `POST` | `/clients` | Admin | Create a new API client |
| `POST` | `/clients/{clientId}/secrets` | Admin | Generate a new client secret |
| `GET` | `/clients/{clientId}/secrets` | Admin | List client secrets |
| `DELETE` | `/clients/{clientId}/secrets/{secretId}` | Admin | Revoke a client secret |
| `POST` | `/clients/connect` | Anonymous | Authenticate with client credentials, returns JWT |

### User Management

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `POST` | `/users` | Anonymous | Register a new user |
| `POST` | `/users/connect` | Anonymous | Authenticate with email/password, returns JWT |

### Jobs

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/jobs` | Client or User | List jobs (paginated, with optional filters) |
| `GET` | `/jobs/{id}` | Anonymous | Get job by integer ID |
| `GET` | `/jobs/by-jobid/{jobId}` | Anonymous | Get job by string JobId |
| `GET` | `/jobs/{jobId}/children` | Client or User | Get child jobs for a parent |
| `POST` | `/jobs` | Client or User | Submit a new job (multipart form with file upload) |
| `POST` | `/jobs/{jobId}/mesh-processing` | Client or User | Trigger mesh processing for a completed job |
| `POST` | `/jobs/{jobId}/mesh-generation` | Client or User | Trigger mesh generation for a completed job |
| `POST` | `/jobs/{jobId}/cancel` | Client or User | **Cancel a job with cascade** (see below) |
| `DELETE` | `/jobs/{jobId}` | Admin | Delete a single non-running job and its files |
| `DELETE` | `/jobs` | Admin | Bulk delete jobs before a cutoff date |

### Job Results & Files

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/jobs/{jobId}/raw-results` | Anonymous | Download raw result file (.glb, .proto, .json) |
| `GET` | `/jobs/{jobId}/logs` | Client or User | Download job logs (stdout, stderr, errors) |
| `GET` | `/jobs/{jobId}/input-file` | Client or User | Download the original input file |
| `GET` | `/jobs/{jobId}/mesh` | Anonymous | Download the mesh .glb file for a job |
| `GET` | `/jobs/{jobId}/previews` | Client or User | List preview images for a particle segmentation job |
| `GET` | `/jobs/{jobId}/previews/{filename}` | Client or User | Download a specific preview image |

### Admin

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `POST` | `/admin/jobs/{jobId}/generate-previews` | Admin | Generate preview images for a completed segmentation job |
| `POST` | `/admin/jobs/backfill-previews` | Admin | Batch generate previews for all completed segmentation jobs |

### Internal

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `POST` | `/heartbeat` | None (token-based) | Container heartbeat reporting |

---

## Cancel Endpoint (Detailed)

### `POST /jobs/{jobId}/cancel`

Cancels a job and all its active child jobs. Optionally cleans up input/output files.

**Auth**: Client or User

**Path Parameters**:
- `jobId` (string) — The string `JobId` of the job to cancel

**Query Parameters**:
- `cleanupFiles` (bool, optional, default: `false`) — When `true`, deletes the input file and matching output directories after all containers are stopped

**Behavior**:
1. Validates the job exists and is cancellable (not `Completed`, `Failed`, or `Stopped`)
2. Stops the parent job's Docker container (graceful `docker stop -t 10` with 15s timeout, falls back to `docker kill` with 5s timeout)
3. Finds all active child jobs (Pending or Running) whose `JobId` starts with `{parentJobId}-`
4. For each active child: stops its container (if running) and marks it as `Stopped`
5. Marks the parent job as `Stopped`, sets `CompletedAt` and `ErrorMessage`
6. If `cleanupFiles=true`: deletes the input file and matching output directories
7. Saves all DB changes in a single transaction

**Response** (200 OK):
```json
{
  "id": 42,
  "jobId": "abc-123",
  "status": "Stopped",
  "previousStatus": "Running",
  "containerStopped": true,
  "cancelledChildren": [
    {
      "id": 43,
      "jobId": "abc-123-mesh-unite",
      "previousStatus": "Pending",
      "containerStopped": false
    }
  ],
  "inputFileDeleted": false,
  "outputDirsDeleted": 0,
  "message": "Job cancelled successfully"
}
```

**Error Responses**:
- `404` — Job not found
- `400` — Job is not cancellable (already Completed, Failed, or Stopped)
- `500` — Cancellation failed unexpectedly

**Edge Cases**:
- **Child enqueued after cascade**: The background service checks for `Stopped` status at dequeue time, preventing late-enqueued children from executing
- **`--rm` containers**: `docker stop`/`kill` triggers exit + auto-remove, no orphaned containers
- **Double cancel**: Returns 400 ("not cancellable") since the job is already `Stopped`
- **Shared files**: Cleanup happens after all containers are stopped; children are cancelled first to avoid race conditions

**Example**:
```bash
# Cancel a job (keep files for inspection)
curl -X POST https://api.example.com/jobs/abc-123/cancel \
  -H "Authorization: Bearer <token>"

# Cancel and clean up all files
curl -X POST "https://api.example.com/jobs/abc-123/cancel?cleanupFiles=true" \
  -H "Authorization: Bearer <token>"
```

## Job Submission Form Fields (Lovamap)

When submitting a Lovamap job via `POST /jobs`, the following form fields control the
analysis:

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `jobId` | string | — | External job identifier (required) |
| `file` | file | — | Input file: CSV, DAT, or JSON (required unless `sourceJobId` is set) |
| `sourceJobId` | string | — | Resolve input from a completed job's output instead of uploading a file |
| `dx` | string | `"4.0"` | Voxel size |
| `generateMesh` | bool | `true` | Generate pore meshes (passes `--write-pore-meshes` to lovamap) |
| `generateParticleMesh` | bool | `false` | Generate particle meshes |
| `clusterExteriorPores` | bool | LOVAMAP's default (on) | Merge exterior pores connected through surface pores into one pore. `false` passes `--disable-cluster-exterior-pores` to lovamap so every exterior pore is reported individually. |
| `uploadUrl` | string | — | Callback URL for result upload |
| `uploadToken` | string | — | JWT for authenticated result upload |

Boolean fields accept: `true`/`false`, `1`/`0`, `yes`/`no`, `y`/`n` (case-insensitive).

## BioMATCHA Jobs (in progress)

`POST /jobs/biomatcha` takes a multipart form. Images can be up to 1 GB and are written to disk as they
arrive. Until the Modal client is added, a valid request is answered with 503 `biomatcha_not_available`.

| Field | Required | Default | Description |
|-------|----------|---------|-------------|
| `file` | yes | | Single-channel 3D stack, `.tif` or `.tiff` |
| `jobId` | yes | | External job identifier |
| `objectName` | yes | | `nucleus`, `cell` or `microgel` |
| `diameterUm` | yes | | Typical object diameter in µm |
| `dx`, `dz` | yes | | Pixel size and Z step in µm |
| `dy` | no | | Only checked: must equal `dx` |
| `fluorescentLabel` | no | `1` | `1`: bright objects, `0`: dark objects |
| `minimumVolumePercent` | no | `2` for microgels | Removes objects smaller than this percentage of a sphere with the given diameter. `2` means 2%. Nuclei and cells use a fixed minimum volume unless this is given. |
| `exportLovamapJson` | no | server setting | Also write a LOVAMAP input file |
| `compute` | no | server setting | `auto`, `local` or `modal` |
| `endUserId` | no | | User to count cloud GPU time for. Only accepted from clients that an admin has marked with `PUT /admin/clients/{clientId}/can-act-for-users` and `{ "allowed": true }`. Without it, the client's own shared quota is used. |

Errors are `{ "error", "message" }`. Unknown fields are refused, so that a typo is not silently ignored.

## Tests

`dotnet test WrapperApi.Tests` starts the API on a temporary Postgres, so `initdb` and `postgres` must be on
the PATH. It does not use your own database, settings or Modal token.

## Environment Variables

| Variable | Default | Description |
|----------|---------|-------------|
| `LOVAMAP_CORE_DB` | — | PostgreSQL connection string (required) |
| `LOVAMAP_IMAGE` | `ghcr.io/seguralab/lovamap:latest` | Docker image for LOVAMAP computation |
| `LOVAMAP_ENTRYPOINT` | `/app/entrypoint.sh` | Entrypoint script in the LOVAMAP container |
| `SEGMENTATION_WORKFLOWS_IMAGE` | — | Docker image for segmentation workflows |
| `PARTICLE_SEGMENTATION_IMAGE` | — | Docker image for particle segmentation |
| `PLATFORM` | `linux/amd64` | Docker platform flag |
| `WRAPPER_API_URL` | `http://localhost:8080` | URL the wrapper API is reachable at (for heartbeats) |
| `MAX_CONCURRENT_JOBS` | `1` | Docker jobs run at once. Each container may use up to 25 GB of memory. |
| `BIOMATCHA_COMPUTE_DEFAULT` | `modal` | Where BioMATCHA jobs run if the request does not say: `auto`, `local` or `modal` |
| `BIOMATCHA_COMPUTE_ALLOWED` | `modal` | Comma-separated values that a request may use |
| `BIOMATCHA_MODAL_URL` | | Base URL of the BioMATCHA Modal API |
| `BIOMATCHA_MODAL_KEY`, `BIOMATCHA_MODAL_SECRET` | | Modal proxy token (secret). Set them in `.env.production` or `.env.preproduction` in LOVAMAP_Core, never in the repo. |
| `BIOMATCHA_IMAGE` | | Image for local GPUs, shown in `/info` (not used yet) |
| `BIOMATCHA_EXPORT_LOVAMAP_JSON_DEFAULT` | `false` | Default of `exportLovamapJson`. Keep it off until BioMATCHA's export handles images with no objects. |
| `HEARTBEAT_TOKEN` | `sdf923lsd` | Token for heartbeat authentication |
| `DOCKER_NETWORK_NAME` | `lovamap_core_network` | Docker network for job containers |
| `HOST_INPUT_DIR` | Same as app input dir | Host-mapped input directory for Docker volume mounts |
| `HOST_OUTPUT_DIR` | Same as app output dir | Host-mapped output directory for Docker volume mounts |
| `NFS_INPUT_DIR` | — | NFS-mounted input directory (fallback) |
| `NFS_OUTPUT_DIR` | — | NFS-mounted output directory (fallback) |
| `JOB_RUN_AS_UID` | — | UID to run job containers as |
| `JOB_RUN_AS_GID` | — | GID to run job containers as |
| `DISABLE_RESULT_UPLOAD` | `false` | Skip uploading results after job completion |
| `SEG_WORKFLOW_ENTRYPOINT` | — | Custom entrypoint for segmentation workflow containers |
| `SEG_WORKFLOW_SCRIPT` | — | Workflow script path |
| `SEG_WORKFLOW_MODE` | — | Workflow mode |
| `SEG_WORKFLOW_NAME` | `unite_meshes` | Default segmentation workflow name |
| `NFS_SYNC_SCRIPT` | — | Script for NFS file synchronization |
