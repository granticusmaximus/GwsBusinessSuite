using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.App;

public partial class SentinelGptPage
{
    private CommandMenuItem[]? _serverCommands;

    // This Mac's model scorecards (29-11-26, plan sentinelgpt-model-intelligence unit 2).
    private readonly ModelScoreStore _modelScores = new(ModelScoreReport.StorePath);
    private CancellationTokenSource? _scoring;

    // Auto (29-11-26, unit 3): the best scored model on this Mac for each prompt; the default once any
    // model is scored. A model picked by hand still wins.
    private const string AutoLabel = "Auto (best for each prompt)";
    private const string TryAnotherModel = "Try another model";
    private readonly ModelFeedbackStore _modelFeedback = new(Path.Combine(FileSystem.Current.AppDataDirectory, "sentinelgpt-model-feedback.json"));
    private bool _autoAvailable;
    private OllamaModelInfo? _autoModel;
    private string? _tryAnotherThan;
    // Thinking for this turn (unit 4), and whether the current agent was built with it.
    private bool _turnThinks;
    private bool _agentThinks;

    // Each chat model's num_ctx on this Mac (ContextWindow): its size, its own limit and the Mac's memory.
    private readonly Dictionary<string, int> _contextWindows = new(StringComparer.OrdinalIgnoreCase);

    private async Task LoadContextWindowsAsync()
    {
        var budget = ModelScoreReport.MemoryBudget();
        foreach (var model in _models)
        {
            var limit = await _ollama.GetContextLimitAsync(model.Name, CancellationToken.None);
            _contextWindows[model.Name] = ContextWindow.For(model.SizeBytes, limit, budget);
        }
    }

    private bool AutoSelected => _autoAvailable && ModelPicker.SelectedIndex == 0;

    private bool HasModelScores()
    {
        var scores = _modelScores.Load();
        return _models.Any(model => scores.ContainsKey(model.Name));
    }

    // Once the first scores arrive, Auto joins the picker without resetting the chat on screen.
    private void RefreshAutoAvailability()
    {
        if (_autoAvailable || !HasModelScores()) return;
        var selected = ModelPicker.SelectedIndex;
        _restoringModelSelection = true;
        try
        {
            _autoAvailable = true;
            ModelPicker.ItemsSource = new[] { AutoLabel }.Concat(_models.Select(DescribeModel)).ToList();
            ModelPicker.SelectedIndex = selected + 1;
        }
        finally
        {
            _restoringModelSelection = false;
        }
    }

    // Under Auto, picks this prompt's model and moves the conversation onto it (the chat carries on;
    // only the model answering it changes). Null when Auto is off or nothing scored fits.
    private async Task<AutoChoice?> UseAutoModelAsync(string prompt, bool appOnly, ChatMessageViewModel answer, CancellationToken cancellationToken)
    {
        var exclude = _tryAnotherThan;
        _tryAnotherThan = null;
        var wasThinking = _agentThinks;
        _turnThinks = false;
        if (!AutoSelected)
        {
            // Off Auto, thinking goes back off (it's Auto's call).
            if (wasThinking && SelectedModel is { } current && _agent is not null) RebuildAgent(current, thinkOn: false);
            return null;
        }
        var kind = ModelAuto.Classify(new PromptSignals(prompt, HasFolder: _workspaceRoot is not null,
            IsCommand: appOnly || prompt.TrimStart().StartsWith('/'), DeepAnalysis: _useDeepAnalysis));
        var loaded = await _ollama.ListLoadedAsync(cancellationToken);
        var choice = ModelAuto.Choose(kind, _models, _modelScores.Load(), loaded, ModelScoreReport.MemoryBudget(),
            penalties: _modelFeedback.Penalties(DateTimeOffset.Now), exclude: exclude is null ? null : [exclude]);
        if (choice is null || _models.FirstOrDefault(model => model.Name == choice.Model) is not { } model)
        {
            if (wasThinking && SelectedModel is { } current && _agent is not null) RebuildAgent(current, thinkOn: false);
            return null;
        }

        _turnThinks = choice.Think && model.SupportsThinking;
        if (!string.Equals(SelectedModel?.Name, model.Name, StringComparison.OrdinalIgnoreCase) || _agent is null || wasThinking != _turnThinks)
            RebuildAgent(model, _turnThinks);
        answer.AnsweredBy = model.Name;
        answer.AnsweredJob = ModelAuto.JobFor(choice.Kind);
        answer.ModelNote = $"Model: {model.Name}, {choice.Reason}";
        return choice;
    }

