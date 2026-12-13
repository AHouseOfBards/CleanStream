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
| GET | /cleanstream/client/config | user | What the web script should do for the caller: `action` (`apply`, `watch` or `off`) for the buffer, `ladder` (the same) for quality steps, `maxBufferSec`, `reportSec`. |
| POST | /cleanstream/client/report | user | A report from the caller's web player, recorded as a `player` event. 204; 400 `report_invalid` without a valid `playSessionId`. |
| GET | /cleanstream/web/cleanstream.js | anon | The web script the Campground injector adds to Jellyfin's page. |

`admin` means a Jellyfin administrator, or an API key from **Dashboard → API Keys**. `user` means any signed-in user,
and the route answers for that user only.

## Anonymous routes

| Route | Why |
|---|---|
| GET /cleanstream/info | A client checks the feature flags before anyone signs in. It returns nothing about users or settings. |
| GET /cleanstream/web/cleanstream.js | A script tag sends no token. The file is the same for everyone and holds no settings or user data; it asks `client/config` as the viewer before it does anything. |

## Changed Jellyfin routes

| Route | Change | Opt-out | Do-no-harm |
|---|---|---|---|
| `GET /web/index.html` | One `<script defer>` tag for `/CleanStream/web/cleanstream.js`, added by the Campground injector (one plugin rewrites the page for all of them). | `?campground=off:cleanstream` in the browser; Mode **Off** makes the script do nothing. | The script does nothing without the Campground runtime, webpack's chunk loader or a config answer, or if hls.js has already loaded. |
| Web player (hls.js, in the browser) | For managed users with **Bigger buffer in the browser** on and Mode **On**: `maxMaxBufferLength` goes up to 30 s from Jellyfin's 6 s at 25 Mbps and up. hls.js still holds the buffer to 60 MB, so a high bitrate gets fewer seconds, never more memory. Only players that use hls.js: Chrome, Edge, Firefox and the Android app's web player. LG and Samsung TV apps use the TV's own player (jellyfin-web `htmlMediaHelper.js`), and native apps never load the page. | The settings above; `?campground=off:cleanstream`. | Watch only changes nothing and reports what it would set. Every other user gets Jellyfin's player untouched. |

CleanStream also changes this Jellyfin service:

| Service | Change | Opt-out | Do-no-harm |
|---|---|---|---|
| `ITranscodeManager.StartFfMpeg` (every HLS and progressive stream, all apps) | For managed users with **Fast start** on and Mode **On**: FFmpeg's `-analyzeduration` drops from Jellyfin's 200 s to 5 s, FFmpeg's own default. Only for local files in a container with a stream header (MKV, MP4, MOV, WebM) whose video and audio Jellyfin's library scan already knows, and never when picture subtitles are burned in. Nothing else in the command changes. | **Fast start** off; Mode **Off** or **Watch only**; untick the user. | If FFmpeg stops before its first segment, Jellyfin's own command starts at once and that file keeps it until Jellyfin restarts. The managed-user check has 500 ms, then the stream starts as stock. Every other call goes straight to Jellyfin's manager. |
| `ITranscodeManager` jobs for quality steps | A step plays under its own play session id (the app's, plus `-cs` and its kbps). When one starts, the other steps of that play session stop, so a viewer has one FFmpeg as with stock Jellyfin. Stopping the app's play session stops its steps, and the app's playback reports keep the playing step alive. | As for the steps below. | Only play session ids ending in `-cs` and digits are touched; nothing else changes for anyone. |

And this route:

| Route | Change | Opt-out | Do-no-harm |
|---|---|---|---|
| `GET /videos/{id}/master.m3u8` | For managed users with **Step down when the connection can't keep up** on and Mode **On**, in Chrome, Edge, Firefox, the Android app's web player and the Android TV app: lower bitrates under the original (40, 25, 16, 10, 6.5, 4 and 2.5 Mbps, those under 80% of it), each a Jellyfin transcode at a set width and height. They copy the original's `CODECS` and `VIDEO-RANGE`, because hls.js only switches between variants that match (an HDR film also gets each step labelled SDR, for SDR screens). Jellyfin transcodes HDR to SDR, so an HDR film's steps are SDR. The original stays first and gets `SegmentLength=3` unless the app set one. The web script seeds hls.js's bandwidth estimate with the app's own bitrate, so playback starts on the original. | The setting; Mode **Off** or **Watch only**; untick the user. Safari, iPhone and iPad, LG and Samsung TV apps and Apple players always get Jellyfin's playlist. | Watch only records the steps it would add and sends Jellyfin's playlist. Any error, a status other than 200, or a playlist over 256 KB goes out as Jellyfin wrote it. |

CleanStream also watches these routes and changes nothing in them:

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
| `report_invalid` | 400 | A player report without a valid `playSessionId`. |

## Authentication

The `client/` routes take any signed-in user's token. The anonymous routes take none. Every other route needs an
administrator's token or an API key. Send it the way Jellyfin's own routes take it
(`Authorization: MediaBrowser Token="..."`).

## Rate limits

No route checks a secret or sends mail. `client/report` keeps one report per play session every 3 s and quietly drops
the rest (the script sends one every 10 s).

## Caching

`/cleanstream/web/cleanstream.js` may be cached for a day; its tag carries the plugin version, so an update loads the new
one. The dashboard reads `/cleanstream/status` and `/cleanstream/sessions` every 10 s while it's open.

## Stability

- Fields keep their type and meaning within API version 1. Ignore fields you don't know, and don't rely on their order.
- Before 1.0 a minor release may remove a deprecated route. 0.4 removed the `/betterplay/` routes from the probe releases.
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
| `delivery` | One video response: path, play session, segment, status, bytes, time to first byte, total time. A quality step's segment carries its base play session and `stepKbps`. |
| `image` | One artwork response, timed the same way. |
| `incident` | An incident, as `GET /cleanstream/incidents/{id}` returns it. |
| `stream` | CleanStream acting on a managed user's stream: `playSessionId`, `mediaSourceId`, `change`, `action` (`apply` or `watch`), or `skipped` with the reason it kept Jellyfin's way. `change` `probe` (start of an FFmpeg run) adds `probeSecFrom` and `probeSecTo`; `ladder` (a master playlist) adds `mainMbps`, `codec`, `segmentSec` and `rungsMbps`. The latest of each shows on its session as `stream` and `ladder`, with `stepKbps` for the step the last segment came from. |
| `player` | A web player report: `bufferAheadSec`, `bandwidthBps`, `levelBitrate`, `maxBufferSec`, `targetBufferSec`, `action`, `waiting`, `errors`, `fatalError`, `errorDetails` (hls.js error name to count, at most 10), `droppedFrames`, `hlsVersion`. The latest one shows as `player` on its session. |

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
