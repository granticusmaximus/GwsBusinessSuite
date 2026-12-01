namespace GwsBusinessSuite.WorldNewsKit;

public sealed record SharedWorldNewsPdf(string Token, string EventId, string Title, string FileName, DateTimeOffset CreatedAt);
public sealed record SharedWorldNewsPdfFile(string FileName, byte[] Pdf);

public sealed partial class WorldNewsStore
{
    public SharedWorldNewsPdf SaveSharedPdf(string eventId, string title, string fileName, byte[] pdf, DateTimeOffset createdAt)
    {
        var token = Guid.NewGuid().ToString("N");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO shared_world_news_pdfs (token, event_id, title, file_name, pdf, created_at)
            VALUES ($token, $event, $title, $file, $pdf, $at)
            """;
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$event", eventId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$file", fileName);
        command.Parameters.AddWithValue("$pdf", pdf);
        command.Parameters.AddWithValue("$at", createdAt.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        return new SharedWorldNewsPdf(token, eventId, title, fileName, createdAt);
    }

    public IReadOnlyList<SharedWorldNewsPdf> SharedPdfs()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT token, event_id, title, file_name, created_at FROM shared_world_news_pdfs ORDER BY created_at DESC, token";
        using var reader = command.ExecuteReader();
        var shares = new List<SharedWorldNewsPdf>();
        while (reader.Read())
            shares.Add(new SharedWorldNewsPdf(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4))));
        return shares;
    }

    public SharedWorldNewsPdfFile? SharedPdf(string token)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_name, pdf FROM shared_world_news_pdfs WHERE token = $token";
        command.Parameters.AddWithValue("$token", token);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new SharedWorldNewsPdfFile(reader.GetString(0), (byte[])reader["pdf"]) : null;
    }

    public bool RevokeSharedPdf(string token)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM shared_world_news_pdfs WHERE token = $token";
        command.Parameters.AddWithValue("$token", token);
        return command.ExecuteNonQuery() != 0;
    }
}
