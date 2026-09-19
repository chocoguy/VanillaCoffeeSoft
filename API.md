# VanillaCoffeeSoft API Reference

Reference for writing consumer apps (and for AI agents writing them) against the
VanillaCoffeeSoft backend.

- **Base URL:** `https://vanillacoffeesoft.net`
- **Stack:** ASP.NET Core Web API, SQLite + Dapper
- **Format:** JSON in, JSON out (`Content-Type: application/json`)
- **Version probe:** `GET /api/version` → `"VCS Api Version: <version>"`

Three product areas share the host, each under its own controller prefix:

| Area | Prefix | Backs |
| --- | --- | --- |
| AniTrak | `/api/AniTrak` | Anime tracking (MAL + AniList sourced) |
| BlueTrains | `/api/BlueTrains` | Metra commuter rail schedules + realtime |
| WindyPoints | `/api/WindyPoints` | Credit card rewards reference data |

---

## Conventions

### Dates and times

Every `DateTime` in a response is serialized as **RFC 3339 UTC with an explicit `Z`**
(e.g. `2026-07-06T00:00:00Z`), regardless of how it is stored. Inbound dates accept any
ISO 8601 form and are normalized to UTC.

Two things that look like dates but are **not** instants:

- `ServiceDate` on BlueTrains live objects is a **string** service-day label
  (`"2026-09-07"`). A service day spans two calendar dates around midnight.
- `?date=` query parameters and `{day}` route segments name a **service day**; the clock
  portion is discarded before it can shift the day across a time zone.

### Authentication

There is no user auth. A handful of AniTrak routes that reach upstream providers or write
to the database require a shared secret passed as a **query string** parameter:

```
?password=<SyncPassword>
```

A wrong or missing password returns `401 Unauthorized` with no body. Every other route on
the API is open. Because the secret travels in the URL, keep it out of client-side code in
anything you ship publicly — proxy those routes through your own server.

### Rate limiting

A global fixed-window limiter allows **60 requests per minute per client IP**, queue
length zero. Over the limit returns `429 Too Many Requests` immediately. Upstream calls
(MAL, AniList) are separately paced server-side, so a burst of search/batch requests can
be slower rather than rejected.

### CORS

`AllowAnyOrigin`, `AllowAnyMethod`, `AllowAnyHeader`. Browser clients can call directly.

### Status codes

| Code | Meaning |
| --- | --- |
| `200` | Success. An empty JSON array is a valid success — see below. |
| `400` | Bad request (missing `q`, empty or oversized batch). |
| `401` | Missing/incorrect `password` on a protected route. |
| `404` | The addressed entity does not exist. |
| `429` | Rate limited. |
| `499` | Client cancelled the request (non-standard, used on cancellation). |
| `500` | Unhandled server error, RFC 7807 problem details. |
| `503` | Upstream realtime feed unavailable (positions routes only). |

**`404` vs empty array — this distinction is load-bearing on collection routes.**
`404` means the parent entity is unknown (no such line, station, or train). `200 []` means
the parent exists and currently has nothing: no trains running, no advisories posted,
nothing due. Clients should render these differently — "unknown line" is a bug in your
code, "nothing running" is Sunday at 3am.

---

## AniTrak — `/api/AniTrak`

### `GET /api/AniTrak/Anime/{aniId}`

Local record by **internal** `AnimeId` (not MAL id). No password.

