using Microsoft.Data.Sqlite;

namespace GwsBusinessSuite.WorldNewsKit;

public sealed record SavedDocument(
    string Id,
    string Url,
    string Title,
    string Source,
    string ContentType,
    string FullText,
    string? Synopsis,
    string? SynopsisModel,
    DateTimeOffset SavedAt,
    int CharCount,
    int PageCount);

public sealed record SavedDocumentSummary(
    string Id,
    string Url,
    string Title,
    string Source,
    string ContentType,
    string? Synopsis,
    string? SynopsisModel,
    DateTimeOffset SavedAt,
    int CharCount,
    int PageCount);

public sealed partial class WorldNewsStore
{
    private const string DocumentsSchema = """
        CREATE TABLE IF NOT EXISTS saved_documents (
            id TEXT PRIMARY KEY,
            url TEXT NOT NULL,
            title TEXT NOT NULL,
            source TEXT NOT NULL,
            content_type TEXT NOT NULL,
            full_text TEXT NOT NULL,
            synopsis TEXT,
            synopsis_model TEXT,
            saved_at INTEGER NOT NULL,
            char_count INTEGER NOT NULL,
            page_count INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_saved_documents_saved ON saved_documents (saved_at DESC);
        CREATE VIRTUAL TABLE IF NOT EXISTS saved_documents_fts USING fts5(title, full_text, synopsis, content='saved_documents', content_rowid='rowid',
            tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER IF NOT EXISTS saved_documents_fts_insert AFTER INSERT ON saved_documents BEGIN
            INSERT INTO saved_documents_fts(rowid, title, full_text, synopsis) VALUES (new.rowid, new.title, new.full_text, new.synopsis); END;
        CREATE TRIGGER IF NOT EXISTS saved_documents_fts_delete AFTER DELETE ON saved_documents BEGIN
            INSERT INTO saved_documents_fts(saved_documents_fts, rowid, title, full_text, synopsis) VALUES ('delete', old.rowid, old.title, old.full_text, old.synopsis); END;
        CREATE TRIGGER IF NOT EXISTS saved_documents_fts_update AFTER UPDATE OF title, full_text, synopsis ON saved_documents BEGIN
            INSERT INTO saved_documents_fts(saved_documents_fts, rowid, title, full_text, synopsis) VALUES ('delete', old.rowid, old.title, old.full_text, old.synopsis);
            INSERT INTO saved_documents_fts(rowid, title, full_text, synopsis) VALUES (new.rowid, new.title, new.full_text, new.synopsis); END;
        """;

    public void SaveDocument(SavedDocument doc)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO saved_documents (id, url, title, source, content_type, full_text, synopsis, synopsis_model, saved_at, char_count, page_count)
            VALUES ($id, $url, $title, $source, $contentType, $fullText, $synopsis, $synopsisModel, $savedAt, $charCount, $pageCount)
            """;
        command.Parameters.AddWithValue("$id", doc.Id);
        command.Parameters.AddWithValue("$url", doc.Url);
        command.Parameters.AddWithValue("$title", doc.Title);
        command.Parameters.AddWithValue("$source", doc.Source);
        command.Parameters.AddWithValue("$contentType", doc.ContentType);
        command.Parameters.AddWithValue("$fullText", doc.FullText);
        command.Parameters.AddWithValue("$synopsis", (object?)doc.Synopsis ?? DBNull.Value);
        command.Parameters.AddWithValue("$synopsisModel", (object?)doc.SynopsisModel ?? DBNull.Value);
        command.Parameters.AddWithValue("$savedAt", doc.SavedAt.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$charCount", doc.CharCount);
        command.Parameters.AddWithValue("$pageCount", doc.PageCount);
        command.ExecuteNonQuery();
    }

    public void UpdateDocumentSynopsis(string id, string synopsis, string model)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE saved_documents SET synopsis = $synopsis, synopsis_model = $model WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$synopsis", synopsis);
        command.Parameters.AddWithValue("$model", model);
        command.ExecuteNonQuery();
    }

    public SavedDocument? GetSavedDocument(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, url, title, source, content_type, full_text, synopsis, synopsis_model, saved_at, char_count, page_count
            FROM saved_documents WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSavedDocument(reader) : null;
    }

    public SavedDocument? GetSavedDocumentByUrl(string url)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, url, title, source, content_type, full_text, synopsis, synopsis_model, saved_at, char_count, page_count
            FROM saved_documents WHERE url = $url LIMIT 1
            """;
        command.Parameters.AddWithValue("$url", url);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSavedDocument(reader) : null;
    }

    public IReadOnlyList<SavedDocumentSummary> ListSavedDocuments(string? query = null, int limit = 100)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var clamped = Math.Clamp(limit, 1, 500);
        if (string.IsNullOrWhiteSpace(query))
        {
            command.CommandText = """
                SELECT id, url, title, source, content_type, synopsis, synopsis_model, saved_at, char_count, page_count
                FROM saved_documents ORDER BY saved_at DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$limit", clamped);
        }
        else if (FullTextQuery.From(query) is { } fts)
        {
            command.CommandText = """
                SELECT id, url, title, source, content_type, synopsis, synopsis_model, saved_at, char_count, page_count
                FROM saved_documents
                WHERE rowid IN (SELECT rowid FROM saved_documents_fts WHERE saved_documents_fts MATCH $fts)
                ORDER BY saved_at DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$fts", fts);
            command.Parameters.AddWithValue("$limit", clamped);
        }
        else
        {
            command.CommandText = """
                SELECT id, url, title, source, content_type, synopsis, synopsis_model, saved_at, char_count, page_count
                FROM saved_documents
                WHERE instr(lower(title || ' ' || full_text || ' ' || COALESCE(synopsis, '')), lower($q)) > 0
                ORDER BY saved_at DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$q", query.Trim());
            command.Parameters.AddWithValue("$limit", clamped);
        }

        var list = new List<SavedDocumentSummary>();
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SavedDocumentSummary(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(7)),
                    reader.GetInt32(8),
                    reader.GetInt32(9)));
            }
        }
        catch (SqliteException) { }
        return list;
    }

    public IReadOnlySet<string> SavedDocumentUrls()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT url FROM saved_documents";
        using var reader = command.ExecuteReader();
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) urls.Add(reader.GetString(0));
        return urls;
    }

    public bool DeleteSavedDocument(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM saved_documents WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    private static SavedDocument ReadSavedDocument(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)),
        reader.GetInt32(9),
        reader.GetInt32(10));
}
