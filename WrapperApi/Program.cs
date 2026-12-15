using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using WrapperApi.Biomatcha;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;
using WrapperApi.Helpers;
using System.Globalization;

var builder = WebApplication.CreateBuilder(args);

var config = builder.Configuration;

// Allow large job uploads (e.g. non-spherical scaffold JSON inputs ~50 MB).
// Defaults are 30 MB (Kestrel) and 128 MB (multipart form), so the JSON
// uploads to /jobs would otherwise be rejected before reaching the handler.
const long MaxUploadBytes = 524_288_000; // 500 MB
builder.Services.Configure<KestrelServerOptions>(o =>
{
    o.Limits.MaxRequestBodySize = MaxUploadBytes;
});
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = MaxUploadBytes;
    o.MemoryBufferThreshold = 500 * 1024 * 1024; // 500 MB — must match MaxUploadBytes and FileService.MaxFileSizeBytes
});

var connectionString = Environment.GetEnvironmentVariable("LOVAMAP_CORE_DB") 
    ?? builder.Configuration.GetConnectionString("LOVAMAP_CORE_DB")
    ?? throw new Exception("LOVAMAP_CORE_DB connection string not found");

builder.Services.AddDbContext<DataContext>(options =>
{
    options.UseNpgsql(connectionString);
});

builder.Services.AddIdentity<User, Role>()
    .AddEntityFrameworkStores<DataContext>()
    .AddDefaultTokenProviders();

var jwtIssuer = builder.Configuration.GetSection("Jwt:Issuer").Get<string>();
var jwtKey = builder.Configuration.GetSection("Jwt:Key").Get<string>();

if (string.IsNullOrEmpty(jwtIssuer) || string.IsNullOrEmpty(jwtKey))
    throw new Exception("JWT configuration must include issuer and key");

builder.Services.AddAuthentication(cfg => {
    cfg.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    cfg.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
}).AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateLifetime = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtIssuer,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            RoleClaimType = ClaimTypes.Role
        };
    });

builder.Services.AddAuthorization();

// --- CORS configuration START ---
var env = config["ENVIRONMENT"] ?? string.Empty;

var envNormalized = env.Trim().ToLowerInvariant();
var isProduction = env == "production" || builder.Environment.IsProduction();
var isDevOrTest = env == "development" || envNormalized == "test" || builder.Environment.IsDevelopment();

const string lovamapOrigin = "https://lovamap.com";
string[] allowedOrigins;

if (isProduction)
{
    // Production: only allow the lovamap domain
    allowedOrigins = new[] { lovamapOrigin };
}
else if (isDevOrTest)
{
    // Development / Test: allow lovamap and local dev origin
    allowedOrigins = new[] { lovamapOrigin, "https://localhost:44381" };
}
else
{
    // Fallback: be conservative and allow both (you can change this as you prefer)
    allowedOrigins = new[] { lovamapOrigin, "https://localhost:44381" };
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("LovamapCors", policy =>
    {
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials();
    });
});
// --- CORS configuration END ---

var inputDir = config["LOVAMAP_INPUT_DIR"] ?? "/app/input";
var outputDir = config["LOVAMAP_OUTPUT_DIR"] ?? "/app/output";

if (env == "Development") {
	inputDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../../input"));
	outputDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../../output"));
}

Directory.CreateDirectory(inputDir);
Directory.CreateDirectory(outputDir);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<HeartbeatService>();
builder.Services.AddSingleton<JobService>(provider =>
{
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
    var env = provider.GetRequiredService<IWebHostEnvironment>();
    var cache = provider.GetRequiredService<HeartbeatCache>();
    var heartbeatService = provider.GetRequiredService<HeartbeatService>();
    var httpFactory = provider.GetRequiredService<IHttpClientFactory>();
    var jobQueue = provider.GetRequiredService<IBackgroundJobQueue>();

    return new JobService(scopeFactory, env, cache, heartbeatService, httpFactory, jobQueue, inputDir, outputDir);
});
builder.Services.AddSingleton<IBackgroundJobQueue, BackgroundJobQueue>();
builder.Services.AddScoped<IJwtGeneratorHelper, JwtGeneratorHelper>();
builder.Services.AddSingleton<HeartbeatCache>();
builder.Services.AddScoped<ISeedService, SeedService>();

builder.AddBiomatcha(inputDir, outputDir);

builder.Services.AddHostedService<BackgroundJobService>();
builder.Services.AddHostedService<HeartbeatFlusherService>();

var app = builder.Build();

app.UseCors("LovamapCors");

// Run migrations
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<DataContext>();
    db.Database.Migrate();
}

// Seed data
var scopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();
using (var scope = scopeFactory.CreateScope())
{
    var seedingService = scope.ServiceProvider.GetRequiredService<ISeedService>();
    await seedingService.SeedAllAsync();
}

app.UseAuthentication();
app.UseAuthorization();

// Test endpoint
app.MapGet("/", () => "LOVAMAP wrapper is running");

// Health endpoint
app.MapGet("/health", () => { return Results.Ok("LOVAMAP Core is responsive"); });

// Info endpoint — returns current tool versions extracted from Docker image tags
app.MapGet("/info", (BiomatchaOptions biomatcha, ILocalGpuProbe localGpu) =>
{
    static string? ExtractTag(string envVar)
    {
        var image = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrEmpty(image)) return null;
        var colonIndex = image.LastIndexOf(':');
        return colonIndex >= 0 ? image[(colonIndex + 1)..] : null;
    }

    return Results.Ok(new
    {
        lovamap = ExtractTag("LOVAMAP_IMAGE"),
        segmentationWorkflows = ExtractTag("SEGMENTATION_WORKFLOWS_IMAGE"),
        particleSegmentation = ExtractTag("PARTICLE_SEGMENTATION_IMAGE"),
        biomatcha = BiomatchaEndpoints.Info(biomatcha, localGpu)
    });
});

// Create a client
app.MapPost("/clients", async (CreateClientDto dto, DataContext db) =>
{
    var client = new Client
    {
        ClientId = dto.ClientId,
        DisplayName = dto.DisplayName,
        AllowedScopes = dto.AllowedScopes,
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    };

    var plainSecret = ClientSecretHelper.GeneratePlainSecret();
    var (hash, salt) = ClientSecretHelper.CreateSecretHash(plainSecret);

    var secret = new ClientSecret
    {
        ClientId = client.Id,
        SecretHash = hash,
        SecretSalt = salt,
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = null
    };

    client.Secrets.Add(secret);

    db.Clients.Add(client);
    await db.SaveChangesAsync();

    return Results.Created($"/clients/{client.Id}", new { secretId = secret.Id, secret = plainSecret });
}).AllowUserRoles("Admin");

// A secret lets its holder act as that client, so clients may only list and create their own.
// Users get here only with the Admin role. Clients get the same answer for a client that is not
// theirs and one that does not exist.
static bool CanManageSecrets(ClaimsPrincipal caller, Client? client) =>
    !caller.HasClaim("tokenType", "client")
    || (client != null && caller.FindFirst(ClaimTypes.NameIdentifier)?.Value == client.Id.ToString());