- `200` → [`Anime`](#anime)
- `404` if not stored locally

### `GET /api/AniTrak/Anime/search` 🔒

Searches **local database first**, then **AniList**, then **MAL** as a last resort.
Writes nothing.

| Param | Type | Default | Notes |
| --- | --- | --- | --- |
| `password` | string | — | Required |
| `q` | string | null | Omitted/blank returns `[]` when local has nothing |
| `page` | int | 1 | |
| `pageSize` | int | 20 | |

- `200` → `Anime[]` (possibly empty)
- `500` if both AniList and MAL fail

Records returned from AniList/MAL fallback are **not persisted** and are sparser than
local records — treat `AnimeId` as unreliable on those.

### `GET /api/AniTrak/Anime/search/forceweb` 🔒

Same cascade, but the local database is skipped entirely. Use when you need fresh upstream
data rather than the cached record.

- `q` is **required**; blank → `400`
- Sets response header **`X-Resolved-Via`**: `AniList` or `MalSearch`
- `200` → `Anime[]`

### `POST /api/AniTrak/Anime/search/batch` 🔒

Resolve up to **100 titles** in one call. This is the route to use when importing a list —
it batches AniList queries via GraphQL aliasing (many titles per HTTP request) and syncs
confident matches into the local database.

`password` is a query parameter; the titles go in the body.

```http
POST /api/AniTrak/Anime/search/batch?password=...
Content-Type: application/json

{ "titles": ["Frieren", "Bocchi the Rock!", "not a real show"] }
```

Response — [`BatchAnimeSearchResponse`](#batchanimesearchresponse):

```json
{
  "results": [
    {
      "query": "Frieren",
      "anime": { "...": "Anime object" },
      "source": "Mal",
      "resolvedVia": "AniList",
      "confidence": "Exact",
      "stored": true
    }
  ],
  "localHits": 0,
  "malHits": 1,
  "unconfirmed": 0,
  "notFound": 1,
  "unavailable": 1,
  "aniListRequestsMade": 1,
  "malCallsMade": 1,
  "malBudgetExhausted": true
}
```

Rules worth coding against:

- `results` has **one entry per submitted title, in submitted order**. Duplicates each get
  an entry but cost one lookup.
- `source: "NotFound"` means the provider says it does not exist — do not retry.
  `source: "Unavailable"` means we never got to ask — **do retry those titles later.**
- `malBudgetExhausted: true` tells you some titles came back `Unavailable` for budget
  reasons. Re-send just those.
- `confidence` below `Strong` is returned but **not stored** (`stored: false`); decide
  yourself whether to trust it.
- `400` for an empty `titles` list or more than 100 entries.

### `GET /api/AniTrak/Anime/seasonal`

Current season (derived from UTC now), local first, falling back to MAL. No password.

- `200` → `Anime[]`

### `GET /api/AniTrak/Anime/{malId}/sync` 🔒

Fetches the **MAL id** and upserts it into the local database.

- `200` → the internal `AnimeId` as a bare integer
- `404` if MAL has no such id

Despite being a write, this is a `GET` — do not let a prefetcher or link-crawler touch it.

### `GET /api/AniTrak/Anime/{malId}/recommendations` 🔒

- `200` → `ParsedReccomendedAnime[]` — `{ malId, title, poster }`
  (note the spelling: `Reccomended`, two c's)
- `404` if MAL returns nothing

### `GET /api/AniTrak/Anime/{malId}/related` 🔒

- `200` → `ParsedRelatedAnime[]` — `{ malId, title, poster, relationType }`

### `GET /api/AniTrak/Anime/{malId}/pictures` 🔒

- `200` → `string[]` of image URLs

---

## BlueTrains — `/api/BlueTrains`

Metra commuter rail. **No route here requires a password.**

Schedule routes serve the static GTFS import. Live routes serve realtime feeds and are
designed for polling — a ~30s interval is the intended cadence.

### Schedule

#### `GET /api/BlueTrains/Train/{trainId:int}?date=yyyy-MM-dd`

Full run with every stop. `date` picks the service day the stop times are composed
against; it defaults to the train's next scheduled date, falling back to the most recent
day it ran.

- `200` → [`Train`](#train) — `404` if unknown

#### `GET /api/BlueTrains/Train/{lineId:int}/{day}`

Every train on a line for a service day (`day` as `yyyy-MM-dd`).

- `200` → `Train[]` — `404` if the **line** is unknown, `[]` if it ran nothing

#### `GET /api/BlueTrains/TrainStation/{trainStationId:int}`

- `200` → [`TrainStation`](#trainstation) — `404` if unknown

#### `GET /api/BlueTrains/TrainStation/Line/{lineId:int}`

- `200` → `TrainStation[]` in line order — `404` if the line is unknown

#### `GET /api/BlueTrains/Line/{lineId:int}`

- `200` → [`TrainLine`](#trainline) — `404` if unknown

#### `GET /api/BlueTrains/Line/All`

- `200` → `TrainLine[]`. Fetch once at launch and cache; line metadata (colors,
  timetable PDF links) changes rarely and every other payload embeds it.

### Advisories

Service alerts. `PostedLine == null` means **systemwide**.

| Route | Returns |
| --- | --- |
| `GET /Advisory/{advisoryId:int}` | One [`TrainAdvisory`](#trainadvisory), `404` if unknown |
| `GET /Advisory/All` | All currently active advisories |
| `GET /Advisory/Line/{lineId:int}` | Advisories for a line (`404` unknown line, `[]` none posted) |
| `GET /Advisory/System` | Systemwide advisories only |
| `GET /Advisory/TrainNumber/{trainNumber:int}` | Advisories mentioning a run number |

`Advisory/TrainNumber` is **best effort**: the feed carries no structured trip reference on
alerts, so matching is done by scanning advisory text for the run number (`train 145`,
`Train #2156`, `#1296`). Expect both misses and the occasional false positive; do not use
it as the only source of disruption info for a run.

### Live

Live routes are deliberately separate from the schedule routes. A full `Train` payload
carries a whole `TrainStation` per stop — an app polling every 30s should not re-download
station names and coordinates to learn twenty delay integers. **Fetch the schedule once,
poll the live route, and merge on `StopNumber`.**

#### `GET /api/BlueTrains/Train/{trainId:int}/Live?date=yyyy-MM-dd`

- `200` → [`LiveTrain`](#livetrain) — `404` if unknown

Defaults to whatever service day is currently running. **Stops the train has already
served are absent from `Stops`** — the feed drops them, and inventing rows would mean
publishing delays never observed. Merge against `Train/{id}` for the complete timetable.

#### `GET /api/BlueTrains/TrainStation/{stationId:int}/Live?limit=20`

Departure board: the schedule always, live values wherever the train is tracked.

- `limit` defaults to `20`, clamped to `1..100`
- `200` → [`LiveDeparture[]`](#livedeparture) — `404` unknown station, `[]` nothing due

#### `GET /api/BlueTrains/Line/{lineId:int}/Live`

- `200` → `LiveTrain[]` — `404` unknown line, `[]` nothing running

#### `GET /api/BlueTrains/Live/Positions`

Where every reporting train is **right now**. Unlike the other live routes, nothing here
is stored: the feed is fetched from Metra on demand and answered straight out, because a
position is worthless a minute later.

- `200` → [`LiveTrainPosition[]`](#livetrainposition)
- `503` when the Metra positions feed is unreachable — there is no stored state to fall
  back on, so this is said out loud rather than returned as an empty map. **Handle `503`
  distinctly from `200 []`.**

#### `GET /api/BlueTrains/Line/{lineId:int}/Positions`

Same, filtered to a line. `404` unknown line, `[]` nothing reporting, `503` feed down.

#### `GET /api/BlueTrains/Live/Status`

Poller health. Stored predictions have no natural expiry, so without this a dead poller is
indistinguishable from a healthy one serving a quiet feed. Check this before showing live
data as authoritative.

- `200` → [`LiveStatus`](#livestatus)

`IsStale` is two-sided: either our polling stopped, or the agency's feed froze. A quiet
overnight feed carries zero trips while its header timestamp keeps advancing — that is
**not** stale.

### Consuming live data correctly

- `IsTracked: false` on a departure means the feed says nothing about that train — it has
  already served the stop, or is not being tracked. **It does not mean "on time."**
- `PredictedTime` is never earlier than `ScheduledTime`: a commuter train does not leave an
  intermediate stop before its published time, and showing "3 min early" leaves riders on
  the platform. `DelaySeconds` keeps the raw signed measurement — ~14% of observations run
  negative — so use `DelaySeconds` for analytics and `PredictedTime` for display.
- `IsEstimated: true` means the value was carried forward from a neighbouring stop, not
  published for this stop. Consider dimming it in UI.
- `StopNumber` is dense `1..N` across `TrainStop`, `LiveTrainStop` and
  `LiveTrainPosition.NextStopNumber`, so it is the safe join key. The underlying GTFS
  sequence is non-contiguous — do not use it.
- `TrainNumber` is **text**, never an int: the feed carries `MX01`, `UNRAV01` and `BV..`
  alongside `702`.
- `LiveTrainPosition.NextStationId` is null at the end of a run and null when the
  trip-update feed is not tracking that train — the two realtime feeds do not always carry
  the same set of trains.
- `Bearing` and `SpeedMetersPerSecond` are optional and floating point; speed is m/s when
  Metra publishes it at all. Never narrow either to an int.

---

## WindyPoints — `/api/WindyPoints`

Credit card rewards reference data. No password on any route.

| Route | Returns |
| --- | --- |
| `GET /CreditCard/{cardId}` | [`CreditCard`](#creditcard), `404` if unknown |
| `GET /CreditCard/search?q=&page=1&pageSize=10` | `CreditCard[]`, always `200` |
| `GET /CreditCard/{cardId}/cashbackrates` | [`CashbackRate[]`](#cashbackrate) |
| `GET /CreditCard/{cardId}/pointrates` | [`PointRate[]`](#pointrate) |
| `GET /Issuers` | `Issuer[]` |
| `GET /Networks` | `Network[]` |
| `GET /Merchants` | `Merchant[]` |
| `GET /SpendCategories` | `SpendCategory[]` |

The rate routes return `200 []` for an unknown card rather than `404` — check the card
exists with `CreditCard/{cardId}` if you need to tell the two apart.

`PointRate.EffectiveCashback` is precomputed (`PointMultiplier × CentsPerPoint`) so
clients can compare point and cashback cards on one axis without duplicating the math.

`IconSF` fields hold **SF Symbols** names for Apple clients; `Icon` holds the
cross-platform equivalent.

---

## Schemas

JSON property names are camelCased by the default serializer (`animeId`, `trainNumber`,
`predictedTime`). The AniTrak `Parsed*` types are the exception — their C# properties are
already lowercase (`malId`, `title`, `poster`, `relationType`).

### AniTrak

#### `Anime`

| Field | Type | Notes |
| --- | --- | --- |
| `animeId` | int | Internal id, used by `Anime/{aniId}` |
| `malId` | int | MyAnimeList id, used by every `{malId}` route |
| `title` | string | |
| `titleShort` | string | |
| `titleRomanized` | string | |
| `titleKana` | string | |
| `year` | int | |
| `episodeCount` | int | |
| `airTime` | string | |
| `onAir` / `offAir` | DateTime | RFC 3339 UTC |
| `synopsis` | string | |
| `reception` | string | |
| `malScore` | double | |
| `malRank` | int | |
| `malWatching`, `malCompleted`, `malOnHold`, `malDropped`, `malPlanToWatch` | int | MAL list counts |
| `poster` | string | Image URL |
| `episodeLength` | int | |
| `lastSynced` / `lastModified` | DateTime | |
| `season` | `{ seasonId, name }` | |
| `airDay` | `{ airDayId, name }` | |
| `mediaType` | `{ mediaTypeId, name }` | |
| `originalSource` | `{ originalSourceId, name }` | |
| `nsfw` | `{ nsfwId, name }` | |
| `studios` | string[] | |
| `tags` | string[] | |

#### `BatchAnimeSearchRequest`

```json
{ "titles": ["string", "..."] }
```

#### `BatchAnimeSearchResponse`

| Field | Type | Notes |
| --- | --- | --- |
| `results` | `BatchAnimeSearchResult[]` | One per submitted title, in order |
| `localHits`, `malHits`, `unconfirmed`, `notFound`, `unavailable` | int | Tallies |
| `aniListRequestsMade` | int | HTTP requests to AniList (« title count) |
| `malCallsMade` | int | Search fallbacks + one detail fetch per stored record |
| `malBudgetExhausted` | bool | Some titles returned `Unavailable` — resend those |

`BatchAnimeSearchResult`:

| Field | Type | Notes |
| --- | --- | --- |
| `query` | string | The title exactly as submitted |
| `anime` | `Anime?` | Null when `source` is `NotFound` or `Unavailable` |
| `source` | enum | `Local` \| `Mal` \| `Unconfirmed` \| `NotFound` \| `Unavailable` |
| `resolvedVia` | enum | `None` \| `Local` \| `AniList` \| `MalSearch` |
| `confidence` | enum | `None` \| `Weak` \| `Strong` \| `Exact` |
| `stored` | bool | Written to the local DB on this request |

All three enums serialize **by name**, not as integers. `source` says where the data came
from; `resolvedVia` says which engine found the id — a `Mal`-sourced record may well have
been found via AniList.

#### `ParsedRelatedAnime` / `ParsedReccomendedAnime`

```json
{ "malId": 0, "title": "", "poster": "", "relationType": "" }
```

`relationType` is present only on related, not recommended.

### BlueTrains

#### `TrainLine`

`{ id, nameShort, nameLong, color, textColor, timetablePdf?, isElectrified, primaryMover }`

`color`/`textColor` are the agency's own hex values. `timetablePdf` is a URL or null
(e.g. `https://schedules.metrarail.com/pdf/MD-W.pdf`).

#### `TrainStation`

`{ id, name, identifier, latLong, isAccessible, isTerminus, fareZone }`

`latLong` is a **string**, not a pair of numbers. Parse before mapping.

#### `Train`

| Field | Type |
| --- | --- |
| `id`, `trainNumber`, `serviceClass` | int, string, int |
| `isOutbound`, `hasCenterBoarding`, `hasFlagStops`, `bikesAllowed`, `isSpecialService` | bool |
| `headSign` | string |
| `rollingStockLevel` | int |
| `line` | `TrainLine` |
| `stops` | `TrainStop[]` |

#### `TrainStop`

`{ id, station: TrainStation, stopNumber, departureTime, hasNotice, centerBoarding, southBoarding, bikesAllowed, isFlagStop, noPickup }`

#### `TrainAdvisory`

`{ id, postedLine: TrainLine?, header, description, posted }` — `postedLine: null` means
systemwide.

#### `LiveTrain`

| Field | Type | Notes |
| --- | --- | --- |
| `id` | int | Matches `Train.id` |
| `trainNumber` | string | |
| `serviceDate` | string | `"2026-09-07"` service-day label, not an instant |
| `line` | `TrainLine?` | |
| `headSign`, `vehicleId` | string | |
| `isCancelled` | bool | |
| `feedTimestamp` | DateTime | When the agency measured this |
| `isStale` | bool | |
| `stops` | `LiveTrainStop[]` | **Already-served stops are absent** |

#### `LiveTrainStop`

`{ stationId, stationName, stopNumber, scheduledTime, predictedTime?, delaySeconds?, isSkipped, isEstimated }`

#### `LiveDeparture`

`{ trainId, trainNumber, line?, headSign, scheduledTime, predictedTime?, delaySeconds?, isCancelled, isSkipped, isEstimated, isTracked }`

#### `LiveTrainPosition`

| Field | Type | Notes |
| --- | --- | --- |
| `trainId` | int | Pairs a map pin with `Train/{id}` and `Train/{id}/Live` |
| `trainNumber` | string | Text — `MX01`, `BV..`, `702` |
| `serviceDate` | string | Empty when the feed omits it |
| `line` | `TrainLine?` | |
| `headSign`, `vehicleId` | string | |
| `lat`, `lon` | double | |
| `bearing` | double? | |
| `speedMetersPerSecond` | double? | m/s, when published |
| `nextStationId` | int? | Null at end of run / when untracked |
| `nextStationName` | string? | |
| `nextStopNumber` | int? | Dense `1..N`, joins to `stopNumber` |
| `measuredAt` | DateTime | |
| `isStale` | bool | |

#### `LiveStatus`

```json
{
  "feeds": [
    {
      "feed": "TripUpdates",
      "lastSuccess": "2026-09-19T14:21:03Z",
      "feedTimestamp": "2026-09-19T14:20:58Z",
      "ageSeconds": 12,
      "entityCount": 84,
      "unresolvedCount": 2,
      "consecutiveFailures": 0,
      "isStale": false
    }
  ]
}
```

`ageSeconds` counts from the agency's own header timestamp — the honest measure of how old
the data is, as opposed to how recently we asked for it.

### WindyPoints

#### `CreditCard`

`{ creditCardId, name, picture?, colorHex?, colorRgb?, advantage?, isPointCard, hasAnnualFee, hasFTF, addendum?, added?, edited?, isActive, network: Network, issuer: Issuer }`

`hasFTF` = has a foreign transaction fee.

#### `CashbackRate`

`{ cashbackRateId, creditCardKey, cashbackMultiplier, icon?, iconSF?, added, edited, isActive, spendCategory: SpendCategory }`

#### `PointRate`

`{ pointRateId, creditCardKey, pointMultiplier, centsPerPoint, effectiveCashback, icon?, iconSF?, added, edited, isActive, spendCategory: SpendCategory }`

#### Lookups

- `Issuer` — `{ issuerId, name, picture? }`
- `Network` — `{ networkId, name, picture?, icon?, iconSF? }`
- `Merchant` — `{ merchantId, name, spendCategory: SpendCategory }`
- `SpendCategory` — `{ spendCategoryId, name, icon?, iconSF? }`

Rate rows can be inactive; filter on `isActive` unless you are showing history.

---

## Recipes

### Departure board for a station

```
GET /api/BlueTrains/TrainStation/{id}/Live?limit=10   // poll every 30s
GET /api/BlueTrains/Live/Status                       // poll every ~2min
```

Render `predictedTime` when `isTracked`, `scheduledTime` otherwise. Show a "delays
unavailable" banner when the matching feed reports `isStale`.

### Live map

```
GET /api/BlueTrains/Line/All                    // once, cache
GET /api/BlueTrains/Live/Positions              // poll every 30s
```

Colour pins from the cached line metadata. On `503`, keep the last positions on screen but
grey them out rather than clearing the map.

### Single train detail

```
GET /api/BlueTrains/Train/{id}          // once — full stop list, station names
GET /api/BlueTrains/Train/{id}/Live     // poll — merge onto the above by stopNumber
```

Stops missing from the live payload are already served; show them as passed, not as
missing data.

### Importing a watch list

```
POST /api/AniTrak/Anime/search/batch?password=...   // ≤100 titles per call
```

Collect every result whose `source` is `Unavailable`, wait, and resend just those. Store
`malId` for the matches; hold `Unconfirmed` results behind a "is this right?" confirmation
before treating them as canonical.
