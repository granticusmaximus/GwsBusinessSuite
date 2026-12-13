using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Mail;
using GwsBusinessSuite.Domain.Entities;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed record MailFetched(MimeMessage Message, string? ThreadId, bool Unread, bool Starred);

// One provider's way of reaching a mailbox for MailService. Ids are the provider's own (Gmail's
// message id; for IMAP the folder, UIDVALIDITY and UID - see ImapMessageId).
public interface IMailboxBackend
{
    string Provider { get; }
    // Signs in before an account is saved (IMAP and SMTP); throws MailException. Returns a warning,
    // not an error, when reading works but this server can't reach the SMTP port at all (a host
    // blocking outgoing mail ports): the mailbox is still worth having, and sending starts working
    // with no reconnect once the port opens.
    Task<string?> VerifyAsync(MailAccount account, string password, CancellationToken cancellationToken);
    Task<MailPage> ListAsync(MailAccount account, string folder, string? search, string? pageToken, CancellationToken cancellationToken);
    Task<MailFetched> GetAsync(MailAccount account, string id, bool markRead, CancellationToken cancellationToken);
    Task SendAsync(MailAccount account, MimeMessage message, string? threadId, CancellationToken cancellationToken);
    Task SetReadAsync(MailAccount account, string id, bool read, CancellationToken cancellationToken);
    Task SetStarredAsync(MailAccount account, string id, bool starred, CancellationToken cancellationToken);
    Task ArchiveAsync(MailAccount account, string id, CancellationToken cancellationToken);
    Task TrashAsync(MailAccount account, string id, CancellationToken cancellationToken);
    // A MailActions action on many messages from one folder; returns how to undo it, if it can be.
    Task<MailUndo?> ApplyAsync(MailAccount account, IReadOnlyList<string> ids, string action, CancellationToken cancellationToken);
    Task UndoAsync(MailAccount account, MailUndo undo, CancellationToken cancellationToken);
    Task<int> UnreadCountAsync(MailAccount account, CancellationToken cancellationToken);
    // The provider's own folders and labels (MailFolders.LabelPrefix / FolderPrefix keys).
    Task<IReadOnlyList<MailFolderView>> ListFoldersAsync(MailAccount account, CancellationToken cancellationToken);
    // Folders (Mail phase 5, 21-11-26): IMAP folders, or Gmail labels through Google's API. Keys are
    // MailFolders.FolderPrefix / LabelPrefix keys, as ListFoldersAsync gives them.
    Task<MailFolderView> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken) =>
        throw new MailException("This mailbox can't make folders.");
    Task RenameFolderAsync(MailAccount account, string folderKey, string name, CancellationToken cancellationToken) =>
        throw new MailException("This mailbox can't rename folders.");
    Task DeleteFolderAsync(MailAccount account, string folderKey, CancellationToken cancellationToken) =>
        throw new MailException("This mailbox can't delete folders.");
    // Moves messages (all from one folder) into a folder; returns how to put them back, if it can.
    Task<MailUndo?> MoveToFolderAsync(MailAccount account, IReadOnlyList<string> ids, string folderKey, CancellationToken cancellationToken) =>
        throw new MailException("This mailbox can't move messages to folders.");

    // The newest inbox messages with the headers MailSorter reads (MailSortHeaders), newest first,
    // for GWS's inbox tabs (21-11-26).
    Task<IReadOnlyList<MailInboxItem>> InboxForSortingAsync(MailAccount account, int max, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MailInboxItem>>([]);
    // Puts the message in Drafts, replacing the draft replacesDraftId; returns the new draft's id.
    Task<string> SaveDraftAsync(MailAccount account, MimeMessage message, string? replacesDraftId, string? threadId, CancellationToken cancellationToken);
    Task DeleteDraftAsync(MailAccount account, string draftId, CancellationToken cancellationToken);
    async Task SendDraftAsync(MailAccount account, string draftId, CancellationToken cancellationToken)
    {
        var draft = await GetAsync(account, draftId, markRead: false, cancellationToken);
        await SendAsync(account, draft.Message, draft.ThreadId, cancellationToken);
        await DeleteDraftAsync(account, draftId, cancellationToken);
    }
}