// Create a client secret
app.MapPost("/clients/{clientId}/secrets", async (string clientId, DataContext db, ClaimsPrincipal caller) =>
{
    var client = await db.Clients.Include(c => c.Secrets).SingleOrDefaultAsync(c => c.ClientId == clientId);
    if (!CanManageSecrets(caller, client)) return Results.Forbid();
    if (client == null) return Results.NotFound();

    var plainSecret = ClientSecretHelper.GeneratePlainSecret();
    var (hash, salt) = ClientSecretHelper.CreateSecretHash(plainSecret);

    var secret = new ClientSecret {
        ClientId = client.Id,
        SecretHash = hash,
        SecretSalt = salt,
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = null
    };

    client.Secrets.Add(secret);
    await db.SaveChangesAsync();

    // return secret plaintext only once
    return Results.Ok(new { secretId = secret.Id, secret = plainSecret });
}).AllowClientOrUserRoles("Admin");

// List secrets for a client (no hashes exposed)
app.MapGet("/clients/{clientId}/secrets", async (string clientId, DataContext db, ClaimsPrincipal caller) =>
{
    var client = await db.Clients.Include(c => c.Secrets).SingleOrDefaultAsync(c => c.ClientId == clientId);
    if (!CanManageSecrets(caller, client)) return Results.Forbid();
    if (client == null) return Results.NotFound();

    var secrets = client.Secrets.Select(s => new
    {
        s.Id,
        s.IsActive,
        s.CreatedAt,
        s.ExpiresAt,
        IsExpired = s.ExpiresAt != null && s.ExpiresAt <= DateTime.UtcNow
    }).OrderByDescending(s => s.CreatedAt).ToList();

    return Results.Ok(secrets);
}).AllowClientOrUserRoles("Admin");

// Revoke a client secret
app.MapDelete("/clients/{clientId}/secrets/{secretId}", async (string clientId, int secretId, DataContext db) =>
{
    var client = await db.Clients.Include(c => c.Secrets).SingleOrDefaultAsync(c => c.ClientId == clientId);
    if (client == null) return Results.NotFound();

    var secret = client.Secrets.SingleOrDefault(s => s.Id == secretId);
    if (secret == null) return Results.NotFound();

    secret.IsActive = false;
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Secret revoked." });
}).AllowUserRoles("Admin");

// Client login to get JWT
app.MapPost("/clients/connect", async (ClientConnectRequest request, DataContext db, IJwtGeneratorHelper jwtGen, ILogger<Program> logger) =>
{
    var clientId = request.ClientId;
    var clientSecret = request.ClientSecret;

    if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
    {
        logger.LogWarning("Client connect: missing clientId or clientSecret (clientId null={ClientIdNull}, secret null={SecretNull})",
            string.IsNullOrEmpty(clientId), string.IsNullOrEmpty(clientSecret));
        return Results.Unauthorized();
    }

    var client = await db.Clients.Include(c => c.Secrets)
                 .SingleOrDefaultAsync(c => c.ClientId == clientId && c.IsActive);
    if (client == null)
    {
        logger.LogWarning("Client connect: no active client found for clientId={ClientId}", clientId);
        return Results.Unauthorized();
    }

    var activeSecrets = client.Secrets.Where(s => s.IsActive && (s.ExpiresAt == null || s.ExpiresAt > DateTime.UtcNow)).ToList();
    logger.LogInformation("Client connect: clientId={ClientId}, active secrets count={Count}", clientId, activeSecrets.Count);

    bool ok = activeSecrets.Any(s => ClientSecretHelper.VerifySecret(clientSecret, s.SecretHash, s.SecretSalt));
    if (!ok)
    {
        logger.LogWarning("Client connect: secret verification failed for clientId={ClientId}", clientId);
        return Results.Unauthorized();
    }

    var token = jwtGen.GenerateJwtTokenForClient(client);
    return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = 3600 });
});

// User login to get JWT
app.MapPost("/users/connect",
    async (UserLoginDto dto, UserManager<User> userManager, IJwtGeneratorHelper jwtGen) =>
{
    if (string.IsNullOrWhiteSpace(dto.Email) || string.IsNullOrWhiteSpace(dto.Password))
        return Results.BadRequest("Email and password are required.");

    var user = await userManager.FindByEmailAsync(dto.Email);
    if (user == null)
        return Results.Unauthorized();

    // Validate password
    var passwordValid = await userManager.CheckPasswordAsync(user, dto.Password);
    if (!passwordValid) return Results.Unauthorized();

    var token = await jwtGen.GenerateJwtToken(user); // returns Task<string>
    return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = 3600 });
});

// User creation - only accessible to admin 
app.MapPost("/users",
    async (CreateUserDto dto, UserManager<User> userManager, RoleManager<Role> roleManager) =>
{
    if (string.IsNullOrWhiteSpace(dto.Email) || string.IsNullOrWhiteSpace(dto.UserName) || string.IsNullOrWhiteSpace(dto.Password) || string.IsNullOrWhiteSpace(dto.Role))
        return Results.BadRequest("Email, userName and password are required.");

    // Check uniqueness
    if (await userManager.FindByEmailAsync(dto.Email) != null)
        return Results.Conflict("A user with that email already exists.");

    if (await userManager.FindByNameAsync(dto.UserName) != null)
        return Results.Conflict("A user with that username already exists.");

    var user = new User
    {
        Email = dto.Email,
        UserName = dto.UserName,
        CreatedAt = DateTime.UtcNow,
        EmailConfirmed = true // change as needed
    };

    var createResult = await userManager.CreateAsync(user, dto.Password);
    if (!createResult.Succeeded)
    {
        // return validation errors
        var errors = createResult.Errors.Select(e => e.Description);
        return Results.BadRequest(new { errors });
    }

    // Ensure "User" role exists, create if missing
    if (!await roleManager.RoleExistsAsync(dto.Role))
        return Results.BadRequest($"Invalid role {dto.Role} indicated.");

    // Add user to role
    var addToRoleResult = await userManager.AddToRoleAsync(user, dto.Role);
    if (!addToRoleResult.Succeeded)
    {
        var errors = addToRoleResult.Errors.Select(e => e.Description);
        // Roll back created user (optional)
        await userManager.DeleteAsync(user);
        return Results.StatusCode(StatusCodes.Status500InternalServerError);
    }

    // Return Created (do not return password)
    var location = $"/users/{user.Id}";
    return Results.Created(location, new { id = user.Id, email = user.Email, userName = user.UserName });
}).AllowUserRoles("Admin");

