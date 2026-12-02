# Account profile and password APIs

All endpoints below require the current user's bearer token. They are additive;
the existing password setup endpoints for accounts without a password remain
unchanged.

## Read and update profile

`GET /api/auth/me` still returns the current account and now includes
`firstName` and `lastName` in addition to the existing `userName`, `userEmail`,
`roles`, and `hasPassword` properties.

Update the two names together:

```http
PATCH /api/auth/me
Authorization: Bearer <token>
Content-Type: application/json

{
  "firstName": "Linh",
  "lastName": "Nguyen"
}
```

Names are trimmed and must each contain 1–50 characters. A successful response
is the updated current-user object. The endpoint is not available to inactive
accounts or accounts with the Admin role.

## Change an existing password

Only active, verified accounts with a password and a User role (and no Admin
role) can use this flow. The current password must be confirmed before an email
code is sent.

### 1. Start

```http
POST /api/auth/password/change
Authorization: Bearer <token>
Content-Type: application/json

{
  "currentPassword": "<current password>"
}
```

Success:

```json
{
  "status": "otp_required",
  "challengeId": "<opaque challenge id>",
  "maskedEmail": "l***@example.com"
}
```

### 2. Resend when needed

```http
POST /api/auth/password/change/resend
Authorization: Bearer <token>
Content-Type: application/json

{
  "challengeId": "<challenge id>"
}
```

Success is `200 { "status": "otp_sent" }`. A one-minute cooldown applies;
challenges expire after 20 minutes, codes expire after 10 minutes, and no more
than five codes are sent per challenge.

### 3. Verify and change

```http
POST /api/auth/password/change/verify
Authorization: Bearer <token>
Content-Type: application/json

{
  "challengeId": "<challenge id>",
  "code": "012345",
  "newPassword": "<new password>"
}
```

The code must contain six digits. The new password must contain 8–256
characters. Success is `200 { "status": "password_changed" }`.

On success, all existing JWTs for that account are invalidated, and active
SignalR sessions on the running backend instance are disconnected. The
frontend should clear the current session and ask the user to sign in again;
the old token cannot be used to fetch a replacement token.

## Error handling

Service errors use a JSON object with a stable `code` and user-facing
`message`. Automatic request validation and the shared authentication rate
limiter may also reject requests with HTTP 400/429; clients should handle the
HTTP status even when those responses do not include an application error code.

| HTTP | `code` | Frontend action |
|---|---|---|
| 400 | `invalid_current_password` | Ask for the current password again. |
| 400 | `invalid_password` | Enforce the 8–256 character limit. |
| 400 | `invalid_otp` | Allow another code entry; five failed entries exhaust the challenge. |
| 400 | `challenge_expired` | Start the flow again. |
| 400 | `attempts_exceeded` | Start again after the challenge expires. |
| 403 | `not_eligible`, `account_unavailable` | Show that this account cannot use the flow. |
| 409 | `password_not_set` | Use the existing `/api/auth/password/setup` flow instead. |
| 409 | `credentials_changed`, `concurrent_request` | Refresh account state and start again. |
| 429 | `rate_limited` | Respect the `Retry-After` header when present; otherwise wait before retrying. |
| 503 | `email_unavailable` | Offer retry; no successful challenge is returned. |
| 503 | `delivery_uncertain` | Resend the code before attempting verification. |

`PATCH /api/auth/me` returns `400 invalid_name` for blank or overlong names,
`403 not_eligible` for unsupported account roles, and `404 account_unavailable`
if the account no longer exists or is inactive. Model-binding validation errors
also return HTTP 400.
