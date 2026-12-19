# Freeway

A multi-provider AI Gateway with project management, usage tracking, analytics, and a web control panel.

## Overview

Freeway is a full-featured AI Gateway built with .NET 10 that:
- Proxies chat completion requests to multiple AI providers (OpenRouter, OpenAI, Gemini, Groq, HuggingFace), as one JSON reply or streamed token by token
- Speaks the OpenAI API: any OpenAI SDK works against it by changing the base URL and key
- Manages projects with individual API keys
- Tracks usage, costs, and analytics per project
- Automatically selects best free, cheapest paid, and cheapest image generation models
- Provides a complete admin API for management
- Includes a modern Next.js web control panel with JWT authentication

## Features

- **OpenAI-Compatible Chat Endpoint**: `POST /chat/completions` (also `/v1/chat/completions`) with model selection (`free`, `paid`, `paid:low`, `paid:moderate`, `paid:premium`, `image`, or specific model ID)
- **Streaming**: `"stream": true` returns OpenAI-format server-sent events on every lane, with the same fallback chain up to the first token and usage on request via `stream_options`
- **OpenAI SDK Compatible**: Point the official Python/Node SDKs (or anything built on them) at `https://<host>/v1` with a project key; streaming, `models.list()`, errors and content-part messages all behave as the SDKs expect
- **Multi-Provider Support**: Fallback across 8 AI providers for reliability
- **Project Management**: Create projects with individual API keys, rate limits, and metadata
- **Usage Tracking**: Logs all requests with tokens, costs, and response times
- **Admin Analytics**: Usage summaries, per-project stats, and detailed logs
- **Model Selection**: Auto-selects best free model (by context), cheapest paid model, and cheapest image generation model (by price)
- **Paid Tiers**: `paid:low`, `paid:moderate` and `paid:premium` route to curated models per cost/capability tier, each with its own fallback chain
- **Image Generation**: Supports image generation models via `model: "image"` with auto-selection of cheapest option
- **Daily Refresh**: Models updated via Hangfire background jobs
- **Weekly Email Report**: Usage, cost and per-project breakdown emailed to the admin
- **Spend Alerts**: Email when a project, model or the gateway overspends, or OpenRouter credit runs low
- **Claude API credit** (optional): Spend the Claude plan's monthly API credit first on every paid lane (Opus 5.5 for premium, Sonnet 5.5 for moderate, Haiku 5.5 for low), counted to the cent and shown on its own dashboard page, then fall back to the Claude Code bridge and only then OpenRouter. Emails before the key expires
- **Local Claude Code** (optional): Serve `paid:premium` from a host Claude Code subscription at no charge, with `paid:moderate` riding along on spare capacity, under a configurable hourly token budget. Falls back to a paid model whenever it is unavailable, or set `use_local_only` to fail instead
- **No paid fallback** (per request): `"no_paid_fallback": true` serves a paid lane only from what is already paid for, the Claude credit and then the Claude Code bridge, and returns `503` instead of reaching a billed model. For free projects; callers that don't send it still fall back to OpenRouter
- **PostgreSQL Storage**: Persistent storage for projects, users, and usage data
- **Web Control Panel**: Next.js 16 dashboard with JWT authentication
- **Docker Ready**: Includes Dockerfile and compose.yml with Traefik support

## Architecture

Built with Clean Architecture pattern:

```
freeway/
├── src/
│   ├── Freeway.Domain/           # Entities, Interfaces
│   ├── Freeway.Application/      # CQRS handlers, DTOs, Validators
│   ├── Freeway.Infrastructure/   # EF Core, Provider clients, Caching
│   ├── Freeway.Api/              # Controllers, Middleware
│   └── Freeway.Web/              # Next.js 16 Control Panel
├── Dockerfile                    # API container
├── compose.yml
└── .env.example
```

## Authentication

Freeway supports multiple authentication methods:

| Method | Header/Cookie | Used For |
|--------|---------------|----------|
| Admin API Key | `X-Api-Key` | Admin endpoints, model info, CLI tools |
| Project API Key | `X-Api-Key` or `Authorization: Bearer <key>` | Chat completions endpoint |
| JWT Bearer Token | `Authorization: Bearer <token>` | Web control panel |

Keys are stored as BCrypt hashes. A key is verified once and then remembered by its
SHA-256 for as long as its project is in the cache, so requests do not pay for BCrypt —
which they used to, once per project, on every call. Rotating, deactivating or deleting
a project reloads the cache, and a remembered key stops working at that moment, exactly
as before.

A key may be sent either way. `Authorization: Bearer` is what every OpenAI SDK sends,
so a Bearer value that is not a valid login token is checked as an API key. When both
headers are present, `X-Api-Key` wins.

### JWT Authentication (Web Panel)

The web control panel uses JWT tokens for authentication:

```bash
# Login
POST /auth/login
{
  "username": "admin",
  "password": "your-password"
}

# Response
{
  "token": "eyJhbGciOiJIUzI1NiIs...",
  "user": { "id": "...", "username": "admin" },
  "expiresAt": "2025-01-02T00:00:00Z"
}
```

## API Endpoints

### Chat Completions (Project Key)

```bash
POST /chat/completions
POST /v1/chat/completions    # same endpoint, for clients whose base URL ends in /v1
```