// Get all jobs
app.MapGet("/jobs", async (HttpRequest request, DataContext db) =>
{
    // --- Caller identity (for ownership scoping) ---
    var caller = request.HttpContext.User;
    var tokenType = caller.FindFirst("tokenType")?.Value;
    var idClaim = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    bool isAdmin = caller.IsInRole("Admin") || caller.IsInRole("Developer");

    // --- Date range filtering ---
    DateTime? ParseAsUtcDateOrDateTime(string key, bool endOfDayIfDateOnly = false)
    {
        if (!request.Query.ContainsKey(key)) return null;
        var s = request.Query[key].ToString().Trim();
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return null;

        // If client sent a date-only string (no 'T' time separator), treat it as date-only.
        var isDateOnly = !s.Contains('T') && s.Length <= 10;

        if (isDateOnly)
        {
            var dt = parsed.Date;
            if (endOfDayIfDateOnly)
                dt = dt.AddDays(1).AddTicks(-1); // end of day (UTC)
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        // If the string included time / offset, normalize to UTC.
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.UtcDateTime;

        return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
    }

    DateTime? start = ParseAsUtcDateOrDateTime("start", endOfDayIfDateOnly: false);
    DateTime? end   = ParseAsUtcDateOrDateTime("end",   endOfDayIfDateOnly: true);

    var now = DateTime.UtcNow;
    if (start == null && end == null)
    {
        start = now.AddDays(-7);
        end = now;
    }
    else if (start != null && end == null)
    {
        end = now;
    }
    else if (start == null && end != null)
    {
        start = end.Value.AddDays(-7);
    }

    var startUtc = DateTime.SpecifyKind(start!.Value, DateTimeKind.Utc);
    var endUtc   = DateTime.SpecifyKind(end!.Value,   DateTimeKind.Utc);

    // --- Build query ---
    var query = db.Jobs
        .AsNoTracking()
        .Where(j => j.SubmittedAt >= startUtc && j.SubmittedAt <= endUtc);

    // Ownership scoping: admins/developers see all jobs, others see only their own.
    if (!isAdmin)
    {
        if (string.Equals(tokenType, "client", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(idClaim, out var callerClientId))
        {
            query = query.Where(j => j.ClientId == callerClientId);
        }
        else if (string.Equals(tokenType, "user", StringComparison.OrdinalIgnoreCase)
                 && !string.IsNullOrEmpty(idClaim))
        {
            query = query.Where(j => j.UserId == idClaim);
        }
        else
        {
            return Results.Forbid();
        }
    }

    // --- Status filtering (comma-separated, e.g. ?status=Failed,Completed) ---
    if (request.Query.ContainsKey("status"))
    {
        var statusParam = request.Query["status"].ToString();
        var parsed = statusParam
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Enum.TryParse<JobStatus>(s, ignoreCase: true, out var v) ? v : (JobStatus?)null)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();

        if (parsed.Count > 0)
            query = query.Where(j => parsed.Contains(j.Status));
    }

    query = query.OrderByDescending(j => j.SubmittedAt);

    // --- Pagination ---
    int page = 1;
    int limit = 50;
    if (request.Query.ContainsKey("page") && int.TryParse(request.Query["page"], out var p) && p >= 1)
        page = p;
    if (request.Query.ContainsKey("limit") && int.TryParse(request.Query["limit"], out var l) && l >= 1)
        limit = Math.Min(l, 200); // cap at 200

    var totalCount = await query.CountAsync();

    // --- Projection (exclude StdOut/StdErr unless ?include=logs) ---
    bool includeLogs = string.Equals(
        request.Query.ContainsKey("include") ? request.Query["include"].ToString() : "",
        "logs", StringComparison.OrdinalIgnoreCase);

    var jobs = await query
        .Skip((page - 1) * limit)
        .Take(limit)
        .Select(j => new JobDto
        {
            Id = j.Id,
            JobId = j.JobId,
            FileName = j.FileName,
            JobType = j.JobType,
            Status = j.Status,
            SubmittedAt = j.SubmittedAt,
            StartedAt = j.StartedAt,
            CompletedAt = j.CompletedAt,
            UserId = j.UserId,
            ClientId = j.ClientId,
            Priority = j.Priority,
            ErrorMessage = j.ErrorMessage,
            StdOut = includeLogs ? j.StdOut : null,
            StdErr = includeLogs ? j.StdErr : null,
            JobUploadSucceeded = j.JobUploadSucceeded,
            HeartbeatPostedAt = j.HeartbeatPostedAt,
            HeartbeatMessage = j.HeartbeatMessage,
            DxValue = j.DxValue,
            RetryCount = j.RetryCount,
            MaxRetries = j.MaxRetries,
            GenerateMesh = j.GenerateMesh,
            GenerateParticleMesh = j.GenerateParticleMesh,
            ClusterExteriorPores = j.ClusterExteriorPores,
            SegmentationParams = j.SegmentationParams,
            SourceJobId = j.SourceJobId,
            EndUserId = j.EndUserId,
            ComputeRequested = j.ComputeRequested,
            ComputeResolved = j.ComputeResolved,
            ObjectCount = j.ObjectCount,
            Warnings = j.Warnings,
            Coverage = j.Coverage,
            Purity = j.Purity,
            ComputeDetails = j.ComputeDetails,
            OutputFiles = j.OutputFiles,
            GpuSeconds = db.ComputeUsages.Where(u => u.ModalJobId == j.ModalJobId)
                .Select(u => new GpuSeconds(u.EstimatedSeconds, u.ContainerSeconds, u.CountedSeconds, u.RefundedAt != null))
                .FirstOrDefault()
        })
        .ToListAsync();

    return Results.Ok(new
    {
        items = jobs,
        page,
        limit,
        totalCount,
        totalPages = (int)Math.Ceiling((double)totalCount / limit)
    });
}).AllowClientOrUser();

// Get job by ID
app.MapGet("/jobs/{id}", async (int id, DataContext db) =>
    await db.Jobs.FindAsync(id) is Job job ? Results.Ok(await job.WithGpuSecondsAsync(db)) : Results.NotFound())
    .AllowClientOrUser();

// Get job by JobID
app.MapGet("/jobs/by-jobid/{jobId}", async (string jobId, DataContext db) =>
    await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId) is Job job ? Results.Ok(await job.WithGpuSecondsAsync(db)) : Results.NotFound())
    .AllowClientOrUser();

