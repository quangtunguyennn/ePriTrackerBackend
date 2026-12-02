using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities;

public class BlogCategory
{
    public Guid Id { get; set; }
    [Required, MaxLength(100)]
    public string Name { get; set; }
}
