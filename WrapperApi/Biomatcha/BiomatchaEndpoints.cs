using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using WrapperApi.Data;

namespace WrapperApi.Biomatcha;

public static class BiomatchaEndpoints
{
    public static void AddBiomatcha(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(new BiomatchaOptions(builder.Configuration));
        builder.Services.AddSingleton<ILocalGpuProbe, NoLocalGpuProbe>();
        builder.Services.AddSingleton<ComputeResolver>();
    }

    /// <summary>The "biomatcha" part of GET /info, which needs no login: no URLs or secrets.</summary>
    public static object Info(BiomatchaOptions options, ILocalGpuProbe localGpu)
    {
        var gpu = localGpu.Check();
        return new
        {
            image = options.Image,
            computeDefault = options.ComputeDefault,
            computeAllowed = options.ComputeAllowed,
            localGpu = new { eligible = gpu.Eligible, reason = gpu.Reason },
            modalConfigured = options.ModalConfigured,
        };
    }

    public static void MapBiomatcha(this WebApplication app, string inputDir)
    {
        // Its own route rather than POST /jobs, because the upload limit is higher and nginx can
        // only set limits per route.
        app.MapPost("/jobs/biomatcha", (HttpRequest request, DataContext db, ClaimsPrincipal caller,
            BiomatchaOptions options, ComputeResolver resolver) =>
            SubmitAsync(request, db, caller, options, resolver, inputDir)).AllowClientOrUser();

        // Let a client (the gateway) submit jobs for its own users, each with their own quota
        app.MapPut("/admin/clients/{clientId}/can-act-for-users", async (
            string clientId, CanActForUsersDto body, DataContext db) =>
        {
            var client = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId);
            if (client == null) return Results.NotFound();
            client.CanActForUsers = body.Allowed;
            await db.SaveChangesAsync();
            return Results.Ok(new { client.ClientId, client.CanActForUsers });
        }).AllowUserRoles("Admin");
    }

    private static async Task<IResult> SubmitAsync(HttpRequest request, DataContext db, ClaimsPrincipal caller,
        BiomatchaOptions options, ComputeResolver resolver, string inputDir)
    {
        var (upload, uploadError) = await StreamedUpload.ReadAsync(request, inputDir);
        if (upload == null) return uploadError!.ToResult();
        using var _ = upload;

        var jobId = upload.Fields.GetValueOrDefault("jobId")?.Trim();
        if (string.IsNullOrEmpty(jobId)) return Invalid("jobId is required.");

        var (account, accountError) = await ComputeAccount.FindAsync(
            db, caller, upload.Fields.GetValueOrDefault("endUserId"));
        if (account == null) return accountError!.ToResult();

        try
        {
            BiomatchaParams.Parse(upload.Fields, options.ExportLovamapJsonDefault);
            if (upload.FilePath == null)
                return new ApiError(400, "missing_input", "Send the image in the field 'file'.").ToResult();
            TiffStack.Read(upload.FilePath);
        }
        catch (InvalidBiomatchaInput ex)
        {
            return Invalid(ex.Message);
        }

        var (_, _, computeError) = resolver.Resolve(upload.Fields.GetValueOrDefault("compute"));
        if (computeError != null) return computeError.ToResult();

        if (await db.Jobs.AnyAsync(j => j.JobId == jobId))
            return new ApiError(409, "job_exists", "A job with this JobId already exists.").ToResult();

        // TODO (plan steps 4 and 5): reserve quota, save the job and run it. Until then, refuse it
        // instead of accepting a job that would never start.
        return new ApiError(503, "biomatcha_not_available",
            "The request is valid, but BioMATCHA jobs cannot be run by this version yet.").ToResult();
    }

    private static IResult Invalid(string message) => new ApiError(400, "invalid_parameters", message).ToResult();
}

public record CanActForUsersDto(bool Allowed);