// Gmail through Google's API with the person's own Google sign-in (MailAccount.TokenProtected).
// An expired token, or a 401, is renewed with the refresh token and the app's Google client
// (GoogleOAuth settings), saved back on the account, and the call tried once more.
public sealed class GmailMailboxBackend(
    ISecretProtector secretProtector,
    IHttpClientFactory httpClientFactory,
    Microsoft.Extensions.Options.IOptions<GoogleOAuthOptions> googleOptions) : IMailboxBackend
{
    public const string HttpClientName = "Mail";
    private const string Api = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const int PageSize = 25;

    public string Provider => MailProviders.Google;

    public Task<string?> VerifyAsync(MailAccount account, string password, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    public async Task<MailPage> ListAsync(MailAccount account, string folder, string? search, string? pageToken, CancellationToken cancellationToken)
    {
        var labels = folder.StartsWith(MailFolders.LabelPrefix, StringComparison.Ordinal) ? folder[MailFolders.LabelPrefix.Length..] : folder switch
        {
            MailFolders.Inbox => "INBOX",
            MailFolders.Starred => "STARRED",
            MailFolders.Sent => "SENT",
            MailFolders.Drafts => "DRAFT",
            MailFolders.Spam => "SPAM",
            MailFolders.Trash => "TRASH",
            _ => null
        };
        // Archive: what's left the inbox, apart from sent mail, drafts, spam and trash.
        var folderQuery = labels is null ? "-in:inbox -in:spam -in:trash -in:drafts -in:sent" : null;
        var query = string.Join(' ', new[] { folderQuery, search }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var path = new StringBuilder($"messages?maxResults={PageSize}");
        if (labels is not null) path.Append("&labelIds=").Append(labels);
        if (query.Length > 0) path.Append("&q=").Append(Uri.EscapeDataString(query));
        if (folder is MailFolders.Spam or MailFolders.Trash) path.Append("&includeSpamTrash=true");
        if (!string.IsNullOrEmpty(pageToken)) path.Append("&pageToken=").Append(Uri.EscapeDataString(pageToken));

        var list = await CallAsync(account, HttpMethod.Get, path.ToString(), null, cancellationToken);
        var ids = list?["messages"]?.AsArray().Select(item => item?["id"]?.GetValue<string>()).OfType<string>().ToList() ?? [];
        var next = list?["nextPageToken"]?.GetValue<string>();

        // One small request per message (Gmail's list gives only ids), a few at a time.
        using var gate = new SemaphoreSlim(8);
        var summaries = await Task.WhenAll(ids.Select(async id =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var item = await CallAsync(account, HttpMethod.Get,
                    $"messages/{id}?format=metadata&metadataHeaders=From&metadataHeaders=To&metadataHeaders=Subject&metadataHeaders=Date&metadataHeaders=Content-Type",
                    null, cancellationToken);
                return item is null ? null : Summary(item);
            }
            finally
            {
                gate.Release();
            }
        }));
        return new MailPage(summaries.OfType<MailMessageSummary>().ToList(), string.IsNullOrEmpty(next) ? null : next);
    }

    public async Task<MailFetched> GetAsync(MailAccount account, string id, bool markRead, CancellationToken cancellationToken)
    {
        var item = await CallAsync(account, HttpMethod.Get, $"messages/{Uri.EscapeDataString(id)}?format=raw", null, cancellationToken)
            ?? throw new MailException("That message is gone.");
        var raw = item["raw"]?.GetValue<string>() ?? throw new MailException("Gmail sent the message back empty.");
        using var stream = new MemoryStream(FromBase64Url(raw));
        var message = await MimeMessage.LoadAsync(stream, cancellationToken);
        var labels = Labels(item);
        var unread = labels.Contains("UNREAD");
        if (markRead && unread) await ModifyAsync(account, id, [], ["UNREAD"], cancellationToken);
        return new MailFetched(message, item["threadId"]?.GetValue<string>(), unread && !markRead, labels.Contains("STARRED"));
    }

    public async Task SendAsync(MailAccount account, MimeMessage message, string? threadId, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await message.WriteToAsync(stream, cancellationToken);
        var body = new JsonObject { ["raw"] = ToBase64Url(stream.ToArray()) };
        if (!string.IsNullOrEmpty(threadId)) body["threadId"] = threadId;
        await CallAsync(account, HttpMethod.Post, "messages/send", body, cancellationToken);
    }

    public Task SetReadAsync(MailAccount account, string id, bool read, CancellationToken cancellationToken) =>
        read ? ModifyAsync(account, id, [], ["UNREAD"], cancellationToken) : ModifyAsync(account, id, ["UNREAD"], [], cancellationToken);

    public Task SetStarredAsync(MailAccount account, string id, bool starred, CancellationToken cancellationToken) =>
        starred ? ModifyAsync(account, id, ["STARRED"], [], cancellationToken) : ModifyAsync(account, id, [], ["STARRED"], cancellationToken);

    public Task ArchiveAsync(MailAccount account, string id, CancellationToken cancellationToken) =>
        ModifyAsync(account, id, [], ["INBOX"], cancellationToken);

    public async Task TrashAsync(MailAccount account, string id, CancellationToken cancellationToken) =>
        await CallAsync(account, HttpMethod.Post, $"messages/{Uri.EscapeDataString(id)}/trash", new JsonObject(), cancellationToken);

    public async Task<int> UnreadCountAsync(MailAccount account, CancellationToken cancellationToken) =>
        (await CallAsync(account, HttpMethod.Get, "labels/INBOX", null, cancellationToken))?["messagesUnread"]?.GetValue<int>() ?? 0;

    // Labels change in batches (batchModify, up to 1,000 ids a call). Trash uses the documented
    // messages.trash one message at a time: the first alone, so an expired sign-in is renewed once,
    // then four at a time. A message that's already gone is skipped.
    public const int BatchSize = 1000;
    private const int MaxParallel = 4;

    public async Task<MailUndo?> ApplyAsync(MailAccount account, IReadOnlyList<string> ids, string action, CancellationToken cancellationToken)
    {
        switch (action)
        {
            case MailActions.Trash:
                await EachAsync(ids, id => CallAsync(account, HttpMethod.Post, $"messages/{Uri.EscapeDataString(id)}/trash", new JsonObject(), cancellationToken), cancellationToken);
                return new MailUndo(action, ids, null);
            case MailActions.DeleteForever:
                foreach (var batch in ids.Chunk(BatchSize))
                    await CallAsync(account, HttpMethod.Post, "messages/batchDelete", new JsonObject { ["ids"] = Ids(batch) }, cancellationToken);
                return null;
        }
        var (add, remove) = action switch
        {
            MailActions.MarkRead => (Array.Empty<string>(), new[] { "UNREAD" }),
            MailActions.MarkUnread => (["UNREAD"], []),
            MailActions.Star => (["STARRED"], []),
            MailActions.Unstar => ([], ["STARRED"]),
            MailActions.Archive => ([], ["INBOX"]),
            _ => throw new MailException("That isn't something Mail can do.")
        };
        await BatchModifyAsync(account, ids, add, remove, cancellationToken);
        return action == MailActions.Archive ? new MailUndo(action, ids, MailFolders.Inbox) : null;
    }

    public async Task UndoAsync(MailAccount account, MailUndo undo, CancellationToken cancellationToken)
    {
        if (undo.Action == MailActions.Trash)
            await EachAsync(undo.Ids, id => CallAsync(account, HttpMethod.Post, $"messages/{Uri.EscapeDataString(id)}/untrash", new JsonObject(), cancellationToken), cancellationToken);
        else if (undo.Action == MailActions.Archive)
            await BatchModifyAsync(account, undo.Ids, ["INBOX"], [], cancellationToken);
        else if (undo.Action.StartsWith(MoveUndoAction, StringComparison.Ordinal))
            await BatchModifyAsync(account, undo.Ids, ["INBOX"], [undo.Action[MoveUndoAction.Length..]], cancellationToken);
    }

    private async Task BatchModifyAsync(MailAccount account, IReadOnlyList<string> ids, string[] add, string[] remove, CancellationToken cancellationToken)
    {
        foreach (var batch in ids.Chunk(BatchSize))
        {
            await CallAsync(account, HttpMethod.Post, "messages/batchModify", new JsonObject
            {
                ["ids"] = Ids(batch),
                ["addLabelIds"] = new JsonArray(add.Select(label => (JsonNode)label).ToArray()),
                ["removeLabelIds"] = new JsonArray(remove.Select(label => (JsonNode)label).ToArray())
            }, cancellationToken);
        }
    }

    // Folders are Gmail labels (phase 5, 21-11-26). Moving to one adds the label and takes the message
    // out of the Inbox, as Gmail's "Move to" does; Undo reverses both.
    public async Task<MailFolderView> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken)
    {
        var created = await CallAsync(account, HttpMethod.Post, "labels", new JsonObject
        {
            ["name"] = name, ["labelListVisibility"] = "labelShow", ["messageListVisibility"] = "show"
        }, cancellationToken) ?? throw new MailException("Gmail didn't make the label.");
        return new MailFolderView(MailFolders.LabelPrefix + created["id"]!.GetValue<string>(), created["name"]?.GetValue<string>() ?? name);
    }

    public Task RenameFolderAsync(MailAccount account, string folderKey, string name, CancellationToken cancellationToken) =>
        CallAsync(account, HttpMethod.Patch, $"labels/{Uri.EscapeDataString(LabelId(folderKey))}", new JsonObject { ["name"] = name }, cancellationToken);

    public Task DeleteFolderAsync(MailAccount account, string folderKey, CancellationToken cancellationToken) =>
        CallAsync(account, HttpMethod.Delete, $"labels/{Uri.EscapeDataString(LabelId(folderKey))}", null, cancellationToken);

    public async Task<MailUndo?> MoveToFolderAsync(MailAccount account, IReadOnlyList<string> ids, string folderKey, CancellationToken cancellationToken)
    {
        var label = LabelId(folderKey);
        await BatchModifyAsync(account, ids, [label], ["INBOX"], cancellationToken);
        return new MailUndo(MoveUndoAction + label, ids, MailFolders.Inbox);
    }

    internal const string MoveUndoAction = "move:";

    private static string LabelId(string folderKey) => folderKey.StartsWith(MailFolders.LabelPrefix, StringComparison.Ordinal)
        ? folderKey[MailFolders.LabelPrefix.Length..]
        : throw new MailException("That isn't one of this mailbox's labels.");

    private static JsonArray Ids(IEnumerable<string> ids) => new(ids.Select(id => (JsonNode)id).ToArray());

    private static async Task EachAsync(IReadOnlyList<string> ids, Func<string, Task<JsonNode?>> call, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return;
        await Gone(call(ids[0]));
        await Parallel.ForEachAsync(ids.Skip(1), new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
            async (id, _) => await Gone(call(id)));

        static async Task Gone(Task<JsonNode?> work)
        {
            try
            {
                await work;
            }
            catch (MailException ex) when (ex.Message == "That message is gone.")
            {
                // Already deleted elsewhere: nothing to do.
            }
        }
    }

    // The labels the person made (Gmail's own - Inbox, Sent, CATEGORY_* - are the standard folders).
    public async Task<IReadOnlyList<MailFolderView>> ListFoldersAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var labels = await CallAsync(account, HttpMethod.Get, "labels", null, cancellationToken);
        return labels?["labels"]?.AsArray()
            .Where(label => label?["type"]?.GetValue<string>() == "user")
            .Select(label => new MailFolderView(MailFolders.LabelPrefix + label!["id"]!.GetValue<string>(), label["name"]?.GetValue<string>() ?? "Label",
                label["color"]?["backgroundColor"]?.GetValue<string>()))
            .OrderBy(label => label.Label, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
    }

    // Gmail drafts have their own ids; the list maps each to the message id Mail knows it by.
    public async Task<string> SaveDraftAsync(MailAccount account, MimeMessage message, string? replacesDraftId, string? threadId, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await message.WriteToAsync(stream, cancellationToken);
        var inner = new JsonObject { ["raw"] = ToBase64Url(stream.ToArray()) };
        if (!string.IsNullOrEmpty(threadId)) inner["threadId"] = threadId;
        var existing = replacesDraftId is null ? null : await DraftIdForAsync(account, replacesDraftId, cancellationToken);
        var saved = existing is null
            ? await CallAsync(account, HttpMethod.Post, "drafts", new JsonObject { ["message"] = inner }, cancellationToken)
            : await CallAsync(account, HttpMethod.Put, $"drafts/{Uri.EscapeDataString(existing)}", new JsonObject { ["id"] = existing, ["message"] = inner }, cancellationToken);
        return saved?["message"]?["id"]?.GetValue<string>() ?? throw new MailException("Gmail didn't say where it saved the draft.");
    }

    public async Task DeleteDraftAsync(MailAccount account, string draftId, CancellationToken cancellationToken)
    {
        if (await DraftIdForAsync(account, draftId, cancellationToken) is { } id)
            await CallAsync(account, HttpMethod.Delete, $"drafts/{Uri.EscapeDataString(id)}", null, cancellationToken);
    }

    private async Task<string?> DraftIdForAsync(MailAccount account, string messageId, CancellationToken cancellationToken)
    {
        string? pageToken = null;
        do
        {
            var page = await CallAsync(account, HttpMethod.Get, "drafts?maxResults=500" + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)), null, cancellationToken);
            var match = page?["drafts"]?.AsArray().FirstOrDefault(draft => draft?["message"]?["id"]?.GetValue<string>() == messageId);
            if (match is not null) return match["id"]?.GetValue<string>();
            pageToken = page?["nextPageToken"]?.GetValue<string>();
        }
        while (pageToken is not null);
        return null;
    }

    private async Task ModifyAsync(MailAccount account, string id, string[] add, string[] remove, CancellationToken cancellationToken) =>
        await CallAsync(account, HttpMethod.Post, $"messages/{Uri.EscapeDataString(id)}/modify", new JsonObject
        {
            ["addLabelIds"] = new JsonArray(add.Select(label => (JsonNode)label).ToArray()),
            ["removeLabelIds"] = new JsonArray(remove.Select(label => (JsonNode)label).ToArray())
        }, cancellationToken);

    // GWS's inbox tabs: the newest inbox messages with the sorting headers (one metadata call each, a
    // few at a time; Gmail's list gives only ids).
    public async Task<IReadOnlyList<MailInboxItem>> InboxForSortingAsync(MailAccount account, int max, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        string? pageToken = null;
        do
        {
            var path = $"messages?labelIds=INBOX&maxResults={Math.Min(500, max - ids.Count)}" + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
            var list = await CallAsync(account, HttpMethod.Get, path, null, cancellationToken);
            ids.AddRange(list?["messages"]?.AsArray().Select(item => item?["id"]?.GetValue<string>()).OfType<string>() ?? []);
            pageToken = list?["nextPageToken"]?.GetValue<string>();
        }
        while (pageToken is not null && ids.Count < max);

        var headerQuery = string.Concat(new[] { "From", "To", "Subject", "Date", "Content-Type", "Message-ID" }.Concat(MailSorter.HeaderNames)
            .Select(name => "&metadataHeaders=" + Uri.EscapeDataString(name)));
        using var gate = new SemaphoreSlim(8);
        var items = await Task.WhenAll(ids.Take(max).Select(async id =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var item = await CallAsync(account, HttpMethod.Get, $"messages/{id}?format=metadata{headerQuery}", null, cancellationToken);
                if (item is null) return null;
                var headers = item["payload"]?["headers"]?.AsArray()
                    .Select(header => (Name: header?["name"]?.GetValue<string>() ?? string.Empty, Value: header?["value"]?.GetValue<string>() ?? string.Empty))
                    .Where(header => header.Name.Length > 0)
                    .GroupBy(header => header.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase) ?? [];
                var summary = Summary(item);
                var key = headers.TryGetValue("Message-ID", out var messageId) && messageId.Trim().Length > 0 ? messageId.Trim().ToLowerInvariant() : summary.Id;
                return new MailInboxItem(summary, key, headers);
            }
            finally
            {
                gate.Release();
            }
        }));
        return items.OfType<MailInboxItem>().OrderByDescending(item => item.Summary.Date).ToList();
    }

    private static MailMessageSummary Summary(JsonNode item)
    {
        var headers = item["payload"]?["headers"]?.AsArray()
            .Select(header => (Name: header?["name"]?.GetValue<string>() ?? string.Empty, Value: header?["value"]?.GetValue<string>() ?? string.Empty))
            .ToList() ?? [];
        string Header(string name) => headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Value ?? string.Empty;
        var labels = Labels(item);
        var date = long.TryParse(item["internalDate"]?.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : DateTimeOffset.MinValue;
        return new MailMessageSummary(
            item["id"]!.GetValue<string>(), item["threadId"]?.GetValue<string>(),
            ParseAddresses(Header("From")).FirstOrDefault() ?? new MailAddress(string.Empty, string.Empty), ParseAddresses(Header("To")),
            Header("Subject"), WebUtility.HtmlDecode(item["snippet"]?.GetValue<string>() ?? string.Empty), date,
            labels.Contains("UNREAD"), labels.Contains("STARRED"),
            Header("Content-Type").StartsWith("multipart/mixed", StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> Labels(JsonNode item) =>
        item["labelIds"]?.AsArray().Select(label => label?.GetValue<string>()).OfType<string>().ToHashSet() ?? [];

    internal static IReadOnlyList<MailAddress> ParseAddresses(string header) =>
        InternetAddressList.TryParse(header, out var list) ? MailMessageRenderer.Addresses(list) : [];

    private async Task<JsonNode?> CallAsync(MailAccount account, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var tokens = Tokens(account);
        if (DateTimeOffset.TryParse(tokens["expiresAt"]?.GetValue<string>(), out var expiresAt) && expiresAt < DateTimeOffset.UtcNow.AddMinutes(1))
            tokens = await RefreshAsync(account, tokens, cancellationToken);
        var response = await SendOnceAsync(tokens, method, path, body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            tokens = await RefreshAsync(account, tokens, cancellationToken);
            response = await SendOnceAsync(tokens, method, path, body, cancellationToken);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode) return text.Length == 0 ? null : JsonNode.Parse(text);
            var reason = Truncate(JsonNode.Parse(text.Length == 0 ? "{}" : text)?["error"]?["message"]?.GetValue<string>() ?? response.ReasonPhrase ?? string.Empty, 200);
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new MailException("Google signed this mailbox out - connect Google again on the Mail page."),
                HttpStatusCode.Forbidden => new MailException($"Google refused ({reason}). Connect Google again on the Mail page and allow Gmail."),
                HttpStatusCode.NotFound => new MailException("That message is gone."),
                _ => new MailException($"Gmail said {(int)response.StatusCode}: {reason}")
            };
        }
    }

    private JsonObject Tokens(MailAccount account) =>
        account.TokenProtected.Length > 0 && JsonNode.Parse(secretProtector.Unprotect(account.TokenProtected)) is JsonObject tokens
            ? tokens
            : throw new MailException("Connect Google again on the Mail page.");

    // A new access token from the refresh token, kept on the account (MailService saves it).
    private async Task<JsonObject> RefreshAsync(MailAccount account, JsonObject tokens, CancellationToken cancellationToken)
    {
        var refreshToken = tokens["refreshToken"]?.GetValue<string>();
        var options = googleOptions.Value;
        if (string.IsNullOrWhiteSpace(refreshToken) || !options.IsConfigured)
            throw new MailException("Google signed this mailbox out - connect Google again on the Mail page.");
        using var response = await httpClientFactory.CreateClient(HttpClientName).PostAsync(TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        }), cancellationToken);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
        var accessToken = answer?["access_token"]?.GetValue<string>();
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(accessToken))
            throw new MailException("Google signed this mailbox out - connect Google again on the Mail page.");
        tokens["accessToken"] = accessToken;
        if (answer!["refresh_token"]?.GetValue<string>() is { Length: > 0 } newRefresh) tokens["refreshToken"] = newRefresh;
        if (answer["expires_in"] is JsonValue seconds && seconds.TryGetValue<int>(out var lifetime))
            tokens["expiresAt"] = DateTimeOffset.UtcNow.AddSeconds(lifetime).ToString("O");
        account.TokenProtected = secretProtector.Protect(tokens.ToJsonString());
        return tokens;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(JsonObject tokens, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var token = tokens["accessToken"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(token)) throw new MailException("Connect Google again on the Mail page.");
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
    }

    public static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    public static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

