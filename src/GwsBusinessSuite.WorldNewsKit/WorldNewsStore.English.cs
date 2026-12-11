using Microsoft.Data.Sqlite;

namespace GwsBusinessSuite.WorldNewsKit;

public sealed partial class WorldNewsStore
{
    private static void EnsureEnglishSchema(SqliteConnection connection)
    {
        foreach (var (name, type) in new[]
        {
            ("source_title", "TEXT"), ("source_snippet", "TEXT"), ("description", "TEXT"),
            ("summary", "TEXT"), ("retry_after", "INTEGER NOT NULL DEFAULT 0")
        })
        {
            using var column = connection.CreateCommand();
            column.CommandText = "SELECT COUNT(*) FROM pragma_table_info('article_translations') WHERE name = $name";
            column.Parameters.AddWithValue("$name", name);
            if ((long)column.ExecuteScalar()! == 0)
                Execute(connection, $"ALTER TABLE article_translations ADD COLUMN {name} {type}");
        }
        using (var column = connection.CreateCommand())
        {
            column.CommandText = "SELECT COUNT(*) FROM pragma_table_info('articles') WHERE name = 'english_pending'";
            if ((long)column.ExecuteScalar()! == 0)
                Execute(connection, """
                    ALTER TABLE articles ADD COLUMN english_pending INTEGER NOT NULL DEFAULT 1;
                    UPDATE articles SET english_pending = 0 WHERE id IN (
                        SELECT t.article_id FROM article_translations t JOIN articles a ON a.id = t.article_id
                        WHERE t.summary IS NOT NULL AND t.english <> '' AND t.source_title = a.title
                          AND COALESCE(t.source_snippet, '') = COALESCE(a.snippet, ''));
                    """);
            column.CommandText = "SELECT COUNT(*) FROM pragma_table_info('events') WHERE name = 'english_article_id'";
            if ((long)column.ExecuteScalar()! == 0)
                Execute(connection, "ALTER TABLE events ADD COLUMN english_article_id TEXT");
        }
        Execute(connection, """
            CREATE TRIGGER IF NOT EXISTS article_english_changed AFTER UPDATE OF title, snippet ON articles
                WHEN old.title IS NOT new.title OR old.snippet IS NOT new.snippet
                BEGIN
                    UPDATE articles SET english_pending = 1 WHERE id = new.id;
                    UPDATE article_translations SET english = '' WHERE article_id = new.id AND source_title IS NULL;
                END;
            CREATE VIRTUAL TABLE IF NOT EXISTS article_english_fts USING fts5(
                english, description, summary, content='article_translations', content_rowid='rowid',
                tokenize='unicode61 remove_diacritics 2');
            CREATE TRIGGER IF NOT EXISTS article_english_insert AFTER INSERT ON article_translations BEGIN
                INSERT INTO article_english_fts(rowid, english, description, summary)
                    VALUES(new.rowid, new.english, new.description, new.summary); END;
            CREATE TRIGGER IF NOT EXISTS article_english_delete AFTER DELETE ON article_translations BEGIN
                INSERT INTO article_english_fts(article_english_fts, rowid, english, description, summary)
                    VALUES('delete', old.rowid, old.english, old.description, old.summary); END;
            CREATE TRIGGER IF NOT EXISTS article_english_update AFTER UPDATE OF english, description, summary ON article_translations BEGIN
                INSERT INTO article_english_fts(article_english_fts, rowid, english, description, summary)
                    VALUES('delete', old.rowid, old.english, old.description, old.summary);
                INSERT INTO article_english_fts(rowid, english, description, summary)
                    VALUES(new.rowid, new.english, new.description, new.summary); END;
            -- A story's first English report, until RepickHeadlines chooses its most typical one (29-11-26:
            -- it used to follow the newest, so one stray report became the story's headline).
            DROP TRIGGER IF EXISTS article_english_grouped;
            CREATE TRIGGER article_english_grouped AFTER UPDATE OF event_id ON articles
                WHEN new.event_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM article_translations t WHERE t.article_id = new.id AND t.english <> ''
                      AND (t.source_title IS NULL OR (t.source_title = new.title
                           AND COALESCE(t.source_snippet, '') = COALESCE(new.snippet, ''))))
                BEGIN
                    UPDATE events SET english_article_id = new.id WHERE id = new.event_id AND english_article_id IS NULL;
                END;
            """);
    }

