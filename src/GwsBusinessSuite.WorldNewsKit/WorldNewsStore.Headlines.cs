using Microsoft.Data.Sqlite;

namespace GwsBusinessSuite.WorldNewsKit;

// A story's headline is its most typical report's (HeadlinePicker, 29-11-26 headline audit), chosen
// again whenever its reports change: after each grouping pass, a merge, a split or a move, and when a
// translation arrives. Candidates are the English reports' own titles and the others' current English
// translations; the chosen report becomes the story's title, and its English report (or none, for an
// English report without one, so the title itself shows). An AI summary's headline still comes first.
public sealed partial class WorldNewsStore
{
    // Every recent story with a few reports, once (the hourly re-check), so stories that stopped growing
    // before this rule get theirs too. Returns how many changed.
    public int RepickRecentHeadlines(DateTimeOffset since, int limit = 3000)
    {
        using var connection = Open();
        var ids = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM events WHERE last_seen >= $since AND article_count >= 3 ORDER BY last_seen DESC LIMIT $limit";
            command.Parameters.AddWithValue("$since", since.ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            while (reader.Read()) ids.Add(reader.GetString(0));
        }
        using var transaction = connection.BeginTransaction();
        var changed = RepickHeadlines(connection, transaction, ids);
        transaction.Commit();
        return changed;
    }

    internal static int RepickHeadlines(SqliteConnection connection, SqliteTransaction? transaction, IEnumerable<string> eventIds)
    {
        using var read = connection.CreateCommand();
        if (transaction is not null) read.Transaction = transaction;
        read.CommandText = $"""
            SELECT a.id, a.title, a.language,
                   CASE WHEN t.english <> '' AND (t.source_title IS NULL OR (t.source_title = a.title
                        AND COALESCE(t.source_snippet, '') = COALESCE(a.snippet, ''))) THEN t.english END
            FROM articles a LEFT JOIN article_translations t ON t.article_id = a.id
            WHERE a.event_id = $id
            ORDER BY a.seen_at DESC, a.id
            LIMIT {HeadlinePicker.MaxCandidates * 2}
            """;
        var readId = read.Parameters.Add(new SqliteParameter { ParameterName = "$id", Value = string.Empty });
        using var write = connection.CreateCommand();
        if (transaction is not null) write.Transaction = transaction;
        write.CommandText = """
            UPDATE events SET title = $title, title_language = $language, english_article_id = $english
            WHERE id = $id AND (title IS NOT $title OR english_article_id IS NOT $english)
            """;
        var writeId = write.Parameters.Add(new SqliteParameter { ParameterName = "$id", Value = string.Empty });
        var title = write.Parameters.Add(new SqliteParameter { ParameterName = "$title", Value = string.Empty });
        var language = write.Parameters.Add(new SqliteParameter { ParameterName = "$language", Value = string.Empty });
        var english = write.Parameters.Add(new SqliteParameter { ParameterName = "$english", Value = DBNull.Value });
        var changed = 0;
        foreach (var eventId in eventIds.Distinct(StringComparer.Ordinal))
        {
            readId.Value = eventId;
            var candidates = new List<(string Id, string Title, string Language, string? English, string Text)>();
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read() && candidates.Count < HeadlinePicker.MaxCandidates)
                {
                    var articleTitle = reader.GetString(1);
                    var articleLanguage = reader.GetString(2);
                    var translated = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var text = HeadlineTranslator.IsEnglish(articleLanguage) ? articleTitle : translated;
                    if (!string.IsNullOrWhiteSpace(text)) candidates.Add((reader.GetString(0), articleTitle, articleLanguage, translated, text));
                }
            }
            if (candidates.Count < 2) continue;
            var chosen = candidates[HeadlinePicker.MostTypical(candidates.Select(c => c.Text).ToList())];
            writeId.Value = eventId;
            title.Value = chosen.Title;
            language.Value = chosen.Language;
            english.Value = chosen.English is null ? DBNull.Value : chosen.Id;
            changed += write.ExecuteNonQuery();
        }
        return changed;
    }
}
