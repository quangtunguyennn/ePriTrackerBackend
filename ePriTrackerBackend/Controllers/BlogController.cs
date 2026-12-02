using System.Security.Claims;
using System.Text.Json;
using ePriTrackerBackend.Services.Blog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ePriTrackerBackend.Controllers;

public sealed class BlogErrorFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is BlogValidationException validation)
        {
            context.Result = new BadRequestObjectResult(new ValidationProblemDetails(validation.Errors));
            context.ExceptionHandled = true;
        }
        else if (context.Exception is BlogConflictException)
        {
            context.Result = new ConflictObjectResult(new ProblemDetails { Status = 409, Title = "Slug or category already exists." });
            context.ExceptionHandled = true;
        }
    }
}

/// <summary>Published blog articles.</summary>
[ApiController, Route("api/blog"), BlogErrorFilter]
public sealed class BlogController(IBlogService blog) : ControllerBase
{
    private static object PublicPost(BlogPostResponse p) => new
    {
        p.Id, p.SchemaVersion, p.Title, p.Slug, p.Excerpt, p.Language, p.Category,
        p.Tags, p.CoverImage, p.Blocks, p.PublishedAt
    };

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int page = 1, CancellationToken ct = default)
    {
        var result = await blog.List(null, page, true, ct);
        return Ok(new { Items = result.Items.Select(PublicPost), result.Page, result.PageSize, result.Total });
    }

    [HttpGet("{slug}")]
    public async Task<IActionResult> Get(string slug, CancellationToken ct)
    {
        var result = await blog.GetPublished(slug, ct);
        return result == null ? NotFound() : Ok(PublicPost(result));
    }
}

/// <summary>Admin-only blog management.</summary>
[ApiController, Route("api/admin/blog"), Authorize(Roles = "Admin"), BlogErrorFilter]
public sealed class AdminBlogController(IBlogService blog) : ControllerBase
{
    [HttpGet("categories")]
    public async Task<IActionResult> Categories(CancellationToken ct) => Ok(await blog.Categories(ct));

    [HttpPost("categories")]
    public async Task<IActionResult> CreateCategory([FromBody] CreateBlogCategoryRequest request, CancellationToken ct)
    {
        var result = await blog.CreateCategory(request.Name, ct);
        return CreatedAtAction(nameof(Categories), result);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string status, [FromQuery] int page = 1, CancellationToken ct = default) =>
        Ok(await blog.List(status, page, false, ct));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var result = await blog.Get(id, ct);
        return result == null ? NotFound() : Ok(result);
    }

    [HttpPost("import"), RequestSizeLimit(1_048_576)]
    public async Task<IActionResult> Import([FromBody] JsonElement body, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        var result = await blog.Create(body, userId, ct);
        return CreatedAtAction(nameof(Get), new { id = result.Id }, result);
    }

    [HttpPost("validate"), RequestSizeLimit(1_048_576)]
    public async Task<IActionResult> Validate([FromBody] JsonElement body, CancellationToken ct)
    {
        await blog.Validate(body, ct);
        return NoContent();
    }

    [HttpPut("{id:guid}"), RequestSizeLimit(1_048_576)]
    public async Task<IActionResult> Update(Guid id, [FromBody] JsonElement body, CancellationToken ct)
    {
        var result = await blog.Update(id, body, ct);
        return result == null ? NotFound() : Ok(result);
    }

    [HttpPost("{id:guid}/publish")]
    public async Task<IActionResult> Publish(Guid id, CancellationToken ct)
    {
        var result = await blog.SetPublished(id, true, ct);
        return result == null ? NotFound() : Ok(result);
    }

    [HttpPost("{id:guid}/unpublish")]
    public async Task<IActionResult> Unpublish(Guid id, CancellationToken ct)
    {
        var result = await blog.SetPublished(id, false, ct);
        return result == null ? NotFound() : Ok(result);
    }
}