// An IMAP message id: the folder, its UIDVALIDITY (so a rebuilt folder can't point at the wrong
// message) and the UID, in one URL-safe string.
public static class ImapMessageId
{
    public static string Encode(string folder, uint uidValidity, uint uid) =>
        GmailMailboxBackend.ToBase64Url(Encoding.UTF8.GetBytes($"{uidValidity}:{uid}:{folder}"));

    public static (string Folder, uint UidValidity, uint Uid) Decode(string id)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(GmailMailboxBackend.FromBase64Url(id)).Split(':', 3);
            return (parts[2], uint.Parse(parts[0], CultureInfo.InvariantCulture), uint.Parse(parts[1], CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException)
        {
            throw new MailException("That message link isn't valid.");
        }
    }
}

// Any other provider: IMAP to read (TLS on 993), SMTP to send, with an app password. Each call
// signs in, does its work and signs out.
public sealed class ImapMailboxBackend(ISecretProtector secretProtector) : IMailboxBackend
{
    private const int PageSize = 25;
    private static readonly Dictionary<string, (SpecialFolder Special, string[] Names)> Specials = new()
    {
        [MailFolders.Sent] = (SpecialFolder.Sent, ["Sent", "Sent Items", "Sent Messages", "Sent Mail", "[Gmail]/Sent Mail"]),
        [MailFolders.Drafts] = (SpecialFolder.Drafts, ["Drafts", "[Gmail]/Drafts"]),
        [MailFolders.Archive] = (SpecialFolder.Archive, ["Archive", "Archives", "[Gmail]/All Mail"]),
        [MailFolders.Spam] = (SpecialFolder.Junk, ["Junk", "Junk E-mail", "Junk Email", "Spam", "Bulk Mail", "[Gmail]/Spam"]),
        [MailFolders.Trash] = (SpecialFolder.Trash, ["Trash", "Deleted Items", "Deleted Messages", "Bin", "[Gmail]/Trash", "[Gmail]/Bin"])
    };