// Get child jobs for a given parent job
app.MapGet("/jobs/{jobId}/children", async (string jobId, DataContext db) =>
{
    var parentJob = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == jobId);
    if (parentJob == null)
        return Results.NotFound($"No job found with JobId '{jobId}'.");

    var prefix = $"{jobId}-";
    var children = await db.Jobs
        .AsNoTracking()
        .Where(j => j.JobId != null && j.JobId.StartsWith(prefix))
        .OrderBy(j => j.SubmittedAt)
        .Select(j => new JobDto
        {
            Id = j.Id,
            JobId = j.JobId,
            FileName = j.FileName,
            JobType = j.JobType,
            Status = j.Status,
            SubmittedAt = j.SubmittedAt,
            StartedAt = j.StartedAt,
            CompletedAt = j.CompletedAt,
            UserId = j.UserId,
            ClientId = j.ClientId,
            Priority = j.Priority,
            StdOut = j.StdOut,
            StdErr = j.StdErr,
            JobUploadSucceeded = j.JobUploadSucceeded,
            HeartbeatPostedAt = j.HeartbeatPostedAt,
            HeartbeatMessage = j.HeartbeatMessage,
            DxValue = j.DxValue,
            RetryCount = j.RetryCount,
            MaxRetries = j.MaxRetries,
            GenerateMesh = j.GenerateMesh,
            GenerateParticleMesh = j.GenerateParticleMesh,
            ClusterExteriorPores = j.ClusterExteriorPores,
            SegmentationParams = j.SegmentationParams,
            SourceJobId = j.SourceJobId,
            EndUserId = j.EndUserId,
            ComputeRequested = j.ComputeRequested,
            ComputeResolved = j.ComputeResolved,
            ObjectCount = j.ObjectCount,
            Warnings = j.Warnings,
            Coverage = j.Coverage,
            Purity = j.Purity,
            ComputeDetails = j.ComputeDetails,
            OutputFiles = j.OutputFiles,
            GpuSeconds = db.ComputeUsages.Where(u => u.ModalJobId == j.ModalJobId)
                .Select(u => new GpuSeconds(u.EstimatedSeconds, u.ContainerSeconds, u.CountedSeconds, u.RefundedAt != null))
                .FirstOrDefault()
        })
        .ToListAsync();

    return Results.Ok(children);
}).AllowClientOrUser();

// Upload file and start job
app.MapPost("/jobs", async (
	HttpRequest request, DataContext db, ClaimsPrincipal user,
	JobService jobService, IBackgroundJobQueue jobQueue) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest("Content-Type must be multipart/form-data");

    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");

	var jobId = JobRequestParser.ParseJobId(form);
    var sourceJobId = JobRequestParser.ParseSourceJobId(form);
    var jobType = JobRequestParser.ParseJobType(form);
    if (jobType == JobType.BiomatchaSegmentation)
        return Results.BadRequest(new { error = "wrong_endpoint", message = "Submit BioMATCHA jobs to POST /jobs/biomatcha." });
    var dxValue = JobRequestParser.ParseDxValue(form);
    var generateMesh = JobRequestParser.ParseGenerateMesh(form);
    var generateParticleMesh = JobRequestParser.ParseGenerateParticleMesh(form);
    var clusterExteriorPores = JobRequestParser.ParseClusterExteriorPores(form);
    var meshWorkflow = jobType == JobType.MeshProcessing
        ? JobRequestParser.ParseMeshWorkflow(form)
        : null;
    var segmentationParams = jobType == JobType.ParticleSegmentation
        ? JobRequestParser.ParseSegmentationParams(form)
        : null;

    if (string.IsNullOrEmpty(jobId)) return Results.BadRequest("jobId is required");
    if (await db.Jobs.AnyAsync(j => j.JobId == jobId))
        return Results.Conflict("A job with this JobId already exists.");

	string fileName;
    if (!string.IsNullOrEmpty(sourceJobId))
    {
        // Source job chaining: resolve input from a completed job's output
        var sourceJob = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.JobId == sourceJobId);
        if (sourceJob == null)
            return Results.NotFound($"Source job '{sourceJobId}' not found.");

        if (sourceJob.Status != JobStatus.Completed)
            return Results.BadRequest($"Source job '{sourceJobId}' must be Completed (current: {sourceJob.Status}).");

        if (string.IsNullOrWhiteSpace(sourceJob.ResultPath))
            return Results.BadRequest($"Source job '{sourceJobId}' has no output file.");

        if (sourceJob.JobType == JobType.BiomatchaSegmentation
            && !sourceJob.ResultPath.EndsWith("_lovamap.json", StringComparison.Ordinal))
            return Results.BadRequest(new
            {
                error = "no_lovamap_input",
                message = sourceJob.ObjectCount == 0
                    ? $"Job '{sourceJobId}' found no objects, so there is nothing for LOVAMAP to analyze."
                    : $"Job '{sourceJobId}' was run with exportLovamapJson off, so it has no LOVAMAP input file.",
            });

        try
        {
            fileName = FileService.ResolveSourceJobFile(sourceJob.ResultPath, inputDir);
        }
        catch (FileNotFoundException ex)
        {
            return Results.BadRequest(ex.Message);
        }
    }
    else if (file != null && file.Length > 0)
    {
        // Standard file upload
        try
        {
            fileName = await FileService.SaveUploadedFileAsync(file, inputDir,
                allowImageFiles: jobType == JobType.ParticleSegmentation);
        }
        catch (InvalidOperationException ex)
        {
            var errorCode = ex.Message.Contains("File too large") ? "file_too_large"
                          : ex.Message.Contains("Unsupported file type") ? "unsupported_file_type"
                          : ex.Message.Contains("size mismatch") ? "upload_failed"
                          : "validation_error";
            return Results.BadRequest(new { error = errorCode, message = ex.Message });
        }
    }
    else
    {
        return Results.BadRequest(new { error = "missing_input", message = "Provide either 'file' or 'sourceJobId'." });
    }

    var tokenType = user?.FindFirst("tokenType")?.Value; // "user" or "client"
    var idClaim = user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    var initiatorType = string.Equals(tokenType, "client", StringComparison.OrdinalIgnoreCase)
            ? InitiatorType.Client
            : string.Equals(tokenType, "user", StringComparison.OrdinalIgnoreCase)
                ? InitiatorType.User
                : InitiatorType.Unknown;

    Console.WriteLine($"[DEBUG CLAIM] tokenType: {tokenType}, subClaim: {idClaim}, initiatorType: {initiatorType}");
                
    // Save job to database
    var job = new Job
    {
		JobId = jobId,
        FileName = fileName,
        JobType = jobType,
        Status = JobStatus.Pending,
        SubmittedAt = DateTime.UtcNow,
        InitiatorType = initiatorType,
        DxValue = dxValue,
        GenerateMesh = jobType == JobType.ParticleSegmentation ? false : generateMesh,
        GenerateParticleMesh = jobType == JobType.Lovamap ? generateParticleMesh : false,
        ClusterExteriorPores = jobType == JobType.Lovamap ? clusterExteriorPores : null,
        MeshWorkflow = meshWorkflow,
        SegmentationParams = segmentationParams,
        SourceJobId = sourceJobId
    };

    if (job.InitiatorType == InitiatorType.Client)
    {
        if (!int.TryParse(idClaim, out var clientIdParsed))
            return Results.Forbid();

        var client = await db.Clients.FindAsync(clientIdParsed);
        if (client == null)
        {
            Console.WriteLine($"[WARN] Auth token claimed client id='{idClaim}' but no client exists.");
            return Results.Forbid();
        }

        job.ClientId = clientIdParsed;
        job.UserId = null;
    }
    else if (job.InitiatorType == InitiatorType.User)
    {
        if (string.IsNullOrEmpty(idClaim))
            return Results.Forbid();

        var dbUser = await db.Users.FindAsync(idClaim);
        if (dbUser == null)
        {
            Console.WriteLine($"[WARN] Auth token claimed user id='{idClaim}' but no user exists.");
            return Results.Forbid();
        }
        job.UserId = dbUser.Id;
        job.ClientId = null;
    }
    else
    {
        return Results.Forbid();
    }

    db.Jobs.Add(job);
    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException dbEx)
    {
        Console.WriteLine($"[ERROR] DbUpdateException saving job: {dbEx}");
        return Results.Problem("Failed to save job. Please contact support.", statusCode: 400);
    }
    
    var uploadUrl = form["uploadUrl"].ToString();
    var uploadToken = form["uploadToken"].ToString();

    // await jobService.RunJobAsync(job, dxValue);
    jobQueue.Enqueue(job, dxValue, uploadUrl, uploadToken);
    
    var jobDto = new JobDto {
        Id = job.Id,
        JobId = job.JobId,
        FileName = job.FileName,
        JobType = job.JobType,
        Status = job.Status,
        SubmittedAt = job.SubmittedAt,
        StartedAt = job.StartedAt,
        UserId = job.UserId,
        ClientId = job.ClientId,
        GenerateMesh = job.GenerateMesh,
        GenerateParticleMesh = job.GenerateParticleMesh,
        ClusterExteriorPores = job.ClusterExteriorPores,
        SegmentationParams = job.SegmentationParams,
        SourceJobId = job.SourceJobId
    };

    return Results.Created($"/jobs/by-jobid/{job.JobId ?? job.Id.ToString()}", jobDto);
}).AllowClientOrUser();

