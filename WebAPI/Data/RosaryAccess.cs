using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace WebAPI.Data;

internal static class RosaryAccess
{
    internal static Task<bool> CanAccessAsync(ApplicationDbContext db, ClaimsPrincipal user, int rosaryId)
    {
        if (user.IsInRole("0") || user.IsInRole("1"))
            return Task.FromResult(true);
        if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            return Task.FromResult(false);

        return db.UsersRosary.AnyAsync(membership =>
            membership.RosaryId == rosaryId && membership.UserId == userId && membership.isAuthorized);
    }
}
