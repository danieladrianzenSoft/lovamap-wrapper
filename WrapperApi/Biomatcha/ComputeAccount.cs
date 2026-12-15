using System.Security.Claims;
using WrapperApi.Data;
using WrapperApi.Models;
using WrapperApi.Services;

namespace WrapperApi.Biomatcha;

/// <summary>Who submitted a job, and whose quota it counts against.</summary>
public record ComputeAccount(string? UserId, int? ClientId, string? EndUserId)
{
    private const int MaxEndUserIdLength = 200;

    /// <summary>
    /// Identifies the quota. Client IDs are numbers, so the parts cannot be confused, and the same
    /// endUserId from two clients gives two accounts.
    /// </summary>
    public string Key => UserId != null ? $"user:{UserId}"
        : EndUserId != null ? $"client:{ClientId}/user:{EndUserId}"
        : $"client:{ClientId}";

    /// <summary>
    /// endUserId is only accepted from clients marked as trusted. Anyone else could make up a new
    /// one for every job and never reach a limit.
    /// </summary>
    public static async Task<(ComputeAccount? Account, ApiError? Error)> FindAsync(
        DataContext db, ClaimsPrincipal caller, string? endUserId)
    {
        var id = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var isClient = caller.HasClaim("tokenType", "client");
        var notAllowed = new ApiError(403, "end_user_not_allowed",
            "endUserId is only accepted from clients that may act for other users.");

        if (!isClient)
        {
            if (id == null || await db.Users.FindAsync(id) == null)
                return (null, new(403, "unknown_caller", "This account no longer exists."));
            return endUserId == null ? (new(id, null, null), null) : (null, notAllowed);
        }

        var client = int.TryParse(id, out var clientId) ? await db.Clients.FindAsync(clientId) : null;
        if (client is not { IsActive: true })
            return (null, new(403, "unknown_caller", "This client no longer exists or is disabled."));
        if (endUserId == null) return (new(null, clientId, null), null);
        if (!client.CanActForUsers) return (null, notAllowed);

        // An empty ID is a mistake in the client. Using its shared quota instead would hide that.
        endUserId = endUserId.Trim();
        if (endUserId.Length is 0 or > MaxEndUserIdLength || endUserId.Any(char.IsControl))
            return (null, new(400, "invalid_parameters", $"endUserId must be 1 to {MaxEndUserIdLength} characters."));
        return (new(null, clientId, endUserId), null);
    }
}
