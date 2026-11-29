#!/usr/bin/env python3
"""News headline audit (29-11-26): is every story's headline connected to its own reports?

Started after an Overwatch window whose words and link told two different stories. Read-only: it
opens a copy of the World News store and never writes.

  Headlines:  for each recent story with 3+ reports, how many of its other reports share real words
              with its headline. A headline fitting under a third of its own reports is listed.
  Links:      (--links N) N reports from different sites: does the linked page's own title match the
              headline shown? Fetched one a second under an honest name, only where robots.txt allows.

Usage: scripts/audit-news-headlines.py PATH/TO/worldnews.db [--hours 48] [--links 30] [--show 15]
29-11-26 results on the day's data: 72 of 887 stories (8.1%) before the most-typical-headline rule,
29 of 799 (3.6%) after; links 26 of 26 matching (4 sites refuse automated readers).
"""
import argparse, html, random, re, sqlite3, time, urllib.error, urllib.parse, urllib.request, urllib.robotparser

UA = "Mozilla/5.0 (compatible; GwsBusinessSuite-Audit/1.0; +https://www.gwsapp.net)"
STOP = set("""the and for with from that this into over after about says said will what when where who why how are was
were has have had its their his her they than then but not you your our out new more amid could would should may can just
now via per off been being also live update updates latest news report reports video watch photos year years day days week
first last two three one""".split())


def words(text):
    return {w for w in re.findall(r"[^\W_]{3,}", (text or "").lower()) if w not in STOP}


def fits(a, b):
    a, b = words(a), words(b)
    shared = len(a & b)
    return bool(a and b and (shared >= 2 or shared / len(a | b) >= 0.25))


def headline_audit(db, hours, show):
    now = db.execute("SELECT MAX(seen_at) FROM articles").fetchone()[0]
    english = {aid: text for aid, text in db.execute(
        "SELECT article_id, english FROM article_translations WHERE english <> ''")}
    summary = {eid: text for eid, text in db.execute(
        "SELECT event_id, headline FROM summaries s WHERE NULLIF(headline, '') IS NOT NULL "
        "AND version = (SELECT MAX(version) FROM summaries WHERE event_id = s.event_id)")}
    flagged, checked = [], 0
    for eid, title, lang, eng_id in db.execute(
            "SELECT id, title, title_language, english_article_id FROM events WHERE last_seen > ? AND article_count >= 3",
            (now - hours * 3600,)).fetchall():
        headline = summary.get(eid) or english.get(eng_id) or title
        if len(words(headline)) < 2:
            continue
        reports = [english.get(aid) or (t if l == "English" else None)
                   for aid, t, l in db.execute("SELECT id, title, language FROM articles WHERE event_id = ?", (eid,))]
        reports = [r for r in reports if r and r != headline]
        if len(reports) < 2:
            continue
        checked += 1
        share = sum(fits(r, headline) for r in reports) / len(reports)
        if share < 1 / 3:
            flagged.append((share, len(reports), headline, reports[:4]))
    print(f"Headlines: {len(flagged)} of {checked} stories ({100 * len(flagged) / max(1, checked):.1f}%) "
          f"have a headline fitting under a third of their own reports")
    for share, n, headline, sample in sorted(flagged, key=lambda f: (f[0], -f[1]))[:show]:
        print(f"\n  [{share:.0%} of {n}] {headline[:110]}")
        for r in sample:
            print(f"      report: {r[:110]}")


def link_audit(db, count):
    now = db.execute("SELECT MAX(seen_at) FROM articles").fetchone()[0]
    picks, hosts = [], set()
    for title, url in db.execute("SELECT title, url FROM articles WHERE language = 'English' AND seen_at > ? "
                                 "AND url NOT LIKE '%news.google.com%' ORDER BY RANDOM() LIMIT 1000", (now - 86400,)):
        host = urllib.parse.urlparse(url).netloc
        if host not in hosts:
            hosts.add(host)
            picks.append((title, url))
        if len(picks) >= count:
            break
    robots, tally, odd = {}, {}, []
    for title, url in picks:
        base = "{0.scheme}://{0.netloc}".format(urllib.parse.urlparse(url))
        if base not in robots:
            rules = urllib.robotparser.RobotFileParser()
            try:
                rules.parse(urllib.request.urlopen(urllib.request.Request(base + "/robots.txt", headers={"User-Agent": UA}),
                                                   timeout=10).read().decode("utf-8", "replace").splitlines())
            except Exception:
                rules.parse([])
            robots[base] = rules
        if not robots[base].can_fetch(UA, url):
            tally["robots.txt says no"] = tally.get("robots.txt says no", 0) + 1
            continue
        try:
            body = urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": UA, "Accept": "text/html"}),
                                          timeout=15).read(400000).decode("utf-8", "replace")
            og = re.search(r'<meta[^>]+property=["\']og:title["\'][^>]+content=["\']([^"\']+)', body, re.I)
            plain = re.search(r"<title[^>]*>(.*?)</title>", body, re.I | re.S)
            page = html.unescape((og.group(1) if og else plain.group(1) if plain else "").strip())
            verdict = "match" if fits(title, page) else "MISMATCH"
            if verdict != "match":
                odd.append((title, page, url))
        except urllib.error.HTTPError as error:
            verdict = f"refused ({error.code})"
        except Exception:
            verdict = "unreachable"
        tally[verdict] = tally.get(verdict, 0) + 1
        time.sleep(1)
    print(f"\nLinks: {tally}")
    for title, page, url in odd:
        print(f"  SHOWN: {title[:100]}\n  PAGE:  {page[:100]}\n  URL:   {url[:120]}\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("db")
    parser.add_argument("--hours", type=int, default=48)
    parser.add_argument("--links", type=int, default=0)
    parser.add_argument("--show", type=int, default=15)
    args = parser.parse_args()
    random.seed(7)
    store = sqlite3.connect(f"file:{args.db}?mode=ro", uri=True)
    headline_audit(store, args.hours, args.show)
    if args.links:
        link_audit(store, args.links)