    // Both indexes have their own external-content table; original article text stays untouched.
    private static bool EnsureEnglishFullText(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM store_flags WHERE name = 'english_fts_built' AND value = 1";
        if ((long)command.ExecuteScalar()! != 0) return false;
        Execute(connection, """
            INSERT INTO article_english_fts(article_english_fts) VALUES('rebuild');
            UPDATE articles SET english_pending = 0 WHERE id IN (
                SELECT t.article_id FROM article_translations t JOIN articles a ON a.id = t.article_id
                WHERE t.summary IS NOT NULL AND t.english <> '' AND t.source_title = a.title
                  AND COALESCE(t.source_snippet, '') = COALESCE(a.snippet, ''));
            UPDATE events SET english_article_id = (
                SELECT a.id FROM articles a JOIN article_translations t ON t.article_id = a.id
                WHERE a.event_id = events.id AND t.english <> ''
                ORDER BY a.seen_at DESC, a.id LIMIT 1)
            WHERE id IN (SELECT a.event_id FROM article_translations t JOIN articles a ON a.id = t.article_id WHERE t.english <> '');
            INSERT OR REPLACE INTO store_flags(name, value) VALUES('english_fts_built', 1);
            """);
        return true;
    }

    private const string CurrentEnglish = """
        t.source_title = a.title AND COALESCE(t.source_snippet, '') = COALESCE(a.snippet, '')
        """;