OpenAI-compatible chat completion endpoint. Send `"stream": true` to receive the reply
as server-sent events instead of one JSON body — see [Streaming](#streaming).

**Request:**
```json
{
  "model": "free",
  "messages": [
    {"role": "user", "content": "Hello!"}
  ],
  "temperature": 0.7,
  "max_tokens": 1000
}
```

**Standard OpenAI parameters:** `model`, `messages`, `temperature`, `max_tokens`,
`max_completion_tokens` (used when `max_tokens` is absent), `top_p`,
`frequency_penalty`, `presence_penalty`, `stop`, `n` (only `1`), `stream` and
`stream_options`.

| field | type | meaning |
|---|---|---|
| `stream` | bool | Reply as server-sent `chat.completion.chunk` events ending in `data: [DONE]`. Works on every lane; see [Streaming](#streaming). |
| `stream_options` | object | `{"include_usage": true}` adds a final chunk with empty `choices` and the request's `usage`, before `[DONE]`. The only way a stream reports token counts, exactly as with OpenAI. |

**Extra parameters (beyond the OpenAI shape):**

| field | type | meaning |
|---|---|---|
| `reasoning` | object | Reasoning effort for models that think before answering, passed straight through (e.g. `{"effort": "low"}`). Usually the largest cost lever available on such a model — see below. Models that don't reason ignore it. |
| `use_local_only` | bool | Serve from the local Claude Code subscription or fail. Never falls back to a paid model, so the request cannot quietly cost money. `503` if the subscription is unavailable, throttled or out of hourly budget; `400` for image models, which it cannot generate. |
| `no_paid_fallback` | bool | Serve a paid lane from the Claude API credit, then the local Claude Code subscription, or fail. Like `use_local_only` it never reaches a billed model, but it also uses the credit. `503` (with both reasons) when neither can answer; `400` for `image` or a specific model ID, which only a billed provider has. `free` is unaffected. Off unless sent, so other callers keep their OpenRouter fallback. |

```json
{
  "model": "paid:premium",
  "messages": [{"role": "user", "content": "Hello!"}],
  "use_local_only": true
}
```

**Model options:**
- `"free"` - Route across free providers. **Never incurs a charge**: if every free
  provider fails, the request returns `503` rather than falling back to a paid model
- `"paid"` - Alias for `"paid:low"` (unchanged behaviour)
- `"paid:low"` - Cheapest paid models
- `"paid:moderate"` - Balanced cost/capability models
- `"paid:premium"` - Highest-capability models
- `"image"` - Cheapest image generation model, ranked by what it costs to generate
- `"<model_id>"` - Use specific model by ID

### Reasoning costs more than it looks

`paid:moderate` and `paid:premium` route to reasoning models, and reasoning is billed
as output at the full rate whether or not anyone reads it. On a short persona reply
through `openai/gpt-5-mini`:

| `reasoning` | completion tokens | of which reasoning | cost |
|---|---|---|---|
| *(omitted)* | 488 | 320 | $0.000985 |
| `{"effort": "low"}` | 246 | **64** | **$0.000501** |
| `{"exclude": true}` | 408 | 256 | $0.000825 |
| `openai/gpt-4.1-mini`, which does not reason | 110 | 0 | $0.000191 |

Two thirds of the default bill is thinking that never reaches the caller. `effort` is
the only field that reliably changes that: `exclude` hides the reasoning but still
pays for it, `max_tokens` inside `reasoning` was ignored, and `{"enabled": false}` is
rejected outright by some endpoints with *"Reasoning is mandatory for this endpoint"*.

If a lane's work is short — classification, moderation verdicts, a reply capped at a
hundred words — reasoning is rarely earning its multiple. Send `{"effort": "low"}`, or
name a model that does not reason.

### Paid Tiers

Each tier is defined by two things, in priority order:

1. **A curated preference list** - an ordered set of model IDs. The first one the upstream
   catalog still offers wins. This is what makes `premium` mean *a capable model* rather than
   merely *an expensive one*.
2. **A price band** - used to classify every other model, and to supply the fallback chain
   when none of the curated models are available.

| Tier | Price band (combined USD/Mtok) | Default head | Curated? |
|------|-------------------------------|--------------|----------|
| `paid:low` | `< 1.00` | cheapest available | no - pure cheapest-first |
| `paid:moderate` | `1.00 - 10.00` | `openai/gpt-5-mini` | yes |
| `paid:premium` | `> 10.00` | `openai/gpt-5.6-sol` | yes |

A model named in a curated list belongs to that tier regardless of its price, so a tier head
never drifts because upstream changed a number. Every tier keeps the same fallback behaviour
as before: the selected model first, then `PAID_FALLBACK_COUNT` backups from the rest of the
tier, with rate-limited models pushed to the back of the queue.

**Only conversational models fill a tier automatically.** The catalog contains
single-purpose models priced and shaped like chat models — summarisers, extractors,
code patchers — and for a while the two cheapest in the whole paid band were
ScaleDown's `summarize` and `extract`, so `paid:low`, being cheapest-first, answered
"write a story" by echoing the prompt back. A model is now only picked automatically if
OpenRouter lists at least one of `temperature`, `top_p`, `tools` or `reasoning` among
its supported parameters. That excludes six of 462 models, all special-purpose, and
nothing else. Curated models, an admin-selected model and any model named directly in
a request are unaffected — `"model": "scaledown/summarize"` still works.

Tiers are configurable via `PAID_TIER_LOW_MAX`, `PAID_TIER_MODERATE_MAX`,
`PAID_TIER_MODERATE_MODELS` and `PAID_TIER_PREMIUM_MODELS` (see `.env.example`).

> **Note:** `:batch` model variants are excluded from every tier. They are priced for
> asynchronous batch submission and are not valid targets for a synchronous chat endpoint.

**Response:**
```json
{
  "id": "chatcmpl-abc123",
  "created": 1234567890,
  "model": "google/gemini-2.0-flash-exp:free",
  "choices": [
    {
      "index": 0,
      "message": {"role": "assistant", "content": "Hello! How can I help?"},
      "finish_reason": "stop"
    }
  ],
  "usage": {
    "prompt_tokens": 10,
    "completion_tokens": 20,
    "total_tokens": 30
  }
}
```

**Errors** carry both this API's `detail` and the `error` object OpenAI clients read,
so an SDK raises with the actual reason rather than a dump of the body:

```json
{
  "detail": "Unknown paid tier 'paid:bogus'. Valid values are ...",
  "error": {"message": "Unknown paid tier 'paid:bogus'. Valid values are ...", "type": "invalid_request_error", "param": null, "code": 400}
}
```

### Streaming

Set `"stream": true` and the reply arrives as server-sent events in OpenAI's format,
on every lane — `free`, every paid tier, a specific model, and local Claude.

```bash
curl -N https://freeway.pranta.dev/v1/chat/completions \
  -H "Authorization: Bearer $FREEWAY_PROJECT_KEY" \
  -H "Content-Type: application/json" \
  -d '{"model":"paid:moderate","stream":true,"stream_options":{"include_usage":true},
       "messages":[{"role":"user","content":"Count to five."}]}'
```

```
data: {"id":"gen-...","object":"chat.completion.chunk","created":1791956946,"model":"openai/gpt-5-mini","choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}]}

data: {"id":"gen-...","object":"chat.completion.chunk","created":1791956946,"model":"openai/gpt-5-mini","choices":[{"index":0,"delta":{"content":"1, 2,"},"finish_reason":null}]}

data: {"id":"gen-...","object":"chat.completion.chunk","created":1791956946,"model":"openai/gpt-5-mini","choices":[{"index":0,"delta":{"content":" 3, 4, 5"},"finish_reason":null}]}

data: {"id":"gen-...","object":"chat.completion.chunk","created":1791956946,"model":"openai/gpt-5-mini","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

data: {"id":"gen-...","object":"chat.completion.chunk","created":1791956946,"model":"openai/gpt-5-mini","choices":[],"usage":{"prompt_tokens":14,"completion_tokens":9,"total_tokens":23}}

data: [DONE]
```

**Fallback works until the first token.** A stream is only handed to the caller once
its first piece has arrived. Until then a streaming request is routed, retried and
failed over exactly like any other — the free lane's provider rotation, a paid tier's
backup models, local Claude falling through to a paid model — and if nothing can serve
it, the response is an ordinary JSON error with the same status code a non-streaming
request would get (`400`, `502`, `503`). Once text is flowing there is nothing left to
fall back from.

**`[DONE]` means complete.** If the upstream fails after the stream has started, the
last event is an error instead, and `[DONE]` is not sent:

```
data: {"error":{"message":"OpenRouter stream error: ...","type":"api_error","param":null,"code":502}}
```

The OpenAI SDKs raise this as an `APIError`, so half an answer is never mistaken for
a whole one.

**How each backend streams:**

| backend | how |
|---|---|
| OpenRouter (every paid tier, specific models, the free lane's OpenRouter rung) | native, token by token, with the billed cost on the final chunk |
| Groq, OpenAI, HuggingFace | native (OpenAI wire format) |
| Gemini | native (`streamGenerateContent?alt=sse`) |
| Local Claude Code | native, via the bridge (`--output-format stream-json`) |

A backend that cannot stream would be replayed as a single chunk rather than refused,
so a caller never gets an error just because a lane happened to pick it.

**Details worth knowing:**

- **Timeouts are between tokens, not overall.** `COMPLETION_TIMEOUT_SECONDS` bounds the
  wait for the first token and each gap after it, so a long answer that keeps arriving
  is never cut off at a fixed total.
- **Reasoning is not forwarded.** Reasoning models stream their thinking first; it
  keeps the connection alive but is not sent, matching the non-streaming reply.
- **`max_tokens` on local Claude** is enforced as text arrives, at about four
  characters a token, ending with `finish_reason: "length"`. Elsewhere the upstream
  enforces it.
- **`paid:moderate` spillover** onto local Claude gets
  `LOCAL_CLAUDE_SPILLOVER_TIMEOUT_SECONDS` to produce its first token rather than to
  finish, since a streaming caller is served as soon as text starts.
- **If the caller disconnects**, the upstream call is cancelled so it stops generating.
  The request is still logged, with the text produced so far, as successful with the
  note `caller disconnected before the reply finished`.

**Logging.** Streamed requests set `usage_logs.streamed = true` and record
`time_to_first_token_ms` — the latency a streaming caller actually feels — alongside
`response_time_ms`, the time to the last token. Cost is recorded exactly as for any
other request; OpenRouter reports the billed amount on a stream's last chunk. A stream
cut short never receives that chunk, so its tokens are estimated from the text and
its cost is marked `estimated` rather than logged as zero.

### Using the OpenAI SDKs

Freeway is a drop-in base URL for the official SDKs and the frameworks built on them.
Use a **project key** as the API key, and the gateway's model names as `model`.

**Python**

```python
from openai import OpenAI

client = OpenAI(base_url="https://freeway.pranta.dev/v1", api_key="fw_your_project_key")

# One reply
reply = client.chat.completions.create(
    model="paid:moderate",
    messages=[{"role": "user", "content": "Hello!"}],
)
print(reply.choices[0].message.content)

# Streaming
stream = client.chat.completions.create(
    model="free",
    messages=[{"role": "user", "content": "Tell me a short story."}],
    stream=True,
    stream_options={"include_usage": True},
)
for chunk in stream:
    if chunk.choices and chunk.choices[0].delta.content:
        print(chunk.choices[0].delta.content, end="", flush=True)
    if chunk.usage:
        print(f"\n[{chunk.usage.total_tokens} tokens]")
```

**Node / TypeScript**

```ts
import OpenAI from "openai";

const client = new OpenAI({ baseURL: "https://freeway.pranta.dev/v1", apiKey: process.env.FREEWAY_PROJECT_KEY });

const stream = await client.chat.completions.create({
  model: "paid:premium",
  messages: [{ role: "user", content: "Explain SSE in one paragraph." }],
  stream: true,
});
for await (const chunk of stream) {
  process.stdout.write(chunk.choices[0]?.delta?.content ?? "");
}
```

**.NET (raw `HttpClient`)**

```csharp
using var request = new HttpRequestMessage(HttpMethod.Post, "https://freeway.pranta.dev/v1/chat/completions")
{
    Content = JsonContent.Create(new { model = "free", stream = true, messages = new[] { new { role = "user", content = "Hi" } } })
};
request.Headers.Add("X-Api-Key", freewayKey);

// ResponseHeadersRead, or HttpClient buffers the whole stream before returning.
using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
response.EnsureSuccessStatusCode();
using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
while (await reader.ReadLineAsync() is { } line)
{
    if (!line.StartsWith("data: ")) continue;
    var data = line["data: ".Length..];
    if (data == "[DONE]") break;
    using var chunk = JsonDocument.Parse(data);
    if (chunk.RootElement.TryGetProperty("error", out var error)) throw new Exception(error.GetProperty("message").GetString());
    var choices = chunk.RootElement.GetProperty("choices");
    if (choices.GetArrayLength() > 0 && choices[0].GetProperty("delta").TryGetProperty("content", out var text))
        Console.Write(text.GetString());
}
```

**What is supported**

| | |
|---|---|
| `base_url` | `https://<host>/v1` (the gateway root works too) |
| API key | A project key, sent by the SDK as `Authorization: Bearer` |
| `client.chat.completions.create(...)` | Yes, with and without `stream=True` |
| `client.chat.completions.stream(...)` (Node helper) | Yes |
| `client.models.list()` | Yes — the gateway's lane names first, then every provider model |
| Content as an array of text parts | Yes, joined into one message |
| `developer` role | Yes, treated as `system` |
| `max_completion_tokens`, `stream_options.include_usage` | Yes |
| `n > 1` | No — `400` |
| Image, audio or file content parts | No — `400`, naming the part type |
| `tools` / function calling, `response_format`, `logprobs` | Not forwarded; ignored |

### Model Endpoints (Admin or Project Key)

```bash
GET /model/free              # Best free model
GET /model/paid              # Selected paid model (low tier)
GET /model/paid/{tier}       # Selected model for low | moderate | premium
GET /model/image             # Cheapest image generation model
GET /models/free             # All free models (ranked by context)
GET /models/paid             # All paid models (ranked by price)
GET /models/paid/{tier}      # Models in one tier, in fallback-chain order
GET /models/image            # All image generation models (ranked by price)
GET /v1/models               # OpenAI-shaped model list: lane names first, then every provider model
GET /v1/providers            # Providers and whether each is configured
GET /health                  # Service health check
```

### Authentication Endpoints (Public/JWT)

```bash
POST /auth/login              # Login with username/password
POST /auth/register           # Register new user (first user becomes admin)
GET  /auth/me                 # Get current user info (requires JWT)
POST /auth/change-password    # Change password (requires JWT)
POST /auth/logout             # Logout (optional, client-side)
```

### Admin Endpoints (Admin Key or JWT)

#### Project Management

```bash
GET    /admin/projects              # List all projects
POST   /admin/projects              # Create project (returns API key ONCE)
GET    /admin/projects/{id}         # Get project
PATCH  /admin/projects/{id}         # Update project
DELETE /admin/projects/{id}         # Delete project
POST   /admin/projects/{id}/rotate-key  # Rotate API key
```

**Create Project Request:**
```json
{
  "name": "My Project",
  "rate_limit_per_minute": 60,
  "metadata": {"team": "backend"}
}
```

**Create Project Response:**
```json
{
  "id": "uuid",
  "name": "My Project",
  "api_key": "fw_abc123...",
  "api_key_prefix": "fw_abc12",
  "rate_limit_per_minute": 60,
  "is_active": true,
  "created_at": "2025-01-01T00:00:00Z"
}
```

> **Important:** The `api_key` is only shown once on create or rotate. Store it securely!

#### Model Selection

```bash
PUT /admin/model/free          # Set selected free model
PUT /admin/model/paid          # Set selected paid model (targets the model's own tier)
PUT /admin/model/paid/{tier}   # Set selected model for low | moderate | premium
PUT /admin/model/image         # Set selected image generation model
```

The model must belong to the tier being set; a mismatch returns `400`.

**Request:**
```json
{
  "model_id": "google/gemma-3-27b-it:free"
}
```

#### Claude API credit

```bash
GET  /admin/credits                              # Used, left, burn rate, projection and what spent it this cycle
POST /admin/credits/check                        # Check the key with a free call and recount
PUT  /admin/credits/grants/{id}                  # Correct a cycle's amount or dates to match the Console
PUT  /admin/credits/key                          # Set when the API key expires
POST /admin/credits/key/test-reminder            # Send the key-expiry reminder now
```

#### Notifications

```bash
GET  /admin/local-claude                         # Can premium use local Claude right now, and why not
POST /admin/local-claude/check                   # Probe the bridge now instead of waiting for the hourly job
GET  /admin/notifications/weekly-report/preview  # Build the report as JSON, send nothing
POST /admin/notifications/weekly-report/send     # Send the weekly report now
GET  /admin/notifications/alerts                 # Alerts currently firing, ignoring cooldown
POST /admin/notifications/alerts/check           # Run the checks and email anything not in cooldown
```

#### Analytics

```bash
GET /admin/analytics/summary                    # Global summary
GET /admin/analytics/usage?project_id={id}      # Project usage stats
GET /admin/analytics/logs?project_id={id}       # Detailed usage logs
```

**Global Summary Response:**
```json
{
  "total_projects": 5,
  "active_projects": 4,
  "total_requests_today": 1250,
  "total_requests_this_month": 45000,
  "total_cost_this_month_usd": 12.50
}
```

## Configuration

Environment variables (see `.env.example`):

| Variable | Required | Description |
|----------|----------|-------------|
| `PORT` | No | API port (default: 8080) |
| `ADMIN_API_KEY` | Yes | Admin API key for CLI/scripts |
| `OPENROUTER_API_KEY` | Yes | OpenRouter API key |
| `OPENAI_API_KEY` | No | OpenAI API key (for fallback) |
| `GEMINI_API_KEY` | No | Google Gemini API key (for fallback) |
| `GROQ_API_KEY` | No | Groq API key (for fallback) |
| `HUGGINGFACE_API_KEY` | No | HuggingFace API key. Not used by the free lane: HuggingFace ended its free tier |
| `PAID_FALLBACK_COUNT` | No | Backup models to try after the primary for `paid`/`image` requests (default: 3) |
| `PAID_TIER_LOW_MAX` | No | Upper bound of the `paid:low` price band, combined USD/Mtok (default: 1.0) |
| `PAID_TIER_MODERATE_MAX` | No | Upper bound of the `paid:moderate` price band, combined USD/Mtok (default: 10.0) |
| `PAID_TIER_MODERATE_MODELS` | No | Comma-separated curated model IDs for `paid:moderate`, best-first |
| `PAID_TIER_PREMIUM_MODELS` | No | Comma-separated curated model IDs for `paid:premium`, best-first |
| `MODEL_COOLDOWN_SECONDS` | No | How long a rate-limited (429) model is skipped before being retried (default: 60) |
| `OPENROUTER_PROVIDER_SORT` | No | OpenRouter endpoint sort: `throughput`, `price`, or `latency` (default: `throughput`). Empty disables sorting |
| `OPENROUTER_ALLOW_FALLBACKS` | No | Let OpenRouter route around a failed/throttled provider to another serving the same model (default: true) |
| `OPENROUTER_IGNORE_PROVIDERS` | No | Comma-separated provider slugs to exclude, e.g. `novita,deepinfra` (default: none) |
| `REQUEST_TIMEOUT_SECONDS` | No | Timeout for provider list/model fetches (default: 30) |
| `COMPLETION_TIMEOUT_SECONDS` | No | Timeout for chat completion calls (default: 120). For a stream it bounds the wait for each token instead of the whole reply |
| `DB_HOST` | No | Database host (default: localhost) |
| `DB_PORT` | No | Database port (default: 5432) |
| `DB_USER` | No | Database user (default: postgres) |
| `DB_PASSWORD` | No | Database password |
| `DB_NAME` | No | Database name (default: freeway) |
| `JWT_SECRET` | Yes | Secret key for JWT tokens (min 32 chars) |
| `JWT_EXPIRY_HOURS` | No | JWT token expiry (default: 24) |
| `HANGFIRE_USERNAME` | No | Hangfire dashboard username |
| `HANGFIRE_PASSWORD` | No | Hangfire dashboard password |
| `ALLOWED_ORIGINS` | No | CORS origins (default: *) |
| `SMTP_HOST` | No | SMTP server (default: `smtp.gmail.com`) |
| `SMTP_PORT` | No | SMTP port; 587 uses STARTTLS, 465 implicit TLS (default: 587) |
| `SMTP_USERNAME` | For email | SMTP user. For Gmail this is the full address |
| `SMTP_PASSWORD` | For email | Gmail **App Password**, not the account password |
| `SMTP_FROM` | No | From address (default: `SMTP_USERNAME`) |
| `SMTP_FROM_NAME` | No | From display name (default: `Freeway`) |
| `ADMIN_NOTIFICATION_EMAIL` | For email | Where reports and alerts are sent |
| `WEEKLY_REPORT_ENABLED` | No | Turn the weekly report on/off (default: true) |
| `WEEKLY_REPORT_CRON` | No | Cron in UTC (default: `0 3 * * 1`, Monday 03:00 UTC) |
| `DASHBOARD_URL` | No | The dashboard's address, e.g. `https://freewayapp.example.com`. The weekly report links to its Credits page to re-enter the Claude credit balance |
| `SPEND_ALERTS_ENABLED` | No | Turn alerts on/off (default: true) |
| `SPEND_ALERT_CRON` | No | Cron in UTC (default: hourly) |
| `ALERT_COOLDOWN_HOURS` | No | How long one alert stays quiet after firing (default: 12) |
| `ALERT_GLOBAL_DAILY_USD` | No | Gateway-wide 24h spend threshold (default: 5) |
| `ALERT_PROJECT_DAILY_USD` | No | Per-project 24h spend threshold (default: 2) |
| `ALERT_PROJECT_DAILY_REQUESTS` | No | Per-project 24h request threshold (default: 5000) |
| `ALERT_MODEL_DAILY_USD` | No | Single-model 24h spend threshold (default: 3) |
| `ALERT_MONTHLY_USD` | No | Month-to-date budget (default: 25) |
| `ALERT_OPENROUTER_CREDIT_USD` | No | Warn below this remaining credit (default: 2) |
| `ALERT_OPENROUTER_KEY_REMAINING_USD` | No | Warn below this remaining key limit (default: 1) |
| `ALERT_OPENROUTER_KEY_EXPIRY_DAYS` | No | Warn this many days before key expiry (default: 14) |
| `CREDENTIAL_ALERTS_ENABLED` | No | Alert when any provider rejects its API key (default: true) |
| `FREE_LANE_OPENROUTER_COUNT` | No | Zero-cost OpenRouter models the free lane may try (default: 3, 0 disables) |
| `FREE_LANE_DAILY_LIMIT` | No | Free requests each project may have answered per day, UTC (default: 300, 0 = no limit). Past it, free requests get a `429` |
| `FREE_LANE_PROJECT_LIMITS` | No | Per-project override by name or id, e.g. `atlas:100,quotely:50`. 0 keeps a project out of the free lane |
| `ANTHROPIC_API_KEY` | No | Claude API key from a workspace with a spend limit. Setting it turns the credit on for the paid lanes |
| `ANTHROPIC_CREDIT_ENABLED` | No | Turn the credit off without removing the key (default: true) |
| `ANTHROPIC_CREDIT_MONTHLY_USD` | No | The monthly grant (default: 100) |
| `ANTHROPIC_CREDIT_RENEWAL_DAY` | No | Day of the month the grant renews, the day of the Console's "Expires on" (default: 1) |
| `ANTHROPIC_CREDIT_STOP_AT` | No | Stop using the credit at this share of the grant (default: 0.97). Only until a real balance is entered |
| `ANTHROPIC_CREDIT_FLOOR_USD` | No | Once a real balance is entered on the Credits page, stop using the credit when this much is left (default: 15) |
| `ANTHROPIC_CREDIT_WARN_USD` | No | Email when this much of the entered balance is left (default: 30) |
| `ANTHROPIC_CREDIT_RENEWAL_ADDS_TO_BALANCE` | No | Add each monthly renewal to the entered balance (default: true; set false if unused credit expires) |
| `ANTHROPIC_CREDIT_PROJECT_CAPS` | No | Per-project credit share per cycle in USD, by name or id, e.g. `quotely:50,atlas:10`. Past it, that project skips the credit (default: none) |
| `ANTHROPIC_CREDIT_TIERS` | No | Lanes that use the credit (default: `premium,moderate,low`) |
| `ANTHROPIC_PREMIUM_MODEL` / `_MODERATE_MODEL` / `_LOW_MODEL` | No | Model per lane (default: `claude-opus-5-5`, `claude-sonnet-5-5`, `claude-haiku-5-5`) |
| `ANTHROPIC_PREMIUM_EFFORT` / `_MODERATE_EFFORT` / `_LOW_EFFORT` | No | Effort when the caller sends none (default: model default, `low`, `low`) |
| `ANTHROPIC_PROMPT_CACHE` | No | Prompt caching (default: true) |
| `ANTHROPIC_TIMEOUT_SECONDS` | No | Answer timeout; for a stream, between events (default: 120). Connecting is capped at 10s |
| `ANTHROPIC_THINKING_HEADROOM_TOKENS` | No | Added to the caller's `max_tokens` for Claude's thinking (default: 4096) |
| `ANTHROPIC_DEFAULT_MAX_TOKENS` | No | When the caller sends no `max_tokens` (default: 16000) |
| `ANTHROPIC_OUTAGE_FAILURES` / `ANTHROPIC_OUTAGE_PAUSE_MINUTES` | No | Failures in a row before skipping the API, and for how long (default: 3, 5) |
| `ANTHROPIC_KEY_LIFETIME_DAYS` | No | Expected key lifetime from first use, 0 for never (default: 30) |
| `ANTHROPIC_KEY_WARN_DAYS` | No | Email this many days before the key expires (default: 3) |
| `ANTHROPIC_KEY_REMINDERS_ENABLED` | No | Key expiry and rejection emails (default: true) |
| `ANTHROPIC_CREDIT_REFRESH_CRON` | No | How often the credit is recounted from the logs (default: every 5 minutes) |
| `LOCAL_CLAUDE_ENABLED` | No | Serve `paid:premium` and `paid:moderate` from a local Claude Code subscription (default: false) |
| `LOCAL_CLAUDE_SPILLOVER_TIMEOUT_SECONDS` | No | How long `paid:moderate` waits before using a paid model instead (default: 5). For a stream, the wait for the first token |
| `BRIDGE_HOURLY_TOKEN_BUDGET` | No | Tokens the bridge may spend per rolling hour. Set, not discovered: the CLI reports no limit (default: 500000) |
| `BRIDGE_SPILLOVER_SHARE` | No | Share of that budget `paid:moderate` may use; the rest is premium's reserve (default: 0.6) |
| `BRIDGE_SPILLOVER_MAX_PLAN_UTILIZATION` | No | Stop `paid:moderate` using the subscription once the plan's usage reaches this fraction, e.g. `0.7` (default: no limit) |
| `BRIDGE_MAX_PLAN_UTILIZATION` | No | Stop all lanes using the subscription once the plan's usage reaches this fraction, e.g. `0.9` (default: no limit) |
| `CLAUDE_HOME` | No | Home directory holding `.claude` and `.claude.json` to mount (default: `/home/ubuntu`) |
| `CLAUDE_UID` / `CLAUDE_GID` | No | uid/gid owning those files (default: 1000) |
| `LOCAL_CLAUDE_URL` | No | Bridge address (default: `http://claude-bridge:8787`) |
| `LOCAL_CLAUDE_TOKEN` | No | Only needed if the bridge is exposed outside the compose network |
| `LOCAL_CLAUDE_TIMEOUT_SECONDS` | No | Timeout for a bridge call (default: 150) |
| `LOCAL_CLAUDE_HEALTH_CRON` | No | How often to probe the bridge (default: hourly) |

## Quick Start

### Prerequisites

- .NET 10 SDK
- Node.js 22+ (for web panel)
- PostgreSQL database

### Local Development

#### 1. Backend API

```bash
# Clone and enter directory
cd freeway

# Configure environment
cp .env.example .env
# Edit .env and set required values:
#   - ADMIN_API_KEY
#   - OPENROUTER_API_KEY
#   - JWT_SECRET (minimum 32 characters)
#   - DB_* values

# Restore and build
dotnet restore
dotnet build

# Run migrations
dotnet ef database update -p src/Freeway.Infrastructure -s src/Freeway.Api

# Run the API
dotnet run --project src/Freeway.Api
```

The API will be available at `http://localhost:8080`.

#### 2. Web Control Panel

```bash
# Enter web directory
cd src/Freeway.Web

# Install dependencies
npm install

# Configure environment
cp .env.example .env.local
# Edit .env.local:
#   NEXT_PUBLIC_API_URL=http://localhost:8080

# Run development server
npm run dev
```

The web panel will be available at `http://localhost:3000`.

#### 3. First User Setup

Navigate to `http://localhost:3000` and register the first user. The first registered user will be created as an admin.

### Docker Deployment

```bash
# Build and start all services
docker compose up -d --build

# View logs
docker compose logs -f freeway
docker compose logs -f freeway-web

# Stop services
docker compose down
```

Services will be available at:
- API: `https://freeway.pranta.dev` (configure in compose.yml)
- Web Panel: `https://freewayapp.pranta.dev` (configure in compose.yml)

## Project Structure

```
freeway/
├── src/
│   ├── Freeway.Domain/
│   │   ├── Entities/              # Project, UsageLog, User, ChatMessage
│   │   ├── Common/                # BaseEntity
│   │   └── Interfaces/            # Service interfaces
│   ├── Freeway.Application/
│   │   ├── Common/                # Result pattern, ValidationBehavior
│   │   ├── DTOs/                  # Data transfer objects
│   │   └── Features/              # CQRS commands, queries, handlers
│   │       ├── Projects/
│   │       ├── Models/
│   │       ├── Analytics/
│   │       ├── Chat/
│   │       └── Health/
│   ├── Freeway.Infrastructure/
│   │   ├── Persistence/           # EF Core DbContext, Configurations
│   │   ├── Services/              # Provider clients, Auth, Caching
│   │   ├── Jobs/                  # Hangfire background jobs
│   │   └── DependencyInjection.cs
│   ├── Freeway.Api/
│   │   ├── Controllers/           # API controllers (including AuthController)
│   │   ├── Middleware/            # Auth, Exception handling
│   │   ├── Attributes/            # RequireAdmin, RequireProject
│   │   └── Program.cs             # Application startup
│   └── Freeway.Web/               # Next.js 16 Control Panel
│       ├── src/
│       │   ├── app/               # App Router pages
│       │   │   ├── (auth)/        # Login page
│       │   │   └── (dashboard)/   # Protected pages
│       │   ├── components/        # React components
│       │   │   ├── ui/            # Reusable UI components
│       │   │   └── layout/        # Sidebar, Header, Mobile Nav
│       │   └── lib/               # Utilities, API client, stores
│       ├── Dockerfile
│       └── package.json
├── Dockerfile                     # API container
├── compose.yml
├── Freeway.sln
└── .env.example
```

## Web Control Panel Features

The Next.js web panel provides:

### Overview
- A one-sentence summary of the window: requests, the share answered without a bill, what was paid and what was saved
- Key figures with trends and comparisons to the previous period: billed spend, requests, share answered free, savings, response time (median and 95th percentile), and the Claude credit as a ring
- Traffic map: every request flowing from the app that sent it, through the lane it asked for, to what answered it (Claude credit, Claude Code, free providers, or OpenRouter). Point at any app, lane, answerer or ribbon to light up its path with exact figures; switch between requests and tokens, or view it as a table
- Requests per day stacked by lane, with a per-day readout and requests, tokens, billed and credit views
- Who answered: each route's share of the window and whether it can take traffic now, including the Claude plan's five-hour and seven-day usage
- Project and model leaderboards with sparklines, the live request feed (new requests slide in; open one for its cost and how it was served), and alerts that need attention
- 7, 30 or 90 day windows; refreshes every 30 seconds

### Design system

The console is drawn like a highway at dusk: a deep plum-indigo sky with magenta,
cyan and amber light at its edges, glassy panels, a violet-to-pink-to-amber accent,
and the five lanes lit in their own colours. Text is set in Overpass, a
descendant of the US highway-sign alphabet. Hue means one thing only, which lane a
request took: free, low, moderate, premium and image, a categorical set validated for
colour-blind safety in both themes. Text never wears a lane colour; a dot, stripe or
bar beside it carries the identity. Who answered a request is told by name and icon,
never by colour. Motion is reserved for one entrance per page, for things that are
live, and for responses to what you do, and it is switched off for reduced motion.

> Lane classes are referenced through `src/lib/theme/lanes.ts` rather than written
> literally in markup, so `tailwind.config.ts` must scan all of `./src/**`. The page
> colour is named `page`, never `base`: a colour called `base` makes `text-base`
> paint text in the background colour.

### Models
- Browse all available models (free, paid, and image tabs)
- Paid tab has Low / Moderate / Premium sub-tabs, listed in fallback-chain order
- Curated models are badged so you can see which are tier-preferred
- Search models by name or ID
- View model details (context length, pricing, capabilities)
- Select active free/paid/image models, per tier for paid

### Projects
- Create, edit, and delete projects
- View and copy API keys
- Rotate API keys with confirmation
- Set rate limits and metadata
- View project status (active/inactive)

### Credits
- The Claude API credit for the current cycle: left, used, the 97% stop mark, burn rate and projection
- The order paid requests go in (credit, bridge, OpenRouter) and why the credit is paused, if it is
- The API key: first seen, expiry (editable), days left, and a test-email button
- Spend by project and by model, recent requests, and past cycles; the cycle's amount and dates are editable

### Project Details
- Detailed usage statistics
- Usage by model breakdown (pie chart)
- Request logs with pagination
- Filter logs by date range

### Settings
- User profile information
- Theme toggle (Light/Dark/System)
- API connection status
- Logout

## Usage Examples

### Create a Project and Make a Request

```bash
# Using curl

# 1. Create a project (with Admin API key)
curl -X POST http://localhost:8080/admin/projects \
  -H "X-Api-Key: your-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"name": "My App", "rate_limit_per_minute": 100}'

# Response includes api_key - save it!

# 2. Make a chat completion (with Project API key)
curl -X POST http://localhost:8080/chat/completions \
  -H "X-Api-Key: fw_your-project-key" \
  -H "Content-Type: application/json" \
  -d '{
    "model": "free",
    "messages": [{"role": "user", "content": "Hello!"}]
  }'

# 3. The same, streamed (-N stops curl buffering the events)
curl -N -X POST http://localhost:8080/v1/chat/completions \
  -H "Authorization: Bearer fw_your-project-key" \
  -H "Content-Type: application/json" \
  -d '{
    "model": "free",
    "stream": true,
    "messages": [{"role": "user", "content": "Hello!"}]
  }'
```

### Using JWT Authentication (Web Panel)

```bash
# 1. Login
curl -X POST http://localhost:8080/auth/login \
  -H "Content-Type: application/json" \
  -d '{"username": "admin", "password": "your-password"}'

# Response: {"token": "eyJ...", "user": {...}, "expiresAt": "..."}

# 2. Use token for admin endpoints
curl http://localhost:8080/admin/projects \
  -H "Authorization: Bearer eyJ..."
```

### Check Usage Analytics

```bash
curl "http://localhost:8080/admin/analytics/usage?project_id=YOUR_PROJECT_ID" \
  -H "X-Api-Key: your-admin-key"
```

---

## Using Freeway with AI Agents

Ready-to-use prompts for an AI assistant (ChatGPT, Claude, etc.) to wire an app up to
your Freeway instance, or to work with it directly.

**Before using these prompts, gather this information:**
- `YOUR_FREEWAY_URL` - Your Freeway API URL (e.g., `https://freeway.pranta.dev`)
- `YOUR_PROJECT_API_KEY` - A project's key (`fw_...`), shown once when the project is created or its key rotated
- `YOUR_ADMIN_API_KEY` - The gateway's `ADMIN_API_KEY`, only for the admin prompts

---

### Getting Started Prompt

```
I have a Freeway instance at [YOUR_FREEWAY_URL]. Freeway is an OpenAI-compatible AI
gateway: it routes chat completions across several providers with automatic
fallback, and tracks usage and cost per project.

Authentication:
- Admin endpoints: header X-Api-Key: [YOUR_ADMIN_API_KEY]
- Chat endpoints: a project key, as X-Api-Key: <key> or Authorization: Bearer <key>

Help me get started by:
1. Creating a project named "[YOUR_PROJECT_NAME]" via
   POST /admin/projects  body {"name": "...", "rate_limit_per_minute": 60}
   The response contains "api_key" - it is shown only once, so tell me to save it.
2. Sending a test chat completion with that key:
   POST /v1/chat/completions  body {"model": "free", "messages": [{"role": "user", "content": "Hello"}]}
3. Sending the same request with "stream": true and showing me the events.

Please give me curl commands for each step.
```

---

### Chat Integration Prompt

```
I want my app to call Freeway, an OpenAI-compatible AI gateway at [YOUR_FREEWAY_URL].
My project key is: [YOUR_PROJECT_API_KEY]  (keep it server-side, never in a browser or mobile app)

ENDPOINT
- POST [YOUR_FREEWAY_URL]/v1/chat/completions  (also served at /chat/completions)
- Headers: Authorization: Bearer <project key>   (or X-Api-Key: <project key>)
- Body is the OpenAI chat completions shape: model, messages, temperature,
  max_tokens (or max_completion_tokens), top_p, stop, stream, stream_options

MODEL VALUES (the gateway picks the actual model and falls back on failure)
- "free"          free providers only; never costs money; 503 if none can answer
- "paid:low"      cheapest paid models
- "paid:moderate" balanced cost and capability
- "paid:premium"  most capable models
  (all three are usually answered by Claude - Haiku, Sonnet, Opus - paid from the
  gateway's Claude plan credit; "model" in the reply says which model answered)
- "<model id>"    a specific model, e.g. "openai/gpt-4.1-mini", single attempt

FREEWAY EXTRAS (optional)
- "reasoning": {"effort": "low"}  cuts cost on reasoning models a lot
- "use_local_only": true          serve from the local Claude subscription or fail (503), never pay
- "no_paid_fallback": true        Claude credit, then the local Claude subscription, or fail (503);
                                  never reaches a billed model. For apps that must never cost money

CREDIT BUDGET
- GET [YOUR_FREEWAY_URL]/v1/budget with the same project key: cycle dates, credit left,
  this project's credit spend (cycle and today), its cap, and spendable_usd (what it can
  spend before the reset without starving other projects)

ERRORS
- JSON body {"detail": "...", "error": {"message": "...", "type": "...", "code": <status>}}
- 400 bad request, 401 bad key, 502 every upstream failed, 503 lane unavailable

My app is written in [LANGUAGE / FRAMEWORK]. Please write a small client for it with
a function that sends a list of messages and returns the reply text, with sensible
timeouts and error handling. If an official OpenAI SDK exists for my language, use
it with base_url = [YOUR_FREEWAY_URL]/v1 instead of raw HTTP.
```

---

### Streaming Integration Prompt

```
I want to stream replies token by token from Freeway, an OpenAI-compatible AI gateway
at [YOUR_FREEWAY_URL], into my app. My project key is: [YOUR_PROJECT_API_KEY]

REQUEST
POST [YOUR_FREEWAY_URL]/v1/chat/completions
Headers: Authorization: Bearer <project key>, Content-Type: application/json
Body: {"model": "[MODEL, e.g. free or paid:moderate]", "stream": true,
       "stream_options": {"include_usage": true}, "messages": [...]}

RESPONSE: server-sent events (text/event-stream), exactly OpenAI's format
- Each event is a line "data: <json>" followed by a blank line
- <json> is a chat.completion.chunk: append choices[0].delta.content when present
- The first chunk has delta {"role": "assistant", "content": ""}
- The last content chunk has choices[0].finish_reason ("stop", or "length" if max_tokens was hit)
- With include_usage, one more chunk follows with "choices": [] and "usage": {...}
- "data: [DONE]" ends a COMPLETE reply

ERRORS
- Before streaming starts: a normal JSON error response with a 4xx/5xx status
  (the gateway retries and falls back across providers before giving up)
- After streaming starts: a final event data: {"error": {"message": "..."}} and NO [DONE].
  Treat the reply as incomplete and show the error.

IMPLEMENTATION NOTES
- Don't let the HTTP client buffer the response (e.g. .NET HttpCompletionOption.ResponseHeadersRead,
  fetch() with response.body.getReader(), Python httpx/requests with stream=True)
- Don't put an overall timeout on the whole stream; long answers keep arriving
- Cancel the request when the user navigates away; the gateway stops the upstream call too
- Never call the gateway from a browser or mobile app with the project key; stream through
  my own backend and relay the text to the client (SSE or WebSocket)

My stack is [BACKEND LANGUAGE] with [FRONTEND / UI]. Please implement streaming end to end:
the backend call, relaying it to the UI, and rendering text as it arrives. If an official
OpenAI SDK exists for my backend language, use it with base_url = [YOUR_FREEWAY_URL]/v1.
```

---

### OpenAI SDK Migration Prompt

```
My app currently calls the OpenAI API with the official SDK. I want it to go through
Freeway, an OpenAI-compatible gateway at [YOUR_FREEWAY_URL], instead.

What changes:
- base_url / baseURL: [YOUR_FREEWAY_URL]/v1
- api_key / apiKey: my Freeway project key [YOUR_PROJECT_API_KEY] (read it from an env var)
- model: one of "free", "paid:low", "paid:moderate", "paid:premium", or a provider model id
  such as "openai/gpt-4.1-mini" (client.models.list() shows them all, lane names first)

What keeps working unchanged: chat.completions.create with and without stream=True,
stream_options.include_usage, the Node .stream() helper, models.list(), message content
given as an array of text parts, the "developer" role, max_completion_tokens, and the
SDK's error classes (BadRequestError, AuthenticationError, APIError mid-stream).

Not supported: n > 1 (400), image/audio/file content parts (400), and tools/function
calling, response_format and logprobs (ignored, not forwarded).

Please find every place my code constructs the OpenAI client or names a model, switch
it to Freeway, and flag any call that relies on something in the unsupported list.
```

---

### Admin & Analytics Prompt

```
I administer a Freeway AI gateway at [YOUR_FREEWAY_URL].
Admin key: [YOUR_ADMIN_API_KEY]  (send as header X-Api-Key)

PROJECTS
- GET    /admin/projects                    list projects
- POST   /admin/projects                    create {"name", "rate_limit_per_minute", "metadata"}; returns api_key once
- PATCH  /admin/projects/{id}               update
- DELETE /admin/projects/{id}               delete
- POST   /admin/projects/{id}/rotate-key    new key, old one stops working immediately

MODELS
- GET /models/paid/{low|moderate|premium}   a tier's fallback chain
- PUT /admin/model/paid/{tier}  {"model_id": "..."}   pin a tier's head model
- GET /v1/models                            everything callable

ANALYTICS
- GET /admin/analytics/summary
- GET /admin/analytics/usage?project_id={id}
- GET /admin/analytics/logs?project_id={id}
  Each log row has model_id, model_type, model_tier, input/output tokens, cost_usd,
  success, error_message, finish_reason, streamed, time_to_first_token_ms and
  response_time_ms.

LOCAL CLAUDE
- GET  /admin/local-claude          can premium use the local subscription right now, and why not
- POST /admin/local-claude/check    probe it now

I want to: [YOUR SPECIFIC REQUEST - e.g. "see which project spent the most this week and how much of it streamed"]

Please give me the exact curl commands.
```

---

### Complete Integration Prompt

```
I'm integrating with Freeway, an OpenAI-compatible AI gateway at [YOUR_FREEWAY_URL].

AUTHENTICATION
- Chat and model endpoints: project key, as Authorization: Bearer <key> or X-Api-Key: <key>
- Admin endpoints: admin key as X-Api-Key, or a JWT from POST /auth/login as Bearer

MY CREDENTIALS
- Project key: [YOUR_PROJECT_API_KEY]
- Admin key: [YOUR_ADMIN_API_KEY] (only if I need admin endpoints)

CHAT
- POST /v1/chat/completions (alias /chat/completions), OpenAI request and response shape
- model: "free" | "paid:low" | "paid:moderate" | "paid:premium" | "<provider model id>"
- Extras: reasoning {"effort": "low"|"medium"|"high"}, use_local_only true|false,
  no_paid_fallback true|false (paid lanes: Claude credit, then local Claude, else 503; never billed)
- n must be 1; content parts must be text

STREAMING
- "stream": true -> text/event-stream of chat.completion.chunk events, "data: [DONE]" at the end
- "stream_options": {"include_usage": true} -> final chunk with usage and empty choices
- Errors before the first token are normal JSON errors with a status code
- Errors after it arrive as data: {"error": {...}} with no [DONE]

MODELS
- GET /v1/models (OpenAI list format), GET /models/free, /models/paid/{tier}, /models/image

ERRORS
- {"detail": "...", "error": {"message", "type", "param", "code"}}
- 400 invalid request, 401 bad key, 502 all upstreams failed, 503 lane unavailable

OFFICIAL SDKS
- Python/Node OpenAI SDKs work with base_url [YOUR_FREEWAY_URL]/v1 and the project key as api_key

I need help with:
[YOUR SPECIFIC REQUEST]

Please provide working code or curl commands with my details filled in.
```

---

## Claude API credit (Max plan) for the paid lanes

Claude Max and Team plans come with monthly Claude API credit ($100 on Max 5x, $200 on
Max 20x). It expires at the end of each billing cycle, so Freeway spends it first. With
`ANTHROPIC_API_KEY` set, every paid lane tries, in order:

| Lane | 1. Claude API credit | 2. Claude Code bridge | 3. OpenRouter (billed) |
|------|----------------------|-----------------------|------------------------|
| `paid:premium` | `claude-opus-5-5` | premium priority | the premium chain |
| `paid:moderate` | `claude-sonnet-5-5` | spare capacity only | the moderate chain |
| `paid:low` (and bare `paid`) | `claude-haiku-5-5` | spare capacity only | the low chain |

OpenRouter is only reached when both of the others could not answer. A request naming a
specific model (`openai/gpt-5-mini`) still gets exactly that model, `free` and `image` are
unchanged, and `use_local_only` still means the bridge and nothing else. To use the credit
and the bridge but never OpenRouter, send `"no_paid_fallback": true` (below). The response
shape does not change; only `model` says which Claude model answered.

**Counting the credit.** Anthropic offers no way for an individual account to read its
balance (the usage and cost Admin API needs an organisation admin key), so Freeway counts
it itself: each response's token usage at list price, including cache reads and writes,
is stored as `usage_logs.credit_cost_usd`. Those rows keep `cost_usd = 0` and
`cost_source = "credit"`, so spend charts still show only money actually charged. A
cycle is a row in `credit_grants`, opened automatically each month on
`ANTHROPIC_CREDIT_RENEWAL_DAY` for `ANTHROPIC_CREDIT_MONTHLY_USD`, and editable on the
dashboard to match the Console's Billing page. The count is re-read from the logs every
five minutes.

**The real balance.** Unused credit can build up, so stopping at a share of one month's
grant can leave money unspent. Enter the balance from the provider's billing page on the
Credits page (or `PUT /admin/credits/balance` with `{"amount_usd": 206}`) and Freeway
switches rules: it counts down from that reading (adding each monthly renewal, unless
`ANTHROPIC_CREDIT_RENEWAL_ADDS_TO_BALANCE=false`) and keeps using the credit until
`ANTHROPIC_CREDIT_FLOOR_USD` is left (default $15). It emails at
`ANTHROPIC_CREDIT_WARN_USD` left (default $30) and again when it stops. Re-enter the
balance whenever you look, to correct drift; each reading re-arms both emails. Clear it
(`DELETE /admin/credits/balance`) to go back to the per-cycle rule. Raise the workspace's
monthly spend limit in the Console too, or the provider will stop it at that limit first.

**When it stops.** The credit is skipped, and the request goes on to the bridge, when:

- with a real balance entered, what is left of it reaches `ANTHROPIC_CREDIT_FLOOR_USD`;
  without one, the count reaches `ANTHROPIC_CREDIT_STOP_AT` of the grant (default 97%);
- Anthropic says the credit balance is too low (paused for an hour, then retried);
- the key is rejected (paused 15 minutes, and you are emailed);
- the API is down: three timeouts or 5xx errors in a row pause it for five minutes, so an
  outage costs a handful of requests ten seconds each rather than every request a timeout;
- it is rate limited or overloaded (paused a minute).

The same Anthropic call also counts a refusal or an unsuitable request (a conversation
ending in an assistant turn, which these models reject as prefill) as "try the next one".

**The key.** A workspace key cannot read its own expiry, so Freeway records when it first
sees each key (by SHA-256 fingerprint; the key itself is never stored) and expects it to
last `ANTHROPIC_KEY_LIFETIME_DAYS`. It emails `ANTHROPIC_KEY_WARN_DAYS` before that, on the
day, and straight away if Anthropic ever rejects the key. Rotating is just deploying the
new key: an unseen fingerprint starts a new clock. The expiry can be set exactly on the
Credits page.

**Request shape.** System and `developer` messages become Anthropic's `system` field.
Sampling parameters (`temperature`, `top_p`, penalties) are not sent, since current Claude
models reject them. `reasoning.effort` maps to Claude's effort (`minimal` is taken as
`low`); without it premium uses the model default and moderate and low use `low`. Because
Claude's own `max_tokens` covers its thinking too, Freeway asks for the caller's
`max_tokens` plus `ANTHROPIC_THINKING_HEADROOM_TOKENS` and cuts the answer to the caller's
limit, with `finish_reason: "length"`. Prompt caching is on by default.

**Setup.** In platform.claude.com make a workspace for Freeway, set its monthly spend limit
to the grant as a hard cap, create a key in it, and set `ANTHROPIC_API_KEY` in `.env`.
Leave the key empty and nothing changes.

```bash
GET  /admin/credits                     # The cycle: used, left, burn rate, projection, what spent it
POST /admin/credits/check               # Check the key (free call), lift a pause, recount
PUT  /admin/credits/grants/{id}         # {"amount_usd", "starts_at", "expires_at", "note"}
PUT  /admin/credits/key                 # {"expires_at": "..."} or null for a key that never expires
POST /admin/credits/key/test-reminder   # Email the expiry reminder now, to check mail works
```

---

## Local Claude Code for the premium lane

`paid:premium` can be served from a Claude Code subscription running on the host
instead of a paid model, through the small sidecar in
[`deploy/claude-bridge`](deploy/claude-bridge). Nothing is billed for those requests.

**It is an optimisation, never a dependency.** If the bridge is missing, throttled,
slow or returns anything unexpected, the request continues to the normal paid chain
and the reason is written to the log:

```
Premium request could not use local Claude (exit 1: usage limit reached); using a paid model instead
Premium request skipped local Claude (rate limited: ...); using a paid model instead
```

Two lanes are eligible, on deliberately different terms:

| | `paid:premium` | `paid:moderate` |
|---|---|---|
| queues when the bridge is busy | yes | **never** |
| deadline | 150s | 5s |
| share of the hourly budget | all of it | 60% |

Premium displaces frontier-model pricing, so a request served there avoids around
$0.025; moderate displaces models costing a fraction of a cent. Both consume the same
subscription quota, so premium is worth roughly 25x more per unit of the scarce
resource and is never made to wait behind the cheaper lane. Moderate rides along on
capacity that would otherwise sit idle and is refused the instant that is in
question, which keeps it from ever turning into latency.

`free`, `paid:low` and `image` are untouched.

Streaming requests use it too. The bridge runs Claude Code with
`--output-format stream-json`, which changes only how the answer is printed, not the
prompt, so the cached prefix and the cost per request are the same as for a single
reply. Text is relayed as Claude Code writes it; for `paid:moderate` the spillover
deadline covers the first token rather than the whole answer.

### Credit budget for a project: `GET /v1/budget`

A project can ask how much of the monthly Claude credit it may still spend, with its
own key (the same `X-Api-Key` or `Authorization: Bearer` it uses for chat). Also
served at `/budget`. Admin keys and logins get `401`: the answer is per project.

```json
{
  "cycle": { "starts_at": "2026-11-09T00:00:00Z", "resets_at": "2026-12-09T00:00:00Z", "days_left": 21.65 },
  "credit": {
    "state": "active",
    "grant_usd": 100.0,
    "used_usd": 5.405,
    "usable_usd": 97.0,
    "remaining_usable_usd": 91.595,
    "burn_per_day_usd": 0.6476,
    "projected_unused_usd": 80.5722
  },
  "project": {
    "id": "6a99c868-42f0-4bdc-87fd-7a0d8639302c",
    "name": "Quotely",
    "credit_used_usd": 1.2034,
    "credit_used_today_usd": 0.0412,
    "requests": 131,
    "share_of_credit": 0.2226,
    "cap_usd": 50.0
  },
  "spendable_usd": 72.31
}
```

- `usable_usd` is the grant times `ANTHROPIC_CREDIT_STOP_AT`: Freeway stops using the
  credit there. `remaining_usable_usd` is what is left of it. Once the owner has entered
  the real balance, `remaining_usable_usd` is instead what is left above the floor, and
  `balance_usd`, `floor_usd` and `balance_as_of` are filled in (null until then).
- `spendable_usd` = max(0, min(remaining_usable − reserve, cap − credit_used)), where
  the reserve is the other projects' spend per day so far × days left × 1.5, so one
  project spending its surplus cannot starve the rest before the reset. It is 0 when
  the credit is off, spent, or has no grant this cycle.
- `credit_used_today_usd` counts from 00:00 UTC, for a job that paces itself
  (for example, spendable ÷ days left per day).
- Figures are Freeway's own count at list price; the provider does not expose the
  balance to an individual account.

**Per-project caps.** `ANTHROPIC_CREDIT_PROJECT_CAPS=quotely:50` gives a project a share
of the credit per cycle, by project name (case-insensitive) or id; several are
comma-separated. Once a project's credit spend this cycle reaches its cap, its paid
requests skip the credit and carry on to the Claude Code bridge, then OpenRouter, or
fail with `503` under `no_paid_fallback`. The cap is checked before each request, so
the last request before it can take the spend slightly past it. Projects without a
cap are unaffected.

### Never billed: `no_paid_fallback`

A free project can ask for the paid lanes without risking a bill:

```bash
curl -X POST https://freeway.example.com/chat/completions   -H "Authorization: Bearer $FREEWAY_KEY"   -H "Content-Type: application/json"   -d '{"model":"paid:premium","messages":[{"role":"user","content":"Hi"}],"no_paid_fallback":true}'
```

The request tries the Claude API credit, then the Claude Code bridge (at premium priority
whatever the lane, since nothing comes after it), and if neither answers it fails with
`503` and both reasons, for example:

```json
{"detail": "no_paid_fallback: neither the Claude API credit nor local Claude could serve this request (Claude credit: Anthropic did not answer in time; local Claude: rate limited: ...).", "error": {"message": "...", "type": "...", "code": 503}}
```

It never reaches OpenRouter. `image` and specific model IDs return `400`, because only a
billed provider has them; `free` behaves as usual. It is per request and off by default,
so every caller that does not send it keeps its normal fallback to a paid model. Where
both are sent, `use_local_only` wins: it is the stricter of the two.

| | Claude credit | Claude Code bridge | OpenRouter (billed) |
|---|---|---|---|
| default | yes | yes | yes |
| `no_paid_fallback` | yes | yes | no, `503` instead |
| `use_local_only` | no | yes | no, `503` instead |

### Demanding it: `use_local_only`

Setting `use_local_only: true` inverts the contract. Everywhere else the subscription
is an optimisation and a paid model is the safety net; here there is no net, and the
request either runs on the subscription or returns `503`.

```bash
curl -X POST https://freeway.example.com/chat/completions   -H "Authorization: Bearer $FREEWAY_KEY"   -H "Content-Type: application/json"   -d '{"model":"paid:premium","messages":[{"role":"user","content":"Hi"}],"use_local_only":true}'
```

It runs at premium priority whatever lane is named -- an explicit caller has accepted
that it may fail, so refusing instantly the way spillover does would answer the wrong
question -- but it is still subject to the hourly budget. That budget exists to stop
the subscription being spent faster than it refills, and asking explicitly is not a
reason to overrun it.

Use it for work that is worth waiting for but not worth paying for: batch jobs,
backfills, anything where an error is a better outcome than a bill.

### What it actually costs

Claude Code carries its agent scaffolding into every invocation. Measured on a
trivial prompt:

| invocation | input tokens | latency |
|---|---|---|
| default | 26,935 | 3.1s |
| as the bridge invokes it | 9,428 | 1.9s |

So roughly **9.4k tokens of overhead per request** before your own prompt, and several
seconds of latency. It saves money and spends quota, several times faster than the
equivalent API call would. Fine at low volume; it will exhaust a subscription quickly
under real traffic.

> Using a Claude Code subscription as the backend for an API gateway is likely outside
> what that subscription permits. Anthropic sells API credits for serving applications.
> This is off by default for that reason.

### How it is logged

A request served this way records `cost_source = "subscription"`, `cost_usd = 0`,
`upstream_provider` set to the Claude model, and `avoided_cost_usd` holding what the
same work would have cost at list price. The weekly email reports the count and the
total avoided, and says why the route was idle when it was.

### Health

A probe runs hourly (`LOCAL_CLAUDE_HEALTH_CRON`), plus once on startup. Without that
startup run the verdict would sit at `unknown` after every deploy and the premium lane
would quietly use a paid model until the next o'clock. It records `available`,
`rate_limited` or `unavailable`.

Check where it stands at any time:

```bash
curl -s https://freeway.pranta.dev/admin/local-claude -H "X-Api-Key: $ADMIN_API_KEY"
```

The request path only ever reads that cached verdict,
so it never blocks on a probe. A real request failing downgrades the verdict
immediately, which is a better signal than the probe anyway.

### Plan usage

The same endpoint reports how much of the Claude plan itself is used — the five-hour
and seven-day windows, each with its reset time — read from what Claude Code reports
on every call:

```json
"plan": {
  "status": "allowed_warning",
  "utilization_percent": 95, "window": "seven_day",
  "windows": {
    "five_hour": {"utilization_percent": 45, "resets_at": "2026-10-14T07:00:00Z"},
    "seven_day": {"utilization_percent": 95, "resets_at": "2026-10-15T01:00:00Z"}
  },
  "max_utilization_percent": null, "spillover_max_utilization_percent": 70
}
```

That allowance is the one your own interactive Claude Code use draws on, so the bridge
can be told to stop before it is gone. `BRIDGE_SPILLOVER_MAX_PLAN_UTILIZATION` stops
`paid:moderate` using the subscription past a fraction of the plan, and
`BRIDGE_MAX_PLAN_UTILIZATION` stops everything, `use_local_only` included. Either way
the refusal is instant, does not mark the bridge unhealthy, and the request goes to a
paid model as it would on any other refusal — except `use_local_only`, which returns
`503` as always. Both are off unless set.

### Setup

The bridge is a compose service. Point it at your credentials and switch it on:

```bash
LOCAL_CLAUDE_ENABLED=true
CLAUDE_HOME=/home/ubuntu    # whose ~/.claude and ~/.claude.json to mount
CLAUDE_UID=1000             # id -u  — must own those files
CLAUDE_GID=1000             # id -g
```

Then `docker compose up -d --build`. No token and no URL: the bridge publishes no
ports and sits on a private network only the API can reach.

Both mounts are read-write because Claude Code refreshes its OAuth token and writes
session state; a read-only mount works until the token expires. `~/.claude.json` sits
beside the directory rather than inside it, hence two mounts. The host and the
container share that state, so interactive use on the same box writes to the same
files.

If you would rather keep credentials off a container entirely,
[`deploy/claude-bridge/README.md`](deploy/claude-bridge/README.md) covers running it
on the host with systemd and a shared token instead.

## Email Notifications

Freeway emails the admin address in two situations.

### Weekly usage report

Sent Monday 03:00 UTC by default, covering the previous Monday-Sunday week:

- Spend this week, last week and the change between them, month to date, and all time
- Requests, success rate, tokens in and out, average response time
- Per-project breakdown with requests, tokens and cost
- Per-lane breakdown (free / low / moderate / premium / image)
- Per-model breakdown with cost per request, so an expensive model is visible even
  when its total is small
- Most used model, the model that cost the most, the cheapest per request, and the
  project that spent the most
- Remaining OpenRouter credit, the key's own limit, and its expiry date

A week with no traffic still sends a short email. Silence would otherwise be
ambiguous: a quiet week and a broken job look identical from the inbox.

### Spend and credit alerts

Checked hourly. Each alert stays quiet for `ALERT_COOLDOWN_HOURS` after firing, so a
runaway key produces one email rather than one per check.

| Alert | Fires when |
|-------|------------|
| Gateway spend | 24h spend across all projects exceeds `ALERT_GLOBAL_DAILY_USD` |
| Project spend | One project's 24h spend exceeds `ALERT_PROJECT_DAILY_USD` |
| Project requests | One project's 24h request count exceeds `ALERT_PROJECT_DAILY_REQUESTS` |
| Model spend | One model's 24h spend exceeds `ALERT_MODEL_DAILY_USD` |
| Monthly budget | Month-to-date spend exceeds `ALERT_MONTHLY_USD` |
| Credit low | OpenRouter remaining credit falls below `ALERT_OPENROUTER_CREDIT_USD` |
| Key limit low | The key's remaining limit falls below `ALERT_OPENROUTER_KEY_REMAINING_USD` |
| Key expiring | The OpenRouter key expires within `ALERT_OPENROUTER_KEY_EXPIRY_DAYS` days |
| Credential rejected | Any provider refuses its configured API key |

Only OpenRouter publishes an expiry date. For every other provider, an expired key is
indistinguishable from one that was revoked, deleted or restricted to the wrong
origin — what the gateway can observe is that it stopped being accepted, which is the
thing worth an email either way. A transient outage is deliberately not reported, so a
provider having a bad afternoon does not look like a dead key.

The request-count alert exists because `rate_limit_per_minute` is stored but not
enforced. A leaked project key is most visible as a spend or request-rate spike, and
on free models the spend rules never fire, so the count rule is the one that catches it.

Alert state is held in memory, matching the other caches in this project. A restart can
repeat an alert once, which is the right way round: a duplicate warning is cheap, a
missed one is not.

### Gmail setup

Gmail rejects account passwords over SMTP. Enable 2-Step Verification, create an
**App Password** at <https://myaccount.google.com/apppasswords>, and use the 16
characters as `SMTP_PASSWORD`. Port 587 uses STARTTLS; 465 uses implicit TLS.

Verify the setup without waiting for Monday:

```bash
curl -X POST https://freeway.pranta.dev/admin/notifications/weekly-report/send   -H "X-Api-Key: your-admin-key"
```

## Hangfire Dashboard

Background job monitoring is available at `/hangfire` (requires basic auth with `HANGFIRE_USERNAME` and `HANGFIRE_PASSWORD`).

Recurring jobs:
- **refresh-models**: Hourly - re-reads OpenRouter's catalog and replaces a selected model that is gone
- **refresh-project-cache**: Daily at 1 AM UTC - reloads project cache from database
- **weekly-usage-report**: Monday 03:00 UTC - emails the previous week's usage
- **spend-alerts**: Hourly - checks spend thresholds and OpenRouter credit

## Deployment

The included `compose.yml` is configured for Traefik reverse proxy:

| Service | Domain | Port |
|---------|--------|------|
| API | `freeway.pranta.dev` | 8080 |
| Web Panel | `freewayapp.pranta.dev` | 3243 |

Features:
- TLS: Automatic via Let's Encrypt
- Network: External `proxy` network
- Health checks: `/health` (API), `/` (Web)
- Automatic restart on failure

To customize domains, edit the Traefik labels in `compose.yml`.

## How It Works

1. **On startup**:
   - Loads environment from `.env` file
   - Initializes PostgreSQL connection via EF Core
   - Loads project cache from database
   - Fetches models from all configured providers
   - Starts Hangfire background job server

2. **Model categorization**:
   - Free models: Have `:free` suffix or zero pricing
   - Paid models: Everything else (valid pricing, context >= 8000, excluding `/auto`,
     `router` and `:batch` variants), then split into low/moderate/premium tiers
   - Image models: Fetched from OpenRouter with `?output_modalities=image`

3. **Model selection**:
   - Free: Best = largest context length
   - Paid: Per tier, the first available curated model, else the cheapest in the tier's band
   - Image: Cheapest by `image_output`, the price to generate. Ranking on prompt +
     completion would be meaningless, since nearly every image model reports 0 for
     both. Auto-routers are excluded: OpenRouter reports variable pricing as `-1`,
     which would otherwise sort them to the front of a cheapest-first list

4. **Background jobs**:
   - Hangfire refreshes the OpenRouter catalog every hour
   - Updates model list from all providers
   - Refreshes project cache from database

5. **Request flow**:
   - Authentication validated (API key or JWT)
   - Model resolved (free/paid/image/specific)
   - Request proxied to appropriate provider, falling back on failure
   - For `"stream": true`, the same routing runs until a backend produces its first
     token; from then on the reply is relayed to the caller as server-sent events
   - Usage logged to database, with the cost the provider actually billed

## Cost Accounting

Every request records what it cost and **where that figure came from**, in
`usage_logs.cost_source`:

| `cost_source` | Meaning |
|---------------|---------|
| `provider` | The amount the upstream actually billed. Authoritative |
| `subscription` | Served by local Claude Code. Nothing billed; `avoided_cost_usd` holds the list price that was not paid |
| `free_tier` | Served by a provider's own free tier (Groq, Gemini). Genuinely zero |
| `estimated` | Tokens multiplied by a cached catalog price. Approximate |
| `backfilled` | Re-costed after the fact at catalog prices. Approximate |
| `legacy` | Written before cost accounting was fixed. Under-reported |
| `unknown` | Neither a price nor a billed amount was available |

OpenRouter requests carry `{"usage":{"include":true}}`, so the response returns
`usage.cost` — the real charge — along with the endpoint that served it
(recorded as `upstream_provider`). Streams get the same figure, on their final chunk.
A stream that ends before that chunk — usually the caller hanging up — has its tokens
estimated from the text and its cost marked `estimated`, rather than logged as zero.

This matters because of provider routing: with `OPENROUTER_PROVIDER_SORT=throughput`,
the endpoint serving a request may not charge the model's headline rate. A measured
request billed `$0.00000036` where the cached-price estimate gave `$0.00000025` — a
44% under-estimate on a single call.

### What the free lane tries

In order, stopping at the first success:

1. Direct free-tier providers (Groq, Gemini), in
   benchmark-ranked order
2. OpenRouter's own zero-cost models, selected model first then by rank, up to
   `FREE_LANE_OPENROUTER_COUNT`
3. `503` — never a paid model

A provider that answers `429` is skipped until its limit resets, using the time it gives
(Gemini, Groq and OpenRouter say). Without one the wait starts at
`MODEL_COOLDOWN_SECONDS` and doubles up to an hour. OpenRouter's daily allowance covers
all its free models, so using it up skips that whole step. Paid lanes are not affected.

Free OpenRouter models are told to think as little as they allow (off, or their lowest
effort, from OpenRouter's catalog), because thinking counts against `max_tokens` and
often used all of it. A finished reply with no text counts as a failure, so the next model
is tried, and a model that fails is rested for a while. A caller's own `reasoning.effort`
is respected.

The free quotas are shared by every project, so each project also has a daily limit of
its own (`FREE_LANE_DAILY_LIMIT`). Only answered requests count.

Step 2 exists because those models were being fetched, ranked and shown on the
dashboard while being unreachable: the orchestrator only considered providers flagged
`IsFreeProvider`, and OpenRouter is not one. The "selected free model" was decorative.
Each candidate is re-checked for having a zero price before it is called, so this rung
cannot produce a charge whatever the catalog says. It must also answer in text alone,
by OpenRouter's modality data: music models such as `google/lyria-4` list zero token
prices and a huge context, but bill per song and cannot hold a chat.

### Why `free` never falls back to paid

The free lane used to fall through to a paid OpenRouter model when every free
provider failed. The request succeeded, but it was logged as `free` with a cost of
zero, so real spend became invisible. On one gateway this hid 181 requests and
283,047 tokens on a paid model.

A lane called `free` must never produce a bill. Callers that want a paid model on
failure ask for one explicitly with `paid` or `paid:<tier>`.

`OpenAiProvider` is likewise **not** treated as a free provider — OpenAI bills per
token, so it must never sit in the free lane's rotation. Nor is `HuggingFaceProvider`:
free HuggingFace accounts no longer get any credit, and every call is billed.

## Tech Stack

### Backend
- **.NET 10** - Runtime
- **ASP.NET Core** - Web framework
- **Entity Framework Core** - ORM
- **PostgreSQL** - Database
- **MediatR** - CQRS pattern
- **FluentValidation** - Request validation
- **Hangfire** - Background jobs
- **Serilog** - Logging
- **BCrypt.Net** - Password & API key hashing
- **JWT** - Web authentication
- **Scalar** - API documentation (available at `/scalar/v1` in development)

### Frontend (Web Panel)
- **Next.js 16** - React framework with App Router
- **React 19** - UI library
- **Tailwind CSS** - Styling, driven by the semantic tokens in `globals.css`
- **IBM Plex Sans / Mono** - Typography, with tabular figures on compared numbers
- **TanStack Query** - Data fetching & caching
- **Zustand** - State management
- **Lucide React** - Icons
- **TypeScript** - Type safety

Charts are plain HTML and CSS rather than a charting library. The one chart in the
panel is a ranked bar list, which a `div` with a width does better than a dependency.

## License

MIT