// Trigger mesh-processing (unite_meshes) for an existing job by JobId
app.MapPost("/jobs/{jobId}/mesh-processing", async (
    string jobId, DataContext db, ClaimsPrincipal user,
    IBackgroundJobQueue jobQueue) =>
{
    var sourceJob = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (sourceJob == null)
        return Results.NotFound($"No job found with JobId '{jobId}'.");

    if (sourceJob.JobType != JobType.Lovamap)
        return Results.BadRequest("Mesh processing can only be triggered from a Lovamap job.");

    if (sourceJob.Status != JobStatus.Completed)
        return Results.BadRequest("Source job must be Completed before mesh processing can run.");

    var baseJobId = sourceJob.JobId ?? sourceJob.Id.ToString();
    var meshJobId = $"{baseJobId}-mesh-unite";
    if (await db.Jobs.AnyAsync(j => j.JobId == meshJobId))
        meshJobId = $"{baseJobId}-mesh-unite-{Guid.NewGuid():N}";

    var meshJob = new Job
    {
        JobId = meshJobId,
        FileName = sourceJob.FileName,
        JobType = JobType.MeshProcessing,
        Status = JobStatus.Pending,
        SubmittedAt = DateTime.UtcNow,
        InitiatorType = sourceJob.InitiatorType,
        UserId = sourceJob.UserId,
        ClientId = sourceJob.ClientId,
        DxValue = sourceJob.DxValue,
        GenerateMesh = false
    };

    db.Jobs.Add(meshJob);
    await db.SaveChangesAsync();

    var dxValue = meshJob.DxValue ?? "4.0";
    jobQueue.Enqueue(meshJob, dxValue, uploadUrl: null, uploadToken: null);

    var meshJobDto = new JobDto {
        Id = meshJob.Id,
        JobId = meshJob.JobId,
        FileName = meshJob.FileName,
        JobType = meshJob.JobType,
        Status = meshJob.Status,
        SubmittedAt = meshJob.SubmittedAt,
        StartedAt = meshJob.StartedAt,
        UserId = meshJob.UserId,
        ClientId = meshJob.ClientId,
        GenerateMesh = meshJob.GenerateMesh
    };

    return Results.Accepted($"/jobs/by-jobid/{meshJob.JobId}", meshJobDto);
}).AllowClientOrUser();

// Trigger mesh generation (mesh_generation) for an existing segmentation job by JobId
app.MapPost("/jobs/{jobId}/mesh-generation", async (
    string jobId, DataContext db, ClaimsPrincipal user,
    IBackgroundJobQueue jobQueue) =>
{
    var sourceJob = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (sourceJob == null)
        return Results.NotFound($"No job found with JobId '{jobId}'.");

    if (sourceJob.JobType != JobType.ParticleSegmentation)
        return Results.BadRequest("Mesh generation can only be triggered from a ParticleSegmentation job.");

    if (sourceJob.Status != JobStatus.Completed)
        return Results.BadRequest("Source job must be Completed before mesh generation can run.");

    var baseJobId = sourceJob.JobId ?? sourceJob.Id.ToString();
    var meshJobId = $"{baseJobId}-mesh-gen";
    if (await db.Jobs.AnyAsync(j => j.JobId == meshJobId))
        meshJobId = $"{baseJobId}-mesh-gen-{Guid.NewGuid():N}";

    var meshJob = new Job
    {
        JobId = meshJobId,
        FileName = sourceJob.FileName,
        JobType = JobType.MeshProcessing,
        MeshWorkflow = "mesh_generation",
        Status = JobStatus.Pending,
        SubmittedAt = DateTime.UtcNow,
        InitiatorType = sourceJob.InitiatorType,
        UserId = sourceJob.UserId,
        ClientId = sourceJob.ClientId,
        DxValue = sourceJob.DxValue,
        GenerateMesh = false
    };

    db.Jobs.Add(meshJob);
    await db.SaveChangesAsync();

    var dxValue = meshJob.DxValue ?? "4.0";
    jobQueue.Enqueue(meshJob, dxValue, uploadUrl: null, uploadToken: null);

    var meshJobDto = new JobDto {
        Id = meshJob.Id,
        JobId = meshJob.JobId,
        FileName = meshJob.FileName,
        JobType = meshJob.JobType,
        Status = meshJob.Status,
        SubmittedAt = meshJob.SubmittedAt,
        StartedAt = meshJob.StartedAt,
        UserId = meshJob.UserId,
        ClientId = meshJob.ClientId,
        GenerateMesh = meshJob.GenerateMesh
    };

    return Results.Accepted($"/jobs/by-jobid/{meshJob.JobId}", meshJobDto);
}).AllowClientOrUser();

