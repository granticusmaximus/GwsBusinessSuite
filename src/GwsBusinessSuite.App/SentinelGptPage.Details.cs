using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.App;

public partial class SentinelGptPage
{
    private CommandMenuItem[]? _serverCommands;

    private static string PinKey(string path) => "SentinelGPT.Pin." + Path.GetFileName(path);

    private void OnPinChatClicked(object? sender, EventArgs e)
    {
        if (sender is not BindableObject { BindingContext: ConversationSummary chat }) return;
        Preferences.Default.Set(PinKey(chat.Path), !chat.IsPinned);
        RefreshHistory();
    }

    private async Task LoadChatCommandsAsync()
    {
        _serverCommands = null;
        var (commands, _) = await _session.ReadAgentCommandsAsync();
        _serverCommands = commands?.Select(command => new CommandMenuItem(
            command.Name, command.Usage, command.Description, command.Custom ? "yours" : "built in")).ToArray();
    }

    // Line icons (SF Symbols) beside the toolbar's words, as in the approved design (29-11-26). The
    // words stay: an icon alone doesn't say what Models or Memory opens.
    private void ShowToolbarIcons()
    {
        foreach (var (button, symbol, color) in new[]
                 {
                     (NewChatButton, "square.and.pencil", "#FBBF24"),
                     (FolderButton, "folder", "#FAFAF9"),
                     (ModelsButton, "square.stack.3d.up", "#FAFAF9"),
                     (SettingsButton, "gearshape", "#FAFAF9"),
                     (MemoryButton, "brain.head.profile", "#FAFAF9")
                 })
        {
            button.ImageSource = SfSymbolImageSource.Get(symbol, color, 13);
            button.ContentLayout = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, 6);
        }
    }

    // The chat search sits straight on the sidebar (Grant, 29-11-26). UIKit's search bar draws its own
    // black bar behind the field, which BackgroundColor="Transparent" doesn't remove: the minimal
    // style and an empty background image do. The field takes the buttons' lighter fill.
    private void FlattenChatSearch()
    {
#if MACCATALYST
        void Flatten()
        {
            if (HistorySearch.Handler?.PlatformView is not UIKit.UISearchBar bar) return;
            bar.SearchBarStyle = UIKit.UISearchBarStyle.Minimal;
            bar.BackgroundImage = new UIKit.UIImage();
            bar.BackgroundColor = UIKit.UIColor.Clear;
            bar.SearchTextField.BackgroundColor = Microsoft.Maui.Platform.ColorExtensions.ToPlatform(Color.FromArgb("#2D2B29"));
        }
        HistorySearch.HandlerChanged += (_, _) => Flatten();
        Flatten();
#endif
    }

    private void OnBrowseCommandsClicked(object? sender, EventArgs e)
    {
        PromptEditor.Text = "/";
        PromptEditor.Focus();
    }

    private async void OnMemoryClicked(object? sender, EventArgs e)
    {
        if (_sending || sender is not Button button || !button.IsEnabled) return;
        button.IsEnabled = false;
        try
        {
            var panel = new VerticalStackLayout { Padding = 24, Spacing = 12 };
            var sheet = new ContentPage
            {
                BackgroundColor = Color.FromArgb("#1C1917"),
                Content = new ScrollView { Content = panel }
            };
            var close = new Button { Text = "Close", HorizontalOptions = LayoutOptions.End };
            close.Clicked += async (_, _) => await Navigation.PopModalAsync();
            var status = DetailLabel("Loading memory…");
            var controls = new VerticalStackLayout { Spacing = 10 };
            panel.Children.Add(close);
            panel.Children.Add(DetailLabel("SentinelGPT memory", 22));
            panel.Children.Add(status);
            panel.Children.Add(controls);
            await Navigation.PushModalAsync(sheet);

            var (memory, error) = await _session.ReadAgentMemoryAsync();
            status.Text = error ?? string.Empty;
            if (memory is null)
            {
                status.Text = error ?? "Memory is unavailable.";
                return;
            }

            var remember = new Switch { IsToggled = memory.RememberFacts };
            var recall = new Switch { IsToggled = memory.RecallChats };
            var facts = new VerticalStackLayout { Spacing = 6 };
            controls.Children.Add(DetailLabel("Remember facts"));
            controls.Children.Add(remember);
            controls.Children.Add(DetailLabel("Recall earlier chats"));
            controls.Children.Add(recall);
            AddButton(controls, "Save memory settings", () => UpdateAsync("/settings",
                new { rememberFacts = remember.IsToggled, recallChats = recall.IsToggled }));

            var fact = new Entry { Placeholder = "Fact to remember", MaxLength = 300 };
            controls.Children.Add(fact);
            AddButton(controls, "Add fact", async () =>
            {
                if (string.IsNullOrWhiteSpace(fact.Text)) return;
                if (await UpdateAsync("", new { fact = fact.Text.Trim() })) fact.Text = string.Empty;
            });
            controls.Children.Add(facts);
            DrawFacts(memory);

            var search = new Entry { Placeholder = "Search earlier chats", MaxLength = 200 };
            var results = new VerticalStackLayout { Spacing = 8 };
            controls.Children.Add(search);
            AddButton(controls, "Search", async () =>
            {
                if (string.IsNullOrWhiteSpace(search.Text)) return;
                var (matches, searchError) = await _session.SearchAgentChatsAsync(search.Text.Trim());
                results.Children.Clear();
                if (matches is not { Length: > 0 })
                    results.Children.Add(DetailLabel(searchError ?? "No matching chats."));
                else
                    foreach (var match in matches)
                        results.Children.Add(DetailLabel($"{match.At.ToLocalTime():dd-MM-yy HH:mm} · {match.Question}\n{match.Gist}"));
            });
            controls.Children.Add(results);

            async Task<bool> UpdateAsync(string path, object data)
            {
                controls.IsEnabled = false;
                try
                {
                    status.Text = await _session.WriteAgentMemoryAsync(path, data) ?? string.Empty;
                    if (status.Text.Length != 0) return false;
                    if (path == "/settings") return true;
                    var (updated, refreshError) = await _session.ReadAgentMemoryAsync();
                    if (updated is not null) DrawFacts(updated);
                    status.Text = refreshError ?? string.Empty;
                    return true;
                }
                finally
                {
                    controls.IsEnabled = true;
                }
            }

            void DrawFacts(AgentMemory current)
            {
                facts.Children.Clear();
                facts.Children.Add(DetailLabel(current.Facts.Count == 0 ? "No remembered facts." : "Remembered facts"));
                foreach (var entry in current.Facts)
                {
                    facts.Children.Add(DetailLabel(entry.Fact));
                    AddButton(facts, "Forget", () => UpdateAsync($"/{entry.Id}/forget", new { }));
                }
            }
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private static Label DetailLabel(string text, double size = 14) =>
        new() { Text = text, FontSize = size, TextColor = Color.FromArgb("#FAFAF9") };

    private static void AddButton(Layout layout, string text, Func<Task> action)
    {
        var button = new Button { Text = text, HorizontalOptions = LayoutOptions.Start };
        button.Clicked += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await action(); }
            finally { button.IsEnabled = true; }
        };
        layout.Children.Add(button);
    }

    // The Copy button under an answer, or Copy in a message's right-click menu.
    private async void OnCopyMessageClicked(object? sender, EventArgs e)
    {
        var message = (sender as BindableObject)?.BindingContext as ChatMessageViewModel
            ?? (sender as MenuFlyoutItem)?.CommandParameter as ChatMessageViewModel;
        if (message is null || string.IsNullOrEmpty(message.Text)) return;
        await Clipboard.Default.SetTextAsync(message.Text);
        message.JustCopied = true;
        await Task.Delay(1500);
        message.JustCopied = false;
    }

    private void OnAnswerDetailsClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: ChatMessageViewModel answer })
            answer.DetailsExpanded = !answer.DetailsExpanded;
    }
}
