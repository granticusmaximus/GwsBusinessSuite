# Civic Watch: every local event in Perry, Warner Robins, Kathleen and Macon (proposal, 28-11-26)

Grant (28-11-26): "I basically want to see any and all events that are happening within those
three cities", viewable by date range, a single date, or event type. Today the Civic tab shows
mostly government items.

## What exists today (checked in code and production logs, 28-11-26)
- `LocalEventsScraperService`, hourly, cached in memory only (1 h), 29 events in production:
  - Robins Region Chamber (Playwright): working.
  - Visit Macon (Playwright, Algolia list rendered client-side): working.
  - Perry city calendar (Playwright): **times out every hour** (45 s).
  - Eventbrite: **refused** (405); paused by RefusedHostPause. Its client also sends a desktop
    Chrome user agent "or Eventbrite serves a challenge page", which is against the refusal rule.
- Shown as the third panel of the Community desk, after county notices and meetings, so the page
  reads as government. Filters: town chips, distance, week / month / this weekend. No event type,
  no chosen date or range, nothing kept once an event's day passes.

## Sources checked live (honest UA `GwsBusinessSuite-CivicWatch/1.0`, robots.txt read)

Allowed and key-less:

| Source | Town | Route | Upcoming seen | Type info |
|---|---|---|---|---|
| City of Perry calendar | Perry | iCal: `perry-ga.gov/calendar-all-events/ical` (replaces the failing Playwright scrape) | 14 (177 in feed) | none (meetings mixed with parade, classes) |
| Perry special events | Perry | Squarespace JSON: `perrygaspecialevents.com/events-calendar?format=json` | 11 festivals, concerts | none |
| Mercer University | Macon | The Events Calendar REST: `events.mercer.edu/wp-json/tribe/events/v1/events` | 50+ | categories (Athletics, Public, Student...); drop Virtual/Zoom |
| Museum of Aviation | Warner Robins | server-rendered list: `museumofaviation.org/events/upcoming-events/` | 9 | categories (Special Event, Veterans, Field Trip...) |
| The Grand Opera House | Macon | server-rendered `thegrandmacon.com/all-events/` | several (Elf, Nutcracker...) | performing arts |
| Houston County Galleria | Centerville (next to WR) | server-rendered `houstoncountygalleria.com/events/` | to parse | - |
| Georgia National Fairgrounds | Perry | `gnfa.com/events` (ASP.NET; list markup still to locate) | ? | Livestock / General |
| Visit Macon, Robins Region Chamber | Macon, WR | existing Playwright scrapes | in the 29 | Visit Macon has category pages |

Not usable (respect the site):
- Middle Georgia Regional Library (Macon): its calendar host CalendarWiz disallows `/calendars/` in robots.txt.
- City of Warner Robins (wrga.gov): bot challenge to automated clients. Warner Robins CVB:
  visitwarnerrobins.com now redirects to landingbird.com (domain lapsed).
- Eventbrite: refuses the server (405). Remove the source and its spoofed user agent.
- Facebook / Instagram / Nextdoor (ToS, login), Ticketmaster (Grant's rule), AllEvents / Patch /
  Georgia Magazine (re-listings of others' events, scraping against their terms), Visit Perry (Wix,
  client-only, no data in the page).
- Kathleen has no calendar of its own (unincorporated); its events come from county-wide sources.

Still to check: Houston County Public Libraries (Revize calendar, data endpoint not found yet),
Houston County schools calendar (hcbe.net/calendar), NewTown Macon (Events Calendar API answers,
0 upcoming now), Macon Arts Alliance, Wesleyan College arts calendar, MGA (presence.io).

## Proposal
1. **Keep events** in a `LocalEvents` table (migration): one row per event (source + source id/URL),
   updated each hour, kept 90 days after it ends. Ranges and past dates work, a restart doesn't blank
   the panel, and a source's bad hour doesn't empty it.
2. **Sources as small classes** behind one interface (feed reader per format: iCal, Events Calendar
   REST, Squarespace JSON, HTML list), each with its town, an hourly pace, the honest user agent,
   RefusedHostPause and robots.txt respected. Add the seven allowed sources above; Perry moves to
   iCal; Eventbrite removed.
3. **Event type** on every event: Music, Arts & theatre, Sports, Family & kids, Festivals & fairs,
   Food & markets, Talks & classes, Holiday, Faith, Business & networking, Outdoors, Government
   meetings. From the source's own category first, then words in the title. Government meetings stay
   (Perry's feed has them) but are one type you can hide.
4. **An Events desk** in Civic Watch (its own desk, not the third panel of Community): date as
   Today / This weekend / a single date / a range (from-to), type chips, town chips (Perry, Warner
   Robins, Kathleen, Macon, and the nearby towns), search, and the source on each event with a link
   to its page. State in the address, like World News.
5. Tests per source parser (saved samples), type classification, the range filter; guides updated.

## Progress
- [x] Investigation (this file).
- [x] Approved and built 28/29-11-26 ("yes build", "Proceed").
  - LocalEvent entity + migration LocalEvents (Source+SourceKey unique; SourceKey = title|start, since
    Perry's iCal regenerates its UIDs every read); unix-seconds columns for SQLite range filters.
  - Application: LocalEventKinds (13 kinds; meetings from the title first, then source category,
    then title words), LocalEventQuery (range overlap, all-day exclusive end, meetings only on ask),
    LocalEventsBrowse (when/day/from/to/type/town/q in the address), LocalEventFeeds parsers: iCal
    (lenient for Perry's unfolded descriptions), The Events Calendar REST, Squarespace event list
    page (Google Calendar link times), Modern Events Calendar list (year inferred).
  - Infrastructure: LocalEventSources (8 sources; Macon Centreplex added, found in the automation
    starter), LocalEventFeedReader (robots.txt per site per day, honest UA, RefusedHostPause),
    LocalEventStore (upsert, drop unlisted future events of a source read fully, prune 90 days
    after end), LocalEventsService. LocalEventsScraperService: Perry's Playwright read (timing out
    hourly) replaced by its iCal feed; Eventbrite removed (405); Chamber/Visit Macon times now
    Eastern (were read as UTC).
  - Perry special events' robots.txt disallows ?format=json and ?format=ical: caught by the reader's
    robots check on the first live run; the page is read instead.
  - Web: Events desk (CivicEventsDesk) with when/kind/town/search; Community keeps "Coming up";
    four signal cards and tabs; ?desk= in the address (js/page-url.js).
  - Live read 29-11-26: 77 upcoming events in 60 days from all 8 sources (was 29 from 2).
  - Tests: LocalEventsTests (parsers from trimmed live samples, kinds, query, browse, store, sources).
- Not added (see "Not usable"): Galleria (2 events), Georgia National Fairgrounds (private AJAX).
