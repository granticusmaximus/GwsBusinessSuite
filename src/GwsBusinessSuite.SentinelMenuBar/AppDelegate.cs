using AppKit;
using Foundation;

namespace GwsBusinessSuite.SentinelMenuBar;

// A menu-bar-only companion (LSUIElement, see Info.plist - no Dock icon, no window) for the
// hosted Sentinel workspace. Every action opens the already-authenticated system browser session
// at the hosted app (see docs/CROSS_PLATFORM_CLIENTS.md). For the at-a-glance status it reads
// GET /api/v1/sentinel/status with a Developer API key (sentinel:read, read-only) that the user
// pastes in once via "Set API key..." and that's kept in the Keychain - it holds no other data.
// Add a Card (Boards K8d) also needs the key to carry boards:write; without it the item says so.
[Register("AppDelegate")]
public class AppDelegate : NSApplicationDelegate
{
    private static string ResolveHostUrl()
    {
        foreach (var candidate in new[]
                 {
                     Environment.GetEnvironmentVariable("GWS_APP_BASE_URL"),
                     Environment.GetEnvironmentVariable("GWS_BASE_URL"),
                     Environment.GetEnvironmentVariable("GWS_HOST_URL")
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                var trimmed = candidate.TrimEnd('/');
                if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                {
                    return trimmed;
                }
            }
        }

        // The DigitalOcean droplet name is not itself a resolvable HTTPS origin. Keep the
        // certificate-backed app hostname as the safe default; the variables above override it.
        return "https://admin.gwsapp.net";
    }

    private static readonly string HostUrl = ResolveHostUrl() + "/";
    private const string BaseUrlSuffix = "/admin";
    private static string BaseUrl => HostUrl + "admin";
    private static string SentinelUrl => BaseUrl + "/sentinel";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(2);

    private const string LastBoardKey = "LastBoardId";

    private readonly StatusClient _client = new(HostUrl);
    private readonly BoardCardClient _cards = new(HostUrl);
    private readonly CardOutbox _outbox = new();
    private NSStatusItem? _statusItem;
    private NSTimer? _timer;
    private StatusSummary? _summary;
    private StatusProblem _problem = StatusProblem.NoKey;
    private DateTimeOffset? _lastChecked;
    private bool _refreshing;

    public override void DidFinishLaunching(NSNotification notification)
    {
        // Ask SentinelGPT / Summarize with SentinelGPT in every app's Services menu (Info.plist NSServices).
        NSApplication.SharedApplication.ServicesProvider = this;
        _statusItem = NSStatusBar.SystemStatusBar.CreateStatusItem(NSStatusItemLength.Variable);
        ConfigureIcon();
        Render();
        _timer = NSTimer.CreateRepeatingScheduledTimer(RefreshInterval, timer => { _ = RefreshAsync(); });
        _ = RefreshAsync();
    }

    public override void WillTerminate(NSNotification notification)
    {
        _timer?.Invalidate();
    }