app.MapDelete("/jobs", async (HttpRequest request, DataContext db) =>
{
    var query = request.Query;

    if (!query.ContainsKey("start") || !DateTime.TryParse(query["start"], out var start))
    {
        return Results.BadRequest("Missing or invalid 'start' query parameter (must be ISO date string).");
    }

    // Force flag deletes jobs regardless of status, not just non-running jobs
    var force = query.ContainsKey("force") &&
                bool.TryParse(query["force"], out var forceParsed) && forceParsed;

    var jobQuery = db.Jobs.AsQueryable()
        .Where(j => j.SubmittedAt <= start)
        // Not even with force: the run on Modal would go on, and nobody could stop it
        .Where(j => j.ModalJobId == null || (j.Status != JobStatus.Pending && j.Status != JobStatus.Running));

    if (!force)
    {
        jobQuery = jobQuery.Where(j => j.Status != JobStatus.Running);
    }

    var jobsToDelete = await jobQuery.ToListAsync();

    int fileDeleteCount = 0;
    int outputDirDeleteCount = 0;

    var deletedIds = jobsToDelete.Select(j => j.Id).ToList();
    foreach (var job in jobsToDelete)
    {
        // Mesh jobs share their parent's files; keep them while a remaining job needs them
        if (await FileService.IsUsedByAnotherJobAsync(db, job, deletedIds))
            continue;

        // Delete input file
        if (FileService.DeleteInputFile(inputDir, job.FileName))
            fileDeleteCount++;

        outputDirDeleteCount += FileService.DeleteMatchingOutputDirs(outputDir, job.FileName);
    }

    db.Jobs.RemoveRange(jobsToDelete);
    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        DeletedCount = jobsToDelete.Count,
        DeletedInputFiles = fileDeleteCount,
        DeletedOutputDirs = outputDirDeleteCount,
        Cutoff = start
    });
}).AllowUserRoles("Admin");

// Cancel a job with cascade (stops running container + children, optional file cleanup)
app.MapPost("/jobs/{jobId}/cancel", async (string jobId, bool? cleanupFiles, DataContext db, JobService jobService,
    ClaimsPrincipal caller, ModalJobRunner modalJobs) =>
{
    var job = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (job == null)
        return Results.NotFound($"No job found with JobId '{jobId}'.");

    if (job.Status == JobStatus.Completed || job.Status == JobStatus.Failed || job.Status == JobStatus.Stopped)
        return Results.BadRequest($"Job is not cancellable (current status: {job.Status}).");

    if (job.ModalJobId != null)
        return await BiomatchaEndpoints.CancelAsync(job, caller, db, modalJobs);

    var result = await jobService.CancelJobWithCascadeAsync(job.Id, cleanupFiles ?? false);
    if (!result.Success)
        return Results.Problem(result.Error ?? "Failed to cancel the job.", statusCode: 500);

    return Results.Ok(new
    {
        job.Id,
        job.JobId,
        Status = "Stopped",
        PreviousStatus = result.ParentPreviousStatus,
        ContainerStopped = result.ContainerStopped,
        CancelledChildren = result.CancelledChildren.Select(c => new
        {
            c.Id,
            c.JobId,
            c.PreviousStatus,
            c.ContainerStopped
        }),
        InputFileDeleted = result.InputFileDeleted,
        OutputDirsDeleted = result.OutputDirsDeleted,
        Message = "Job cancelled successfully"
    });
}).AllowClientOrUser();

// Delete a single job (non-running only)
app.MapDelete("/jobs/{jobId}", async (string jobId, DataContext db) =>
{
    var job = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (job == null)
        return Results.NotFound($"No job found with JobId '{jobId}'.");

    if (job.Status == JobStatus.Running)
        return Results.BadRequest("Cannot delete a running job. Cancel the job first.");
    if (job.ModalJobId != null && job.Status == JobStatus.Pending)
        return Results.BadRequest("Cannot delete an unfinished cloud GPU job. Cancel the job first.");

    // Mesh jobs share their parent's files; deleting one must not remove the parent's results
    var filesInUse = await FileService.IsUsedByAnotherJobAsync(db, job);
    var inputFileDeleted = !filesInUse && FileService.DeleteInputFile(inputDir, job.FileName);
    var outputDirsDeleted = filesInUse ? 0 : FileService.DeleteMatchingOutputDirs(outputDir, job.FileName);

    db.Jobs.Remove(job);
    await db.SaveChangesAsync();

    return Results.Ok(new
    {
        job.Id,
        job.JobId,
        InputFileDeleted = inputFileDeleted,
        OutputDirsDeleted = outputDirsDeleted,
        Message = "Job deleted successfully"
    });
}).AllowUserRoles("Admin");

