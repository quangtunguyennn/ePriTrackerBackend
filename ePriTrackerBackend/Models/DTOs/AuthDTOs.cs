namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>Successful sign-in result. The controller returns JSON { token, userRoles } as before.</summary>
    public class LoginResultDTO
    {
        public string Token { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
    }

    /// <summary>Response of GET /api/auth/me – field names match the previous anonymous object.</summary>
    public class CurrentUserDTO
    {
        public string UserName { get; set; }
        public string UserEmail { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
        public bool HasPassword { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
    }
}
