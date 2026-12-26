# ASP.NET Core endpoints

This page covers `Homeostat.AspNetCore`: the HTTP endpoints that show Homeostat's state to people and dashboards, the
control endpoints to pause, resume, answer approval requests and flip switches, the operator dashboard, and the Slack
and Teams approval endpoints. It also covers the Homeostat health check from `Homeostat.HealthChecks`.

```bash
dotnet add package Homeostat.AspNetCore
```

```csharp
var app = builder.Build();

app.MapHomeostatStatus("operations");     // GET  /homeostat/status, /coverage, /history
app.MapHomeostatControl("operations");    // POST /homeostat/pause, /resume, ...
```

`"operations"` is an [authorization policy](https://learn.microsoft.com/aspnet/core/security/authorization/policies)
of your application, for example "members of the on-call group". **Both methods require one**: called without a
policy, they throw an `ArgumentException` at startup. Only for local demos and tests, `allowAnonymous: true` maps
them without authorization. To build the policy inline instead of registering it by name, pass a lambda:

```csharp
app.MapHomeostatStatus(p => p.RequireRole("operations"));
app.MapHomeostatControl(p => p.RequireRole("operations"));
app.MapHomeostatDashboard(p => p.RequireRole("operations"));
```

All three take an optional route prefix (`"/homeostat"` by default) and return a `RouteGroupBuilder`, so the usual
endpoint conventions apply (rate limiting, OpenAPI tags, CORS). The first argument is the policy, not a route: pass
the prefix by name (`MapHomeostatControl("operations", prefix: "/ops")`). A policy that starts with `/` is refused at
startup with an `ArgumentException`, as it is for `MapHomeostatAlerts`. The JSON they return is the contract; the .NET types
behind it are internal.

## Status

`GET /homeostat/status` returns everything at once:

```json
{
  "application": "weather-api",
  "instance": "weather-api-7d9f8",
  "paused": false,
  "pauseReason": null,
  "dryRun": false,
  "budget": { "used": 2, "limit": 10, "remaining": 8, "windowSeconds": 3600 },
  "conditions": [
    {
      "name": "weather-feed-down",
      "status": "Active",
      "pendingSince": "2030-01-01T10:00:00+00:00",
      "activeSince": "2030-01-01T10:00:30+00:00",
      "clearingSince": null,
      "suppressedBy": null,
      "lastSignalAt": "2030-01-01T10:00:40+00:00",
      "lastSeverity": "Unhealthy",
      "lastMessage": "Weather feed is not responding."
    }
  ],
  "switches": [ "serve-cached-forecast" ],
  "pendingApprovals": [
    {
      "id": "5f0c3e0c2a8b4d0e9d7a1c2b3e4f5a6b",
      "conditionName": "weather-feed-down",
      "step": 1,
      "stepName": "SwitchToBackupProviderAction",
      "requestedAt": "2030-01-01T10:00:52+00:00",
      "expiresAt": "2030-01-01T10:15:52+00:00",
      "triggeringSignal": { "source": "weather-feed", "severity": "Unhealthy", "timestamp": "2030-01-01T10:00:30+00:00", "value": null, "message": "Weather feed is not responding.", "tags": null }
    }
  ],
  "recentRuns": [
    {
      "condition": "weather-feed-down",
      "outcome": "Healed",
      "startedAt": "2030-01-01T09:12:00+00:00",
      "completedAt": "2030-01-01T09:12:09+00:00",
      "steps": [ { "name": "RenewFeedClientAction", "succeeded": true, "verification": "Healed", "error": null, "undoSucceeded": null } ],
      "instance": "weather-api-7d9f8"
    }
  ],
  "storeError": null
}
```

Enums are written as names (`"Unhealthy"`, `"Healed"`), never as numbers, and property names in camel case. A signal
value that is not a finite number (a detector may publish `double.NaN`) is written as the string `"NaN"`,
`"Infinity"` or `"-Infinity"` (the history records no value for it), so one such value never makes the endpoint fail. The
shape of this document, and of the history and coverage documents below, is part of the public contract: fields
are added in minor versions, never renamed or removed before a major version (see [Versioning](versioning.md)).

### Healing groups in the status

In an application with [healing groups](guardrails.md#healing-groups), the status also has a `groups` list (the groups
of `IHomeostatControl.GetGroups()`: those of the registered conditions, those configured with `ConfigureGroup`, and
those with a pause in the store, ordered by name), and `group` on each condition, run and pending approval of a group:

```json
{
  "groups": [
    {
      "name": "reports",
      "conditions": [ "reports-db-slow", "reports-export-stuck" ],
      "paused": true,
      "pauseReason": "paused until 2030-01-01T11:00:00.0000000+00:00 by alice",
      "pausedBy": "alice",
      "pausedUntil": "2030-01-01T11:00:00+00:00",
      "maxConcurrentHealings": 1,
      "maxActionsPerWindow": 3,
      "budget": { "used": 3, "limit": 3, "remaining": 0, "windowSeconds": 3600 }
    }
  ],
  "conditions": [ { "name": "reports-db-slow", "status": "Active", "group": "reports" } ]
}
```

`paused` is the group's own pause (by a person, or one of its maintenance windows); the global pause, which pauses every
group, is the status's own `paused`. `pausedBy` and `pausedUntil` are shown while the group's pause applies (a timed pause stays stored after its end until
the group is resumed: it is not shown then, even while a maintenance window of the group keeps `paused` true). The budget
of each group that has one is read from the store together with the global budget, each read bounded alike; when it
cannot be read, `budget` is left out (`maxActionsPerWindow` still shows the limit) and `storeError` says why. Fields that
are `null` are left out: an application without groups gets no `groups` field and no `group` on conditions, runs or
approvals, so its status is the same as before.

If the store cannot be read, the endpoint still answers: `storeError` says so, with the type of the error (for
example `TimeoutException`; the message itself, which can name servers, is only in the application log), and each of `budget`,
`recentRuns` and `pendingApprovals` that could not be read is `null` (budget) or empty (runs, approvals). Times are
those of the application's `TimeProvider`. Conditions are those of the instance that answers; `switches` lists the
application switches and the switches of that instance. Budget, runs and pending approvals come from the
[store](persistence-and-clusters.md), so with a shared store they cover every instance, and so do the pause and the
application switches. The endpoint is read-only but reveals condition names, error messages and approval ids, which is
why it needs a policy too.

## Coverage and history

`MapHomeostatStatus` also maps:

- `GET /homeostat/coverage` (`?last=04:00:00` or `?since=2026-11-02T08:00:00Z`, default the last 24 hours, at most
  365 days back): which conditions activated, which plans ran and which steps never ran. See
  [Learning and foresight](intelligence.md#coverage). An invalid `last` or `since` answers `400`; a run history that
  cannot be read answers `503`.
- `GET /homeostat/history` (optionally `?condition=feed-down`): the latest activations and clears, newest first, with
  the instance and the signal that caused them. With the file and Redis stores the history survives restarts and, with
  a shared store, covers every instance; with the default in-memory store it covers this process. When the store
  cannot be read, the endpoint answers with this instance's events.

```json
[ { "condition": "feed-down", "kind": "Activated", "at": "2026-11-02T09:14:05Z", "instance": "web-1",
    "source": "weather-feed", "severity": "Unhealthy", "value": null, "message": "timeout" } ]
```

## Control

| Endpoint | Effect | Response |
|---|---|---|
| `POST /homeostat/pause` | Kill switch on: no new step starts, on every instance that shares the store | `204` |
| `POST /homeostat/pause?for=00:30:00` | Paused for a duration (at most 30 days, `d.hh:mm:ss` format), then resumes by itself (for deployment scripts) | `204`, or `400` for an invalid duration |
| `POST /homeostat/resume` | Kill switch off | `204` |
| `POST /homeostat/groups/{group}/pause` | Pauses one [healing group](guardrails.md#healing-groups) only, on every instance that shares the store; the other groups go on | `204`, `400` for an invalid name, or `409` when 256 other groups are paused already |
| `POST /homeostat/groups/{group}/pause?for=00:30:00` | Pauses the group for a duration (same format and limit as the global pause), then it resumes by itself | `204`, or `400` for an invalid duration |
| `POST /homeostat/groups/{group}/resume` | Lets the group heal again (the global pause and the group's maintenance windows still apply) | `204`, or `400` for an invalid name |
| `POST /homeostat/approvals/{id}/approve` | Approves a pending step, on any instance | `204`, or `404` if the request does not exist (any more) |
| `POST /homeostat/approvals/{id}/reject` | Rejects it: the run stops and the plan is held | `204` or `404` |
| `POST /homeostat/conditions/{name}/release` | Lifts the hold of the condition's plan after a rejection ([details](healing-plans.md#releasing-a-hold)) | `204`, or `404` for an unknown condition or one without a plan |
| `POST /homeostat/switches/{name}/on` | Turns an application switch on, for every instance (`?scope=application` is the same) | `204` |
| `POST /homeostat/switches/{name}/on?scope=instance` | Turns the switch on for the instance that answers only | `204`, or `400` for any other `scope` value |
| `POST /homeostat/switches/{name}/off` | Turns a switch off, for the application and the instance that answers | `204` |

The switch endpoints answer `400` for a name that is longer than 200 characters or contains control characters; the
group endpoints do too, and for a blank group name; the release endpoint only for control characters. A name with a
slash (`feed/eu`) is sent escaped (`feed%2Feu`), as the dashboard and the CLI do; ASP.NET Core leaves `%2F` escaped in
route values, so the endpoints decode it (only it: the other escapes are already decoded).

Pause, group pauses, approvals and switches are kept in the [store](persistence-and-clusters.md#shared-control-state). When the
store cannot be reached, a change that lets Homeostat act (resume, resume a group, turn a switch on, answer an approval, release a
hold) answers `503` and is not made ("nothing was changed"). A change in the safe direction (pause, pause a group, turn a switch off)
applies at once on the instance that answers, answers `204`, and is written to the store as soon as the store takes it,
so an outage never keeps chaos, an isolated circuit or a paused consumer on. A request waits at most 15 seconds for
the store. A store that does not answer in time (a timeout) also answers `503`, with a message that depends on the
change: a resume (of Homeostat or of a group) or a turn-on that times out is decided again in the safe direction
(Homeostat or the group pauses again, the switch is turned off), whatever the instance showed before (its view may be behind the store), so it was not made; an approval or the release of a hold may still be applied by the store after the
answer, so check `GET /status` before trying again. A change runs to its
end even when the client disconnects (the store call does not take the request's token); the endpoint then returns
without an answer. Changes reach the other instances within `ControlRefreshInterval`
(5 seconds by default).

The name of the authenticated user (`User.Identity.Name`) is recorded as the approver in logs, events and the audit
log, and with the pauses and the switches it turns on: who paused appears in `pauseReason` (of the status, or of the
group).

A group pause that the control refuses (`ControlState.MaxGroupPauses`, 256, other groups are paused already) answers
`409` with the reason; it is not a store failure. That holds also when the answering instance's view was behind the
store and the store refused the pause: nothing is applied, on that instance or elsewhere. The group endpoints accept any valid group
name, also one that no condition of the answering instance uses (decision G4: conditions can come from configuration,
or from another instance, later than the pause): check the name in `GET /status` before pausing.

> [!IMPORTANT]
> The policy decides who can pause Homeostat or approve a failover. Make it specific (an operations role or group),
> never "any authenticated user", especially in an application with end-user accounts. The application must also use
> authentication and authorization (`app.UseAuthorization()`).

Against cross-site request forgery, every control request must carry an `Authorization: Bearer` token or the
`X-Requested-With` header (any value), and requests that the browser marks as cross-site or same-site
(`Sec-Fetch-Site`) are refused with `403`. A page on another site cannot add those headers, so users signed in with
cookies, Windows authentication, Basic or client certificates are protected. The dashboard and the `homeostat` CLI
send the header; with curl, add `-H "X-Requested-With: curl"`. The [security guide](security.md) collects these rules
with the other hardening steps.

## Dashboard

```csharp
app.MapHomeostatStatus("operations");
app.MapHomeostatControl("operations");
app.MapHomeostatDashboard("operations");   // GET /homeostat/dashboard
```

The dashboard is a page for operators. It shows active conditions first, steps waiting for approval with **Approve**
and **Reject** buttons, a **Pause** button (until resumed, or for 15 minutes, 1 hour or 4 hours) and **Resume**,
switches (turn them off, or on by name), the action budget, the healing groups (when the application has some: each
group's state, budget and limits, with **Pause** and **Resume** buttons and a duration for the pause), the recent runs
with their steps (and the group of each condition, run and approval), the condition history
and the coverage of the last 24 hours (steps that always failed or never ran). It refreshes every 5 seconds (history
and coverage every 30 seconds; nothing while the tab is hidden) and follows the system light or dark theme.

- It reads `{prefix}/status` and calls the control endpoints: map all three with the same prefix and policy. Without
  `MapHomeostatControl` it is read-only.
- It is self-contained (no CDN, fonts or images) and served with a strict Content-Security-Policy
  (`default-src 'none'`, scripts and styles only from the application, no framing). Condition names and messages can
  come from external alerts, so every value is rendered as text, never as HTML.
- Its requests carry `X-Requested-With`, which the control endpoints require from callers without a bearer token.

## Slack approvals

With `AddSlackNotifications(o => o.ApprovalButtons = true)` (package `Homeostat.Http`, see
[Notifications](notifications.md#slack)), approval requests appear in Slack with **Approve** and **Reject** buttons.
Map the endpoint that receives the clicks, and set it as the interactivity request URL of the Slack app:

```csharp
app.MapHomeostatSlackInteractions(o =>
{
    o.SigningSecret = builder.Configuration["Slack:SigningSecret"];
    o.AllowedUserIds.Add("U024BE7LH");        // who may approve; or o.AllowAnyChannelMember = true
});                                           // POST /homeostat/slack/interactions
```

`SigningSecret` is required, and so is at least one entry in `AllowedUserIds` unless `AllowAnyChannelMember` is
`true`: without them, the call throws at startup.

| Check | Behavior |
|---|---|
| Slack signature (`X-Slack-Signature`, HMAC-SHA256 of the body with the signing secret) | Required, constant-time comparison; otherwise `401`. Bodies over 64 KB get `413` |
| Request age (`X-Slack-Request-Timestamp`) | At most 5 minutes (`MaxRequestAge`), against replays |
| User | Must be in `AllowedUserIds` unless `AllowAnyChannelMember`; others are told privately that they cannot approve |
| Decision | Recorded with the approver `slack:{user name} ({user id})`; the buttons in the message are replaced with the decision |

Slack expects an answer within 3 seconds, so the endpoint waits at most 2 seconds for the store and answers Slack at
once; the message is updated in the background, through the response URL of the click. When the store does not answer
in time, the user is told privately that the answer may still be recorded and to check the pending approvals before
answering again; when the store fails, that nothing was changed and to try again.

The endpoint authenticates Slack by its signature, so it is mapped without an authorization policy.

## Microsoft Teams approvals

Teams has no buttons that call an application without a registered bot, but it has outgoing webhooks. A team owner
creates one (team settings, *Apps*, *Create an outgoing webhook*) with a name, for example `Homeostat`, and the URL of
the endpoint below; Teams shows a security token. People then mention it in a channel of that team:

```text
@Homeostat pending            lists the steps waiting for approval
@Homeostat approve 4f1c...    approves one
@Homeostat reject 4f1c...     rejects one
```

```csharp
app.MapHomeostatTeamsCommands(o =>
{
    o.SecurityToken = builder.Configuration["Teams:OutgoingWebhookToken"];
    o.AllowedUserIds.Add("6f1c2a77-5b8e-4d55-9a8e-0c2f1e0b9d41");   // Microsoft Entra object IDs; or o.AllowAnyTeamMember = true
});                                                              // POST /homeostat/teams/messages
```

| Check | Behavior |
|---|---|
| Signature (`Authorization: HMAC ...`, HMAC-SHA256 of the body with the security token) | Required, constant-time comparison; otherwise `401`. Bodies over 64 KB get `413` |
| Message age (`timestamp` of the message) and id | Both required; at most 5 minutes old (`MaxRequestAge`); each message id is acted on once per instance (a request replayed to another instance within 5 minutes could be acted on again, but approving or rejecting twice has no further effect) |
| User | `approve` and `reject` need the sender's Entra object ID in `AllowedUserIds`, unless `AllowAnyTeamMember`; `pending` is open to the team |
| Decision | Recorded with the approver `teams:{name} ({object id})`; the reply appears in the thread |

The endpoint waits at most 4 seconds for the store. When the store fails, the reply says that nothing was changed
and asks to send the command again. When it does not answer in time, the command may still be carried out: the reply
asks to check with `pending` first, and the message stays marked as handled, so a replay of the same message cannot
apply it a second time.

With `AddTeamsNotifications(o => o.ApprovalCommand = "Homeostat")`, approval request cards say what to type. Outgoing
webhooks work in standard (public) channels of the team where they are created, not in private channels or chats, so
point the notification workflow at such a channel. The endpoint authenticates Teams by its signature, so it is mapped
without an authorization policy, and it must be reachable from Teams over HTTPS.

## Alerts

`MapHomeostatAlerts` receives Prometheus Alertmanager, Grafana and Azure Monitor notifications as signals: see
[Integrations](integrations.md#alerts-from-your-monitoring).

## Homeostat as a health check

The `Homeostat.HealthChecks` package adds a health check that describes Homeostat itself:

```csharp
builder.Services.AddHealthChecks()
    .AddCheck<WeatherFeedHealthCheck>("weather-feed")
    .AddHomeostatCheck();   // name "homeostat"
```

| State | Status | Description |
|---|---|---|
| Nothing to report | Healthy | `No active condition.` |
| Paused, a healing group paused, the budget or a group's budget exhausted, a step waiting for approval, or an active condition | Degraded (configurable) | The reasons, for example `paused by alice; action budget of group 'reports' exhausted; active: weather-feed-down` |
| Store unavailable | Degraded (always) | `The Homeostat store is unavailable.` (the store's error is in the application log only, never in the result: it can name servers) |

The result data contains `paused`, `dry_run`, `active_conditions`, `budget_remaining` and `pending_approvals`; in an
application with [healing groups](guardrails.md#healing-groups), also `paused_groups` (the groups paused themselves, by
a person or a maintenance window) and `exhausted_group_budgets` (the groups whose own budget is used up: their healing
stopped while the others go on). Like the global pause and budget, either one needs attention (the `failureStatus`).
The group budgets are read inside the same bounded read as the global budget and the approvals, shared by concurrent
probes; a group budget that cannot be read makes the store count as unavailable (Degraded), never as not exhausted.
Use `failureStatus: HealthStatus.Unhealthy` to make it stricter (`null`, the default, means Degraded), `tags` to
select it in a dedicated endpoint, and `timeout` to bound it like any other check. A store outage, and a check that
fails or exceeds its `timeout`, are always reported as Degraded, whatever `failureStatus`: the store is shared, so an
Unhealthy result would take every replica out of rotation at once for a problem of Homeostat, not of the application
(Degraded answers `200` by default). This check is never turned into a Homeostat signal, so it cannot trigger conditions about itself. It
answers within one second even when the store does not.

> [!WARNING]
> Keep this check out of liveness probes. "A condition is active" means the application is being healed, not that it
> must be restarted. Use it in readiness or monitoring endpoints.

See also: [Notifications and audit](notifications.md), [Persistence and clusters](persistence-and-clusters.md),
[Security](security.md).
