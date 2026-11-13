using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using WebAPI.Data;
using WebAPI.Models;
namespace WebAPI
{
    [ApiController]
    [Route("api/[controller]")]
    public class MessagesController:ControllerBase
    {
        private static readonly TimeZoneInfo MessageTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        private readonly ApplicationDbContext _context;
        public MessagesController(ApplicationDbContext context)
        {
            _context = context;
        }
        [HttpGet("getMessages/{rosaryId}")]
        public async Task<IActionResult> GetMessages(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
                return Forbid();

            var messages = await _context.RosaryMessages.Where(ur => ur.RosaryId == rosaryId).Select(ur => ur).ToListAsync();
            if (messages.Any())
            {

                return Ok(messages);
                
            }
            else
            {
                return NotFound("API: nie znaleziono");
            }

        }
        [HttpPost("newMessage")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> newMessage([FromBody] NewRosaryMessage request)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, request.RosaryId))
                return Forbid();
            if (!await _context.Rosary.AnyAsync(rosary => rosary.Id == request.RosaryId))
                return NotFound();
            if (string.IsNullOrWhiteSpace(request.MessageTitle) || string.IsNullOrWhiteSpace(request.MessageBody))
                return BadRequest("Tytuł i treść wiadomości są wymagane.");

            _context.RosaryMessages.Add(new RosaryMessages
            {
                RosaryId = request.RosaryId,
                MessageTitle = request.MessageTitle,
                MessageBody = request.MessageBody,
                AuthorName = User.Identity?.Name ?? "Użytkownik",
                CreatedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MessageTimeZone)
            });
            await _context.SaveChangesAsync();
            return Ok();
        }
        [HttpGet("GetExternalNumbers/{rosaryId}")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> getExternalNumbers(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
                return Forbid();
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
                return Unauthorized();
            if (!await _context.Users.AnyAsync(user => user.Id == userId && user.canSendSMS))
                return Forbid();

            var phoneNumbers = await _context.ExternalMembers.Where(ur=>ur.RosaryId==rosaryId).Select(ur => ur.PhoneNumber).ToListAsync();
           
                return Ok(phoneNumbers);
          
        }
        [HttpGet("GetAdminExternalNumbers/{rosaryId}")]
        [Authorize(Roles = "0,1,2")]
        public async Task<IActionResult> getAdminExternalNumbers(int rosaryId)
        {
            if (!await RosaryAccess.CanAccessAsync(_context, User, rosaryId))
                return Forbid();

            var phoneNumbers = await _context.ExternalMembers.Where(ur => ur.RosaryId == rosaryId).ToListAsync();

            return Ok(phoneNumbers);

        }
        public sealed record NewRosaryMessage(int RosaryId, string MessageTitle, string MessageBody);
    }
}