app.MapGet("/jobs/{jobId}/raw-results", async (string jobId, DataContext db, ILogger<Program> logger) =>
{
	if (string.IsNullOrWhiteSpace(jobId))
    {
        return Results.BadRequest("jobId is required.");
    }

    // Look up job by JobId (string GUID), not int Id
    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
    {
        logger.LogWarning("Raw result requested for non-existent job {JobId}", jobId);
        return Results.NotFound($"Job with JobId '{jobId}' not found.");
    }

    if (string.IsNullOrWhiteSpace(job.ResultPath))
    {
        logger.LogWarning("Job {JobId} has no ResultPath stored.", jobId);
        return Results.NotFound($"Job '{jobId}' does not have a result path stored.");
    }

    var path = job.ResultPath;

    if (!File.Exists(path))
    {
        logger.LogWarning("Result file for job {JobId} not found at {Path}", jobId, path);
        return Results.NotFound($"Result file not found at '{path}'.");
    }

    try
    {
        var stream = File.OpenRead(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var contentType = ext switch
        {
            ".glb" => "model/gltf-binary",
            ".proto" => "application/x-protobuf",
            ".tif" => "image/tiff",
            _ => "application/json"
        };
        var fileName = Path.GetFileName(path);
        return Results.File(stream, contentType, fileDownloadName: fileName, enableRangeProcessing: false);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error reading result file for job {JobId} at {Path}", jobId, path);
        return Results.StatusCode(500);
    }
}).AllowAnonymous();

app.MapGet("/jobs/{jobId}/logs", async (string jobId, DataContext db, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    var sb = new System.Text.StringBuilder();
    sb.AppendLine($"=== Job Logs: {jobId} ===");
    sb.AppendLine($"Type:      {job.JobType}");
    sb.AppendLine($"Status:    {job.Status}");
    sb.AppendLine($"Submitted: {job.SubmittedAt:O}");
    if (job.StartedAt.HasValue) sb.AppendLine($"Started:   {job.StartedAt:O}");
    if (job.CompletedAt.HasValue) sb.AppendLine($"Completed: {job.CompletedAt:O}");
    sb.AppendLine();

    if (!string.IsNullOrWhiteSpace(job.ErrorMessage))
    {
        sb.AppendLine("=== Error Message ===");
        sb.AppendLine(job.ErrorMessage);
        sb.AppendLine();
    }

    sb.AppendLine("=== STDOUT ===");
    sb.AppendLine(string.IsNullOrWhiteSpace(job.StdOut) ? "(empty)" : job.StdOut);
    sb.AppendLine();

    sb.AppendLine("=== STDERR ===");
    sb.AppendLine(string.IsNullOrWhiteSpace(job.StdErr) ? "(empty)" : job.StdErr);

    var content = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    return Results.File(content, "text/plain", fileDownloadName: $"job-{jobId}-logs.txt");
}).AllowClientOrUser();

app.MapGet("/jobs/{jobId}/input-file", async (string jobId, DataContext db, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    if (string.IsNullOrWhiteSpace(job.FileName))
        return Results.NotFound($"Job '{jobId}' does not have an input file recorded.");

    var path = Path.Combine(inputDir, job.FileName);

    if (!File.Exists(path))
        return Results.NotFound($"Input file for job '{jobId}' not found on disk.");

    var ext = Path.GetExtension(path).ToLowerInvariant();
    var contentType = ext switch
    {
        ".json" => "application/json",
        ".csv" => "text/csv",
        ".tif" or ".tiff" => "image/tiff",
        ".lif" => "application/octet-stream",
        ".mat" => "application/octet-stream",
        ".dat" => "application/octet-stream",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };

    var stream = File.OpenRead(path);
    return Results.File(stream, contentType, fileDownloadName: job.FileName);
}).AllowClientOrUser();

app.MapGet("/jobs/{jobId}/mesh", async (string jobId, DataContext db, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
    {
        logger.LogWarning("Mesh requested for non-existent job {JobId}", jobId);
        return Results.NotFound($"Job with JobId '{jobId}' not found.");
    }

    Job? meshJob = null;
    if (job.JobType == JobType.MeshProcessing)
    {
        meshJob = job;
    }
    else if (job.JobType == JobType.Lovamap)
    {
        var baseJobId = job.JobId ?? job.Id.ToString();
        var meshJobPrefix = $"{baseJobId}-mesh-unite";

        meshJob = await db.Jobs
            .AsNoTracking()
            .Where(j => j.JobType == JobType.MeshProcessing &&
                        j.JobId != null &&
                        j.JobId.StartsWith(meshJobPrefix))
            .OrderByDescending(j => j.SubmittedAt)
            .FirstOrDefaultAsync();
    }
    else if (job.JobType == JobType.ParticleSegmentation)
    {
        var baseJobId = job.JobId ?? job.Id.ToString();
        var meshJobPrefix = $"{baseJobId}-mesh-gen";

        meshJob = await db.Jobs
            .AsNoTracking()
            .Where(j => j.JobType == JobType.MeshProcessing &&
                        j.JobId != null &&
                        j.JobId.StartsWith(meshJobPrefix))
            .OrderByDescending(j => j.SubmittedAt)
            .FirstOrDefaultAsync();
    }

    if (meshJob == null)
        return Results.NotFound($"No mesh-processing job found for '{jobId}'.");

    if (meshJob.Status == JobStatus.Pending)
        return Results.NotFound($"Mesh generation pending for '{jobId}'.");

    if (meshJob.Status == JobStatus.Running)
        return Results.NotFound($"Mesh generation in process for '{jobId}'.");

    if (meshJob.Status == JobStatus.Failed)
        return Results.NotFound($"Mesh generation failed for '{jobId}'.");

    var baseName = Path.GetFileNameWithoutExtension(meshJob.FileName);
    var baseJobIdForOutput = meshJob.JobId ?? meshJob.Id.ToString();

    // mesh_generation output name varies — find the .glb in the directory
    string? meshPath = null;
    var jobOutputDir = Path.Combine(outputDir, baseName);

    if (meshJob.MeshWorkflow == "mesh_generation")
    {
        if (Directory.Exists(jobOutputDir))
        {
            // Exclude _pores.glb files — those belong to unite_meshes jobs
            // that share the same output directory
            meshPath = Directory.EnumerateFiles(jobOutputDir, "*.glb", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).EndsWith("_pores.glb"))
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .FirstOrDefault();
        }
    }
    else
    {
        meshPath = Path.Combine(jobOutputDir, $"{baseJobIdForOutput}_pores.glb");
    }

    if (!File.Exists(meshPath))
    {
        logger.LogWarning("Mesh file for job {JobId} not found at {Path}", jobId, meshPath);
        return Results.NotFound($"Mesh file not found at '{meshPath}'.");
    }

    try
    {
        var stream = File.OpenRead(meshPath);
        const string contentType = "model/gltf-binary";
        var fileName = Path.GetFileName(meshPath);
        return Results.File(stream, contentType, fileName, enableRangeProcessing: false);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error reading mesh file for job {JobId} at {Path}", jobId, meshPath);
        return Results.StatusCode(500);
    }
}).AllowAnonymous();

app.MapGet("/jobs/{jobId}/previews", async (string jobId, DataContext db, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    if (job.JobType != JobType.ParticleSegmentation)
        return Results.BadRequest("Previews are only available for particle segmentation jobs.");

    var baseName = Path.GetFileNameWithoutExtension(job.FileName);
    var previewDir = Path.Combine(outputDir, baseName, "previews");

    // Fallback to NFS if local directory doesn't exist
    if (!Directory.Exists(previewDir))
    {
        var nfsOutputDir = Environment.GetEnvironmentVariable("NFS_OUTPUT_DIR");
        if (!string.IsNullOrWhiteSpace(nfsOutputDir))
            previewDir = Path.Combine(nfsOutputDir, baseName, "previews");
    }

    if (!Directory.Exists(previewDir))
        return Results.NotFound("No previews found for this job.");

    var files = Directory.EnumerateFiles(previewDir)
        .Select(f => Path.GetFileName(f))
        .OrderBy(f => f)
        .ToList();

    if (files.Count == 0)
        return Results.NotFound("Preview directory exists but contains no files.");

    return Results.Ok(new { jobId, files });
}).AllowClientOrUser();

app.MapGet("/jobs/{jobId}/previews/{filename}", async (string jobId, string filename, DataContext db, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    if (string.IsNullOrWhiteSpace(filename))
        return Results.BadRequest("filename is required.");

    // Path traversal guard
    if (filename.Contains("..") || filename.Contains('/') || filename.Contains('\\'))
        return Results.BadRequest("Invalid filename.");

    var job = await db.Jobs
        .AsNoTracking()
        .FirstOrDefaultAsync(j => j.JobId == jobId);

    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    if (job.JobType != JobType.ParticleSegmentation)
        return Results.BadRequest("Previews are only available for particle segmentation jobs.");

    var baseName = Path.GetFileNameWithoutExtension(job.FileName);
    var filePath = Path.Combine(outputDir, baseName, "previews", filename);

    // Fallback to NFS if local file doesn't exist
    if (!File.Exists(filePath))
    {
        var nfsOutputDir = Environment.GetEnvironmentVariable("NFS_OUTPUT_DIR");
        if (!string.IsNullOrWhiteSpace(nfsOutputDir))
            filePath = Path.Combine(nfsOutputDir, baseName, "previews", filename);
    }

    if (!File.Exists(filePath))
        return Results.NotFound($"Preview file '{filename}' not found.");

    var ext = Path.GetExtension(filePath).ToLowerInvariant();
    var contentType = ext switch
    {
        ".png" => "image/png",
        ".json" => "application/json",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream"
    };

    try
    {
        var stream = File.OpenRead(filePath);
        return Results.File(stream, contentType, fileDownloadName: filename);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error reading preview file {Filename} for job {JobId}", filename, jobId);
        return Results.StatusCode(500);
    }
}).AllowClientOrUser();