    public string Provider => MailProviders.Imap;

    public async Task<string?> VerifyAsync(MailAccount account, string password, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ImapMailboxConnector.ConnectAsync(account.ImapHost, account.ImapPort, account.LoginUsername, password, cancellationToken);
            await client.Inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MailException)
        {
            throw new MailException($"Couldn't sign in to {account.ImapHost} (IMAP): {ex.Message}");
        }
        using var smtp = new MailKit.Net.Smtp.SmtpClient { Timeout = 15_000 };
        try
        {
            await SmtpRelay.ConnectAsync(smtp, account.SmtpHost, account.SmtpPort, MailTransport.ParseSecurity(account.SmtpSecurity), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failure = await SmtpReachability.DescribeConnectFailureAsync(account.SmtpHost, account.SmtpPort, ex, cancellationToken);
            if (failure.PortBlocked) return $"Reading works, so the app password is right, but mail can't be sent from here yet. {failure.Message}";
            throw new MailException($"Signed in to read mail, but couldn't connect to {account.SmtpHost} to send (SMTP): {failure.Message}");
        }
        try
        {
            await smtp.AuthenticateAsync(account.LoginUsername, password, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new MailException($"Signed in to read mail, but couldn't sign in to {account.SmtpHost} to send (SMTP): {ex.Message}");
        }
        return null;
    }

    public async Task<MailPage> ListAsync(MailAccount account, string folder, string? search, string? pageToken, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var mailFolder = await FolderAsync(client, folder, cancellationToken)
            ?? throw new MailException($"This mailbox has no {folder} folder.");
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        SearchQuery query = folder == MailFolders.Starred ? SearchQuery.Flagged : SearchQuery.All;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            query = query.And(SearchQuery.SubjectContains(text).Or(SearchQuery.FromContains(text)).Or(SearchQuery.BodyContains(text)));
        }
        var uids = (await mailFolder.SearchAsync(query, cancellationToken)).OrderByDescending(uid => uid.Id).ToList();
        var offset = int.TryParse(pageToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ? Math.Max(0, start) : 0;
        var page = uids.Skip(offset).Take(PageSize).ToList();
        var fetched = page.Count == 0 ? [] : await mailFolder.FetchAsync(page,
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate
            | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText, cancellationToken);
        var summaries = fetched.OrderByDescending(item => item.UniqueId.Id).Select(item => new MailMessageSummary(
            ImapMessageId.Encode(mailFolder.FullName, mailFolder.UidValidity, item.UniqueId.Id), null,
            MailMessageRenderer.Address(item.Envelope?.From.Mailboxes.FirstOrDefault()),
            item.Envelope is null ? [] : MailMessageRenderer.Addresses(item.Envelope.To),
            item.Envelope?.Subject ?? string.Empty, item.PreviewText ?? string.Empty,
            item.Envelope?.Date ?? item.InternalDate ?? DateTimeOffset.MinValue,
            item.Flags is { } flags && !flags.HasFlag(MessageFlags.Seen), item.Flags?.HasFlag(MessageFlags.Flagged) == true,
            item.Attachments?.Any() == true)).ToList();
        await client.DisconnectAsync(true, cancellationToken);
        return new MailPage(summaries, offset + PageSize < uids.Count ? (offset + PageSize).ToString(CultureInfo.InvariantCulture) : null);
    }

    // GWS's inbox tabs: the newest inbox messages with the sorting headers, in one FETCH.
    public async Task<IReadOnlyList<MailInboxItem>> InboxForSortingAsync(MailAccount account, int max, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var uids = (await inbox.SearchAsync(SearchQuery.All, cancellationToken)).OrderByDescending(uid => uid.Id).Take(max).ToList();
        if (uids.Count == 0) { await client.DisconnectAsync(true, cancellationToken); return []; }
        var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags
            | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText)
        {
            Headers = new HeaderSet(MailSorter.HeaderNames)
        };
        var fetched = await inbox.FetchAsync(uids, request, cancellationToken);
        var items = fetched.OrderByDescending(item => item.UniqueId.Id).Select(item =>
        {
            var headers = (item.Headers ?? [])
                .GroupBy(header => header.Field, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
            var id = ImapMessageId.Encode(inbox.FullName, inbox.UidValidity, item.UniqueId.Id);
            var summary = new MailMessageSummary(id, null,
                MailMessageRenderer.Address(item.Envelope?.From.Mailboxes.FirstOrDefault()),
                item.Envelope is null ? [] : MailMessageRenderer.Addresses(item.Envelope.To),
                item.Envelope?.Subject ?? string.Empty, item.PreviewText ?? string.Empty,
                item.Envelope?.Date ?? item.InternalDate ?? DateTimeOffset.MinValue,
                item.Flags is { } flags && !flags.HasFlag(MessageFlags.Seen), item.Flags?.HasFlag(MessageFlags.Flagged) == true,
                item.Attachments?.Any() == true);
            var key = item.Envelope?.MessageId is { Length: > 0 } messageId ? messageId.Trim().ToLowerInvariant() : id;
            return new MailInboxItem(summary, key, headers);
        }).ToList();
        await client.DisconnectAsync(true, cancellationToken);
        return items;
    }

    public async Task<MailFetched> GetAsync(MailAccount account, string id, bool markRead, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var (folder, uid) = await OpenAsync(client, id, markRead ? FolderAccess.ReadWrite : FolderAccess.ReadOnly, cancellationToken);
        var message = await folder.GetMessageAsync(uid, cancellationToken);
        var flags = (await folder.FetchAsync([uid], MessageSummaryItems.Flags, cancellationToken)).FirstOrDefault()?.Flags ?? MessageFlags.None;
        var unread = !flags.HasFlag(MessageFlags.Seen);
        if (markRead && unread) await folder.AddFlagsAsync(uid, MessageFlags.Seen, true, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        return new MailFetched(message, null, unread && !markRead, flags.HasFlag(MessageFlags.Flagged));
    }

    public async Task SendAsync(MailAccount account, MimeMessage message, string? threadId, CancellationToken cancellationToken)
    {
        var password = Password(account);
        using (var smtp = new MailKit.Net.Smtp.SmtpClient { Timeout = 30_000 })
        {
            try
            {
                await SmtpRelay.ConnectAsync(smtp, account.SmtpHost, account.SmtpPort, MailTransport.ParseSecurity(account.SmtpSecurity), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var failure = await SmtpReachability.DescribeConnectFailureAsync(account.SmtpHost, account.SmtpPort, ex, cancellationToken);
                throw new MailException(failure.PortBlocked
                    ? $"Couldn't send. {failure.Message} {SmtpReachability.PasswordNeverTried}"
                    : $"Couldn't connect to {account.SmtpHost} to send: {failure.Message}");
            }
            await smtp.AuthenticateAsync(account.LoginUsername, password, cancellationToken);
            await smtp.SendAsync(message, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
        }
        // Gmail files what it sends itself; other servers need the copy put in Sent.
        if (IsGmail(account)) return;
        try
        {
            using var client = await ConnectAsync(account, cancellationToken);
            if (await FolderAsync(client, MailFolders.Sent, cancellationToken) is { } sent)
            {
                await sent.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
                await sent.AppendAsync(new AppendRequest(message, MessageFlags.Seen), cancellationToken);
            }
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new MailException($"Sent, but couldn't put a copy in Sent: {ex.Message}");
        }
    }

    public Task SetReadAsync(MailAccount account, string id, bool read, CancellationToken cancellationToken) =>
        FlagAsync(account, id, MessageFlags.Seen, read, cancellationToken);

    public Task SetStarredAsync(MailAccount account, string id, bool starred, CancellationToken cancellationToken) =>
        FlagAsync(account, id, MessageFlags.Flagged, starred, cancellationToken);

    public Task ArchiveAsync(MailAccount account, string id, CancellationToken cancellationToken) =>
        MoveAsync(account, id, MailFolders.Archive, cancellationToken);

    public Task TrashAsync(MailAccount account, string id, CancellationToken cancellationToken) =>
        MoveAsync(account, id, MailFolders.Trash, cancellationToken);

    // One sign-in for the whole selection: flags or a move on the UID set. The move's UID map
    // (UIDPLUS) says where the messages went, which is the Undo; without it there's none.
    public async Task<MailUndo?> ApplyAsync(MailAccount account, IReadOnlyList<string> ids, string action, CancellationToken cancellationToken)
    {
        if (!MailActions.All.Contains(action)) throw new MailException("That isn't something Mail can do.");
        var groups = ids.Select(ImapMessageId.Decode).GroupBy(id => (id.Folder, id.UidValidity)).ToList();
        using var client = await ConnectAsync(account, cancellationToken);
        var moved = new List<string>();
        var undoable = MailActions.Removes(action) && action != MailActions.DeleteForever && groups.Count == 1;
        string? from = null;
        foreach (var group in groups)
        {
            var folder = await client.GetFolderAsync(group.Key.Folder, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            if (folder.UidValidity != group.Key.UidValidity) throw new MailException("That folder changed on the server - reload the list.");
            var uids = group.Select(id => new UniqueId(id.UidValidity, id.Uid)).ToList();
            switch (action)
            {
                case MailActions.MarkRead: await folder.AddFlagsAsync(uids, MessageFlags.Seen, true, cancellationToken); break;
                case MailActions.MarkUnread: await folder.RemoveFlagsAsync(uids, MessageFlags.Seen, true, cancellationToken); break;
                case MailActions.Star: await folder.AddFlagsAsync(uids, MessageFlags.Flagged, true, cancellationToken); break;
                case MailActions.Unstar: await folder.RemoveFlagsAsync(uids, MessageFlags.Flagged, true, cancellationToken); break;
                case MailActions.DeleteForever: await DeleteForGoodAsync(client, folder, uids, cancellationToken); break;
                default:
                    var destination = await FolderAsync(client, action == MailActions.Archive ? MailFolders.Archive : MailFolders.Trash, cancellationToken);
                    if (action == MailActions.Archive && IsGmailAllMail(client, destination))
                    {
                        var archived = await GmailArchiveAsync(client, folder, uids, destination!, cancellationToken);
                        moved.AddRange(archived);
                        if (archived.Count != uids.Count) undoable = false;
                        from = folder.FullName;
                    }
                    else if (destination is not null && destination.FullName != folder.FullName)
                    {
                        // Each message's new UID, looked up by its old one (a server can report a wider
                        // range than was moved: GreenMail answered 4 pairs for 3 messages on 06-11-26).
                        var map = await folder.MoveToAsync(uids, destination, cancellationToken);
                        foreach (var uid in uids)
                        {
                            if (map.TryGetValue(uid, out var now)) moved.Add(ImapMessageId.Encode(destination.FullName, now.Validity, now.Id));
                            else undoable = false;
                        }
                        from = folder.FullName;
                    }
                    else if (action == MailActions.Trash)
                    {
                        // Already in Trash (or there's none): delete it for good.
                        await DeleteForGoodAsync(client, folder, uids, cancellationToken);
                        undoable = false;
                    }
                    else throw new MailException("This mailbox has no Archive folder.");
                    break;
            }
        }
        await client.DisconnectAsync(true, cancellationToken);
        return undoable && from is not null && moved.Count == ids.Count ? new MailUndo(action, moved, MailFolders.FolderPrefix + from) : null;
    }

    public async Task UndoAsync(MailAccount account, MailUndo undo, CancellationToken cancellationToken)
    {
        if (undo.FromFolder is null || undo.Ids.Count == 0) return;
        using var client = await ConnectAsync(account, cancellationToken);
        var back = await FolderAsync(client, undo.FromFolder, cancellationToken) ?? throw new MailException("The folder they came from is gone.");
        foreach (var group in undo.Ids.Select(ImapMessageId.Decode).GroupBy(id => (id.Folder, id.UidValidity)))
        {
            var folder = await client.GetFolderAsync(group.Key.Folder, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            if (folder.UidValidity != group.Key.UidValidity) throw new MailException("That folder changed on the server, so they can't be put back.");
            var uids = group.Select(id => new UniqueId(id.UidValidity, id.Uid)).ToList();
            // A Gmail archive is undone by putting the label back; a MOVE out of All Mail could
            // delete the message instead (see GmailArchiveAsync).
            if (IsGmailAllMail(client, folder))
            {
                await folder.StoreAsync(uids, new StoreLabelsRequest(StoreAction.Add, [GmailLabel(client, back)]) { Silent = true }, cancellationToken);
                // A move into a label is undone by taking that label off again too.
                if (undo.Action.StartsWith(GmailMailboxBackend.MoveUndoAction, StringComparison.Ordinal))
                    await folder.StoreAsync(uids, new StoreLabelsRequest(StoreAction.Remove, [undo.Action[GmailMailboxBackend.MoveUndoAction.Length..]]) { Silent = true }, cancellationToken);
            }
            else
                await folder.MoveToAsync(uids, back, cancellationToken);
        }
        await client.DisconnectAsync(true, cancellationToken);
    }

    private static async Task DeleteForGoodAsync(ImapClient client, IMailFolder folder, IList<UniqueId> uids, CancellationToken cancellationToken)
    {
        await folder.AddFlagsAsync(uids, MessageFlags.Deleted, true, cancellationToken);
        if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) await folder.ExpungeAsync(uids, cancellationToken);
        else await folder.ExpungeAsync(cancellationToken);
    }

    public async Task<int> UnreadCountAsync(MailAccount account, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        await client.Inbox.StatusAsync(StatusItems.Unread, cancellationToken);
        var unread = client.Inbox.Unread;
        await client.DisconnectAsync(true, cancellationToken);
        return unread;
    }

    // Every folder that isn't the inbox or one of the standard ones, by its full path.
    public async Task<IReadOnlyList<MailFolderView>> ListFoldersAsync(MailAccount account, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var standard = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { client.Inbox.FullName };
        foreach (var key in Specials.Keys)
            if (await FolderAsync(client, key, cancellationToken) is { } folder) standard.Add(folder.FullName);
        if ((client.Capabilities & (ImapCapabilities.SpecialUse | ImapCapabilities.XList)) != 0)
            foreach (var extra in new[] { SpecialFolder.All, SpecialFolder.Flagged, SpecialFolder.Important })
                if (client.GetFolder(extra) is { } folder) standard.Add(folder.FullName);
        var folders = client.PersonalNamespaces.Count == 0 ? [] : await client.GetFoldersAsync(client.PersonalNamespaces[0], false, cancellationToken);
        var custom = folders
            .Where(folder => !standard.Contains(folder.FullName) && !folder.Attributes.HasFlag(FolderAttributes.NoSelect) && !folder.Attributes.HasFlag(FolderAttributes.NonExistent))
            .Select(folder => new MailFolderView(MailFolders.FolderPrefix + folder.FullName, folder.FullName.Replace(folder.DirectorySeparator.ToString(), " / ")))
            .OrderBy(folder => folder.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        await client.DisconnectAsync(true, cancellationToken);
        return custom;
    }

    public async Task<string> SaveDraftAsync(MailAccount account, MimeMessage message, string? replacesDraftId, string? threadId, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var drafts = await FolderAsync(client, MailFolders.Drafts, cancellationToken) ?? throw new MailException("This mailbox has no Drafts folder.");
        await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uid = await drafts.AppendAsync(new AppendRequest(message, MessageFlags.Draft | MessageFlags.Seen), cancellationToken);
        var id = uid is { } saved ? ImapMessageId.Encode(drafts.FullName, drafts.UidValidity, saved.Id)
            : throw new MailException("The server saved the draft but didn't say where - look in Drafts.");
        await client.DisconnectAsync(true, cancellationToken);
        if (replacesDraftId is not null) await DeleteDraftAsync(account, replacesDraftId, cancellationToken);
        return id;
    }

    public async Task DeleteDraftAsync(MailAccount account, string draftId, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var (folder, uid) = await OpenAsync(client, draftId, FolderAccess.ReadWrite, cancellationToken);
        await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, cancellationToken);
        if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) await folder.ExpungeAsync([uid], cancellationToken);
        else await folder.ExpungeAsync(cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task FlagAsync(MailAccount account, string id, MessageFlags flag, bool on, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var (folder, uid) = await OpenAsync(client, id, FolderAccess.ReadWrite, cancellationToken);
        if (on) await folder.AddFlagsAsync(uid, flag, true, cancellationToken);
        else await folder.RemoveFlagsAsync(uid, flag, true, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    // Gmail archive (21-11-26): "The IMAP server replied to the 'MOVE' command with a 'NO' response:
    // System Error (Failure)". Archive used to MOVE the message into [Gmail]/All Mail, where every
    // Gmail message already is; in Gmail, archiving means taking a label off (the Inbox's, or the
    // folder's you're in). So it removes that label (X-GM-LABELS) and finds the message's UID in All
    // Mail by its Gmail message id, for Undo. Returns the encoded All Mail ids it found.
    private static bool IsGmailAllMail(ImapClient client, IMailFolder? folder) =>
        folder is not null && client.Capabilities.HasFlag(ImapCapabilities.GMailExt1) && folder.Attributes.HasFlag(FolderAttributes.All);

    private static string GmailLabel(ImapClient client, IMailFolder folder) =>
        string.Equals(folder.FullName, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase) ? "\\Inbox" : folder.FullName;

    private static async Task<IReadOnlyList<string>> GmailArchiveAsync(ImapClient client, IMailFolder folder, IList<UniqueId> uids, IMailFolder allMail, CancellationToken cancellationToken)
    {
        if (folder.Attributes.HasFlag(FolderAttributes.All)) return [];
        var summaries = await folder.FetchAsync(uids, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailMessageId), cancellationToken);
        await folder.StoreAsync(uids, new StoreLabelsRequest(StoreAction.Remove, [GmailLabel(client, folder)]) { Silent = true }, cancellationToken);
        var found = new List<string>();
        await allMail.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        foreach (var gmailId in summaries.Select(summary => summary.GMailMessageId).OfType<ulong>())
        {
            var match = await allMail.SearchAsync(SearchQuery.GMailMessageId(gmailId), cancellationToken);
            if (match.Count == 1) found.Add(ImapMessageId.Encode(allMail.FullName, match[0].Validity, match[0].Id));
        }
        return found;
    }

    // Folders (phase 5, 21-11-26): real IMAP folders under the personal namespace (on Gmail, labels).
    public async Task<MailFolderView> CreateFolderAsync(MailAccount account, string name, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        if (client.PersonalNamespaces.Count == 0) throw new MailException("This mailbox doesn't let Mail make folders.");
        var root = client.GetFolder(client.PersonalNamespaces[0]);
        var created = await root.CreateAsync(name, true, cancellationToken) ?? throw new MailException("The mailbox didn't make the folder.");
        await client.DisconnectAsync(true, cancellationToken);
        return new MailFolderView(MailFolders.FolderPrefix + created.FullName, created.FullName.Replace(created.DirectorySeparator.ToString(), " / "));
    }

    public async Task RenameFolderAsync(MailAccount account, string folderKey, string name, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var folder = await client.GetFolderAsync(FolderPath(folderKey), cancellationToken);
        var parent = folder.ParentFolder ?? client.GetFolder(client.PersonalNamespaces[0]);
        await folder.RenameAsync(parent, name, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    public async Task DeleteFolderAsync(MailAccount account, string folderKey, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var folder = await client.GetFolderAsync(FolderPath(folderKey), cancellationToken);
        await folder.DeleteAsync(cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    // Gmail over IMAP: the folder's label goes on and the current folder's comes off (no MOVE; see
    // GmailArchiveAsync). Other servers: MOVE, whose UID map is the Undo.
    public async Task<MailUndo?> MoveToFolderAsync(MailAccount account, IReadOnlyList<string> ids, string folderKey, CancellationToken cancellationToken)
    {
        var groups = ids.Select(ImapMessageId.Decode).GroupBy(id => (id.Folder, id.UidValidity)).ToList();
        if (groups.Count != 1) throw new MailException("Move messages from one folder at a time.");
        using var client = await ConnectAsync(account, cancellationToken);
        var destination = await client.GetFolderAsync(FolderPath(folderKey), cancellationToken);
        var group = groups[0];
        var folder = await client.GetFolderAsync(group.Key.Folder, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        if (folder.UidValidity != group.Key.UidValidity) throw new MailException("That folder changed on the server - reload the list.");
        if (folder.FullName == destination.FullName) { await client.DisconnectAsync(true, cancellationToken); return null; }
        var uids = group.Select(id => new UniqueId(id.UidValidity, id.Uid)).ToList();
        var moved = new List<string>();
        if (client.Capabilities.HasFlag(ImapCapabilities.GMailExt1) && client.GetFolder(SpecialFolder.All) is { } allMail)
        {
            await folder.StoreAsync(uids, new StoreLabelsRequest(StoreAction.Add, [destination.FullName]) { Silent = true }, cancellationToken);
            moved.AddRange(await GmailArchiveAsync(client, folder, uids, allMail, cancellationToken));
            await client.DisconnectAsync(true, cancellationToken);
            return moved.Count == ids.Count ? new MailUndo(GmailMailboxBackend.MoveUndoAction + destination.FullName, moved, MailFolders.FolderPrefix + folder.FullName) : null;
        }
        var map = await folder.MoveToAsync(uids, destination, cancellationToken);
        foreach (var uid in uids)
            if (map.TryGetValue(uid, out var now)) moved.Add(ImapMessageId.Encode(destination.FullName, now.Validity, now.Id));
        await client.DisconnectAsync(true, cancellationToken);
        return moved.Count == ids.Count ? new MailUndo(GmailMailboxBackend.MoveUndoAction + destination.FullName, moved, MailFolders.FolderPrefix + folder.FullName) : null;
    }

    private static string FolderPath(string folderKey) => folderKey.StartsWith(MailFolders.FolderPrefix, StringComparison.Ordinal)
        ? folderKey[MailFolders.FolderPrefix.Length..]
        : throw new MailException("That isn't one of this mailbox's folders.");

    private async Task MoveAsync(MailAccount account, string id, string target, CancellationToken cancellationToken)
    {
        using var client = await ConnectAsync(account, cancellationToken);
        var (folder, uid) = await OpenAsync(client, id, FolderAccess.ReadWrite, cancellationToken);
        var destination = await FolderAsync(client, target, cancellationToken);
        if (target == MailFolders.Archive && IsGmailAllMail(client, destination))
        {
            await GmailArchiveAsync(client, folder, [uid], destination!, cancellationToken);
        }
        else if (destination is not null && destination.FullName != folder.FullName)
        {
            await folder.MoveToAsync(uid, destination, cancellationToken);
        }
        else if (target == MailFolders.Trash)
        {
            // Already in Trash (or there's none): delete it for good.
            await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, cancellationToken);
            if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) await folder.ExpungeAsync([uid], cancellationToken);
            else await folder.ExpungeAsync(cancellationToken);
        }
        else
        {
            throw new MailException("This mailbox has no Archive folder.");
        }
        await client.DisconnectAsync(true, cancellationToken);
    }

    private async Task<(IMailFolder Folder, UniqueId Uid)> OpenAsync(ImapClient client, string id, FolderAccess access, CancellationToken cancellationToken)
    {
        var (path, uidValidity, uid) = ImapMessageId.Decode(id);
        var folder = await client.GetFolderAsync(path, cancellationToken);
        await folder.OpenAsync(access, cancellationToken);
        if (folder.UidValidity != uidValidity) throw new MailException("That folder changed on the server - reload the list.");
        return (folder, new UniqueId(uidValidity, uid));
    }

    private static async Task<IMailFolder?> FolderAsync(ImapClient client, string key, CancellationToken cancellationToken)
    {
        if (key is MailFolders.Inbox or MailFolders.Starred) return client.Inbox;
        if (key.StartsWith(MailFolders.FolderPrefix, StringComparison.Ordinal))
            return await client.GetFolderAsync(key[MailFolders.FolderPrefix.Length..], cancellationToken);
        if (!Specials.TryGetValue(key, out var special)) return null;
        if ((client.Capabilities & (ImapCapabilities.SpecialUse | ImapCapabilities.XList)) != 0)
        {
            if (client.GetFolder(special.Special) is { } found) return found;
            // Gmail calls its archive All Mail.
            if (key == MailFolders.Archive && client.GetFolder(SpecialFolder.All) is { } all) return all;
        }
        if (client.PersonalNamespaces.Count == 0) return null;
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], false, cancellationToken);
        return special.Names
            .Select(name => folders.FirstOrDefault(folder => string.Equals(folder.FullName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(folder => folder is not null);
    }

    private async Task<ImapClient> ConnectAsync(MailAccount account, CancellationToken cancellationToken)
    {
        try
        {
            return await ImapMailboxConnector.ConnectAsync(account.ImapHost, account.ImapPort, account.LoginUsername, Password(account), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MailException)
        {
            throw new MailException($"Couldn't sign in to {account.ImapHost}: {ex.Message}");
        }
    }

    private string Password(MailAccount account) =>
        account.PasswordProtected.Length > 0 ? secretProtector.Unprotect(account.PasswordProtected) : throw new MailException("Enter the mailbox's app password again.");

    private static bool IsGmail(MailAccount account) =>
        account.ImapHost.Equals("imap.gmail.com", StringComparison.OrdinalIgnoreCase) || account.SmtpHost.Equals("smtp.gmail.com", StringComparison.OrdinalIgnoreCase);
}
