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
        /// Pełny dostęp mają administratorzy i główni zelatorzy (role 0 i 1) oraz zatwierdzeni członkowie tej róży (<c>isAuthorized == true</c>).
        /// </summary>
        /// <param name="db">Kontekst bazy danych służący do sprawdzenia tabeli powiązań <c>UsersRosary</c>.</param>
        /// <param name="user">Obiekt <see cref="ClaimsPrincipal"/> reprezentujący tożsamość i role zalogowanego użytkownika z tokenu JWT.</param>
        /// <param name="rosaryId">Identyfikator róży różańcowej, do której weryfikowany jest dostęp.</param>
        /// <returns>Zadanie zwracające <c>true</c>, gdy użytkownik ma prawo dostępu do róży; w przeciwnym razie <c>false</c>.</returns>
        internal static Task<bool> CanAccessAsync(ApplicationDbContext db, ClaimsPrincipal user, int rosaryId)
        {
            if (user.IsInRole("0") || user.IsInRole("1"))
            {
                return Task.FromResult(true);
            }

            if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Task.FromResult(false);
            }

            return db.UsersRosary.AnyAsync(membership =>
                membership.RosaryId == rosaryId && membership.UserId == userId && membership.isAuthorized);
        }
    }
}