    // The agent for this model (and thinking), carrying the conversation over.
    private void RebuildAgent(OllamaModelInfo model, bool thinkOn)
    {
        var history = _agent?.Messages.ToList();
        if (AutoSelected) _autoModel = model;
        _agent = CreateAgent(model, thinkOn);
        if (history is { Count: > 0 })
        {
            _agent.LoadConversation(history);
            _agent.ReplaceSystemPrompt(BuildSystemPrompt(model.SupportsTools ? _devTools : null, model.SupportsTools, _persona)
                + DescribeSkillsForPrompt());
        }
    }

    // Try another model: counts against the model and job that answered, and leaves that model out
    // of the next choice.
    private void NoteAutoRetry(ChatMessageViewModel retried)
    {
        if (retried.RetryLabel != TryAnotherModel || retried.AnsweredBy is not { } model || retried.AnsweredJob is not { } job) return;
        _modelFeedback.Record(model, job, DateTimeOffset.Now);
        _tryAnotherThan = model;
        // And on the person's Misses list in the app, to mark and test again (unit 9).
        if (retried.RetryPrompt is { } question)
            _ = _session.RecordMissAsync(_appAgentConversation, question, retried.Text, model);
    }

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
                     (MemoryButton, "brain.head.profile", "#FAFAF9"),
                     (PictureButton, "photo", "#FAFAF9")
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

    // The full catalogue is on ollama.com (no public API lists it): open it, and the name typed into
    // the box installs it (29-11-26).
    private async void OnOpenOllamaLibraryClicked(object? sender, EventArgs e) =>
        await Launcher.Default.OpenAsync(new Uri("https://ollama.com/library"));

    // Score models, or Stop scoring while it runs.
    private async void OnScoreModelsClicked(object? sender, EventArgs e)
    {
        if (_scoring is not null)
        {
            await _scoring.CancelAsync();
            return;
        }
        await ScoreModelsAsync(null);
    }

    // Scores every installed chat model, or just one (after it's installed). It talks only to this
    // Mac's Ollama (no fallback), one model and one task at a time, and waits while a chat is being
    // answered, so SentinelGPT always comes first.
    private async Task ScoreModelsAsync(string? onlyModel)
    {
        if (_scoring is not null) return;
        using var scoring = _scoring = new CancellationTokenSource();
        ScoreModelsButton.Text = "Stop scoring";
        using var client = new OllamaClient(_ollama.PrimaryAddress);
        try
        {
            var models = (await client.ListModelDetailsAsync(scoring.Token))
                .Where(model => ModelScorecard.JobsFor(model).Count > 0
                                && (onlyModel is null || OllamaModelInstaller.HasModel([model.Name], onlyModel)))
                .ToList();
            var picture = ScorecardPicture.Draw();
            var progress = new Progress<string>(text => ModelsStatusLabel.Text = text);
            foreach (var model in models)
            {
                var previous = _modelScores.Load().GetValueOrDefault(model.Name);
                var score = await ModelScorecard.RunAsync(model, async (messages, tools, think, token) =>
                {
                    while (_sending) await Task.Delay(1000, token);
                    return await client.ChatAsync(model.Name, messages, tools, token, think);
                }, picture, previous, DateTimeOffset.Now, progress, scoring.Token);
                _modelScores.Save(score);
                ShowModelScores();
                RefreshAutoAvailability();
            }
            ModelsStatusLabel.Text = models.Count == 0 ? "No chat models to score." : "Scored. Each model's results are under its name.";
            // The server's Auto uses the same scores (it keeps them only from an Admin's Mac it uses).
            if (models.Count > 0) _ = ModelScoreReport.SendAsync(_session, _ollama, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            ModelsStatusLabel.Text = "Scoring stopped.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            ModelsStatusLabel.Text = $"Scoring stopped: Ollama on this Mac didn't answer ({ex.Message}).";
        }
        finally
        {
            _scoring = null;
            ScoreModelsButton.Text = "Score models";
        }
    }

    private void ShowModelScores()
    {
        var scores = _modelScores.Load().Values.ToList();
        foreach (var row in _modelLibrary)
            row.Score = scores.FirstOrDefault(score => OllamaModelInstaller.HasModel([score.Model], row.Name));
    }

    // ---- Ask from anywhere (30-11-26, unit 10) ----

    // A question from the menu-bar app's Services (SentinelLaunch): into the box, ready to send.
    private void TakeLaunchedQuestion()
    {
        if (SentinelLaunch.Take() is not { } question) return;
        PromptEditor.Text = question;
        PromptEditor.Focus();
    }

    // The picture going with the next message, base64 JPEG.
    private string? _picture;

    private async void OnAttachPictureClicked(object? sender, EventArgs e)
    {
        var picture = PictureAttachment.FromClipboard();
        if (picture is null)
        {
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Choose a picture", FileTypes = FilePickerFileType.Images });
                if (file is not null) picture = PictureAttachment.FromFile(file.FullPath);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or PermissionException or NotSupportedException)
            {
                StatusLabel.Text = $"Couldn't open the picture: {ex.Message}";
            }
        }
        if (picture is null)
        {
            StatusLabel.Text = "No picture: press Control-Shift-Command-4 to copy part of the screen, or choose an image.";
            return;
        }
        _picture = picture;
        PictureChip.IsVisible = true;
        PromptEditor.Focus();
    }

