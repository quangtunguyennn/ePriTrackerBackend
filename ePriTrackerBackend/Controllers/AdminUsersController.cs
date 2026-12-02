using ePriTrackerBackend.Services.Admin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ePriTrackerBackend.Controllers;

/// <summary>Admin-only user management.</summary>
[ApiController, Route("api/admin/users"), Authorize(Roles = "Admin")]
public sealed class AdminUsersController(IAdminUserService users) : ControllerBase
{
    /// <summary>List all accounts or search by name or email.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string search, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        if (page < 1 || page > 100000) return BadRequest(new { message = "Page must be between 1 and 100000." });
        if (search?.Length > 200) return BadRequest(new { message = "Search must be at most 200 characters." });
        return Ok(await users.ListAsync(search, page, ct));
    }

    /// <summary>Deactivate a non-admin account without deleting its data.</summary>
    [HttpPost("{id:guid}/deactivate")]
    public async Task<IActionResult> Deactivate(Guid id, CancellationToken ct)
    {
        return await users.DeactivateAsync(id, ct) switch
        {
            DeactivateUserResult.Success => NoContent(),
            DeactivateUserResult.NotFound => NotFound(new { message = "User not found." }),
            DeactivateUserResult.ProtectedAdmin => Conflict(new { message = "Admin accounts cannot be deactivated." }),
            _ => throw new InvalidOperationException("Unexpected deactivation result.")
        };
    }
}
