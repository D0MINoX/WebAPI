using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace WebAPI.Data
{
    /// <summary>
    /// Pomocnicza klasa autoryzacyjna weryfikująca uprawnienia zalogowanego użytkownika
    /// do odczytu i zarządzania zasobami konkretnej róży różańcowej.
    /// </summary>
    internal static class RosaryAccess
    {
        /// <summary>
        /// Sprawdza asynchronicznie, czy podany użytkownik posiada dostęp do wskazanej róży różańcowej.
        /// Pełny dostęp ma administrator (rola 0), główny zelator / moderator parafialny (rola 1) wyłącznie w obrębie własnej parafii,
        /// natomiast zelatorzy i członkowie (role 2–3) wyłącznie do zatwierdzonych róż z tabeli <c>UsersRosary</c>.
        /// </summary>
        /// <param name="db">Kontekst bazy danych służący do sprawdzenia parafii i tabeli powiązań <c>UsersRosary</c>.</param>
        /// <param name="user">Obiekt <see cref="ClaimsPrincipal"/> reprezentujący tożsamość i role zalogowanego użytkownika z tokenu JWT.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej, do której weryfikowany jest dostęp.</param>
        /// <returns>Zadanie zwracające <c>true</c>, gdy użytkownik ma prawo dostępu do róży; w przeciwnym razie <c>false</c>.</returns>
        internal static async Task<bool> CanAccessAsync(ApplicationDbContext db, ClaimsPrincipal user, int rosaryId)
        {
            if (user.IsInRole("0"))
            {
                return true;
            }

            if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return false;
            }

            if (user.IsInRole("1"))
            {
                int? actorParish = await db.Users
                    .Where(u => u.Id == userId)
                    .Select(u => u.Parish)
                    .SingleOrDefaultAsync();

                if (actorParish.HasValue && await db.Rosary.AnyAsync(r => r.Id == rosaryId && r.ParishValue == actorParish.Value))
                {
                    return true;
                }

                return await db.UsersRosary.AnyAsync(membership =>
                    membership.RosaryId == rosaryId && membership.UserId == userId && membership.isAuthorized);
            }

            return await db.UsersRosary.AnyAsync(membership =>
                membership.RosaryId == rosaryId && membership.UserId == userId && membership.isAuthorized);
        }
    }
}
