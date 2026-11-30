using System.ComponentModel;
using System.Runtime.CompilerServices;
using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.App;

// One row in the model library. Mutable and observable rather than a plain record because a row
// changes state in place while its download runs ("Install" -> "12%" -> "Installed") - rebuilding
// the whole list on each progress line would fight the CollectionView for scroll position.
public sealed class BrowsableModelViewModel(BrowsableModel entry) : INotifyPropertyChanged
{
    private readonly SuggestedModel model = entry.Model;
    private bool _isInstalled = entry.IsInstalled;
    private string? _progress;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => model.Name;

    public string Description => model.Description;

    // Tool support is stated on every row, not just the ones lacking it: "no tools" only reads
    // as a warning if "tools" is visible elsewhere for contrast. Installed models show what Ollama
    // reports (size, tools, vision, thinking) rather than the catalogue's guess (29-11-26).
    public string Headline => entry.Headline;

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (_isInstalled == value) return;
            _isInstalled = value;
            Raise(nameof(IsInstalled));
            Raise(nameof(ActionText));
            Raise(nameof(CanInstall));
        }
    }

    public string? Progress
    {
        get => _progress;
        set
        {
            if (_progress == value) return;
            _progress = value;
            Raise(nameof(Progress));
            Raise(nameof(ActionText));
            Raise(nameof(CanInstall));
        }
    }

    // This Mac's scorecard for the model (29-11-26), under its description; red when a job scored
    // lower than the run before.
    private ModelScore? _score;

    public ModelScore? Score
    {
        get => _score;
        set
        {
            _score = value;
            Raise(nameof(Score));
            Raise(nameof(ScoreLine));
            Raise(nameof(HasScore));
            Raise(nameof(ScoreColor));
        }
    }

    public string ScoreLine => _score is null ? string.Empty : $"Scored {_score.ScoredAt.ToLocalTime():dd-MM-yy HH:mm}: {_score.Summary}";

    public bool HasScore => _score is not null;

    public Color ScoreColor => _score is { Dropped.Count: > 0 } ? Color.FromArgb("#F87171") : Color.FromArgb("#A8A29E");

    public string ActionText => _progress ?? (_isInstalled ? "Installed" : "Install");

    // Disabled both while a download is in flight and once the model is present, so the same
    // button can't queue a second pull of something already arriving.
    public bool CanInstall => _progress is null && !_isInstalled;

    private void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
