# CleanStream API

| | |
|---|---|
| Plugin id | `575fdaea-52dd-4363-a84b-69c5c52daded` |
| Base path | `/cleanstream/` |
| Jellyfin | 12.0 and newer |
| API version | 1 |

Routes ignore case. Paths are written in lowercase here.

## All routes

| Method | Path | Auth | Purpose |
|---|---|---|---|
| GET | /cleanstream/info | anon | API version and feature flags. |
| GET | /cleanstream/status | admin | Version, mode, what's recorded, which hooks have fired and when, server settings that matter. |
| GET | /cleanstream/events | admin | Recent probe events, oldest first. Query: `minutes` (30), `kind`, `limit` (500). |
| DELETE | /cleanstream/events | admin | Forgets the events held in memory. The log files are kept. |
| GET | /cleanstream/sessions | admin | One line per play session: health, buffer, why it transcodes, startup breakdown, whether its user is managed. Query: `minutes` (180). |
| GET | /cleanstream/incidents | admin | Incidents, newest first. Query: `hours` (168), `cause`, `drive`, `limit` (200). |
| GET | /cleanstream/incidents/{id} | admin | One incident. |
| GET | /cleanstream/drives | admin | One line per drive: sessions, time to first byte for copied video, incidents by cause, libraries. Query: `hours` (168). |
| GET | /cleanstream/setup-checks | admin | The setup check, worst first. |
| GET | /cleanstream/logs | admin | The probe log files, newest first. |
| GET | /cleanstream/logs/{name} | admin | Downloads one day's probe log (`yyyy-MM-dd.jsonl`). |
| GET | /betterplay/status | admin | Deprecated: use `GET /cleanstream/status`. |
| GET | /betterplay/probe | admin | Deprecated: use `GET /cleanstream/events`. |
| GET | /betterplay/sessions | admin | Deprecated: use `GET /cleanstream/sessions`. |
| POST | /betterplay/clear | admin | Deprecated: use `DELETE /cleanstream/events`. |
| GET | /betterplay/logs/{name} | admin | Deprecated: use `GET /cleanstream/logs/{name}`. |

`admin` means a Jellyfin administrator, or an API key from **Dashboard → API Keys**.

## Anonymous routes

| Route | Why |
|---|---|
| GET /cleanstream/info | A client checks the feature flags before anyone signs in. It returns nothing about users or settings. |

## Changed Jellyfin routes

None. CleanStream watches playback and changes nothing. These are the Jellyfin routes it watches:

| Route | What it records | Registered type |
|---|---|---|
| `POST`/`GET /Items/{id}/PlaybackInfo` | The request and Jellyfin's answer, and how long it took. The answer passes on untouched. | `PlaybackInfoProbe` (action filter) |
| `/videos/*`, `/Items/{id}/Download`, artwork | Bytes sent, time to first byte and total time. Every write passes straight through. | `DeliveryMeterStartupFilter` (middleware) |

## Errors

The body is plain text for the person reading it, and its wording may change. Branch on the `X-Campground-Error`
header, which doesn't change once released. Treat an unknown code by its status.

| Code | Status | When |
|---|---|---|
| `log_name_invalid` | 400 | The log file name isn't `yyyy-MM-dd.jsonl`. |
| `log_not_found` | 404 | There's no log file for that day. |
| `incident_not_found` | 404 | No incident has that id. It may have been removed with its user, or aged out. |

## Authentication

Every route except `/cleanstream/info` needs an administrator's token or an API key, sent the way Jellyfin's own routes
take it (`Authorization: MediaBrowser Token="..."`).

## Rate limits

None. No route checks a secret or sends mail.

## Caching

None yet. The dashboard reads `/cleanstream/status` and `/cleanstream/sessions` every 10 s while it's open.

## Stability

- Fields keep their type and meaning within API version 1. Ignore fields you don't know, and don't rely on their order.
- Before 1.0 a minor release may remove a deprecated route. The `/betterplay/` routes go in 0.4.
- `features` in `/cleanstream/info` is empty: no client needs anything from CleanStream before sign-in.

## Privacy

Probe events and incidents hold user names, titles, file paths and device ids. Addresses are stored as a keyed hash
that only matches on the same server, unless the admin turns on **Keep real addresses**. Tokens, keys, passwords and
e-mail addresses are removed before anything is stored. Deleting a Jellyfin user removes their events and incidents.

## Events

`GET /cleanstream/events` returns probe events. Each has `t` (UTC) and `kind`:

| Kind | From |
|---|---|
| `playbackinfo` | A PlaybackInfo request and Jellyfin's answer: each version's container, video, audio and subtitle tracks, and transcode reasons. |
| `start`, `progress`, `stop` | The app's playback reports: position, paused, play method, transcode details. |
| `delivery` | One video response: path, play session, segment, status, bytes, time to first byte, total time. |
| `image` | One artwork response, timed the same way. |
| `incident` | An incident, as `GET /cleanstream/incidents/{id}` returns it. |

## Incidents

An incident is something that went wrong in a play session, with its likely cause.

| Field | |
|---|---|
| `trigger` | `stall`, `failed-start`, `restart`, `error`, `slow-read` or `no-media-info`. |
| `cause` | `storage`, `transcoder`, `request-error`, `network`, `missing-media-info`, `app` or `unknown`. |
| `summary` | One plain sentence. |
| `at` | When it happened (UTC). |
| `drive`, `library`, `path` | Where the file is. |
| `requests`, `progress` | The session's last 30 video requests, and its reports from a minute before to 30 s after. |
| `serverLog`, `ffmpegLog` | Jellyfin's warnings and errors within 30 s, and the name of the encode's FFmpeg log. |
| `fingerprint`, `suspects`, `wouldTry` | Failed starts only: the stream's details, the ones this app has never played, and the smallest change that might fix it. CleanStream doesn't make the change. |

## For other plugins

CleanStream offers no Campground capability yet. It uses:

| Contract | From | When it's missing |
|---|---|---|
| `campground.household.v1` | Bonfire | Every user is their own main account, so a profile isn't managed through its main account. |
| `UserDataCleanup` | Campground.Shared | n/a: it's compiled in. |
