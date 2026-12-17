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
| ParticleSegmentation | `3` | Segmentation of an image. `segmentationMethod` is `gong` (default, in a local container) or `biomatcha` (Cellpose on a cloud GPU), see [Segmentation Jobs](#segmentation-jobs). |
| MonolayerAnalysis | `4` | Particle diameters in a 2D image, with Cellpose or circle finding, see [Monolayer Analysis Jobs](#monolayer-analysis-jobs). Has no child jobs. |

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
| `GET` | `/info` | Anonymous | Returns Docker image versions for lovamap, segmentation-workflows, and particle-segmentation, and the BioMATCHA version deployed on Modal |

### Client Management

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `POST` | `/clients` | Admin | Create a new API client |
| `POST` | `/clients/{clientId}/secrets` | Admin, or the client itself | Generate a new client secret |
| `GET` | `/clients/{clientId}/secrets` | Admin, or the client itself | List client secrets |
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
| `POST` | `/jobs` | Client or User | Submit a new job of any type (multipart form with file upload) |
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
| `GET` | `/jobs/{jobId}/particle-diameters` | Owner or Admin | Diameter of every particle of a segmentation or monolayer job, with a flag for those at the image edge |
| `GET` | `/jobs/{jobId}/previews` | Client or User | List preview images for a particle segmentation or monolayer job |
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

## Segmentation Jobs

Send `jobType=ParticleSegmentation` to `POST /jobs`, and choose the method:

| | `segmentationMethod=gong` (default) | `segmentationMethod=biomatcha` |
|---|---|---|
| Runs | In a container on this machine | On a cloud GPU (Modal), counted against a quota |
| Segments | Particles | Particles (`microgel`), cells and nuclei |
| Files | `.tif`, `.tiff`, `.lif`, `.mat`, up to 500 MB | `.tif`, `.tiff`, up to 1 GB. One channel, square pixels. |
| Object size | `diameterUm`, or `radiusUm` | `diameterUm` |
| Unknown fields | Ignored | Refused |

**Use `diameterUm` for both.** Gong's code takes a radius, so half the diameter is passed on. `radiusUm` keeps working
for Gong. If both are sent and do not match, the job is refused. Gong's other fields are in the
[API reference](../documentation/api-reference.md).

Both methods make a particle mesh when they finish (`{jobId}-mesh-gen`), and their result can be the `sourceJobId` of a
LOVAMAP job. Both have preview images at `/jobs/{jobId}/previews`, see [Preview images](#preview-images) for BioMATCHA.

Files are written to disk as they arrive.

## Monolayer Analysis Jobs

Send `jobType=MonolayerAnalysis` and one single-channel 2D `.tif` or `.tiff` to `POST /jobs`. Optional: `diameterUm`
(approximate diameter, recommended), `pixelSizeUm` (if the file has no calibration) and `method`: `cellpose` (default) or
`circles` (circle finding for round particles, needs monolayer-analysis 0.2.0 or newer).

The container (`MONOLAYER_ANALYSIS_IMAGE`) runs on CPU and without a network. It refuses flags that it does not know,
so do not pass it Gong's. It sends no heartbeats and makes its own previews. The result is `results.json`; see the
[API reference](../documentation/api-reference.md#monolayer-analysis-jobs).

**Setting it up on a server:**

1. Give the server access to the image, which is private: `docker login ghcr.io` with an account that can read it.
2. Add `MONOLAYER_ANALYSIS_IMAGE=ghcr.io/seguralab/monolayer-analysis:<version>` to `.env` (read by compose) and to
   `.env.production` or `.env.preproduction` (read by this API). Do this before deploying: like the other job images, it is
   pulled by `docker compose up`, which can fail if the variable is not set or the image cannot be pulled.
3. Run `docker compose up -d --build`, and check `monolayerAnalysis` in `/info`. `docker compose restart` is not enough:
   it does not read the `.env` files again.
4. Only then update lovamap-gw.

## BioMATCHA Jobs

| Field | Required | Default | Description |
|-------|----------|---------|-------------|
| `file` | yes | | Single-channel 3D stack, `.tif` or `.tiff` |
| `jobId` | yes | | External job identifier |
| `jobType`, `segmentationMethod` | yes | | `ParticleSegmentation` and `biomatcha` |
| `objectName` | yes | | `nucleus`, `cell` or `microgel` |
| `diameterUm` | yes | | Typical object diameter in µm |
| `dx`, `dz` | yes | | Pixel size and Z step in µm |
| `dy` | no | | Only checked: must equal `dx` |
| `fluorescentLabel` | no | `1` | `1`: bright objects, `0`: dark objects |
| `minimumVolumePercent` | no | `2` for microgels | Removes objects smaller than this percentage of a sphere with the given diameter. `2` means 2%. Nuclei and cells use a fixed minimum volume unless this is given. |
| `exportLovamapJson` | no | server setting | Also write a LOVAMAP input file |
| `resolution` | no | `normal` | Voxel count of the LOVAMAP file: `normal` (about 50 million) or `high` (about 200 million). Does not change the segmentation itself. |
| `compute` | no | server setting | `auto`, `local` or `modal` |
| `endUserId` | no | | User to count cloud GPU time for. Only accepted from clients that an admin has marked with `PUT /admin/clients/{clientId}/can-act-for-users` and `{ "allowed": true }`. Without it, the client's own shared quota is used. |

Errors are `{ "error", "message" }`. Unknown fields are refused, so that a typo is not silently ignored.

### Where jobs run

**For now, every BioMATCHA job runs on Modal.** Running on a local GPU is planned but not built: no GPU counts as
suitable yet, and `BIOMATCHA_IMAGE` is not used.

This API decides where a job runs, once, when it is submitted. A request can ask for a `compute` value, but only one that
`BIOMATCHA_COMPUTE_ALLOWED` lists. Without one, `BIOMATCHA_COMPUTE_DEFAULT` applies.

| `compute` | Runs on |
|-----------|---------|
| `auto` | The local GPU if it is suitable, otherwise Modal if allowed, otherwise 409 `compute_unavailable` |
| `local` | The local GPU only. Without a suitable one: 409 `compute_unavailable`. Never moves to Modal. |
| `modal` | Modal, counted against the [quota](#cloud-gpu-quota) |

"Local" means the machine that runs this API, not the user's own computer. To use the GPU of a PC, LOVAMAP_Core has to run
on that PC, and clients have to connect to it there.

| Machine | `BIOMATCHA_COMPUTE_DEFAULT` | `BIOMATCHA_COMPUTE_ALLOWED` |
|---------|-----------------------------|-----------------------------|
| Production server (no GPU) | `modal` | `modal` |
| Machine with a suitable NVIDIA GPU, once local runs are built | `auto` | `auto,local,modal`, or `auto,local` to forbid Modal |

Both settings default to `modal`, so a GPU machine does not use its own GPU until they are changed.

Clients, including Claude through the MCP, should leave `compute` out, unless the user does not want their data in the
cloud: then send `local`. The full plan, with the GPU requirements and the MCP rules, is in the
[BioMATCHA GPU design doc](https://github.com/seguralab/BioMATCHA/blob/deploy/docs/gpu_compute_design.md).

### Following a job

Poll `GET /jobs/by-jobid/{jobId}`. `heartbeatMessage` shows the stage: `uploading`, `queued`, `loading`,
`segmenting`, `writing`, `downloading`. Modal runs at most 4 jobs at once; the others stay `queued`, which is
not billed and has no time limit.

Extra fields of a finished job:

| Field | Description |
|-------|-------------|
| `objectCount` | Number of objects found |
| `warnings` | Show these to the user. A `Completed` job can still be a poor segmentation. |
| `coverage`, `purity` | Quality, 0 to 1. `null` means not available. It does not mean 0 and is no reason for a warning. |
| `outputFiles` | Names for `GET /jobs/{jobId}/outputs/{name}` |
| `gpuSeconds` | `estimated`, `container` (time used), `counted` (taken from the quota), `refunded` |
| `computeRequested`, `computeResolved`, `computeDetails` | Where it ran. `computeDetails` is JSON text. |
| `biomatchaVersion`, `biomatchaCodeVersion` | Version and git commit that ran, also for failed and cancelled jobs. `null` if Modal did not report them. |

The main result (`resultPath`, `/raw-results`) is the LOVAMAP input file, so a LOVAMAP job can use the job as its
`sourceJobId`. If no objects were found, the job is `Completed` with `objectCount` 0 and a warning, and the result
is the labels image. No mesh is made, and using such a job as a source gives 400 `no_lovamap_input`.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| `GET` | `/jobs/{jobId}/outputs` | Owner or Admin | List the result files |
| `GET` | `/jobs/{jobId}/outputs/{name}` | Owner or Admin | Download one result file |

### Preview images

Before the upload, while the job is still `Pending`, Gong's image (`PARTICLE_SEGMENTATION_IMAGE`) makes the input slices
with `--preview-only`, so that users see them while the job waits for a GPU. If that fails or takes over 2 minutes, the
job continues without them.

When the job finishes, the preview files in its results (`input_slice_*.png`, `segmented_slice_*.png`, `preview_info.json`)
are saved in the `previews` folder and replace the early ones. They are not listed in `outputFiles`. If BioMATCHA could
not make them, the early ones stay.

**Cancelling:** `POST /jobs/{jobId}/cancel` answers 202 with status `Cancelling`. Keep polling: the job becomes
`Stopped`, or `Completed` if it had just finished. `cleanupFiles` has no effect. An unfinished job cannot be
deleted, not even with `force`.

### Cloud GPU quota

Each account has a monthly limit of GPU seconds (calendar month, UTC). A submission reserves an estimate, which is
replaced by the time used. Failed and cancelled runs count too, because they are billed. Accounts are a user, a
client, or an `endUserId` of a client. Over the limit, the answer is 429 `gpu_quota_exceeded` with `usedSeconds`,
`inFlightSeconds`, `estimateSeconds`, `limitSeconds`, `resetsAt` and `requestMoreUrl`.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| `GET` | `/users/me/compute-usage` | Client or User | Usage this month. Trusted clients can add `?endUserId=`. |
| `GET` | `/admin/compute-usage?month=2026-12` | Admin | Usage per account, and `needsReview` |
| `PUT` | `/admin/users/{userId}/compute-quota` | Admin | `{ "monthlyLimitSeconds": 36000, "note": "..." }`. `null` goes back to the default. |
| `PUT` | `/admin/clients/{clientId}/compute-quota` | Admin | The same for a client, or with `?endUserId=` for one of its users |
| `POST` | `/admin/jobs/{jobId}/refund` | Admin | Count the job as 0 seconds |

`needsReview` lists jobs whose time may be too high. If a run is killed or times out, Modal measures until the next
poll, so the time can include a wait of ours, for example while this server was down. `reviewReason` says how long.

### How Modal jobs run

`ModalJobRunner` does the work. Everything it needs is in the database, so it continues after a restart. Modal jobs
do not use the `MAX_CONCURRENT_JOBS` slots. Network errors are retried with the same Modal job ID, which never starts
a second run. **A failed run is never repeated automatically**, because every run is billed. Run only one instance of
this API per database.

**Version:** the number comes from the BioMATCHA repo; nothing is set here. `GET /info` never waits for Modal: it
returns the last known version and, if that is over 5 minutes old, asks again in the background (`DeployedVersion`).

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
| `MONOLAYER_ANALYSIS_IMAGE` | — | Docker image for monolayer analysis. Without it, those jobs fail. |
| `PLATFORM` | `linux/amd64` | Docker platform flag |
| `WRAPPER_API_URL` | `http://localhost:8080` | URL the wrapper API is reachable at (for heartbeats) |
| `MAX_CONCURRENT_JOBS` | `1` | Docker jobs run at once. Each container may use up to 25 GB of memory. |
| `BIOMATCHA_COMPUTE_DEFAULT` | `modal` | Where BioMATCHA jobs run if the request does not say: `auto`, `local` or `modal` |
| `BIOMATCHA_COMPUTE_ALLOWED` | `modal` | Comma-separated values that a request may use |
| `BIOMATCHA_MODAL_URL` | | Base URL of the BioMATCHA Modal API |
| `BIOMATCHA_MODAL_KEY`, `BIOMATCHA_MODAL_SECRET` | | Modal proxy token (secret). Set them in `.env.production` or `.env.preproduction` in LOVAMAP_Core, never in the repo. |
| `BIOMATCHA_IMAGE` | | Image for local GPUs, shown in `/info` (not used yet) |
| `BIOMATCHA_EXPORT_LOVAMAP_JSON_DEFAULT` | `true` | Default of `exportLovamapJson` |
| `BIOMATCHA_QUOTA_DEFAULT_SECONDS` | `18000` | Monthly cloud GPU seconds per account (tentative) |
| `BIOMATCHA_QUOTA_REQUEST_URL` | | Where users can ask for more, e.g. `mailto:...`. Returned as `requestMoreUrl`. |
| `BIOMATCHA_POLL_SECONDS` | `5` | How often running Modal jobs are checked |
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
