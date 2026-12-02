# Blog JSON v1

## Database

Migration `AddBlog` creates two tables:

- `BlogCategory`: `Id`, `Name` (unique). Admin creates categories before importing.
- `BlogPost`: article metadata, category and creator foreign keys, unique `Slug`,
  timestamps, status, and validated `TagsJson`, `CoverJson` and `BlocksJson`.

`BlocksJson` is an ordered JSON array. Images have no fixed position: each image
appears exactly where its block occurs in the imported or edited array.
There is no media table or binary storage in this phase.

Generate and review the SQL migration before applying it using the project's
normal deployment process. The application does not apply the migration
automatically.

## Workflow

Admin creates a category using `POST /api/admin/blog/categories`, selects a
JSON file in the Blog panel, edits the JSON if necessary, validates and previews
it, then confirms saving. `POST /api/admin/blog/validate` validates without
writing; `POST /api/admin/blog/import` always creates a draft even when `status`
is present. Publish and unpublish are separate admin operations. Public endpoints
return published posts only. `PUT` replaces the validated content without
changing the existing publication state.

All admin endpoints require the existing Admin role. A normalized slug must be
unique; collisions return HTTP 409. Validation errors are returned as
`ValidationProblemDetails` with field paths.

## Limits and supported images

JSON request/file: at most 1 MiB. Title and slug: 200 characters; excerpt: 500;
category: 100; tags: at most 30 of 50 characters; blocks: 1–200. Text and
individual block fields are also bounded by the backend validator.

Only absolute HTTPS image URLs are supported. Image upload, `assetId`, local
file paths and base64 are not supported in this phase. Images remain external;
their availability and content are controlled by their hosting service.
Text is rendered as React text, not HTML.

See `blog.http` for API examples. No sample request should be sent against a
production database without reviewing its effects.
