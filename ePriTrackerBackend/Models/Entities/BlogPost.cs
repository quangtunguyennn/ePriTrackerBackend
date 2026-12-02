using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities;

public class BlogPost
{
    public Guid Id { get; set; }
    [Required, MaxLength(200)]
    public string Title { get; set; }
    [Required, MaxLength(200)]
    public string Slug { get; set; }
    [Required, MaxLength(500)]
    public string Excerpt { get; set; }
    [Required, MaxLength(2)]
    public string Language { get; set; }
    public Guid CategoryId { get; set; }
    public BlogCategory Category { get; set; }
    [Required]
    public string TagsJson { get; set; }
    public string CoverJson { get; set; }
    [Required]
    public string BlocksJson { get; set; }
    [Required, MaxLength(10)]
    public string Status { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
}
