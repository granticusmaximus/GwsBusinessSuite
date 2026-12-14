using System.ComponentModel;
using System.Runtime.CompilerServices;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.App;

public sealed class ChatMessageViewModel(bool isUser) : INotifyPropertyChanged
{
    private string _text = string.Empty;
    private bool _isError;
    private bool _isApproved;
    private bool _isComplete;
    private string? _retryPrompt;
    private string _steps = string.Empty;
    private bool _detailsExpanded;
    private IReadOnlyList<AgentActivityLine> _activityLines = [];
    private string _activityStatus = "thinking\u2026";
    private string _elapsedText = "0s";
    private string? _workedFor;
    private int _activitySteps;

    // Live activity (13-12-26): while the answer is being worked on, the bubble shows what
    // SentinelGPT is doing, its newest steps (finished ones ticked) and a seconds count; afterwards
    // it folds into "Worked for 14s" on the details button. AgentActivity holds the wording.
    public DateTime? StartedAt { get; set; }

    public IReadOnlyList<AgentActivityLine> ActivityLines
    {
        get => _activityLines;
        private set
        {
            _activityLines = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActivityLines));
        }
    }

    public bool HasActivityLines => _activityLines.Count > 0 && !IsComplete;

    // Present tense, like a messaging app's "typing...": "searching...", "writing...".
    public string ActivityStatus
    {
        get => _activityStatus;
        private set
        {
            if (_activityStatus == value) return;
            _activityStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActivityHeadline));
        }
    }

    public string ActivityHeadline => char.ToUpperInvariant(_activityStatus[0]) + _activityStatus[1..];

    public string ElapsedText
    {
        get => _elapsedText;
        private set
        {
            if (_elapsedText == value) return;
            _elapsedText = value;
            OnPropertyChanged();
        }
    }

    public bool ShowActivity => IsAssistant && !IsComplete && !IsSystemNotice;

    // The server agent's steps so far (and whether the answer is being written yet).
    public void ShowSteps(IReadOnlyList<string> steps, bool writing)
    {
        _activitySteps = steps.Count;
        ActivityLines = AgentActivity.Lines(steps);
        ActivityStatus = AgentActivity.Status(steps.Count > 0 ? steps[^1] : null, writing);
    }

    // This Mac's own agent: one tool at a time, or thinking, or writing.
    private readonly List<string> _localSteps = [];

    public void AddLocalStep(string step)
    {
        if (_localSteps.Count > 0 && _localSteps[^1] == step) return;
        _localSteps.Add(step);
        ShowSteps(_localSteps, writing: false);
    }

    public void ShowThinking() => ActivityStatus = AgentActivity.Status(null, thinking: true);

    public void ShowWriting() => ActivityStatus = AgentActivity.Status(null, writing: true);

    public void ShowStatus(string status) => ActivityStatus = status;

    public void Tick(DateTime now)
    {
        if (StartedAt is { } started) ElapsedText = AgentActivity.Elapsed(now - started);
    }

    public string DetailsLabel => _workedFor is { } worked ? $"{worked} \u00B7 What this answer used" : "What this answer used";

    public bool DetailsExpanded
    {
        get => _detailsExpanded;
        set
        {
            _detailsExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetailsIconSource));
        }
    }

    // The disclosure chevron on "What this answer used": right while folded, down while open.
    public ImageSource? DetailsIconSource =>
        SfSymbolImageSource.Get(DetailsExpanded ? "chevron.down" : "chevron.right", "#D6D3D1", 11);

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsUser { get; } = isUser;
    public bool IsAssistant => !IsUser;

    // SentinelGPT's agent (30-10-26): what it looked up and did, and the cards for its changes.
    public string Steps
    {
        get => _steps;
        set
        {
            _steps = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSteps));
        }
    }

    public bool HasSteps => _steps.Length > 0;

    public System.Collections.ObjectModel.ObservableCollection<AgentActionItem> Actions { get; } = [];

    public string Text
    {
        get => _text;
        set
        {
            _text = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasText));
            OnPropertyChanged(nameof(ShowStreamingCaret));
            OnPropertyChanged(nameof(FormattedText));
        }
    }

    public bool HasText => _text.Length > 0;

    // Native MAUI labels do not understand Markdown. Both sides of the chat are drawn as styled
    // spans (yours too since 12-12-26: pasted Markdown or HTML reads back formatted, never as source);
    // Copy still copies the text exactly as it was written.
    public FormattedString FormattedText
    {
        get
        {
            var formatted = new FormattedString();
            foreach (var run in ChatMarkdown.Parse(_text)) formatted.Spans.Add(SpanFor(run));
            return formatted;
        }
    }

    private static Span SpanFor(ChatMarkdown.Run run)
    {
        var span = new Span
        {
            Text = run.Text,
            FontAttributes = run.Style switch
            {
                ChatMarkdown.Style.Bold or ChatMarkdown.Style.Heading => FontAttributes.Bold,
                ChatMarkdown.Style.Italic or ChatMarkdown.Style.Quote => FontAttributes.Italic,
                ChatMarkdown.Style.BoldItalic => FontAttributes.Bold | FontAttributes.Italic,
                _ => FontAttributes.None
            },
            FontFamily = run.Style == ChatMarkdown.Style.Code ? "Menlo" : null,
            FontSize = run.Style switch { ChatMarkdown.Style.Heading => 17, ChatMarkdown.Style.Code => 13, _ => 14 },
            TextColor = run.Style switch
            {
                ChatMarkdown.Style.Link => Color.FromArgb("#60A5FA"),
                ChatMarkdown.Style.Code => Color.FromArgb("#E7E5E4"),
                ChatMarkdown.Style.Quote or ChatMarkdown.Style.Muted => Color.FromArgb("#A8A29E"),
                _ => Color.FromArgb("#FAFAF9")
            },
            TextDecorations = run.Style switch
            {
                ChatMarkdown.Style.Link => TextDecorations.Underline,
                ChatMarkdown.Style.Strike => TextDecorations.Strikethrough,
                _ => TextDecorations.None
            }
        };
        // A web or mail link opens in the default browser or mail app when clicked.
        if (run.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var target)
            && target.Scheme is "http" or "https" or "mailto")
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await Launcher.Default.OpenAsync(target);
            span.GestureRecognizers.Add(tap);
        }
        return span;
    }


    // A caret while tokens are still arriving, so a paused stream is visibly distinguishable
    // from a finished answer - without it, a model that stalls mid-sentence looks like a model
    // that simply ended mid-sentence.
    public bool ShowStreamingCaret => IsAssistant && !IsComplete && HasText && !IsSystemNotice;

    public bool IsError
    {
        get => _isError;
        set
        {
            _isError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BubbleColor));
        }
    }

    // Answers use the admin theme's raised surface and notices use its inset surface.
    public Color BubbleColor => IsError ? Color.FromArgb("#2B1515")
        : IsSystemNotice ? Color.FromArgb("#191715")
        : Color.FromArgb("#211E1B");

    // Local output from a slash command, not something the model said. Styled and labelled
    // differently on purpose: presenting the app's own answer in an identical bubble would let a
    // user believe the assistant knows things it was never told.
    public bool IsSystemNotice { get; init; }

    public bool IsModelAnswer => IsAssistant && !IsSystemNotice;

    // Command output is a list of names and usages; a proportional font ruins the alignment.
    public string TextFontFamily => IsSystemNotice ? "Menlo" : string.Empty;

    public bool IsApproved
    {
        get => _isApproved;
        set
        {
            _isApproved = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ApproveIconSource));
        }
    }

    // A filled glyph once approved mirrors SF Symbols' own outline/filled convention for a
    // toggled state (the same visual language as Apple's own "liked" indicators).
    // Auto (29-11-26): the model it chose for this answer and the job it read the prompt as, so Retry
    // can count against that pair and try another model; ModelNote is the "why" for the details.
    public string? AnsweredBy { get; set; }
    public GwsBusinessSuite.OllamaKit.ModelJob? AnsweredJob { get; set; }
    public string? ModelNote { get; set; }

    // Copy (29-11-26): a Mac Label can't be selected, so each message copies whole. The icon turns
    // into a checkmark for a moment after a copy.
    private bool _justCopied;

    public bool JustCopied
    {
        get => _justCopied;
        set
        {
            _justCopied = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CopyIconSource));
        }
    }

    public ImageSource? CopyIconSource => SfSymbolImageSource.Get(JustCopied ? "checkmark" : "doc.on.doc", "#78716C", 13);

    public ImageSource? ApproveIconSource =>
        SfSymbolImageSource.Get(IsApproved ? "hand.thumbsup.fill" : "hand.thumbsup", "#78716C");

    // Set once a turn resolves (successfully or not) - lets the transcript template hide the
    // approve/speak/retry row while a streaming answer is still arriving.
    public bool IsComplete
    {
        get => _isComplete;
        set
        {
            _isComplete = value;
            if (value && StartedAt is { } started && _workedFor is null)
            {
                _workedFor = AgentActivity.WorkedFor(DateTime.UtcNow - started, _activitySteps);
                OnPropertyChanged(nameof(DetailsLabel));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowActivity));
            OnPropertyChanged(nameof(HasActivityLines));
            OnPropertyChanged(nameof(ShowStreamingCaret));
        }
    }

    // Only meaningful on the most recent assistant message; the page clears this on every other
    // message when a new turn starts so at most one "Retry" affordance is ever visible.
    public string? RetryPrompt
    {
        get => _retryPrompt;
        set
        {
            _retryPrompt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasRetryPrompt));
        }
    }

    public bool HasRetryPrompt => RetryPrompt is not null;

    // "Retry" after a failure; "Try another model" under Auto after an answer (29-11-26).
    private string _retryLabel = "Retry";

    public string RetryLabel
    {
        get => _retryLabel;
        set
        {
            _retryLabel = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