    public void EnsureEnglishQueueIndex()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_articles_english_pending'";
        if ((long)command.ExecuteScalar()! != 0) return;
        command.CommandTimeout = 0;
        command.CommandText = "CREATE INDEX IF NOT EXISTS ix_articles_english_pending ON articles(seen_at, id) WHERE english_pending = 1";
        command.ExecuteNonQuery();
    }

    private const string EnglishEventHeadline = """
        COALESCE(
            (SELECT headline FROM summaries WHERE event_id = e.id AND NULLIF(headline, '') IS NOT NULL ORDER BY version DESC LIMIT 1),
            (SELECT t.english FROM articles a JOIN article_translations t ON t.article_id = a.id
             WHERE a.id = e.english_article_id AND a.event_id = e.id
               AND (t.source_title IS NULL OR (t.source_title = a.title
                    AND COALESCE(t.source_snippet, '') = COALESCE(a.snippet, ''))) AND t.english <> ''),
            CASE WHEN lower(e.title_language) = 'english' THEN NULL ELSE 'English translation pending' END)
        """;

    public ReportTranslation? LatestEnglishReport(string eventId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT t.article_id, t.source_title, t.source_snippet, t.english, t.description, t.summary
            FROM article_translations t JOIN articles a ON a.id = t.article_id
            WHERE a.event_id = $event AND {CurrentEnglish} AND t.summary IS NOT NULL
            ORDER BY a.seen_at DESC, a.id LIMIT 1
            """;
        command.Parameters.AddWithValue("$event", eventId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadEnglishReport(reader) : null;
    }

    // How far back translation and summaries reach (05-12-26): 26,000 reports a day came in and the AI
    // droplet managed a few dozen, so a backlog of 550,000 never shrank. Older reports that were never
    // translated stay hidden rather than queue forever.
    public static readonly TimeSpan EnglishWindow = TimeSpan.FromHours(72);

    // Summaries (and full translations) for the biggest stories first, within the window, and only for
    // reports in a story with at least two reports (05-12-26): a summary of every stray report kept the AI
    // droplet busy all day, ahead of the story analysis people read. Stray reports show their headline.
    public bool StorySummariesOnly { get; set; } = true;

    public IReadOnlyList<WorldArticle> ReportsDueEnglish(DateTimeOffset now, int limit, bool oldestFirst = false) =>
        QueryArticles($"""
            WHERE english_pending = 1 AND seen_at >= $since
              {(StorySummariesOnly ? "AND event_id IN (SELECT id FROM events WHERE article_count >= 2 AND last_seen >= $since)" : "")}
              AND NOT EXISTS (SELECT 1 FROM article_translations t
                              WHERE t.article_id = articles.id AND t.retry_after > $now)
            ORDER BY COALESCE((SELECT e.article_count FROM events e WHERE e.id = articles.event_id), 1) DESC,
                     seen_at {(oldestFirst ? "ASC" : "DESC")}, id LIMIT $limit
            """, ("$now", now.ToUnixTimeSeconds()), ("$since", (now - EnglishWindow).ToUnixTimeSeconds()),
            ("$limit", Math.Clamp(limit, 1, HeadlineTranslator.ReportsPerCall)));

    // Reports in other languages with no English headline yet, within the window: the biggest
    // stories' first, newest first (05-12-26). Headlines only, 40 a call, so a story can be shown.
    // languages (10-12-26): only these (the machine translator's), or, with except, all but these (the
    // language model's share). eventIds: only these stories' reports (a story being opened).
    public IReadOnlyList<WorldArticle> HeadlinesDueEnglish(DateTimeOffset now, int limit,
        IReadOnlyCollection<string>? languages = null, bool except = false, IReadOnlyCollection<string>? eventIds = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var languageFilter = "";
        if (languages is { Count: > 0 })
        {
            var names = languages.Select((language, i) => (Name: $"$lang{i}", Value: language.Trim().ToLowerInvariant())).ToList();
            foreach (var (name, value) in names) command.Parameters.AddWithValue(name, value);
            languageFilter = $"AND lower(a.language) {(except ? "NOT IN" : "IN")} ({string.Join(',', names.Select(n => n.Name))})";
        }
        var eventFilter = "";
        if (eventIds is { Count: > 0 })
        {
            var names = eventIds.Select((id, i) => (Name: $"$event{i}", Value: id)).ToList();
            foreach (var (name, value) in names) command.Parameters.AddWithValue(name, value);
            eventFilter = $"AND a.event_id IN ({string.Join(',', names.Select(n => n.Name))})";
        }
        command.CommandText = $"""
            SELECT a.id FROM articles a
            LEFT JOIN events e ON e.id = a.event_id
            WHERE a.english_pending = 1 AND a.seen_at >= $since AND lower(a.language) <> 'english' {languageFilter} {eventFilter}
              AND NOT EXISTS (SELECT 1 FROM article_translations t
                              WHERE t.article_id = a.id AND (t.english <> '' OR t.retry_after > $now))
            ORDER BY CASE WHEN a.event_id IS NOT NULL AND NOT EXISTS (
                         SELECT 1 FROM articles a2 JOIN article_translations t2 ON t2.article_id = a2.id
                         WHERE a2.event_id = a.event_id AND a2.language = a.language AND t2.english <> ''
                     ) THEN 0 ELSE 1 END,
                     COALESCE(e.article_count, 1) DESC, a.seen_at DESC, a.id
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$since", (now - EnglishWindow).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var ids = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetString(0));
        if (ids.Count == 0) return [];
        var parameters = ids.Select((id, i) => ($"$id{i}", (object)id)).ToArray();
        var order = ids.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i, StringComparer.Ordinal);
        return QueryArticles($"WHERE id IN ({string.Join(',', parameters.Select(p => p.Item1))})", parameters)
            .OrderBy(article => order[article.Id]).ToList();
    }

    // English headlines (no description or summary yet). A report that already has a full English
    // report keeps it. The summary pass can still add one later.
    public int SaveEnglishHeadlines(IReadOnlyDictionary<string, string> headlines, IReadOnlyList<WorldArticle> batch, DateTimeOffset at)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var saved = 0;
        foreach (var article in batch)
        {
            if (!headlines.TryGetValue(article.Id, out var english) || string.IsNullOrWhiteSpace(english)) continue;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO article_translations(article_id, english, created_at, source_title, source_snippet, description, summary, retry_after)
                SELECT id, $english, $at, title, snippet, NULL, NULL, 0 FROM articles
                WHERE id = $id AND title = $sourceTitle
                ON CONFLICT(article_id) DO UPDATE SET
                    english = excluded.english, created_at = excluded.created_at, source_title = excluded.source_title,
                    source_snippet = excluded.source_snippet, retry_after = 0
                WHERE article_translations.summary IS NULL
                """;
            command.Parameters.AddWithValue("$id", article.Id);
            command.Parameters.AddWithValue("$sourceTitle", article.Title);
            command.Parameters.AddWithValue("$english", english.Trim());
            command.Parameters.AddWithValue("$at", at.ToUnixTimeSeconds());
            var written = command.ExecuteNonQuery();
            saved += written;
            if (written > 0) UpdateEnglishEvent(connection, transaction, article.Id);
        }
        transaction.Commit();
        return saved;
    }

    public void DeferEnglishReports(IEnumerable<string> articleIds, DateTimeOffset retryAt)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var id in articleIds.Distinct(StringComparer.Ordinal))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO article_translations(article_id, english, created_at, retry_after)
                SELECT id, '', 0, $retry FROM articles WHERE id = $id
                ON CONFLICT(article_id) DO UPDATE SET retry_after = excluded.retry_after
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$retry", retryAt.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public int SaveEnglishReports(IReadOnlyList<ReportTranslation> translations, DateTimeOffset at)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var saved = 0;
        foreach (var translation in translations)
        {
            if (string.IsNullOrWhiteSpace(translation.Headline) || string.IsNullOrWhiteSpace(translation.Summary) ||
                (!string.IsNullOrWhiteSpace(translation.SourceSnippet) && string.IsNullOrWhiteSpace(translation.Description)))
                throw new ArgumentException("An English report requires a headline, summary and any supplied feed description.", nameof(translations));
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO article_translations(article_id, english, created_at, source_title, source_snippet, description, summary, retry_after)
                SELECT id, $english, $at, title, snippet, $description, $summary, 0 FROM articles
                WHERE id = $id AND title = $sourceTitle AND COALESCE(snippet, '') = COALESCE($sourceSnippet, '')
                ON CONFLICT(article_id) DO UPDATE SET
                    english = excluded.english, created_at = excluded.created_at, source_title = excluded.source_title,
                    source_snippet = excluded.source_snippet, description = excluded.description,
                    summary = excluded.summary, retry_after = 0
                """;
            command.Parameters.AddWithValue("$id", translation.ArticleId);
            command.Parameters.AddWithValue("$sourceTitle", translation.SourceTitle);
            command.Parameters.AddWithValue("$sourceSnippet", (object?)translation.SourceSnippet ?? DBNull.Value);
            command.Parameters.AddWithValue("$english", translation.Headline);
            command.Parameters.AddWithValue("$description", (object?)translation.Description ?? DBNull.Value);
            command.Parameters.AddWithValue("$summary", translation.Summary);
            command.Parameters.AddWithValue("$at", at.ToUnixTimeSeconds());
            var written = command.ExecuteNonQuery();
            saved += written;
            if (written > 0) UpdateEnglishEvent(connection, transaction, translation.ArticleId);
        }
        transaction.Commit();
        return saved;
    }

    private static void UpdateEnglishEvent(SqliteConnection connection, SqliteTransaction transaction, string articleId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE articles SET english_pending = CASE WHEN EXISTS (
                SELECT 1 FROM article_translations t WHERE t.article_id = articles.id
                  AND t.summary IS NOT NULL AND t.english <> '' AND t.source_title = articles.title
                  AND COALESCE(t.source_snippet, '') = COALESCE(articles.snippet, '')) THEN 0 ELSE 1 END
            WHERE id = $id;
            UPDATE events SET english_article_id = $id
            WHERE id = (SELECT event_id FROM articles WHERE id = $id) AND english_article_id IS NULL
            """;
        command.Parameters.AddWithValue("$id", articleId);
        command.ExecuteNonQuery();
        // A new translation can change which report is most typical (29-11-26 headline audit).
        command.CommandText = "SELECT event_id FROM articles WHERE id = $id";
        if (command.ExecuteScalar() is string eventId) RepickHeadlines(connection, transaction, [eventId]);
    }

    private IReadOnlyList<WorldArticle> WithEnglish(IReadOnlyList<WorldArticle> articles)
    {
        if (articles.Count == 0) return articles;
        var translations = new Dictionary<string, ReportTranslation>(StringComparer.Ordinal);
        using var connection = Open();
        foreach (var batch in articles.Select(article => article.Id).Distinct(StringComparer.Ordinal).Chunk(500))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT t.article_id, COALESCE(t.source_title, a.title),
                    CASE WHEN t.source_title IS NULL THEN a.snippet ELSE t.source_snippet END,
                    t.english, t.description, t.summary
                FROM article_translations t JOIN articles a ON a.id = t.article_id
                WHERE (t.source_title IS NULL OR ({CurrentEnglish})) AND t.english <> ''
                  AND t.article_id IN ({string.Join(',', batch.Select((_, i) => $"$id{i}"))})
                """;
            for (var i = 0; i < batch.Length; i++) command.Parameters.AddWithValue($"$id{i}", batch[i]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                translations.Add(reader.GetString(0), ReadEnglishReport(reader));
        }

        return articles.Select(article => translations.TryGetValue(article.Id, out var translation) &&
            translation.SourceTitle == article.Title && (translation.SourceSnippet ?? "") == (article.Snippet ?? "")
            ? article with { English = translation } : article).ToList();
    }

    private static ReportTranslation ReadEnglishReport(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));

    private static string EnglishTextMatch(string articleAlias, string parameter, bool fullText) =>
        $"""
        {articleAlias}.id IN (SELECT t.article_id FROM article_translations t JOIN articles a ON a.id = t.article_id
                WHERE (t.source_title IS NULL OR ({CurrentEnglish})) AND
        """ + (fullText
            ? $" t.rowid IN (SELECT rowid FROM article_english_fts WHERE article_english_fts MATCH {parameter}))"
            : $" instr(lower(t.english || ' ' || COALESCE(t.description, '') || ' ' || COALESCE(t.summary, '')), lower({parameter})) > 0)");
}