app.MapPost("/jobs/{jobId}/confirm-threshold", async (string jobId, HttpRequest request, DataContext db, JobService jobService, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    // Parse the threshold value from the request body
    int threshold;
    try
    {
        var body = await System.Text.Json.JsonSerializer.DeserializeAsync<System.Text.Json.JsonElement>(request.Body);
        if (!body.TryGetProperty("th", out var thProp))
            return Results.BadRequest("Request body must include 'th' (threshold value).");

        threshold = thProp.ValueKind == System.Text.Json.JsonValueKind.Number
            ? thProp.GetInt32()
            : int.Parse(thProp.GetString()!);
    }
    catch (Exception ex)
    {
        return Results.BadRequest($"Invalid request body: {ex.Message}");
    }

    var job = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    if (job.Status != JobStatus.AwaitingThreshold)
        return Results.BadRequest($"Job is not awaiting threshold selection (current status: {job.Status}).");

    var (succeeded, errorMessage) = await jobService.ConfirmThresholdAsync(job.Id, threshold);

    if (!succeeded)
        return Results.BadRequest(errorMessage ?? "Failed to confirm threshold.");

    logger.LogInformation("Job {JobId} threshold confirmed: th={Threshold}", jobId, threshold);
    return Results.Ok(new { jobId, threshold, status = "Pending" });
}).AllowClientOrUser();

app.MapPost("/admin/jobs/{jobId}/generate-previews", async (string jobId, DataContext db, JobService jobService, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(jobId))
        return Results.BadRequest("jobId is required.");

    var job = await db.Jobs.FirstOrDefaultAsync(j => j.JobId == jobId);
    if (job == null)
        return Results.NotFound($"Job with JobId '{jobId}' not found.");

    if (job.JobType != JobType.ParticleSegmentation)
        return Results.BadRequest("Previews can only be generated for particle segmentation jobs.");

    if (job.Status != JobStatus.Completed)
        return Results.BadRequest($"Job must be completed (current status: {job.Status}).");

    // Check if previews already exist (idempotent)
    var baseName = Path.GetFileNameWithoutExtension(job.FileName);
    var previewDir = Path.Combine(outputDir, baseName, "previews");
    if (!Directory.Exists(previewDir))
    {
        var nfsOutputDir = Environment.GetEnvironmentVariable("NFS_OUTPUT_DIR");
        if (!string.IsNullOrWhiteSpace(nfsOutputDir))
            previewDir = Path.Combine(nfsOutputDir, baseName, "previews");
    }

    if (Directory.Exists(previewDir) && Directory.EnumerateFiles(previewDir).Any())
        return Results.Ok(new { jobId, status = "skipped", message = "Previews already exist." });

    // Check input file exists (local or NFS)
    var inputFilePath = Path.Combine(inputDir, job.FileName);
    if (!File.Exists(inputFilePath))
    {
        var nfsInputDir = Environment.GetEnvironmentVariable("NFS_INPUT_DIR");
        if (!string.IsNullOrWhiteSpace(nfsInputDir))
            inputFilePath = Path.Combine(nfsInputDir, job.FileName);
    }

    if (!File.Exists(inputFilePath))
        return Results.NotFound($"Input file '{job.FileName}' not found on local disk or NFS.");

    var result = await jobService.RunPreviewGenerationForBackfillAsync(job);
    if (!result.Succeeded)
        return Results.Problem($"Preview generation failed: {result.ErrorMessage}", statusCode: 500);

    return Results.Ok(new { jobId, status = "generated", message = "Previews generated successfully." });
}).AllowUserRoles("Admin");

app.MapPost("/admin/jobs/backfill-previews", async (DataContext db, JobService jobService, ILogger<Program> logger) =>
{
    var segJobs = await db.Jobs
        .Where(j => j.JobType == JobType.ParticleSegmentation && j.Status == JobStatus.Completed)
        .ToListAsync();

    int generated = 0, skipped = 0, failed = 0;
    var failures = new List<object>();

    foreach (var job in segJobs)
    {
        var baseName = Path.GetFileNameWithoutExtension(job.FileName);

        // Check if previews already exist (local or NFS)
        var previewDir = Path.Combine(outputDir, baseName, "previews");
        if (!Directory.Exists(previewDir))
        {
            var nfsOutputDir = Environment.GetEnvironmentVariable("NFS_OUTPUT_DIR");
            if (!string.IsNullOrWhiteSpace(nfsOutputDir))
                previewDir = Path.Combine(nfsOutputDir, baseName, "previews");
        }

        if (Directory.Exists(previewDir) && Directory.EnumerateFiles(previewDir).Any())
        {
            skipped++;
            continue;
        }

        // Check input file exists
        var inputFilePath = Path.Combine(inputDir, job.FileName);
        if (!File.Exists(inputFilePath))
        {
            var nfsInputDir = Environment.GetEnvironmentVariable("NFS_INPUT_DIR");
            if (!string.IsNullOrWhiteSpace(nfsInputDir))
                inputFilePath = Path.Combine(nfsInputDir, job.FileName);
        }

        if (!File.Exists(inputFilePath))
        {
            skipped++;
            continue;
        }

        try
        {
            var result = await jobService.RunPreviewGenerationForBackfillAsync(job);
            if (result.Succeeded)
            {
                generated++;
            }
            else
            {
                failed++;
                failures.Add(new { jobId = job.JobId, error = result.ErrorMessage });
            }
        }
        catch (Exception ex)
        {
            failed++;
            failures.Add(new { jobId = job.JobId, error = ex.Message });
            logger.LogError(ex, "Error generating previews for job {JobId}", job.JobId);
        }
    }

    return Results.Ok(new { total = segJobs.Count, generated, skipped, failed, failures });
}).AllowUserRoles("Admin");

app.MapBiomatcha();

app.MapPost("/heartbeat", async (HttpRequest request, HeartbeatCache cache) =>
{
    var heartbeatToken = request.Headers["X-Heartbeat-Token"].ToString();
    if (!request.HasFormContentType)
    {
        return Results.BadRequest("Content-Type must be application/x-www-form-urlencoded");
    }

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[HEARTBEAT] Error - form could not be parsed: {ex}");
        return Results.BadRequest("Invalid or missing form data.");
    }

    var jobId = form["jobId"].ToString();
    if (string.IsNullOrEmpty(jobId)) jobId = form["jobid"].ToString();

    var description = form["desc"].ToString();

    if (string.IsNullOrEmpty(jobId))
    {
        Console.WriteLine($"[HEARTBEAT-DEBUG] Missing jobId ${jobId}");
        return Results.BadRequest("Missing jobId");
    }

    if (string.IsNullOrEmpty(description))
    {
        Console.WriteLine($"Missing description");
        return Results.BadRequest("Missing 'desc'");
    }
    
    cache.Update(jobId, description);
    Console.WriteLine($"[HEARTBEAT] Job {jobId}: {description} at {DateTime.UtcNow}");

    return Results.Ok();
});

app.Run();