    private void ConfigureIcon()
    {
        if (_statusItem?.Button is not { } button)
        {
            return;
        }

        // Placeholder SF Symbol glyph until a dedicated Sentinel logo exists (tracked in
        // docs/CROSS_PLATFORM_CLIENTS.md) - marked as a template image so AppKit recolors it
        // automatically for the menu bar's light/dark appearance, matching every other menu
        // extra rather than a fixed-color icon.
        var image = NSImage.GetSystemSymbol("shield.lefthalf.filled", null);
        if (image is not null)
        {
            image.Template = true;
            button.Image = image;
            button.ImagePosition = NSCellImagePosition.ImageLeading;
        }
        else
        {
            button.Title = "S";
        }

        button.ToolTip = "Sentinel";
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var (summary, problem) = await _client.FetchAsync(KeychainKeyStore.Read());
            InvokeOnMainThread(() =>
            {
                _problem = problem;
                // Keep showing the last good numbers through a brief network blip.
                if (summary is not null) _summary = summary;
                if (problem is StatusProblem.NoKey or StatusProblem.KeyRejected) _summary = null;
                _lastChecked = DateTimeOffset.Now;
                Render();
            });
            if (problem == StatusProblem.None) await SendQueuedCardsAsync();
        }
        finally
        {
            _refreshing = false;
        }
    }

    // Cards typed while the server was out of reach, sent now it's back.
    private async Task SendQueuedCardsAsync()
    {
        var queued = _outbox.List();
        if (queued.Count == 0) return;
        var left = new List<QueuedCard>();
        foreach (var card in queued)
        {
            var (_, problem) = await _cards.AddCardAsync(KeychainKeyStore.Read(), card.BoardId, card.Text);
            if (problem == CardProblem.Unreachable) left.Add(card);
        }
        _outbox.Replace(left);
        InvokeOnMainThread(Render);
    }

    private void Render()
    {
        if (_statusItem?.Button is { } button)
        {
            // The number of things wanting attention sits next to the icon; "!" when the server
            // reports an error-level container alert.
            var count = _summary?.AttentionCount ?? 0;
            button.Title = _summary?.Health == "critical" ? " !" : count > 0 ? $" {count}" : string.Empty;
            button.ToolTip = _summary is null ? "Sentinel" : count == 0 ? "Sentinel - nothing needs attention" : $"Sentinel - {count} need attention";
        }

        if (_statusItem is not null)
        {
            _statusItem.Menu = BuildMenu();
        }
    }

    private NSMenu BuildMenu()
    {
        var menu = new NSMenu();
        foreach (var line in StatusMenuLines.Build(_summary, _problem, DateTimeOffset.Now))
        {
            menu.AddItem(line.Path is null
                ? new NSMenuItem(line.Text) { Enabled = false }
                : CreateItem(line.Text, () => OpenUrl(BaseUrl + line.Path)));
        }
        if (_lastChecked is { } checkedAt)
        {
            menu.AddItem(new NSMenuItem($"Updated {checkedAt:HH:mm}") { Enabled = false });
        }
        menu.AddItem(CreateItem("Refresh Now", () => _ = RefreshAsync(), "r"));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(CreateItem("Add a Card...", () => _ = AddCardAsync(), "n"));
        if (_outbox.List().Count is var waiting and > 0)
        {
            menu.AddItem(new NSMenuItem(waiting == 1 ? "1 card waiting to send" : $"{waiting} cards waiting to send") { Enabled = false });
        }
        menu.AddItem(CreateItem("Open GWS Business Suite", OpenMacApp, "o"));
        menu.AddItem(CreateItem("Open Sentinel", OpenSentinel));
        menu.AddItem(CreateItem("Open Dashboard", OpenDashboard));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(CreateItem("Set API Key...", PromptForKey));
        if (KeychainKeyStore.Read() is not null)
        {
            menu.AddItem(CreateItem("Remove API Key", RemoveKey));
        }
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(CreateItem("Quit Sentinel", Quit, "q"));
        return menu;
    }

    private void PromptForKey()
    {
        // A menu-bar app has no window of its own, so bring it forward for the dialog.
        if (OperatingSystem.IsMacOSVersionAtLeast(14))
        {
            NSApplication.SharedApplication.Activate();
        }
        else
        {
            NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
        }
        var field = new NSSecureTextField(new CoreGraphics.CGRect(0, 0, 320, 24)) { PlaceholderString = "gws_..." };
        var alert = new NSAlert
        {
            MessageText = "Developer API key",
            InformativeText = "Create a key with the sentinel:read scope in Settings > Developer API (add boards:write to use Add a Card), then paste it here. It's stored in your Keychain and only used for status counts and the cards you add.",
            AccessoryView = field
        };
        alert.AddButton("Save");
        alert.AddButton("Cancel");
        alert.Window.InitialFirstResponder = field;
        if (alert.RunModal() == (nint)(long)NSAlertButtonReturn.First && !string.IsNullOrWhiteSpace(field.StringValue))
        {
            KeychainKeyStore.Save(field.StringValue.Trim());
            _ = RefreshAsync();
        }
    }

    // Asks for a one-line card and the board it goes on, then adds it - or keeps it for later when
    // the server can't be reached.
    private async Task AddCardAsync()
    {
        var key = KeychainKeyStore.Read();
        if (key is null)
        {
            InvokeOnMainThread(PromptForKey);
            return;
        }
        var (boards, problem) = await _cards.ListBoardsAsync(key);
        InvokeOnMainThread(() =>
        {
            if (problem == CardProblem.NotAllowed)
            {
                ShowMessage("This key can't add cards", "Create a Developer API key with the boards:write scope (and sentinel:read for the status) in Settings > Developer API, then set it here.");
                return;
            }
            var offline = problem == CardProblem.Unreachable;
            BringForward();
            var picker = new NSPopUpButton(new CoreGraphics.CGRect(0, 30, 340, 26), false);
            var last = NSUserDefaults.StandardUserDefaults.StringForKey(LastBoardKey);
            foreach (var board in boards)
            {
                picker.AddItem($"{board.Icon ?? "🗂️"} {board.Title}");
                if (board.Id.ToString() == last) picker.SelectItem(picker.ItemCount - 1);
            }
            if (boards.Count == 0) picker.AddItem(offline ? "The board you used last" : "Your most recent board");
            var field = new NSTextField(new CoreGraphics.CGRect(0, 0, 340, 24)) { PlaceholderString = "Fix login !high #bug @me fri ~3" };
            var accessory = new NSView(new CoreGraphics.CGRect(0, 0, 340, 58));
            accessory.AddSubview(picker);
            accessory.AddSubview(field);
            var alert = new NSAlert
            {
                MessageText = "Add a card",
                InformativeText = offline
                    ? "The server can't be reached; the card will be added when it can."
                    : "!priority, #label, @person, a day (fri, 05-11) and ~points set the card's fields.",
                AccessoryView = accessory
            };
            alert.AddButton("Add");
            alert.AddButton("Cancel");
            alert.Window.InitialFirstResponder = field;
            if (alert.RunModal() != (nint)(long)NSAlertButtonReturn.First || string.IsNullOrWhiteSpace(field.StringValue)) return;
            Guid? boardId = boards.Count > 0 && picker.IndexOfSelectedItem >= 0 ? boards[(int)picker.IndexOfSelectedItem].Id
                : Guid.TryParse(last, out var lastId) ? lastId : null;
            if (boardId is { } chosen) NSUserDefaults.StandardUserDefaults.SetString(chosen.ToString(), LastBoardKey);
            _ = SendCardAsync(key, boardId, field.StringValue.Trim());
        });
    }

    private async Task SendCardAsync(string key, Guid? boardId, string text)
    {
        var (card, problem) = await _cards.AddCardAsync(key, boardId, text);
        InvokeOnMainThread(() =>
        {
            switch (problem)
            {
                case CardProblem.None when card is not null:
                    if (Confirm($"Added to {card.BoardTitle}", $"\u201c{card.Title}\u201d is in {card.Column}.", "Open Card")) OpenUrl(HostUrl + card.Url.TrimStart('/'));
                    break;
                case CardProblem.Unreachable:
                    _outbox.Add(new QueuedCard(boardId, text, DateTimeOffset.Now));
                    Render();
                    ShowMessage("Saved for later", "The server can't be reached right now; the card will be added on the next refresh.");
                    break;
                case CardProblem.NotAllowed:
                    ShowMessage("This key can't add cards", "Create a Developer API key with the boards:write scope in Settings > Developer API, then set it here.");
                    break;
                default:
                    ShowMessage("The card wasn't added", "It needs a title as well as its !priority, #labels or @people, and the board has to still be there.");
                    break;
            }
        });
    }

    private static void BringForward()
    {
        // A menu-bar app has no window of its own, so bring it forward for the dialog.
        if (OperatingSystem.IsMacOSVersionAtLeast(14))
        {
            NSApplication.SharedApplication.Activate();
        }
        else
        {
            NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
        }
    }

    private static void ShowMessage(string title, string text)
    {
        BringForward();
        var alert = new NSAlert { MessageText = title, InformativeText = text };
        alert.AddButton("OK");
        alert.RunModal();
    }

    private static bool Confirm(string title, string text, string action)
    {
        BringForward();
        var alert = new NSAlert { MessageText = title, InformativeText = text };
        alert.AddButton(action);
        alert.AddButton("OK");
        return alert.RunModal() == (nint)(long)NSAlertButtonReturn.First;
    }

    private void RemoveKey()
    {
        KeychainKeyStore.Remove();
        _summary = null;
        _problem = StatusProblem.NoKey;
        Render();
    }

    private static NSMenuItem CreateItem(string title, Action action, string keyEquivalent = "")
    {
        var item = new NSMenuItem(title) { KeyEquivalent = keyEquivalent };
        item.Activated += (_, _) => action();
        return item;
    }

    // The installed Mac app (scripts/install-gws-mac.sh); the browser when it isn't installed.
    // ---- Services (30-11-26, plan sentinelgpt-model-intelligence unit 10) ----
    // Text selected in any app, then right-click > Services > Ask SentinelGPT: the Mac app's SentinelGPT
    // tab opens with the text in its box, ready to send (nothing is sent until the person presses Send).

    [Export("askSentinelGpt:userData:error:")]
    public void AskSentinelGpt(NSPasteboard pasteboard, NSString userData, out NSString? error) =>
        SendToSentinelGpt(pasteboard, summarize: false, out error);

    [Export("summarizeWithSentinelGpt:userData:error:")]
    public void SummarizeWithSentinelGpt(NSPasteboard pasteboard, NSString userData, out NSString? error) =>
        SendToSentinelGpt(pasteboard, summarize: true, out error);

    private static void SendToSentinelGpt(NSPasteboard pasteboard, bool summarize, out NSString? error)
    {
        var text = pasteboard.GetStringForType(NSPasteboardType.String.GetConstant()!);
        if (string.IsNullOrWhiteSpace(text))
        {
            error = new NSString("Select some text first.");
            return;
        }
        error = null;
        NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(SentinelLink(summarize ? "Summarize this:\n\n" + text : text)));
    }

    // The same link as GwsBusinessSuite.SentinelAgentKit.SentinelLink.Ask, which the Mac app reads (this
    // small app doesn't reference the kit): gwssuite://sentinelgpt?ask=..., at most 8,000 characters.
    public static string SentinelLink(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length > 8000) trimmed = trimmed[..8000];
        return "gwssuite://sentinelgpt?ask=" + Uri.EscapeDataString(trimmed);
    }

    private static void OpenMacApp()
    {
        var appUrl = NSWorkspace.SharedWorkspace.UrlForApplication("net.gwsapp.businesssuite");
        if (appUrl is null)
        {
            OpenUrl(BaseUrl);
            return;
        }
        var configuration = NSWorkspaceOpenConfiguration.Create();
        configuration.Activates = true;
        NSWorkspace.SharedWorkspace.OpenApplication(appUrl, configuration, (_, _) => { });
    }

    private static void OpenSentinel() => OpenUrl(SentinelUrl);
    private static void OpenDashboard() => OpenUrl(BaseUrl);
    private static void Quit() => NSApplication.SharedApplication.Terminate(null);

    private static void OpenUrl(string url)
    {
        if (NSUrl.FromString(url) is { } nsUrl)
        {
            NSWorkspace.SharedWorkspace.OpenUrl(nsUrl);
        }
    }
}