    private void OnRemovePictureClicked(object? sender, EventArgs e)
    {
        _picture = null;
        PictureChip.IsVisible = false;
    }

    private string? TakePicture()
    {
        var picture = _picture;
        _picture = null;
        PictureChip.IsVisible = false;
        return picture;
    }

    // The model on this Mac to read a picture with: Auto's pick for pictures, else the chosen model if it
    // can, else the smallest one that can. Null when none can.
    private OllamaModelInfo? PictureModel(out string reason)
    {
        if (AutoSelected && ModelAuto.Choose(PromptKind.Vision, _models, _modelScores.Load(), [], ModelScoreReport.MemoryBudget(), requireTools: false)
                is { } choice && _models.FirstOrDefault(model => model.Name == choice.Model) is { } chosen)
        {
            reason = choice.Reason;
            return chosen;
        }
        if (SelectedModel is { SupportsVision: true } selected)
        {
            reason = "the chosen model reads pictures";
            return selected;
        }
        reason = "the model on this Mac that reads pictures";
        return _models.Where(model => model.SupportsVision).OrderBy(model => model.SizeBytes ?? long.MaxValue).FirstOrDefault();
    }

    // A question about a picture: answered on this Mac only (its own Ollama address, no fallback), so
    // the picture never leaves it. The chat keeps a note of it as text for follow-ups.
    private async Task RunPictureTurnAsync(string prompt, string picture, ChatMessageViewModel answer, CancellationToken token)
    {
        if (PictureModel(out var reason) is not { } model)
        {
            answer.Text = "No model on this Mac can read pictures. Open Models and install one marked \"vision\" (for example gemma4 or llava).";
            answer.IsError = true;
            answer.IsComplete = true;
            return;
        }
        try
        {
            using var local = new OllamaClient(_ollama.PrimaryAddress);
            var result = await local.ChatAsync(model.Name,
            [
                new OllamaChatMessage("system",
                    "You are SentinelGPT on the person's Mac. Answer their question about the picture they attached: describe what matters for it, "
                    + "copy any text in it exactly, and say plainly when something can't be made out. The picture stays on this Mac."),
                new OllamaChatMessage("user", prompt) { Images = [picture] }
            ], [], token, think: model.SupportsThinking ? false : null);
            answer.Text = result.Content.Trim();
            answer.ModelNote = $"Model: {model.Name}, {reason}";
            answer.Steps = answer.ModelNote;
            answer.IsComplete = true;
            StatusLabel.Text = $"{model.Name} · This Mac (picture)";
            if (_agent is not null)
            {
                _agent.LoadConversation((OllamaChatMessage[])[.. _agent.Messages, new OllamaChatMessage("user", "[Picture] " + prompt),
                    new OllamaChatMessage("assistant", answer.Text)]);
                _currentSessionPath = await _sessions.SaveAsync(_currentSessionPath, model.Name, _agent.Messages, CancellationToken.None,
                    workspaceRoot: _workspaceRoot, appConversationId: _appAgentConversation);
                RefreshHistory();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            answer.Text = $"This Mac's model couldn't read the picture: {ex.Message}";
            answer.IsError = true;
            answer.IsComplete = true;
        }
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
